using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Kittex.Core;

namespace Kittex.Desktop;

public partial class MainWindow
{
    private ConnectorRuntimeManager? _connectorRuntime;
    private PilotCloudLoopbackServer? _managedDemoCloudServer;
    private readonly HashSet<string> _selectedTurnCitationIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _artifactCloudCitationMap = new(StringComparer.Ordinal);
    private ExternalCitationRecord? _docPreviewCloudCitation;

    internal bool IsConnectorRuntimeInitialized => _connectorRuntime is not null;
    internal ConnectorRuntimeManager? ConnectorRuntimeForSelfCheck => EnsureConnectorRuntime();
    internal IReadOnlyCollection<string> SelectedTurnCitationIdsForSelfCheck => _selectedTurnCitationIds;
    internal ExternalCitationRecord? CurrentPreviewCloudCitationForSelfCheck => _docPreviewCloudCitation;

    internal ConnectorRuntimeManager? EnsureConnectorRuntime()
    {
        if (_closing || _workspaceStore is null)
            return null;

        _connectorRuntime ??= new ConnectorRuntimeManager(
            store: _workspaceStore,
            secretStore: new DelegateConnectorSecretStore(
                readSecret: k => _credentialStore.ReadKey(k),
                saveSecret: (k, v) => _credentialStore.SaveKey(k, v),
                removeSecret: k => _credentialStore.RemoveKey(k),
                hasSecret: k => _credentialStore.HasKey(k)),
            coordinator: _workCoordinator,
            httpClient: _http);

        return _connectorRuntime;
    }

    private async Task DisposeConnectorSubsystemAsync()
    {
        if (_connectorRuntime is { } runtime)
        {
            _connectorRuntime = null;
            try
            {
                await runtime.DisposeAsync();
            }
            catch (Exception)
            {
            }
        }

        if (_managedDemoCloudServer is { } demoServer)
        {
            _managedDemoCloudServer = null;
            try
            {
                await demoServer.DisposeAsync();
            }
            catch (Exception)
            {
            }
        }
    }

    private Task<PilotCloudLoopbackServer> EnsureManagedDemoCloudServerAsync()
    {
        _managedDemoCloudServer ??= new PilotCloudLoopbackServer(seedDefaultFiles: true);
        return Task.FromResult(_managedDemoCloudServer);
    }

    internal bool HasEnabledProjectConnectorsOrMcp(string? projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId) || _workspaceStore is null)
            return false;

        try
        {
            return _workspaceStore.ListEnabledMcpServersForProject(projectId).Count > 0 ||
                   _workspaceStore.ListEnabledPluginsForProject(projectId).Count > 0 ||
                   _workspaceStore.ListEnabledConnectorsForProject(projectId).Count > 0;
        }
        catch
        {
            return false;
        }
    }

    // ==================== MainWindow Entry Points ====================

    private void OpenConnectorsClicked(object? sender, RoutedEventArgs e)
    {
        RememberModalFocusTrigger(ConnectorsButton);
        StartAction(() => OpenConnectorsManagerAsync(initialTabIndex: 0));
    }

    private void PlusManageConnectorsClicked(object? sender, RoutedEventArgs e)
    {
        RememberModalFocusTrigger(ComposerPlusButton);
        ComposerPlusFlyout?.Hide();
        StartAction(() => OpenConnectorsManagerAsync(initialTabIndex: 0));
    }

    private void PlusConnectorResourcesClicked(object? sender, RoutedEventArgs e)
    {
        RememberModalFocusTrigger(ComposerPlusButton);
        ComposerPlusFlyout?.Hide();
        StartAction(OpenConnectorResourcesPickerAsync);
    }

    private void DocPreviewWriteBackClicked(object? sender, RoutedEventArgs e) =>
        StartAction(() => ExecuteDocPreviewWriteBackInteractiveAsync());

    internal async Task OpenConnectorsManagerAsync(int initialTabIndex = 0)
    {
        var runtime = EnsureConnectorRuntime();
        if (runtime is null)
            return;

        var handles = ConnectorDialogs.CreateManagementDialog(
            owner: this,
            runtime: runtime,
            activeProject: _activeProject,
            activeThreadId: _thread?.Id,
            initialTabIndex: initialTabIndex,
            ensureDemoCloudServerAsync: EnsureManagedDemoCloudServerAsync,
            onCitationCreatedAsync: async (citation, openInPreview) =>
            {
                AddSelectedTurnCitationInUi(citation);
                if (openInPreview)
                    await OpenCitationInDocumentPreviewAsync(citation);
            },
            onSurfaceNotice: (msg, severity) => ShowNotice(msg, severity));

        try
        {
            await handles.Dialog.ShowDialog(this);
            if (_closing)
                return;

            RenderSelectedTurnAssetsUi();
            if (_activeSurfaceMode == WorkSurfaceMode.Work)
                await RefreshWorkSurfaceAsync(preferTaskId: _selectedWorkTask?.Id);
            RefreshControls();
        }
        finally
        {
            RestoreRememberedFocus(ConnectorsButton);
        }
    }

    internal async Task OpenConnectorResourcesPickerAsync()
    {
        var runtime = EnsureConnectorRuntime();
        if (runtime is null)
            return;

        if (_activeProject is not { } proj)
        {
            ShowNotice("Select a project first to browse project-scoped MCP, plugin, and cloud resources.", NoticeSeverity.Warning);
            RestoreRememberedFocus(ComposerPlusButton);
            return;
        }

        bool reopenManage = false;
        var selection = await ConnectorDialogs.ShowConnectorResourcePickerDialogAsync(
            owner: this,
            project: proj,
            runtime: runtime,
            threadId: _thread?.Id,
            onOpenManageConnectors: () => reopenManage = true);

        if (_closing)
            return;

        if (reopenManage)
        {
            await OpenConnectorsManagerAsync(initialTabIndex: 0);
            return;
        }

        if (selection is null)
        {
            RestoreRememberedFocus(ComposerPlusButton);
            return;
        }

        if (selection.CitedResource is { } citation)
        {
            AddSelectedTurnCitationInUi(citation);
            if (selection.OpenInPreview)
                await OpenCitationInDocumentPreviewAsync(citation);
            else
                ShowNotice($"Cited “{citation.Title}” from {citation.ProviderLabel}.", NoticeSeverity.Info);
        }
        else if (!string.IsNullOrWhiteSpace(selection.InsertedPromptText) && Composer is not null)
        {
            string current = Composer.Text ?? "";
            string next = string.IsNullOrWhiteSpace(current)
                ? selection.InsertedPromptText!
                : $"{current.TrimEnd()}\n\n{selection.InsertedPromptText}";
            Composer.Text = next;
            Composer.CaretIndex = next.Length;
            ShowNotice("Inserted MCP prompt template into message.", NoticeSeverity.Info);
        }

        RefreshControls();
        FocusComposer();
    }

    // ==================== Selected External Citation Chips & Turn Wiring ====================

    internal void AddSelectedTurnCitationInUi(ExternalCitationRecord citation)
    {
        ArgumentNullException.ThrowIfNull(citation);
        _selectedTurnCitationIds.Add(citation.Id);
        RenderSelectedTurnAssetsUi();
        RefreshControls();
    }

    internal void SetSelectedTurnCitationsInUi(IEnumerable<string> citationIds)
    {
        _selectedTurnCitationIds.Clear();
        foreach (string id in citationIds)
        {
            if (!string.IsNullOrWhiteSpace(id))
                _selectedTurnCitationIds.Add(id.Trim());
        }
        RenderSelectedTurnAssetsUi();
        RefreshControls();
    }

    internal IReadOnlyList<ExternalCitationRecord> ResolveSelectedTurnCitationsSnapshot()
    {
        if (_workspaceStore is null || _activeProject is not { } proj || _selectedTurnCitationIds.Count == 0)
            return [];

        var list = new List<ExternalCitationRecord>(_selectedTurnCitationIds.Count);
        foreach (string cid in _selectedTurnCitationIds)
        {
            if (_workspaceStore.GetExternalCitation(cid) is { } rec &&
                string.Equals(rec.ProjectId, proj.Id, StringComparison.Ordinal))
            {
                list.Add(rec);
            }
        }
        return list;
    }

    private void AppendSelectedCitationChipsToPanel()
    {
        if (SelectedAssetsPanel is null || _workspaceStore is null || _activeProject is not { } proj || _selectedTurnCitationIds.Count == 0)
            return;

        foreach (string cid in _selectedTurnCitationIds.ToArray())
        {
            var citation = _workspaceStore.GetExternalCitation(cid);
            if (citation is null || !string.Equals(citation.ProjectId, proj.Id, StringComparison.Ordinal))
                continue;

            var captured = citation;
            string sourceBadge = captured.SourceKind switch
            {
                ExternalCitationSourceKind.CloudConnector => "Cloud",
                ExternalCitationSourceKind.Plugin => "Plugin",
                _ => "MCP"
            };
            string chipLabelText = string.IsNullOrWhiteSpace(captured.RemoteRevisionId)
                ? captured.Title
                : $"{captured.Title} · {captured.RemoteRevisionId}";

            var previewBtn = new Button
            {
                Content = "Preview",
                FontSize = 11,
                Padding = new Thickness(5, 1),
                MinHeight = 0,
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = _ready && !_closing
            };
            previewBtn.Classes.Add("quiet");
            AutomationProperties.SetName(previewBtn, $"Preview cited resource {captured.Title}");
            previewBtn.Click += (_, _) => StartAction(() => OpenCitationInDocumentPreviewAsync(captured));

            var removeBtn = new Button
            {
                Content = "×",
                FontSize = 12,
                Padding = new Thickness(5, 1),
                MinHeight = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            removeBtn.Classes.Add("quiet");
            AutomationProperties.SetName(removeBtn, $"Remove cited resource {captured.Title}");
            removeBtn.Click += (_, _) =>
            {
                _selectedTurnCitationIds.Remove(captured.Id);
                RenderSelectedTurnAssetsUi();
                RefreshControls();
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            row.Children.Add(WorkspaceDialogs.CreateBadge(sourceBadge, highlight: true));
            row.Children.Add(new TextBlock
            {
                Text = chipLabelText,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 230,
                TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis
            });
            row.Children.Add(previewBtn);
            row.Children.Add(removeBtn);

            var chip = new Border
            {
                Tag = captured,
                CornerRadius = new CornerRadius(999),
                BorderThickness = new Thickness(1),
                BorderBrush = Palette("Rule"),
                Background = Palette("Sidebar"),
                Padding = new Thickness(8, 2, 4, 2),
                Margin = new Thickness(0, 0, 6, 4),
                Child = row
            };
            ToolTip.SetTip(chip, $"{captured.ProviderLabel} · {captured.ResourceUri}");
            SelectedAssetsPanel.Children.Add(chip);
        }
    }

    private void BindCitationsToUserTurn(string projectId, string threadId, string? userTurnId, IReadOnlyList<ExternalCitationRecord> citations)
    {
        if (_workspaceStore is null || citations.Count == 0)
            return;

        foreach (var cite in citations)
        {
            if (!string.Equals(cite.ProjectId, projectId, StringComparison.Ordinal))
                continue;

            try
            {
                byte[] bytes = _workspaceStore.ReadExternalCitationBytes(cite.Id);
                _ = _workspaceStore.UpsertExternalCitation(
                    projectId: projectId,
                    sourceKind: cite.SourceKind,
                    providerId: cite.ProviderId,
                    providerLabel: cite.ProviderLabel,
                    resourceUri: cite.ResourceUri,
                    title: cite.Title,
                    mediaType: cite.MediaType,
                    contentBytes: bytes,
                    remoteItemId: cite.RemoteItemId,
                    remoteRevisionId: cite.RemoteRevisionId,
                    threadId: threadId,
                    turnId: userTurnId,
                    taskId: cite.TaskId,
                    excerptOverride: cite.Excerpt);
            }
            catch
            {
            }
        }
    }

    private Dictionary<string, List<ExternalCitationRecord>>? BuildThreadCitationsByTurn(
        string? projectId,
        string? threadId,
        out List<ExternalCitationRecord>? unlinkedCitations)
    {
        unlinkedCitations = null;
        if (_workspaceStore is null || string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(threadId) || _closing)
            return null;

        try
        {
            var threadCitations = _workspaceStore.ListExternalCitations(projectId, threadId);
            if (threadCitations.Count == 0)
                return null;

            var byTurn = new Dictionary<string, List<ExternalCitationRecord>>(StringComparer.Ordinal);
            unlinkedCitations = [];
            foreach (var c in threadCitations)
            {
                if (!string.IsNullOrWhiteSpace(c.TurnId))
                {
                    if (!byTurn.TryGetValue(c.TurnId!, out var bucket))
                    {
                        bucket = [];
                        byTurn[c.TurnId!] = bucket;
                    }
                    bucket.Add(c);
                }
                else
                {
                    unlinkedCitations.Add(c);
                }
            }
            return byTurn;
        }
        catch
        {
            return null;
        }
    }

    // ==================== Document Preview Integration & Conflict-Safe Cloud Write-Back ====================

    internal Task QueueOpenCitationInPreviewAsync(ExternalCitationRecord citation)
    {
        StartAction(() => OpenCitationInDocumentPreviewAsync(citation));
        return Task.CompletedTask;
    }

    internal async Task OpenCitationInDocumentPreviewAsync(ExternalCitationRecord citation)
    {
        ArgumentNullException.ThrowIfNull(citation);
        if (_workspaceStore is null || EnsureDocumentWorkerClient() is null)
            throw new WorkspaceValidationException("invalid_state", "Document Preview is not initialized.");

        var (freshCitation, bytes) = await InStorageAsync(() =>
        {
            var latest = _workspaceStore.RequireExternalCitation(citation.Id);
            byte[] data = _workspaceStore.ReadExternalCitationBytes(latest.Id);
            return (latest, data);
        });

        string fileName = BuildPreviewFileNameForCitation(freshCitation);
        string provenance = string.IsNullOrWhiteSpace(freshCitation.RemoteRevisionId)
            ? freshCitation.ProviderLabel
            : $"{freshCitation.ProviderLabel} · {freshCitation.RemoteRevisionId}";

        _docPreviewCloudCitation = freshCitation.SourceKind == ExternalCitationSourceKind.CloudConnector
            ? freshCitation
            : null;

        await OpenUnimportedSourceInDocumentPreviewAsync(
            new EphemeralPreviewSource(
                ProvenanceBadge: provenance,
                Title: freshCitation.Title,
                FileName: fileName,
                MediaType: freshCitation.MediaType,
                Bytes: bytes,
                SourceAssetId: null,
                SourcePath: null,
                Citation: freshCitation),
            preserveCloudCitation: true);
    }

    private static string BuildPreviewFileNameForCitation(ExternalCitationRecord citation)
    {
        string raw = string.IsNullOrWhiteSpace(citation.Title) ? "resource" : Path.GetFileName(citation.Title.Trim());
        if (!string.IsNullOrWhiteSpace(Path.GetExtension(raw)))
            return raw;

        string ext = (citation.MediaType ?? "").Trim().ToLowerInvariant() switch
        {
            "text/markdown" => ".md",
            "text/csv" => ".csv",
            "application/json" => ".json",
            "application/pdf" => ".pdf",
            _ => ".txt"
        };
        return raw + ext;
    }

    private ExternalCitationRecord? ResolveCloudCitationForPreviewArtifact(ArtifactRecord? artifact)
    {
        if (artifact is null || _workspaceStore is null)
            return null;

        if (_artifactCloudCitationMap.TryGetValue(artifact.Id, out string? mappedCitationId))
        {
            var mapped = _workspaceStore.GetExternalCitation(mappedCitationId);
            if (mapped is { SourceKind: ExternalCitationSourceKind.CloudConnector })
                return mapped;
        }

        if (!string.IsNullOrWhiteSpace(artifact.ProjectId))
        {
            try
            {
                var matchingWb = _workspaceStore.ListConnectorWritebackRecords(artifact.ProjectId)
                    .FirstOrDefault(w => string.Equals(w.ConflictArtifactId, artifact.Id, StringComparison.Ordinal));
                if (matchingWb is not null)
                {
                    if (!string.IsNullOrWhiteSpace(matchingWb.CitationId) &&
                        _workspaceStore.GetExternalCitation(matchingWb.CitationId!) is { SourceKind: ExternalCitationSourceKind.CloudConnector } linkedCite)
                    {
                        _artifactCloudCitationMap[artifact.Id] = linkedCite.Id;
                        return linkedCite;
                    }

                    var fallbackCite = _workspaceStore.ListExternalCitations(artifact.ProjectId)
                        .FirstOrDefault(c =>
                            c.SourceKind == ExternalCitationSourceKind.CloudConnector &&
                            string.Equals(c.ProviderId, matchingWb.ConnectorId, StringComparison.Ordinal) &&
                            string.Equals(c.RemoteItemId, matchingWb.RemoteItemId, StringComparison.Ordinal));
                    if (fallbackCite is not null)
                    {
                        _artifactCloudCitationMap[artifact.Id] = fallbackCite.Id;
                        return fallbackCite;
                    }
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private void SyncDocPreviewCloudWriteBackButton(bool available, bool streaming, bool hasDoc)
    {
        if (DocPreviewWriteBackButton is null)
            return;

        bool isCloudOrigin = hasDoc && _docPreviewCloudCitation is { SourceKind: ExternalCitationSourceKind.CloudConnector };
        DocPreviewWriteBackButton.IsVisible = isCloudOrigin;
        DocPreviewWriteBackButton.IsEnabled = available && !streaming && isCloudOrigin;
    }

    internal byte[] GetEffectiveDocPreviewWriteBackBytes()
    {
        if (_docPreviewModel is
            {
                Format: ArtifactFormat.Markdown or ArtifactFormat.Csv or ArtifactFormat.StructuredText or ArtifactFormat.PlainText
            } &&
            _docPreviewTextSourceMode &&
            DocPreviewTextSourceEditor is { Text: { } editedText })
        {
            return Encoding.UTF8.GetBytes(editedText);
        }

        return _docPreviewCurrentBytes;
    }

    internal async Task ExecuteDocPreviewWriteBackInteractiveAsync()
    {
        var runtime = EnsureConnectorRuntime();
        if (runtime is null || _workspaceStore is null || _docPreviewCloudCitation is not { } citation)
            return;

        string projectId = _activeProject?.Id ?? citation.ProjectId;
        var connector = await InStorageAsync(() => _workspaceStore.GetCloudConnector(citation.ProviderId));
        if (connector is null)
        {
            ShowNotice($"Cloud connector “{citation.ProviderLabel}” is no longer configured.", NoticeSeverity.Warning);
            return;
        }

        string fileId = !string.IsNullOrWhiteSpace(citation.RemoteItemId)
            ? citation.RemoteItemId!
            : ExtractCloudFileIdFromUri(citation.ResourceUri);
        if (string.IsNullOrWhiteSpace(fileId))
        {
            ShowNotice("Cannot determine remote cloud file ID for write-back.", NoticeSeverity.Warning);
            return;
        }

        try
        {
            try
            {
                _ = runtime.EnsureConnectorScopes(connector.Id, [PilotCloudScopes.FilesRead, PilotCloudScopes.FilesWrite]);
            }
            catch (ConnectorScopeConsentRequiredException scopeEx)
            {
                var upgraded = await ConnectorDialogs.RunInteractiveOAuthConsentFlowAsync(
                    this,
                    runtime,
                    connector,
                    scopeEx.RequiredScopes);
                if (upgraded is null)
                {
                    ShowNotice("Write-back cancelled. Your existing read-only cloud access remains active.", NoticeSeverity.Info);
                    return;
                }
                connector = upgraded;
            }

            byte[] proposedBytes = GetEffectiveDocPreviewWriteBackBytes();
            var (freshCitation, baseBytes) = await InStorageAsync(() =>
            {
                var latest = _workspaceStore.RequireExternalCitation(citation.Id);
                return (latest, _workspaceStore.ReadExternalCitationBytes(latest.Id));
            });

            string baseRev = freshCitation.RemoteRevisionId ?? "etag-v1";
            var diffStats = ConnectorDialogs.ComputeCloudWriteBackDiff(freshCitation.Title, baseBytes, proposedBytes);

            bool confirmed = await ConnectorDialogs.ShowCloudWriteBackPreviewDialogAsync(
                this,
                freshCitation,
                baseRev,
                diffStats.UnifiedDiff,
                diffStats.LinesAdded,
                diffStats.LinesRemoved);
            if (!confirmed || _closing)
                return;

            var outcome = await StageOrExecuteCloudWriteBackInUiAsync(
                projectId: projectId,
                connectorId: connector.Id,
                fileId: fileId,
                baseRevisionId: baseRev,
                proposedBytes: proposedBytes,
                citationId: freshCitation.Id,
                approveImmediately: true);

            await ApplyCloudWriteBackOutcomeToUiAsync(outcome);
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, NoticeSeverity.Warning);
        }
    }

    internal async Task<ConnectorWritebackResult> StageOrExecuteCloudWriteBackInUiAsync(
        string projectId,
        string connectorId,
        string fileId,
        string baseRevisionId,
        ReadOnlyMemory<byte> proposedBytes,
        string? citationId = null,
        string? taskId = null,
        bool approveImmediately = false,
        string? approvalDecision = null,
        WorkExecutionPolicy? policyOverride = null)
    {
        var runtime = EnsureConnectorRuntime()
            ?? throw new WorkspaceValidationException("invalid_state", "Connector runtime is not initialized.");

        return await Task.Run(() => runtime.StageOrWriteBackCloudFileAsync(
            projectId: projectId,
            connectorId: connectorId,
            fileId: fileId,
            baseRevisionId: baseRevisionId,
            proposedBytes: proposedBytes,
            citationId: citationId,
            taskId: taskId,
            approveImmediately: approveImmediately,
            approvalDecision: approvalDecision,
            policyOverride: policyOverride));
    }

    internal async Task ApplyCloudWriteBackOutcomeToUiAsync(ConnectorWritebackResult outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (_closing)
            return;

        if (outcome.Status == "awaiting_approval")
        {
            if (_activeSurfaceMode != WorkSurfaceMode.Work)
                await SwitchSurfaceModeAsync(WorkSurfaceMode.Work);
            await RefreshWorkSurfaceAsync(preferTaskId: outcome.Record.TaskId);
            ShowNotice($"Write-back to “{outcome.Record.Title}” is awaiting Work approval.", NoticeSeverity.Info);
            return;
        }

        if (outcome.Status == "denied")
        {
            await RefreshWorkSurfaceAsync(preferTaskId: outcome.Record.TaskId);
            ShowNotice($"Write-back to “{outcome.Record.Title}” was denied. No remote changes were written.", NoticeSeverity.Warning);
            return;
        }

        if (outcome.ConflictDetected && outcome.ConflictArtifact is { } conflictArtifact)
        {
            if (!string.IsNullOrWhiteSpace(outcome.Record.CitationId))
                _artifactCloudCitationMap[conflictArtifact.Id] = outcome.Record.CitationId!;

            await OpenArtifactInDocumentPreviewAsync(conflictArtifact.Id, revisionNumber: 2);
            _ = await CompareArtifactRevisionsInPreviewAsync(leftRevision: 1, rightRevision: 2);

            ShowNotice(
                $"Remote file “{outcome.Record.Title}” changed ({outcome.Record.ConflictRemoteRevisionId}). " +
                "Both the remote version (v1) and your conflict-preserved revision (v2) were saved safely and opened in Compare.",
                NoticeSeverity.Warning);
            return;
        }

        if (outcome.UpdatedCitation is { } updatedCite)
        {
            _docPreviewCloudCitation = updatedCite;
            await OpenCitationInDocumentPreviewAsync(updatedCite);
            ShowNotice(
                $"Wrote revision back to “{updatedCite.Title}” ({outcome.Record.ResultingRevisionId ?? updatedCite.RemoteRevisionId}).",
                NoticeSeverity.Info);
        }
    }

    // ==================== Non-Blocking Resilience & Crash Helpers (m7-accept) ====================

    internal async Task<McpServerRecord> DisconnectMcpServerInUiAsync(string serverId, bool markRevoked = true)
    {
        var runtime = EnsureConnectorRuntime()
            ?? throw new WorkspaceValidationException("invalid_state", "Connector runtime is not initialized.");

        var updated = await Task.Run(() => runtime.DisconnectMcpServerAsync(serverId, markRevoked));
        ShowNotice($"Disconnected MCP server “{updated.DisplayName}” and cleared local credentials.", NoticeSeverity.Warning);
        RefreshControls();
        return updated;
    }

    internal async Task<CloudConnectorRecord> DisconnectCloudConnectorInUiAsync(string connectorId, bool markRevoked = true)
    {
        var runtime = EnsureConnectorRuntime()
            ?? throw new WorkspaceValidationException("invalid_state", "Connector runtime is not initialized.");

        var updated = await Task.Run(() => runtime.DisconnectCloudConnectorAsync(connectorId, markRevoked));
        ShowNotice($"Disconnected “{updated.DisplayName}” and revoked local credentials.", NoticeSeverity.Warning);
        RefreshControls();
        return updated;
    }

    internal async Task<McpServerRecord> CrashMcpServerInUiAsync(string serverId, int exitCode = 137)
    {
        var runtime = EnsureConnectorRuntime()
            ?? throw new WorkspaceValidationException("invalid_state", "Connector runtime is not initialized.");

        var faulted = await Task.Run(() => runtime.CrashMcpServerAsync(serverId, exitCode));
        ShowNotice(
            $"MCP server “{faulted.DisplayName}” exited unexpectedly and was isolated. Reconnect in Connectors & MCP when ready.",
            NoticeSeverity.Warning);
        RefreshControls();
        return faulted;
    }

    internal async Task<PluginRuntimeStatusSnapshot> CrashPluginHostInUiAsync(string pluginId, string faultKind = "crash_exit", int exitCode = 137)
    {
        var runtime = EnsureConnectorRuntime()
            ?? throw new WorkspaceValidationException("invalid_state", "Connector runtime is not initialized.");

        var snap = await Task.Run(() => runtime.CrashPluginHostAsync(pluginId, faultKind, exitCode));
        ShowNotice(
            $"Isolated plugin host for “{snap.Registration.DisplayName}” stopped unexpectedly. Kittex isolated the crash and remains ready.",
            NoticeSeverity.Warning);
        RefreshControls();
        return snap;
    }

    internal async Task<bool> TryExecuteStandaloneConnectorApprovalInUiAsync(
        WorkspaceProject project,
        WorkApprovalRecord resolvedApproval,
        string normalizedDecision,
        string? grantId)
    {
        var store = _workspaceStore;
        if (store is null)
            return false;

        string reqKey = resolvedApproval.RequestIdKey ?? "";
        bool isConnectorApproval =
            reqKey.StartsWith("mcp:", StringComparison.OrdinalIgnoreCase) ||
            reqKey.StartsWith("cloud_write:", StringComparison.OrdinalIgnoreCase);
        if (!isConnectorApproval)
            return false;

        var runtime = EnsureConnectorRuntime();
        if (runtime is null)
            return false;

        bool hasAgentRuns = await InStorageAsync(() =>
            store.ListWorkAgentRuns(project.Id, resolvedApproval.TaskId).Count > 0);
        if (hasAgentRuns)
            return false; // Let WorkAgentRunner.RunPromptAsync(..., resume: true) drain and continue the agent loop!

        if (normalizedDecision == "deny")
        {
            await RefreshWorkSurfaceAsync(preferTaskId: resolvedApproval.TaskId);
            return true;
        }

        if (reqKey.StartsWith("cloud_write:", StringComparison.OrdinalIgnoreCase))
        {
            string wbId = reqKey["cloud_write:".Length..];
            var wbOutcome = await Task.Run(() => runtime.CommitApprovedWritebackAsync(wbId, grantId));
            await RefreshWorkSurfaceAsync(preferTaskId: resolvedApproval.TaskId);
            await ApplyCloudWriteBackOutcomeToUiAsync(wbOutcome);
            return true;
        }

        if (!string.IsNullOrWhiteSpace(resolvedApproval.StepId))
        {
            var step = await InStorageAsync(() => store.GetWorkStep(resolvedApproval.StepId!));
            if (step is not null &&
                TryParsePendingConnectorToolStepJson(
                    step.ArgumentsJson,
                    out string? kind,
                    out string? providerId,
                    out string? toolName,
                    out JsonElement? args))
            {
                string? activeThreadId = _thread?.Id;
                if (string.Equals(kind, "plugin", StringComparison.OrdinalIgnoreCase))
                {
                    _ = await Task.Run(() => runtime.InvokePluginToolThroughWorkAsync(
                        projectId: project.Id,
                        pluginId: providerId!,
                        toolName: toolName!,
                        arguments: args,
                        taskId: resolvedApproval.TaskId,
                        stepId: step.Id,
                        threadId: activeThreadId,
                        explicitGrantId: grantId));
                }
                else
                {
                    _ = await Task.Run(() => runtime.InvokeMcpToolThroughWorkAsync(
                        projectId: project.Id,
                        serverId: providerId!,
                        toolName: toolName!,
                        arguments: args,
                        taskId: resolvedApproval.TaskId,
                        stepId: step.Id,
                        threadId: activeThreadId,
                        explicitGrantId: grantId));
                }

                await RefreshWorkSurfaceAsync(preferTaskId: resolvedApproval.TaskId);
                return true;
            }
        }

        return false;
    }

    private static bool TryParsePendingConnectorToolStepJson(
        string? rawJson,
        out string? kind,
        out string? providerId,
        out string? toolName,
        out JsonElement? arguments)
    {
        kind = null;
        providerId = null;
        toolName = null;
        arguments = null;
        if (string.IsNullOrWhiteSpace(rawJson))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (!root.TryGetProperty("connectorToolKind", out var kindEl) || kindEl.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("providerId", out var provEl) || provEl.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("toolName", out var toolEl) || toolEl.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            kind = kindEl.GetString();
            providerId = provEl.GetString();
            toolName = toolEl.GetString();
            if (root.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.Object)
                arguments = argsEl.Clone();

            return !string.IsNullOrWhiteSpace(kind) &&
                   !string.IsNullOrWhiteSpace(providerId) &&
                   !string.IsNullOrWhiteSpace(toolName);
        }
        catch
        {
            return false;
        }
    }

    private static string ExtractCloudFileIdFromUri(string? resourceUri)
    {
        if (string.IsNullOrWhiteSpace(resourceUri))
            return "";

        const string marker = "/files/";
        int idx = resourceUri.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        return idx >= 0 ? resourceUri[(idx + marker.Length)..].Trim('/') : "";
    }
}
