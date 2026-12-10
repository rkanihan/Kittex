using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Kittex.Core;

namespace Kittex.Desktop;

internal sealed record ComposerModelChoice(
    ChatConnection Connection,
    string ModelId);

public partial class MainWindow
{
    private readonly List<ChatConnection> _connections = [];
    private readonly Dictionary<string, bool> _keyPresence = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<string>> _validatedModels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<string>> _persistedModelCatalogs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _codexLimitsByConnection = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _codexCustomExecutables = new(StringComparer.Ordinal);
    private ChatConnection _selectedConnection = DemoConnection;
    private ChatConnection _confirmedConnection = DemoConnection;
    private Func<DestinationSwitchPreview, Task<bool>>? _destinationSwitchApprover;
    private Func<CodexApprovalRequest, CancellationToken, Task<CodexApprovalDecision>>? _codexApprovalApprover;
    private Func<CancellationToken, Task<CodexAppServerClient>>? _codexClientFactoryOverride;

    internal void ConfigureCodexOverridesForSelfCheck(
        Func<CancellationToken, Task<CodexAppServerClient>>? clientFactory,
        Func<CodexApprovalRequest, CancellationToken, Task<CodexApprovalDecision>>? approvalApprover)
    {
        _codexClientFactoryOverride = clientFactory;
        _codexApprovalApprover = approvalApprover;
    }

    internal ChatConnection SelectedConnection => _selectedConnection;
    internal IReadOnlyList<ChatConnection> AllMenuConnectionsForSelfCheck => OrderedConnections().Prepend(DemoConnection).ToArray();
    internal IReadOnlyDictionary<string, IReadOnlyList<string>> PersistedModelCatalogsForSelfCheck => _persistedModelCatalogs;

    internal static string ProviderName(string provider) => provider switch
    {
        "openai" => "OpenAI API",
        "anthropic" => "Anthropic API",
        "gemini" => "Gemini API",
        "deepseek" => "DeepSeek API",
        "grok" => "xAI Grok API",
        "compatible" => "Compatible endpoint",
        "codex" => "OpenAI Codex",
        "claude-code" => "Claude Code",
        _ => "Local demo",
    };

    internal static string AccountLabel(ChatConnection connection)
    {
        if (connection.Provider == "local")
            return connection.DisplayName;

        string baseLabel = connection.DisplayName == ProviderName(connection.Provider)
            ? connection.DisplayName
            : $"{connection.DisplayName} · {ProviderName(connection.Provider)}";
        string badge = ExternalClientManager.GetRouteBadge(connection.AccessKind);
        return $"{baseLabel} · {badge}";
    }

    internal static string FormatCapabilitiesSummary(EndpointCapabilities? caps)
    {
        var effective = caps ?? OpenAiCompatibleChatProvider.BaselineCapabilities;
        var enabled = new List<string>(7);
        if (effective.Text) enabled.Add("Text");
        if (effective.Streaming) enabled.Add("Streaming");
        if (effective.Vision) enabled.Add("Vision");
        if (effective.Attachments) enabled.Add("Attachments");
        if (effective.Tools) enabled.Add("Tools");
        if (effective.Citations) enabled.Add("Citations");
        if (effective.Audio) enabled.Add("Audio");
        return enabled.Count == 0 ? "None" : string.Join(", ", enabled);
    }

    private static ComboBoxItem PickerItem(string label, object value)
    {
        var item = new ComboBoxItem
        {
            Content = label,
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

    internal static bool RequiresStoredApiKey(ChatConnection connection) =>
        connection.Provider is "openai" or "anthropic" or "gemini" or "deepseek" or "grok" &&
        connection.AccessKind == ConnectionAccessKind.NativeChat;

    internal bool IsConnectionReadyToSend(ChatConnection connection)
    {
        if (connection.Provider == "local")
            return true;

        if (connection.LifecycleState != SessionLifecycleState.Active)
            return false;

        if (connection.AccessKind == ConnectionAccessKind.ExternalHandoff ||
            connection.Provider == "claude-code")
        {
            return false;
        }

        if (connection.Provider == "codex" && connection.AccessKind != ConnectionAccessKind.SubscriptionSession)
            return false;

        if (string.IsNullOrWhiteSpace(connection.Model))
            return false;

        if (connection.Provider == "compatible")
        {
            return !string.IsNullOrWhiteSpace(connection.EndpointBaseUrl) ||
                   !string.IsNullOrWhiteSpace(connection.EndpointOrigin);
        }

        return !RequiresStoredApiKey(connection) || HasKey(connection.Id);
    }

    private void ApplyPhase1ConnectionsSnapshot(
        IReadOnlyList<ChatConnection> list,
        IReadOnlyDictionary<string, ConnectionModelCatalogRecord> catalogs)
    {
        _connections.Clear();
        _connections.AddRange(list);

        _persistedModelCatalogs.Clear();
        foreach (var (connId, catRecord) in catalogs)
            _persistedModelCatalogs[connId] = catRecord.Models;

        if (_selectedConnection.Id != DemoConnection.Id)
        {
            var refreshedSelected = _connections.FirstOrDefault(c => string.Equals(c.Id, _selectedConnection.Id, StringComparison.Ordinal));
            _selectedConnection = refreshedSelected ?? DemoConnection;
            _confirmedConnection = _selectedConnection;
            if (RequiresStoredApiKey(_selectedConnection))
            {
                try
                {
                    _keyPresence[_selectedConnection.Id] = _credentialStore.HasKey(_selectedConnection.Id);
                }
                catch (Exception)
                {
                    _keyPresence[_selectedConnection.Id] = false;
                }
            }
        }

        RefreshConnectionPickers();
    }

    private async Task HydrateRemainingStoredConnectionKeysAsync()
    {
        if (_connections.Count == 0 || _closing)
            return;

        var snapshot = _connections.ToArray();
        var presence = await InStorageAsync(() =>
        {
            var map = new Dictionary<string, bool>(snapshot.Length, StringComparer.Ordinal);
            foreach (var conn in snapshot)
            {
                try
                {
                    map[conn.Id] = _credentialStore.HasKey(conn.Id);
                }
                catch (Exception)
                {
                    map[conn.Id] = false;
                }
            }
            return map;
        });

        if (_closing)
            return;

        foreach (var (id, hasSecret) in presence)
            _keyPresence[id] = hasSecret;

        RefreshComposerModelAndThinkingOnUi();
    }

    internal async Task LoadConnectionsAsync()
    {
        try
        {
            var saved = await InStorageAsync(() =>
            {
                var list = _store!.ListConnections();
                var catalogs = _store.ListConnectionModelCatalogs();
                var presence = new Dictionary<string, bool>(StringComparer.Ordinal);
                foreach (var conn in list)
                {
                    try
                    {
                        presence[conn.Id] = _credentialStore.HasKey(conn.Id);
                    }
                    catch (Exception)
                    {
                        presence[conn.Id] = false;
                    }
                }
                return (list, catalogs, presence);
            });

            _connections.Clear();
            _connections.AddRange(saved.list);

            _persistedModelCatalogs.Clear();
            foreach (var (connId, catRecord) in saved.catalogs)
                _persistedModelCatalogs[connId] = catRecord.Models;

            foreach (var (id, hasSecret) in saved.presence)
                _keyPresence[id] = hasSecret;

            if (_selectedConnection.Id != DemoConnection.Id)
            {
                var refreshedSelected = _connections.FirstOrDefault(c => string.Equals(c.Id, _selectedConnection.Id, StringComparison.Ordinal));
                _selectedConnection = refreshedSelected ?? DemoConnection;
                _confirmedConnection = _selectedConnection;
            }
        }
        catch (Exception)
        {
            ShowNotice("Kittex couldn’t read the saved connections.", "settings", "read_failed");
        }

        RefreshConnectionPickers();
    }

    private void RememberConnection(ChatConnection connection)
    {
        _connections.RemoveAll(existing => existing.Id == connection.Id);
        _connections.Add(connection);
        if (_selectedConnection.Id == connection.Id)
            _selectedConnection = connection;
        if (_confirmedConnection.Id == connection.Id)
            _confirmedConnection = connection;
    }

    private IEnumerable<ChatConnection> OrderedConnections() =>
        _connections.OrderBy(AccountLabel, StringComparer.CurrentCultureIgnoreCase);

    internal IReadOnlyList<string> GetMergedModelsForConnection(ChatConnection connection)
    {
        _validatedModels.TryGetValue(connection.Id, out var validated);
        _persistedModelCatalogs.TryGetValue(connection.Id, out var persisted);

        IReadOnlyList<string>? discovered = null;
        if (validated is { Count: > 0 } && persisted is { Count: > 0 })
        {
            discovered = validated.Concat(persisted).Distinct(StringComparer.Ordinal).ToArray();
        }
        else if (validated is { Count: > 0 })
        {
            discovered = validated;
        }
        else if (persisted is { Count: > 0 })
        {
            discovered = persisted;
        }

        return ProviderModelCatalog.MergeAvailableModels(connection, discovered);
    }

    internal static string FormatComposerModelPillLabel(ChatConnection connection)
    {
        if (connection.Provider == "local")
        {
            string localModel = string.IsNullOrWhiteSpace(connection.Model) ? "Scripted" : connection.Model;
            return $"{connection.DisplayName} · {localModel} ▾";
        }

        string modelLabel = string.IsNullOrWhiteSpace(connection.Model) ? "Choose model" : connection.Model;
        return $"{connection.DisplayName} · {modelLabel} ▾";
    }

    internal void RefreshConnectionPickers()
    {
        if (_selectedConnection.Id != DemoConnection.Id)
        {
            var latest = _connections.FirstOrDefault(c => string.Equals(c.Id, _selectedConnection.Id, StringComparison.Ordinal));
            if (latest is not null)
                _selectedConnection = latest;
            else
                _selectedConnection = DemoConnection;
        }
        _confirmedConnection = _selectedConnection;

        RefreshComposerModelAndThinkingOnUi();
        RefreshControls();
    }

    internal void RefreshComposerModelAndThinkingOnUi()
    {
        var active = _selectedConnection;
        if (ComposerModelButton is not null)
        {
            ComposerModelButton.Content = FormatComposerModelPillLabel(active);
        }

        if (ComposerModelMenuPanel is not null)
        {
            ComposerModelMenuPanel.Children.Clear();
            foreach (var conn in OrderedConnections().Prepend(DemoConnection))
            {
                bool isSelectedConn = string.Equals(conn.Id, active.Id, StringComparison.Ordinal);
                var groupHeader = new StackPanel { Spacing = 1, Margin = new Thickness(4, 3, 4, 1) };
                groupHeader.Children.Add(new TextBlock
                {
                    Text = AccountLabel(conn),
                    FontWeight = FontWeight.SemiBold,
                    FontSize = 11,
                    Foreground = Palette(isSelectedConn ? "AccentRose" : "SecondaryInk"),
                    TextWrapping = TextWrapping.Wrap
                });

                if (conn.Provider != "local")
                {
                    groupHeader.Children.Add(new TextBlock
                    {
                        Text = DestinationSwitchInspector.FormatDataDestinationLabel(conn),
                        FontSize = 10,
                        Foreground = Palette("SecondaryInk"),
                        TextWrapping = TextWrapping.Wrap
                    });
                }

                ComposerModelMenuPanel.Children.Add(groupHeader);

                var models = GetMergedModelsForConnection(conn);
                if (models.Count == 0)
                {
                    var emptyChoice = new ComposerModelChoice(conn, "");
                    var selectAccountBtn = new Button
                    {
                        Tag = emptyChoice,
                        Content = isSelectedConn ? "● Enter custom model ID below…" : "Select connection…",
                        FontSize = 12,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                        Padding = new Thickness(10, 4),
                        MinHeight = 26
                    };
                    selectAccountBtn.Classes.Add("quiet");
                    AutomationProperties.SetName(selectAccountBtn, AccountLabel(conn));
                    selectAccountBtn.Click += (_, _) =>
                    {
                        ComposerModelFlyout?.Hide();
                        StartAction(() => SelectComposerModelChoiceInUiAsync(emptyChoice.Connection, emptyChoice.ModelId));
                    };
                    ComposerModelMenuPanel.Children.Add(selectAccountBtn);
                }
                else
                {
                    foreach (string modelId in models)
                    {
                        bool isCurrent = isSelectedConn && string.Equals(modelId, active.Model, StringComparison.Ordinal);
                        var choice = new ComposerModelChoice(conn, modelId);
                        var modelBtn = new Button
                        {
                            Tag = choice,
                            Content = isCurrent ? $"● {modelId}" : modelId,
                            FontSize = 12,
                            FontWeight = isCurrent ? FontWeight.SemiBold : FontWeight.Normal,
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                            HorizontalContentAlignment = HorizontalAlignment.Left,
                            Padding = new Thickness(10, 4),
                            MinHeight = 26
                        };
                        modelBtn.Classes.Add("quiet");
                        AutomationProperties.SetName(modelBtn, $"{AccountLabel(conn)} · {modelId}");
                        ToolTip.SetTip(modelBtn, $"{AccountLabel(conn)} · {modelId}");
                        modelBtn.Click += (_, _) =>
                        {
                            ComposerModelFlyout?.Hide();
                            StartAction(() => SelectComposerModelChoiceInUiAsync(choice.Connection, choice.ModelId));
                        };
                        ComposerModelMenuPanel.Children.Add(modelBtn);
                    }
                }
            }
        }

        RefreshComposerThinkingMenuOnUi(active);
    }

    private void RefreshComposerThinkingMenuOnUi(ChatConnection active)
    {
        if (ComposerThinkingButton is null || ComposerThinkingMenuPanel is null)
            return;

        var supported = ProviderModelCatalog.GetSupportedThinkingEfforts(active.Provider, active.Model);
        ComposerThinkingMenuPanel.Children.Clear();
        if (supported.Count == 0)
        {
            ComposerThinkingButton.IsVisible = false;
            return;
        }

        ComposerThinkingButton.IsVisible = true;
        var currentEffort = ProviderModelCatalog.NormalizeThinkingEffort(active.Provider, active.Model, active.ThinkingEffort);
        string activeLabel = ThinkingEffortFormatters.FormatDisplayLabel(currentEffort, active.Provider);
        ComposerThinkingButton.Content = $"Thinking: {activeLabel} ▾";
        ToolTip.SetTip(ComposerThinkingButton, $"Thinking effort: {activeLabel} ({active.Model})");

        foreach (var effort in supported)
        {
            string optLabel = ThinkingEffortFormatters.FormatDisplayLabel(effort, active.Provider);
            bool isSelected = effort == currentEffort;
            var capturedEffort = effort;
            var optBtn = new Button
            {
                Tag = capturedEffort,
                Content = isSelected ? $"● {optLabel}" : optLabel,
                FontSize = 12,
                FontWeight = isSelected ? FontWeight.SemiBold : FontWeight.Normal,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 4),
                MinHeight = 26
            };
            optBtn.Classes.Add("quiet");
            AutomationProperties.SetName(optBtn, $"Thinking {optLabel}");
            optBtn.Click += (_, _) =>
            {
                ComposerThinkingFlyout?.Hide();
                StartAction(() => SetThinkingEffortInUiAsync(capturedEffort));
            };
            ComposerThinkingMenuPanel.Children.Add(optBtn);
        }
    }

    private void ComposerModelFlyoutOpened(object? sender, EventArgs e)
    {
        RefreshComposerModelAndThinkingOnUi();
        RefreshControls();
    }

    private void ComposerRefreshModelsClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () => { _ = await RefreshComposerModelCatalogInUiAsync(); });

    private void ComposerCustomModelInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            StartAction(async () => { _ = await ApplyCustomModelFromComposerInUiAsync(); });
        }
    }

    private void ComposerApplyCustomModelClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () => { _ = await ApplyCustomModelFromComposerInUiAsync(); });

    private void ComposerManageConnectionsClicked(object? sender, RoutedEventArgs e)
    {
        ComposerModelFlyout?.Hide();
        OpenSettings(sender, e);
    }

    private void ComposerClientStatusClicked(object? sender, RoutedEventArgs e)
    {
        ComposerModelFlyout?.Hide();
        InspectOrLaunchClientClicked(sender, e);
    }

    internal async Task<bool> SelectComposerModelChoiceInUiAsync(ChatConnection targetConnection, string modelId)
    {
        ArgumentNullException.ThrowIfNull(targetConnection);
        string trimmedModel = (modelId ?? "").Trim();

        if (string.Equals(targetConnection.Id, _selectedConnection.Id, StringComparison.Ordinal))
        {
            if (targetConnection.Provider == "local")
            {
                string effectiveLocal = string.IsNullOrWhiteSpace(trimmedModel) ? "Scripted" : trimmedModel;
                _selectedConnection = targetConnection with { Model = effectiveLocal, ThinkingEffort = ThinkingEffort.Default };
                _confirmedConnection = _selectedConnection;
                RefreshConnectionPickers();
                FocusComposer();
                return true;
            }

            if (string.IsNullOrWhiteSpace(trimmedModel) || string.Equals(trimmedModel, _selectedConnection.Model, StringComparison.Ordinal))
            {
                RefreshConnectionPickers();
                return true;
            }

            var normalizedEffort = ProviderModelCatalog.NormalizeThinkingEffort(
                _selectedConnection.Provider,
                trimmedModel,
                _selectedConnection.ThinkingEffort);
            var updated = await PersistModelAndThinkingUpdateAsync(_selectedConnection, trimmedModel, normalizedEffort);
            RememberConnection(updated);
            _selectedConnection = updated;
            _confirmedConnection = updated;
            RefreshConnectionPickers();
            FocusComposer();
            return true;
        }

        string chosenModel = string.IsNullOrWhiteSpace(trimmedModel) ? targetConnection.Model : trimmedModel;
        var candidate = targetConnection with
        {
            Model = chosenModel,
            ThinkingEffort = ProviderModelCatalog.NormalizeThinkingEffort(
                targetConnection.Provider,
                chosenModel,
                targetConnection.ThinkingEffort)
        };

        bool approved = await ApplyConnectionSelectionAsync(_selectedConnection, candidate);
        if (!approved)
            return false;

        if (candidate.Provider != "local" &&
            (!string.Equals(chosenModel, targetConnection.Model, StringComparison.Ordinal) ||
             candidate.ThinkingEffort != targetConnection.ThinkingEffort))
        {
            var persisted = await PersistModelAndThinkingUpdateAsync(candidate, chosenModel, candidate.ThinkingEffort);
            RememberConnection(persisted);
            _selectedConnection = persisted;
            _confirmedConnection = persisted;
            RefreshConnectionPickers();
        }

        FocusComposer();
        return true;
    }

    private async Task<ChatConnection> PersistModelAndThinkingUpdateAsync(
        ChatConnection baseConnection,
        string newModel,
        ThinkingEffort effort)
    {
        var updated = await InStorageAsync(() =>
            _store!.UpdateConnectionModelAndThinking(baseConnection.Id, newModel, effort));

        if (baseConnection.Provider == "compatible" &&
            (!string.IsNullOrWhiteSpace(baseConnection.EndpointBaseUrl) || !string.IsNullOrWhiteSpace(baseConnection.EndpointOrigin)))
        {
            try
            {
                string? optionalKey = await InStorageAsync(() => _credentialStore.ReadKey(baseConnection.Id));
                var compat = new OpenAiCompatibleChatProvider(_http, () => optionalKey);
                var probe = await compat.ProbeEndpointAsync(updated, CancellationToken.None, probeCapabilitiesEndpoint: true);
                updated = await InStorageAsync(() => _store!.UpdateConnectionCapabilities(updated.Id, probe.Capabilities));
            }
            catch (Exception)
            {
            }
        }

        return updated;
    }

    internal async Task<ChatConnection> SetThinkingEffortInUiAsync(ThinkingEffort effort)
    {
        var active = _selectedConnection;
        var normalized = ProviderModelCatalog.NormalizeThinkingEffort(active.Provider, active.Model, effort);
        if (active.Provider == "local" || _store is null)
        {
            _selectedConnection = active with { ThinkingEffort = ThinkingEffort.Default };
            _confirmedConnection = _selectedConnection;
            RefreshConnectionPickers();
            return _selectedConnection;
        }

        var updated = await InStorageAsync(() =>
            _store.UpdateConnectionModelAndThinking(active.Id, active.Model, normalized));
        RememberConnection(updated);
        _selectedConnection = updated;
        _confirmedConnection = updated;
        RefreshConnectionPickers();
        FocusComposer();
        return updated;
    }

    internal async Task<IReadOnlyList<string>> RefreshComposerModelCatalogInUiAsync(ChatConnection? connectionOverride = null)
    {
        var conn = connectionOverride ?? _selectedConnection;
        if (conn.Provider is "local" or "claude-code" || _store is null)
        {
            var fallback = ProviderModelCatalog.GetCuratedModels(conn.Provider);
            RefreshConnectionPickers();
            return fallback;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            IReadOnlyList<string> discovered;

            if (conn.Provider == "codex")
            {
                string? customExe = _codexCustomExecutables.GetValueOrDefault(conn.Id);
                await using var codexClient = _codexClientFactoryOverride is not null
                    ? await _codexClientFactoryOverride(timeout.Token)
                    : await CodexAppServerClient.StartAsync(customExe, _activeProject?.RootPath ?? conn.WorkspaceId, cancellationToken: timeout.Token);
                var codexModels = await codexClient.ListModelsAsync(timeout.Token);
                discovered = codexModels.Select(static m => m.Model).Where(static s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToArray();
            }
            else if (conn.Provider == "compatible")
            {
                string? optionalKey = await InStorageAsync(() => _credentialStore.ReadKey(conn.Id));
                var compat = new OpenAiCompatibleChatProvider(_http, () => optionalKey);
                var probe = await compat.ProbeEndpointAsync(conn, timeout.Token, probeCapabilitiesEndpoint: true);
                var updatedCapsConn = await InStorageAsync(() => _store.UpdateConnectionCapabilities(conn.Id, probe.Capabilities));
                RememberConnection(updatedCapsConn);
                discovered = probe.Models;
            }
            else
            {
                string? apiKey = await InStorageAsync(() => _credentialStore.ReadKey(conn.Id));
                string? normOrigin = !string.IsNullOrWhiteSpace(conn.EndpointOrigin)
                    ? conn.EndpointOrigin
                    : (!string.IsNullOrWhiteSpace(conn.EndpointBaseUrl)
                        ? OriginCredentialGuard.NormalizeOrigin(conn.EndpointBaseUrl)
                        : null);
                discovered = await ProviderModelCatalog.ListAsync(
                    _http,
                    conn.Provider,
                    apiKey,
                    timeout.Token,
                    conn.WorkspaceId,
                    conn.EndpointBaseUrl,
                    normOrigin);
            }

            var savedCat = await InStorageAsync(() =>
                _store.SaveConnectionModelCatalog(conn.Id, conn.Provider, discovered));
            _persistedModelCatalogs[conn.Id] = savedCat.Models;
            _validatedModels[conn.Id] = savedCat.Models;
            RefreshConnectionPickers();
            ShowNotice($"Refreshed {savedCat.Models.Count} model(s) for {conn.DisplayName}.", NoticeSeverity.Info);
            RecordDiagnostic("catalog", "refreshed");
            return savedCat.Models;
        }
        catch (ProviderServiceException error)
        {
            ShowNotice(error.Message, "catalog", error.Kind.ToString());
            return GetMergedModelsForConnection(conn);
        }
        catch (OperationCanceledException)
        {
            ShowNotice("Model catalog refresh timed out.", "catalog", "timeout");
            return GetMergedModelsForConnection(conn);
        }
        catch (Exception)
        {
            ShowNotice("Kittex couldn’t refresh models from this provider.", "catalog", "read_failed");
            return GetMergedModelsForConnection(conn);
        }
    }

    internal async Task<bool> ApplyCustomModelFromComposerInUiAsync(string? customModelId = null)
    {
        string entered = (customModelId ?? ComposerCustomModelInput?.Text ?? "").Trim();
        if (entered.Length == 0 || entered.Any(static c => !char.IsAsciiLetterOrDigit(c) && !".:_-/".Contains(c)))
        {
            ShowNotice("Enter a valid model ID without spaces.", NoticeSeverity.Warning);
            return false;
        }

        var conn = _selectedConnection;
        if (conn.Provider == "local" || _store is null)
        {
            ShowNotice("Select or add an API or endpoint connection before applying a custom model ID.", NoticeSeverity.Warning);
            return false;
        }

        var existingDiscovered = _persistedModelCatalogs.GetValueOrDefault(conn.Id) ?? [];
        var nextCatalog = new[] { entered }.Concat(existingDiscovered).Distinct(StringComparer.Ordinal).ToArray();
        var normEffort = ProviderModelCatalog.NormalizeThinkingEffort(conn.Provider, entered, conn.ThinkingEffort);

        var (updatedConn, savedCat) = await InStorageAsync(() =>
        {
            var cat = _store.SaveConnectionModelCatalog(conn.Id, conn.Provider, nextCatalog);
            var upd = _store.UpdateConnectionModelAndThinking(conn.Id, entered, normEffort);
            return (upd, cat);
        });

        _persistedModelCatalogs[conn.Id] = savedCat.Models;
        RememberConnection(updatedConn);
        _selectedConnection = updatedConn;
        _confirmedConnection = updatedConn;
        if (ComposerCustomModelInput is not null)
            ComposerCustomModelInput.Text = "";
        ComposerModelFlyout?.Hide();
        RefreshConnectionPickers();
        FocusComposer();
        return true;
    }

    internal async Task<bool> ApplyConnectionSelectionAsync(ChatConnection previous, ChatConnection target)
    {
        ClearNotice();
        if (target.Provider != "local")
        {
            ChatConnection? effectiveCurrent = previous.Provider == "local" ? null : previous;
            bool quotaExhausted = previous.LifecycleState == SessionLifecycleState.QuotaExhausted;
            var switchPreview = DestinationSwitchInspector.Evaluate(
                effectiveCurrent,
                target,
                quotaExhausted,
                _completedHistory.Count);

            if (switchPreview.RequiresExplicitConfirmation)
            {
                bool approved = _destinationSwitchApprover is not null
                    ? await _destinationSwitchApprover(switchPreview)
                    : await WorkspaceDialogs.ConfirmDestinationSwitchAsync(this, switchPreview);

                if (!approved)
                {
                    _selectedConnection = previous;
                    _confirmedConnection = previous;
                    RefreshComposerModelAndThinkingOnUi();
                    RefreshControls();
                    return false;
                }
            }

            try
            {
                SetKeyPresence(target.Id, await InStorageAsync(() => _credentialStore.HasKey(target.Id)));
            }
            catch (Exception)
            {
                SetKeyPresence(target.Id, false);
                ShowNotice("Kittex couldn’t check this connection’s saved API key.", "settings", "read_failed");
            }
        }

        _selectedConnection = target;
        _confirmedConnection = target;
        RememberIfKnown(target);
        RefreshComposerModelAndThinkingOnUi();
        RefreshControls();
        return true;
    }

    private void RememberIfKnown(ChatConnection target)
    {
        if (target.Provider == "local")
            return;

        int idx = _connections.FindIndex(c => string.Equals(c.Id, target.Id, StringComparison.Ordinal));
        if (idx >= 0)
            _connections[idx] = target;
    }

    private void InspectOrLaunchClientClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        var conn = SelectedConnection;
        if (conn.Provider == "local")
            return;

        await WorkspaceDialogs.ShowClientStatusAndHandoffAsync(
            this,
            _externalClients,
            conn,
            _activeProject?.RootPath,
            _codexCustomExecutables.GetValueOrDefault(conn.Id),
            async (updatedConn, snapshot, customExe) =>
            {
                if (!string.IsNullOrWhiteSpace(customExe))
                    _codexCustomExecutables[updatedConn.Id] = customExe;
                else
                    _codexCustomExecutables.Remove(updatedConn.Id);

                if (snapshot?.RateLimits is { } limits)
                    _codexLimitsByConnection[updatedConn.Id] = limits.FormatSummary();
                else
                    _codexLimitsByConnection.Remove(updatedConn.Id);

                string[]? modelIds = null;
                if (snapshot?.Models is { Count: > 0 } codexModels)
                {
                    modelIds = codexModels.Select(m => m.Model).ToArray();
                    _validatedModels[updatedConn.Id] = modelIds;
                }

                var saved = await InStorageAsync(() =>
                {
                    var s = _store!.SaveConnection(updatedConn);
                    if (modelIds is { Length: > 0 })
                        _store.SaveConnectionModelCatalog(s.Id, s.Provider, modelIds);
                    return s;
                });
                if (modelIds is { Length: > 0 })
                    _persistedModelCatalogs[saved.Id] = modelIds;

                RememberConnection(saved);
                RefreshConnectionPickers();
            });
    });

    private async Task<IChatProvider?> PrepareProviderAsync(ChatConnection connection)
    {
        if (connection.Provider == "local")
            return _demo;

        if (connection.LifecycleState == SessionLifecycleState.QuotaExhausted)
        {
            ShowNotice(
                $"Subscription allowance on “{connection.DisplayName}” is exhausted. Paid API fallback is paused — explicitly select a paid API profile in the picker to continue.",
                "session",
                "quota_exhausted");
            return null;
        }

        if (connection.LifecycleState != SessionLifecycleState.Active)
        {
            ShowNotice(
                $"Connection “{connection.DisplayName}” is {ChatStore.FormatLifecycleState(connection.LifecycleState)}. Reactivate or sign in through Connections before sending.",
                "session",
                "session_inactive");
            return null;
        }

        if (connection.Provider == "claude-code" || connection.AccessKind == ConnectionAccessKind.ExternalHandoff)
        {
            await WorkspaceDialogs.ShowClientStatusAndHandoffAsync(this, _externalClients, connection, _activeProject?.RootPath);
            return null;
        }

        if (connection.Provider == "codex")
        {
            if (string.IsNullOrWhiteSpace(connection.Model))
            {
                ShowNotice("Inspect your Codex account and select a Codex model in Connections or Client status before sending.");
                return null;
            }

            string? customExe = _codexCustomExecutables.GetValueOrDefault(connection.Id);
            string? effectiveWorkspace = _activeProject?.RootPath ?? connection.WorkspaceId;

            return new CodexChatProvider(
                customExecutablePath: customExe,
                workingDirectory: effectiveWorkspace,
                approvalPolicy: "untrusted",
                approvalHandler: async (request, ct) =>
                {
                    if (_codexApprovalApprover is not null)
                        return await _codexApprovalApprover(request, ct);

                    return await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                        () => WorkspaceDialogs.PromptCodexApprovalAsync(this, request));
                },
                onSessionMetadata: (account, limits) =>
                {
                    string? entitlement = account.IsSignedIn ? account.FormatEntitlementBadge() : null;
                    string? limitsSummary = limits?.FormatSummary();
                    bool quotaExhausted = limits is { IsQuotaExhausted: true };

                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (!string.IsNullOrWhiteSpace(limitsSummary))
                            _codexLimitsByConnection[connection.Id] = limitsSummary;

                        var currentInMemory = _connections.FirstOrDefault(c => c.Id == connection.Id) ?? connection;
                        var updatedInMemory = currentInMemory with
                        {
                            AccountTier = entitlement ?? currentInMemory.AccountTier,
                            LifecycleState = quotaExhausted ? SessionLifecycleState.QuotaExhausted : currentInMemory.LifecycleState
                        };
                        if (updatedInMemory != currentInMemory)
                            RememberConnection(updatedInMemory);

                        RefreshControls();
                    });

                    if ((entitlement is not null && entitlement != connection.AccountTier) || quotaExhausted)
                    {
                        _ = InStorageAsync(() =>
                        {
                            var latest = _store!.GetConnection(connection.Id);
                            if (latest is null)
                                return;

                            var next = latest with
                            {
                                AccountTier = entitlement ?? latest.AccountTier,
                                LifecycleState = quotaExhausted ? SessionLifecycleState.QuotaExhausted : latest.LifecycleState
                            };
                            if (next != latest)
                            {
                                var saved = _store.SaveConnection(next);
                                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                                {
                                    RememberConnection(saved);
                                    RefreshControls();
                                });
                            }
                        });
                    }
                },
                onApprovalResolved: (_, decision) =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        RecordDiagnostic("codex_approval", decision.ToString()));
                },
                customClientFactory: _codexClientFactoryOverride);
        }

        string? key = null;
        try
        {
            key = await InStorageAsync(() => _credentialStore.ReadKey(connection.Id));
        }
        catch (Exception)
        {
            ShowNotice("Kittex couldn’t read the selected account’s API key. Check the key in Connections.", "settings", "read_failed");
            return null;
        }

        bool needsKey = RequiresStoredApiKey(connection);
        if ((needsKey && string.IsNullOrEmpty(key)) || string.IsNullOrWhiteSpace(connection.Model))
        {
            SetKeyPresence(connection.Id, !string.IsNullOrEmpty(key));
            RefreshConnectionPickers();
            ShowNotice(needsKey
                ? "Save an API key and select or enter a model in Connections before sending."
                : "Enter a model ID and endpoint URL in Connections before sending.");
            return null;
        }

        return ProviderRoutingHelper.CreateStreamingProvider(
            connection,
            _http,
            () => key,
            meta =>
            {
                if (meta.ApiTier != "unknown" && meta.ApiTier != connection.AccountTier)
                {
                    _ = InStorageAsync(() =>
                    {
                        var updated = _store!.UpdateConnectionAccountTier(connection.Id, meta.ApiTier);
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            RememberConnection(updated);
                            RefreshControls();
                        });
                    });
                }
            });
    }

    private void OpenSettings(object? sender, RoutedEventArgs e) => StartAction(ShowSettingsAsync);

    private async Task ShowSettingsAsync()
    {
        try
        {
            var imported = await InStorageAsync(() =>
            {
                if (!_store!.CanImportLegacyOpenAiConnection() || !_credentialStore.HasKey(ChatStore.LegacyOpenAiConnectionId))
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
            var dialog = new ChatDialog("Connections", width: 540);
            dialog.AddText("Configure native API accounts, local OpenAI-compatible endpoints, Codex subscription sessions, and Claude Code workspace handoffs. Secrets stay in the OS vault or the official vendor client.");
            var accounts = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "No connections saved" };
            AutomationProperties.SetName(accounts, "Saved connections");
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
            dialog.AddField("Saved connections", accounts);
            var remove = dialog.AddButton("Remove");
            var edit = dialog.AddButton("Edit");
            dialog.AddCancel("Close");
            var add = dialog.AddButton("Add connection", primary: true);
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
                SetKeyPresence(existing.Id, await InStorageAsync(() => _credentialStore.HasKey(existing.Id)));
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

        var dialog = new ChatDialog(current is null ? "Add connection" : "Edit connection", width: 560, maxHeight: 690);

        var provider = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        (string Label, string Id)[] providerChoices =
        [
            ("OpenAI API (Responses)", "openai"),
            ("Anthropic API (Messages)", "anthropic"),
            ("Google Gemini Developer API", "gemini"),
            ("DeepSeek API", "deepseek"),
            ("xAI Grok API", "grok"),
            ("Custom / Local OpenAI-Compatible Endpoint", "compatible"),
            ("OpenAI Codex App Server (Subscription)", "codex"),
            ("Anthropic Claude Code (External Handoff)", "claude-code")
        ];
        for (int idx = 0; idx < providerChoices.Length; idx++)
        {
            provider.Items.Add(PickerItem(providerChoices[idx].Label, providerChoices[idx].Id));
            if (current?.Provider == providerChoices[idx].Id)
                provider.SelectedIndex = idx;
        }
        if (provider.SelectedIndex < 0)
            provider.SelectedIndex = 0;

        string SelectedProvider() => (string)((ComboBoxItem)provider.SelectedItem!).Tag!;

        var accessCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        accessCombo.Items.Add(PickerItem("Native chat", ConnectionAccessKind.NativeChat));
        accessCombo.Items.Add(PickerItem("Subscription session", ConnectionAccessKind.SubscriptionSession));
        accessCombo.Items.Add(PickerItem("External handoff", ConnectionAccessKind.ExternalHandoff));
        accessCombo.SelectedIndex = (int)(current?.AccessKind ?? ProviderRoutingHelper.DefaultAccessKindForProvider(SelectedProvider()));
        ConnectionAccessKind SelectedAccessKind() => (ConnectionAccessKind)((ComboBoxItem)accessCombo.SelectedItem!).Tag!;

        var billingCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        billingCombo.Items.Add(PickerItem("Work API", BillingProfileKind.WorkApi));
        billingCombo.Items.Add(PickerItem("Personal subscription", BillingProfileKind.PersonalSubscription));
        billingCombo.Items.Add(PickerItem("Personal API", BillingProfileKind.PersonalApi));
        billingCombo.Items.Add(PickerItem("Local endpoint", BillingProfileKind.LocalEndpoint));
        billingCombo.SelectedIndex = (int)(current?.BillingKind ?? ProviderRoutingHelper.DefaultBillingKindForProvider(SelectedProvider()));
        BillingProfileKind SelectedBillingKind() => (BillingProfileKind)((ComboBoxItem)billingCombo.SelectedItem!).Tag!;

        var lifecycleCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        lifecycleCombo.Items.Add(PickerItem("Active", SessionLifecycleState.Active));
        lifecycleCombo.Items.Add(PickerItem("Signed out", SessionLifecycleState.SignedOut));
        lifecycleCombo.Items.Add(PickerItem("Cancelled", SessionLifecycleState.Cancelled));
        lifecycleCombo.Items.Add(PickerItem("Expired", SessionLifecycleState.Expired));
        lifecycleCombo.Items.Add(PickerItem("Revoked", SessionLifecycleState.Revoked));
        lifecycleCombo.Items.Add(PickerItem("Subscription quota exhausted", SessionLifecycleState.QuotaExhausted));
        lifecycleCombo.SelectedIndex = (int)(current?.LifecycleState ?? SessionLifecycleState.Active);
        SessionLifecycleState SelectedLifecycle() => (SessionLifecycleState)((ComboBoxItem)lifecycleCombo.SelectedItem!).Tag!;

        var name = new TextBox { Text = current?.DisplayName, MaxLength = 80, PlaceholderText = "For example, Personal Plus, Work OpenAI, or Local Ollama" };
        var endpointInput = new TextBox { Text = current?.EndpointBaseUrl, MaxLength = 400, PlaceholderText = "http://127.0.0.1:11434/v1 (explicit origin binding)" };
        var key = new TextBox { PasswordChar = '●', MaxLength = 1200 };
        var workspace = new TextBox { Text = current?.WorkspaceId, MaxLength = 256, PlaceholderText = "Anthropic workspace ID or Google Cloud project ID" };
        var tierInput = new TextBox { Text = current?.AccountTier, MaxLength = 80, PlaceholderText = "Optional tier (free or paid)" };
        var clientExeInput = new TextBox { MaxLength = 400, PlaceholderText = "Optional codex / claude executable path" };
        var model = new TextBox { Text = current?.Model, MaxLength = 200, PlaceholderText = "Choose or enter a model ID" };
        var models = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Choose a discovered model" };

        AutomationProperties.SetName(provider, "Provider");
        AutomationProperties.SetName(accessCombo, "Route kind");
        AutomationProperties.SetName(billingCombo, "Billing profile");
        AutomationProperties.SetName(lifecycleCombo, "Session lifecycle state");
        AutomationProperties.SetName(name, "Account name");
        AutomationProperties.SetName(endpointInput, "Endpoint URL");
        AutomationProperties.SetName(key, "API key");
        AutomationProperties.SetName(workspace, "Workspace or project ID");
        AutomationProperties.SetName(model, "Model ID");
        AutomationProperties.SetName(models, "Discovered models");

        dialog.AddField("Provider", provider);
        dialog.AddField("Route & access kind", accessCombo);
        dialog.AddField("Billing profile", billingCombo);
        var lifecycleField = dialog.AddField("Session lifecycle", lifecycleCombo);
        dialog.AddField("Connection name", name);
        var endpointField = dialog.AddField("Endpoint URL (origin-bound)", endpointInput);
        var keyField = dialog.AddField("API key", key);
        var workspaceField = dialog.AddField("Workspace / Project ID (optional)", workspace);
        var tierField = dialog.AddField("Account tier (optional)", tierInput);
        var clientExeField = dialog.AddField("Client executable (optional)", clientExeInput);
        dialog.AddField("Model ID", model);
        var modelField = dialog.AddField("Discovered models", models);

        EndpointCapabilities? probedCapabilities = current?.Capabilities;
        var capabilitySummary = dialog.AddText("");
        var message = dialog.AddText("");
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);

        var pending = false;
        var discovered = current is null
            ? null
            : (_validatedModels.GetValueOrDefault(current.Id) ?? _persistedModelCatalogs.GetValueOrDefault(current.Id));
        string? probedCodexEntitlement = current?.Provider == "codex" ? current.AccountTier : null;
        string? probedCodexLimits = current is null ? null : _codexLimitsByConnection.GetValueOrDefault(current.Id);
        if (current is not null && _codexCustomExecutables.TryGetValue(current.Id, out var savedExe))
            clientExeInput.Text = savedExe;

        var removeKey = dialog.AddButton("Remove key");
        var checkClient = dialog.AddButton("Check client version");
        var codexSignIn = dialog.AddButton("ChatGPT sign-in…");
        var validate = dialog.AddButton("Test & probe");
        var cancel = dialog.AddCancel();
        var save = dialog.AddButton("Save connection", primary: true);
        CancellationTokenSource? editorLoginCts = null;

        string EnteredKey() => (key.Text ?? "").Trim();
        string? WorkspaceId() => SelectedProvider() is "anthropic" or "gemini" or "codex" or "claude-code" && !string.IsNullOrWhiteSpace(workspace.Text)
            ? workspace.Text.Trim()
            : null;

        bool StoredKey() => current is not null && HasKey(current.Id);

        void UpdateEditor()
        {
            string prov = SelectedProvider();
            bool isVendorCli = prov is "codex" or "claude-code";
            bool isCodex = prov == "codex" && SelectedAccessKind() == ConnectionAccessKind.SubscriptionSession;
            bool isCompatible = prov == "compatible";
            bool hasKey = StoredKey();

            provider.IsEnabled = !pending && current is null;
            accessCombo.IsEnabled = billingCombo.IsEnabled = lifecycleCombo.IsEnabled = !pending;
            name.IsEnabled = endpointInput.IsEnabled = key.IsEnabled = workspace.IsEnabled = tierInput.IsEnabled = clientExeInput.IsEnabled = model.IsEnabled = models.IsEnabled = !pending;

            lifecycleField.IsVisible = current is not null || isVendorCli;
            endpointField.IsVisible = isCompatible || prov is "deepseek" or "grok" or "gemini" || SelectedAccessKind() == ConnectionAccessKind.ExternalHandoff;
            keyField.IsVisible = !isVendorCli && SelectedAccessKind() != ConnectionAccessKind.ExternalHandoff;
            workspaceField.IsVisible = prov is "anthropic" or "gemini" or "codex" or "claude-code";
            workspace.PlaceholderText = isVendorCli
                ? "Optional default workspace folder path"
                : "Anthropic workspace ID or Google Cloud project ID";
            tierField.IsVisible = prov is "gemini" or "codex";
            tierInput.PlaceholderText = prov == "codex"
                ? "Detected automatically (for example, ChatGPT Plus · Codex entitlement)"
                : "Optional tier (free or paid)";
            clientExeField.IsVisible = isVendorCli;
            modelField.IsVisible = discovered is { Count: > 0 };

            key.PlaceholderText = isCompatible
                ? (hasKey ? "Key saved (optional). Enter to replace." : "Optional API key (bound to endpoint origin)")
                : (hasKey ? "Key saved. Enter a key to replace it." : "Enter the account’s API key");

            removeKey.IsVisible = current is not null && !isVendorCli;
            removeKey.IsEnabled = !pending && current is not null && (hasKey || keyReadFailed);

            checkClient.IsVisible = isVendorCli;
            checkClient.IsEnabled = !pending;

            codexSignIn.IsVisible = isCodex;
            codexSignIn.Content = editorLoginCts is not null ? "Cancel sign-in" : "ChatGPT sign-in…";
            codexSignIn.IsEnabled = !pending || editorLoginCts is not null;

            validate.IsVisible = isCodex || (!isVendorCli && SelectedAccessKind() != ConnectionAccessKind.ExternalHandoff);
            validate.Content = isCodex
                ? "Inspect account & models"
                : isCompatible
                    ? "Test & probe capabilities"
                    : "Validate & list models";
            validate.IsEnabled = !pending && (isCodex || isCompatible || hasKey || EnteredKey().Length > 0);
            cancel.IsEnabled = save.IsEnabled = !pending;

            if (isCompatible || probedCapabilities is not null)
            {
                capabilitySummary.Text = $"Capabilities: {FormatCapabilitiesSummary(probedCapabilities)}";
                capabilitySummary.IsVisible = true;
            }
            else if (isCodex && (!string.IsNullOrWhiteSpace(probedCodexEntitlement) || !string.IsNullOrWhiteSpace(probedCodexLimits)))
            {
                capabilitySummary.Text = string.Join(" · ",
                    new[] { probedCodexEntitlement, probedCodexLimits }.Where(s => !string.IsNullOrWhiteSpace(s)));
                capabilitySummary.IsVisible = true;
            }
            else
            {
                capabilitySummary.Text = "";
                capabilitySummary.IsVisible = false;
            }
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

        bool CheckCredentialInputs()
        {
            if (EnteredKey().Any(character => character is < '!' or > '~'))
            {
                Report("Enter an API key without spaces, line breaks, or non-ASCII characters.");
                key.Focus();
                return false;
            }

            if (SelectedProvider() is "anthropic" or "gemini" &&
                WorkspaceId() is { } workspaceId && workspaceId.Any(c => c is < '!' or > '~'))
            {
                Report("Enter a workspace or project ID without spaces.");
                workspace.Focus();
                return false;
            }

            string rawEndpoint = (endpointInput.Text ?? "").Trim();
            if (rawEndpoint.Length > 0)
            {
                try
                {
                    _ = OriginCredentialGuard.NormalizeOrigin(rawEndpoint);
                }
                catch (ProviderServiceException ex)
                {
                    Report(ex.Message);
                    endpointInput.Focus();
                    return false;
                }
            }
            else if (SelectedProvider() == "compatible")
            {
                Report("Configure an explicit HTTP or HTTPS endpoint URL for this compatible endpoint.");
                endpointInput.Focus();
                return false;
            }

            return true;
        }

        FillModels(discovered);
        Report(keyReadFailed ? "Kittex couldn’t read the saved key from the credential store."
            : discovered is not null ? "Connection validated for this session." : "");

        provider.SelectionChanged += (_, _) =>
        {
            if (current is null)
            {
                accessCombo.SelectedIndex = (int)ProviderRoutingHelper.DefaultAccessKindForProvider(SelectedProvider());
                billingCombo.SelectedIndex = (int)ProviderRoutingHelper.DefaultBillingKindForProvider(SelectedProvider());
            }
            probedCapabilities = null;
            FillModels(null);
            Report("");
        };
        accessCombo.SelectionChanged += (_, _) => UpdateEditor();
        models.SelectionChanged += (_, _) =>
        {
            if (models.SelectedItem is ComboBoxItem { Tag: string selected })
                model.Text = selected;
        };
        dialog.Closing += (_, args) => args.Cancel |= pending;
        dialog.Opened += (_, _) => name.Focus();

        checkClient.Click += async (_, _) =>
        {
            pending = true;
            UpdateEditor();
            try
            {
                var report = await _externalClients.InspectClientAsync(
                    SelectedProvider(),
                    _activeProject?.RootPath,
                    string.IsNullOrWhiteSpace(clientExeInput.Text) ? null : clientExeInput.Text.Trim());

                string wsNote = report.PreservedWorkspacePath is { Length: > 0 } p
                    ? $"\nPreserved workspace: {p}"
                    : "";
                Report($"{report.StatusMessage}\nFallback: {report.FallbackGuidance}{wsNote}");
            }
            finally
            {
                pending = false;
                UpdateEditor();
            }
        };

        void ApplyCodexStatusToEditor(CodexStatusSnapshot status)
        {
            probedCodexEntitlement = status.Account.IsSignedIn ? status.Account.FormatEntitlementBadge() : null;
            probedCodexLimits = status.RateLimits?.FormatSummary();
            if (!string.IsNullOrWhiteSpace(probedCodexEntitlement))
                tierInput.Text = probedCodexEntitlement;

            var modelIds = status.Models.Select(m => m.Model).ToArray();
            FillModels(modelIds);
            if (string.IsNullOrWhiteSpace(model.Text) && status.Models.Count > 0)
            {
                model.Text = (status.Models.FirstOrDefault(m => m.IsDefault) ?? status.Models[0]).Model;
            }

            if (!status.Account.IsSignedIn && status.Account.RequiresOpenaiAuth)
                lifecycleCombo.SelectedIndex = (int)SessionLifecycleState.SignedOut;
            else if (status.RateLimits is { IsQuotaExhausted: true })
                lifecycleCombo.SelectedIndex = (int)SessionLifecycleState.QuotaExhausted;
            else
                lifecycleCombo.SelectedIndex = (int)SessionLifecycleState.Active;

            string accountSummary = status.Account.FormatAccountSummary(includeEmail: true);
            string limitsText = status.RateLimits is not null ? $"\nLimits: {status.RateLimits.FormatSummary()}" : "";
            Report($"Codex app server ready · {accountSummary} ({modelIds.Length} model(s)).{limitsText}");
        }

        codexSignIn.Click += async (_, _) =>
        {
            if (editorLoginCts is not null)
            {
                editorLoginCts.Cancel();
                return;
            }

            editorLoginCts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            pending = true;
            UpdateEditor();
            CodexAppServerClient? loginClient = null;
            string? activeLoginId = null;

            try
            {
                string? customExe = string.IsNullOrWhiteSpace(clientExeInput.Text) ? null : clientExeInput.Text.Trim();
                loginClient = _codexClientFactoryOverride is not null
                    ? await _codexClientFactoryOverride(editorLoginCts.Token)
                    : await CodexAppServerClient.StartAsync(customExe, _activeProject?.RootPath, cancellationToken: editorLoginCts.Token);

                var challenge = await loginClient.StartChatGptLoginAsync(editorLoginCts.Token);
                activeLoginId = challenge.LoginId;
                Report("Browser opened for managed ChatGPT sign-in. Complete authentication in your browser or click Cancel sign-in…");
                using var _ = Process.Start(new ProcessStartInfo(challenge.AuthUrl) { UseShellExecute = true });

                var completion = await loginClient.WaitForLoginCompletionAsync(challenge.LoginId, editorLoginCts.Token);
                if (!completion.Success)
                {
                    Report(string.IsNullOrWhiteSpace(completion.ErrorMessage)
                        ? "Managed ChatGPT sign-in did not complete."
                        : $"Managed ChatGPT sign-in failed: {completion.ErrorMessage}");
                    return;
                }

                var status = await loginClient.InspectStatusAsync(editorLoginCts.Token);
                ApplyCodexStatusToEditor(status);
            }
            catch (OperationCanceledException)
            {
                if (loginClient is not null && !string.IsNullOrWhiteSpace(activeLoginId))
                    _ = loginClient.CancelLoginAsync(activeLoginId, CancellationToken.None);
                Report("Managed ChatGPT sign-in cancelled.");
            }
            catch (Exception ex)
            {
                Report($"Could not complete managed ChatGPT sign-in: {ex.Message}");
            }
            finally
            {
                editorLoginCts?.Dispose();
                editorLoginCts = null;
                if (loginClient is not null)
                    await loginClient.DisposeAsync();
                pending = false;
                UpdateEditor();
            }
        };

        validate.Click += async (_, _) =>
        {
            if (!CheckCredentialInputs())
                return;

            pending = true;
            UpdateEditor();
            string prov = SelectedProvider();
            string enteredKey = EnteredKey();
            string? workspaceId = WorkspaceId();
            string? rawEndpoint = string.IsNullOrWhiteSpace(endpointInput.Text) ? null : endpointInput.Text.Trim();
            Report($"Probing {ProviderName(prov)}…");

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                if (prov == "codex")
                {
                    string? customExe = string.IsNullOrWhiteSpace(clientExeInput.Text) ? null : clientExeInput.Text.Trim();
                    await using var codexClient = _codexClientFactoryOverride is not null
                        ? await _codexClientFactoryOverride(timeout.Token)
                        : await CodexAppServerClient.StartAsync(customExe, _activeProject?.RootPath ?? workspaceId, cancellationToken: timeout.Token);
                    var status = await codexClient.InspectStatusAsync(timeout.Token);
                    ApplyCodexStatusToEditor(status);
                    return;
                }

                string? apiKey = enteredKey.Length > 0 ? enteredKey
                    : current is not null ? await InStorageAsync(() => _credentialStore.ReadKey(current.Id)) : null;

                if (prov != "compatible" && string.IsNullOrEmpty(apiKey))
                {
                    if (current is not null)
                        SetKeyPresence(current.Id, false);
                    Report("Enter an API key to validate this connection.");
                    return;
                }

                if (prov is "compatible" or "deepseek" or "grok")
                {
                    string? normOrigin = rawEndpoint is not null ? OriginCredentialGuard.NormalizeOrigin(rawEndpoint) : null;
                    var draftConn = new ChatConnection(
                        Id: current?.Id ?? "probe",
                        DisplayName: string.IsNullOrWhiteSpace(name.Text) ? "Probe" : name.Text.Trim(),
                        Model: (model.Text ?? "").Trim(),
                        Provider: prov,
                        AccessKind: SelectedAccessKind(),
                        BillingKind: SelectedBillingKind(),
                        EndpointOrigin: normOrigin,
                        EndpointBaseUrl: rawEndpoint);

                    var compat = new OpenAiCompatibleChatProvider(_http, () => apiKey);
                    var probe = await compat.ProbeEndpointAsync(draftConn, timeout.Token, probeCapabilitiesEndpoint: true);
                    probedCapabilities = probe.Capabilities;
                    FillModels(probe.Models);
                    if (string.IsNullOrWhiteSpace(model.Text) && probe.Models.Count > 0)
                        model.Text = probe.Models[0];
                    Report($"Connected to {probe.NormalizedOrigin} ({probe.Models.Count} model(s)). Capabilities: {FormatCapabilitiesSummary(probe.Capabilities)}.");
                }
                else
                {
                    string? normOrigin = rawEndpoint is not null ? OriginCredentialGuard.NormalizeOrigin(rawEndpoint) : null;
                    var catalog = await ProviderModelCatalog.ListAsync(
                        _http,
                        prov,
                        apiKey,
                        timeout.Token,
                        workspaceId,
                        rawEndpoint,
                        normOrigin);
                    FillModels(catalog);
                    Report(catalog.Count > 0
                        ? "Key validated. Choose a discovered model or enter a model ID."
                        : "Key validated. Enter a model ID if you know one.");
                }
            }
            catch (ProviderServiceException error)
            {
                Report(error.Message);
                RecordDiagnostic("catalog", error.Kind.ToString());
            }
            catch (OperationCanceledException)
            {
                Report("Connection probe timed out. Try again or enter a model ID manually.");
                RecordDiagnostic("catalog", "timeout");
            }
            catch (Exception)
            {
                Report("Kittex couldn’t reach or validate this endpoint.");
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
                await InStorageAsync(() => _credentialStore.RemoveKey(account.Id));
                SetKeyPresence(account.Id, false);
                keyReadFailed = false;
                key.Clear();
                FillModels(null);
                Report("Saved API key removed.");
            }
            catch (Exception)
            {
                Report("Kittex couldn’t remove the saved API key.");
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
            string prov = SelectedProvider();
            var enteredName = (name.Text ?? "").Trim();
            var modelId = (model.Text ?? "").Trim();
            var enteredKey = EnteredKey();
            var workspaceId = WorkspaceId();
            string? rawEndpoint = string.IsNullOrWhiteSpace(endpointInput.Text) ? null : endpointInput.Text.Trim();
            string? accountTier = prov is "gemini" or "codex" && !string.IsNullOrWhiteSpace(tierInput.Text) ? tierInput.Text.Trim() : null;
            string? customClientExe = prov is "codex" or "claude-code" && !string.IsNullOrWhiteSpace(clientExeInput.Text) ? clientExeInput.Text.Trim() : null;

            if (enteredName.Length == 0)
            {
                Report("Enter a name that identifies this connection.");
                name.Focus();
                return;
            }
            if (_connections.Any(account => account.Id != current?.Id && account.Provider == prov
                && string.Equals(account.DisplayName, enteredName, StringComparison.OrdinalIgnoreCase)))
            {
                Report("Use a different name for this provider’s connection.");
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

            string? normOrigin = rawEndpoint is not null ? OriginCredentialGuard.NormalizeOrigin(rawEndpoint) : null;
            var catalog = discovered;
            var saved = false;
            pending = true;
            UpdateEditor();
            try
            {
                if (current is null)
                {
                    var connection = new ChatConnection(
                        Id: Guid.NewGuid().ToString("N"),
                        DisplayName: enteredName,
                        Model: modelId,
                        Provider: prov,
                        WorkspaceId: workspaceId,
                        AccessKind: SelectedAccessKind(),
                        BillingKind: SelectedBillingKind(),
                        EndpointOrigin: normOrigin,
                        EndpointBaseUrl: rawEndpoint,
                        LifecycleState: SelectedLifecycle(),
                        Capabilities: probedCapabilities,
                        AccountTier: accountTier);
                    current = await InStorageAsync(() => _store!.SaveConnection(connection));
                    RememberConnection(current);
                }
                else if (enteredKey.Length > 0)
                {
                    var connection = current;
                    current = await InStorageAsync(() => _store!.AdvanceCredentialRevision(connection.Id));
                    RememberConnection(current);
                }

                if (enteredKey.Length > 0)
                {
                    var id = current.Id;
                    _validatedModels.Remove(id);
                    await InStorageAsync(() => _credentialStore.SaveKey(id, enteredKey));
                    SetKeyPresence(id, true);
                    keyReadFailed = false;
                    key.Clear();
                }

                var updated = current with
                {
                    DisplayName = enteredName,
                    Model = modelId,
                    Provider = prov,
                    WorkspaceId = workspaceId,
                    AccessKind = SelectedAccessKind(),
                    BillingKind = SelectedBillingKind(),
                    EndpointOrigin = normOrigin,
                    EndpointBaseUrl = rawEndpoint,
                    LifecycleState = SelectedLifecycle(),
                    Capabilities = probedCapabilities,
                    AccountTier = accountTier,
                    ThinkingEffort = ProviderModelCatalog.NormalizeThinkingEffort(prov, modelId, current.ThinkingEffort)
                };
                if (current.WorkspaceId != workspaceId)
                    _validatedModels.Remove(current.Id);
                if (current != updated)
                    current = await InStorageAsync(() => _store!.SaveConnection(updated));

                RememberConnection(current);
                if (catalog is not null)
                {
                    _validatedModels[current.Id] = catalog;
                    var persistedCat = await InStorageAsync(() =>
                        _store!.SaveConnectionModelCatalog(current.Id, current.Provider, catalog));
                    _persistedModelCatalogs[current.Id] = persistedCat.Models;
                }
                if (!string.IsNullOrWhiteSpace(probedCodexLimits))
                    _codexLimitsByConnection[current.Id] = probedCodexLimits;
                if (!string.IsNullOrWhiteSpace(customClientExe))
                    _codexCustomExecutables[current.Id] = customClientExe;
                else
                    _codexCustomExecutables.Remove(current.Id);
                saved = true;
            }
            catch (Exception)
            {
                Report("Kittex couldn’t finish saving the connection. Check credential store and profile access, then retry.");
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
        dialog.AddText($"Remove the saved key for {AccountLabel(connection)} from the credential store.");
        dialog.AddCancel();
        var remove = dialog.AddButton("Remove key", primary: true);
        remove.Click += (_, _) => dialog.Close(true);
        return await dialog.ShowDialog<bool>(owner);
    }

    private async Task RemoveConnectionAsync(ChatConnection connection)
    {
        var dialog = new ChatDialog("Remove connection?");
        dialog.AddText($"Remove {AccountLabel(connection)} and any saved API key from this Kittex profile.");
        dialog.AddCancel();
        var remove = dialog.AddButton("Remove connection", primary: true);
        remove.Click += (_, _) => dialog.Close(true);
        if (!await dialog.ShowDialog<bool>(this))
            return;

        try
        {
            var selected = SelectedConnection.Id == connection.Id;
            await InStorageAsync(() => _credentialStore.RemoveKey(connection.Id));
            SetKeyPresence(connection.Id, false);
            await InStorageAsync(() => _store!.DeleteConnection(connection.Id));
            _connections.RemoveAll(account => account.Id == connection.Id);
            _keyPresence.Remove(connection.Id);
            _persistedModelCatalogs.Remove(connection.Id);
            if (selected)
            {
                _selectedConnection = DemoConnection;
                _confirmedConnection = DemoConnection;
            }
            ShowNotice(selected ? "Connection removed. Local demo is selected." : "Connection removed.");
            RecordDiagnostic("settings", "account_removed");
        }
        catch (Exception)
        {
            ShowNotice("Kittex couldn’t finish removing the connection.", "settings", "remove_account_failed");
        }
        finally
        {
            RefreshConnectionPickers();
        }
    }
}
