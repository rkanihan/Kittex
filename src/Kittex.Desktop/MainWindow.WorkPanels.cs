using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Kittex.Core;

namespace Kittex.Desktop;

public partial class MainWindow
{
    internal const double MinInspectorDockWidth = 300.0;
    internal const double DefaultInspectorDockWidth = 460.0;
    internal const double FallbackMaxInspectorDockWidth = 820.0;
    internal const double MinCenterColumnWidth = 360.0;

    private double _inspectorDockWidth = DefaultInspectorDockWidth;
    private double? _forcedSelfCheckLayoutWidth;
    private bool _inForceLayoutForSelfCheck;
    private bool _hasExplicitInspectorWidth;
    private bool _preserveRestoredInspectorWidthAcrossStartupLayout;
    private double? _restoredInspectorDockWidth;
    private bool _sidebarAutoCollapsedForNarrowInspector;
    private bool _isDraggingInspectorSplitter;
    private double _splitterDragStartWindowX;
    private double _splitterDragStartDockWidth;
    private string _activeFilesSubmode = "tree";

    private readonly HashSet<string> _collapsedTreeDirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _collapsedAgentRunIds = new(StringComparer.Ordinal);
    private WorkProjectTreeResult? _currentProjectTree;
    private string? _selectedTreeRelativePath;
    private string? _selectedDiffFilePath;
    private string _selectedDiffLeftSpec = "baseline";
    private string _selectedDiffRightSpec = "disk";
    private WorkDiffLayoutKind _selectedDiffLayout = WorkDiffLayoutKind.Unified;
    private WorkDiffPresentationKind? _selectedDiffPresentationOverride;
    private WorkRevisionDiffResult? _lastRevisionDiffResult;
    private bool _updatingDiffPickers;
    private string? _selectedAgentRunId;
    private int _liveTerminalUiUpdateQueued;

    internal WorkProjectTreeResult? CurrentProjectTree => _currentProjectTree;
    internal WorkRevisionDiffResult? CurrentRevisionDiffResult => _lastRevisionDiffResult;
    internal string? SelectedAgentRunId => _selectedAgentRunId;
    internal string ActiveFilesSubmode => _activeFilesSubmode;

    private string CurrentDockScopeKey => _activeProject?.Id ?? "__global__";

    private void InitializeWorkPanelsSubsystem()
    {
        SizeChanged += OnMainWindowInspectorSizeChanged;
        if (RootLayoutGrid is not null)
            RootLayoutGrid.SizeChanged += OnMainWindowInspectorSizeChanged;

        if (InspectorSplitter is not null)
        {
            InspectorSplitter.PointerPressed += OnInspectorSplitterPointerPressed;
            InspectorSplitter.PointerMoved += OnInspectorSplitterPointerMoved;
            InspectorSplitter.PointerReleased += OnInspectorSplitterPointerReleased;
            InspectorSplitter.PointerCaptureLost += OnInspectorSplitterPointerCaptureLost;
            InspectorSplitter.KeyDown += OnInspectorSplitterKeyDown;
        }

        SyncInspectorSplitterVisibility();

        if (DiffLayoutPicker is not null && DiffPresentationPicker is not null)
        {
            _updatingDiffPickers = true;
            try
            {
                DiffLayoutPicker.Items.Clear();
                var unifiedItem = PickerItem("Unified diff", WorkDiffLayoutKind.Unified);
                DiffLayoutPicker.Items.Add(unifiedItem);
                DiffLayoutPicker.Items.Add(PickerItem("Side-by-side diff", WorkDiffLayoutKind.SideBySide));
                DiffLayoutPicker.SelectedItem = unifiedItem;

                DiffPresentationPicker.Items.Clear();
                var autoItem = PickerItem("Auto (Coding / Document)", "auto");
                DiffPresentationPicker.Items.Add(autoItem);
                DiffPresentationPicker.Items.Add(PickerItem("Coding (monospace)", "coding"));
                DiffPresentationPicker.Items.Add(PickerItem("Document (prose)", "document"));
                DiffPresentationPicker.SelectedItem = autoItem;
            }
            finally
            {
                _updatingDiffPickers = false;
            }
        }

        SetFilesViewSubmode("tree");
    }

    internal void SetFilesViewSubmode(string submode)
    {
        string norm = (submode ?? "tree").Trim().ToLowerInvariant() switch
        {
            "folder" or "explorer" => "folder",
            "search" => "search",
            "library" or "assets" => "library",
            _ => "tree"
        };
        _activeFilesSubmode = norm;

        if (FilesTreeViewContainer is not null)
            FilesTreeViewContainer.IsVisible = norm == "tree";
        if (FilesExplorerViewContainer is not null)
            FilesExplorerViewContainer.IsVisible = norm == "folder";
        if (FilesSearchViewContainer is not null)
            FilesSearchViewContainer.IsVisible = norm == "search";
        if (FilesLibraryViewContainer is not null)
            FilesLibraryViewContainer.IsVisible = norm == "library";

        StyleFilesModeButton(FilesTreeModeButton, "Tree", norm == "tree");
        StyleFilesModeButton(FilesFolderModeButton, "Folder", norm == "folder");
        StyleFilesModeButton(FilesSearchModeButton, "Search", norm == "search");
        StyleFilesModeButton(FilesLibraryModeButton, "Library", norm == "library");
    }

    private static void StyleFilesModeButton(Button? btn, string label, bool active)
    {
        if (btn is null)
            return;

        btn.Content = label;
        btn.Classes.Set("active", active);
    }

    private void FilesTreeModeClicked(object? sender, RoutedEventArgs e)
    {
        SetFilesViewSubmode("tree");
        StartAction(RefreshWorkTreePanelAsync);
    }

    private void FilesFolderModeClicked(object? sender, RoutedEventArgs e)
    {
        SetFilesViewSubmode("folder");
        StartAction(RefreshExplorerAsync);
    }

    private void FilesSearchModeClicked(object? sender, RoutedEventArgs e) =>
        SetFilesViewSubmode("search");

    private void FilesLibraryModeClicked(object? sender, RoutedEventArgs e)
    {
        SetFilesViewSubmode("library");
        StartAction(RefreshAllActiveAssetsAsync);
    }

    // ==================== Resizable Splitter & Column-Driven Dock Sizing (m5-inspector-splitter-layout) ====================

    internal double GetEffectiveInspectorDockWidth()
    {
        if (WorkspaceInspectorPane?.IsVisible != true)
            return 0.0;

        if (_hasExplicitInspectorWidth &&
            ResolveEffectiveLayoutWidth() >= 960.0 &&
            double.IsFinite(_inspectorDockWidth) &&
            _inspectorDockWidth > 1.0)
        {
            return _inspectorDockWidth;
        }

        if (RootLayoutGrid is not null &&
            RootLayoutGrid.ColumnDefinitions.Count >= 4 &&
            RootLayoutGrid.ColumnDefinitions[3].Width.IsAbsolute &&
            RootLayoutGrid.ColumnDefinitions[3].Width.Value > 1.0)
        {
            return RootLayoutGrid.ColumnDefinitions[3].Width.Value;
        }

        if (WorkspaceInspectorPane.Bounds.Width > 1.0)
            return WorkspaceInspectorPane.Bounds.Width;

        return double.IsFinite(_inspectorDockWidth) && _inspectorDockWidth > 1.0
            ? _inspectorDockWidth
            : DefaultInspectorDockWidth;
    }

    private double ResolveEffectiveLayoutWidth()
    {
        if (_forcedSelfCheckLayoutWidth is { } forcedW &&
            forcedW > 0.0 &&
            double.IsFinite(forcedW))
        {
            return forcedW;
        }

        if (RootLayoutGrid is not null &&
            RootLayoutGrid.Bounds.Width > 0.0 &&
            double.IsFinite(RootLayoutGrid.Bounds.Width))
        {
            return RootLayoutGrid.Bounds.Width;
        }

        if (Bounds.Width > 0.0 && double.IsFinite(Bounds.Width))
            return Bounds.Width;

        return 0.0;
    }

    internal double ComputeMaxInspectorDockWidth()
    {
        double layoutW = ResolveEffectiveLayoutWidth();
        if (layoutW <= 0.0)
            return FallbackMaxInspectorDockWidth;

        bool isOpen = WorkspaceInspectorPane?.IsVisible == true;
        bool narrowCollapsed = isOpen && (layoutW < 936.0 || (_sidebarAutoCollapsedForNarrowInspector && layoutW < 960.0));
        double sidebarWidth;
        if (narrowCollapsed)
        {
            sidebarWidth = 0.0;
        }
        else if (RootLayoutGrid is not null &&
                 RootLayoutGrid.ColumnDefinitions.Count > 0 &&
                 RootLayoutGrid.ColumnDefinitions[0].ActualWidth > 0.0)
        {
            sidebarWidth = RootLayoutGrid.ColumnDefinitions[0].ActualWidth;
        }
        else
        {
            sidebarWidth = 264.0;
        }

        double minCenter = narrowCollapsed ? 414.0 : MinCenterColumnWidth;
        return Math.Max(MinInspectorDockWidth, layoutW - sidebarWidth - minCenter - 6.0);
    }

    private void OnMainWindowInspectorSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_closing || WorkspaceInspectorPane is null)
            return;

        if (!_inForceLayoutForSelfCheck &&
            IsVisible &&
            ReferenceEquals(sender, this) &&
            e.NewSize.Width > 0.0)
        {
            _forcedSelfCheckLayoutWidth = null;
        }

        if (WorkspaceInspectorPane.IsVisible || _sidebarAutoCollapsedForNarrowInspector)
            SyncInspectorSplitterVisibility();
        else
            SyncMarginVinesVisibility();
    }

    private void SyncInspectorSplitterVisibility()
    {
        if (WorkspaceInspectorPane is not null)
        {
            WorkspaceInspectorPane.Width = double.NaN;
            WorkspaceInspectorPane.HorizontalAlignment = HorizontalAlignment.Stretch;
        }

        bool isOpen = WorkspaceInspectorPane?.IsVisible == true;
        double layoutW = ResolveEffectiveLayoutWidth();

        if (RootLayoutGrid is not null && RootLayoutGrid.ColumnDefinitions.Count >= 4)
        {
            if (!isOpen || layoutW <= 0.0 || layoutW >= 960.0)
            {
                if (_sidebarAutoCollapsedForNarrowInspector)
                {
                    _sidebarAutoCollapsedForNarrowInspector = false;
                    if (LeftSidebarBorder is not null)
                        LeftSidebarBorder.IsVisible = true;
                    RootLayoutGrid.ColumnDefinitions[0].Width = new GridLength(264.0, GridUnitType.Pixel);
                }
            }
            else if (isOpen && layoutW < 936.0)
            {
                _sidebarAutoCollapsedForNarrowInspector = true;
                if (LeftSidebarBorder is not null)
                    LeftSidebarBorder.IsVisible = false;
                RootLayoutGrid.ColumnDefinitions[0].Width = new GridLength(0.0, GridUnitType.Pixel);
            }

            // Column 1 (center stream) MUST remain 1* (GridUnitType.Star) permanently.
            RootLayoutGrid.ColumnDefinitions[1].Width = new GridLength(1.0, GridUnitType.Star);

            if (isOpen)
            {
                if (!_hasExplicitInspectorWidth &&
                    string.Equals(GetActiveInspectorTabTag(), "preview", StringComparison.OrdinalIgnoreCase) &&
                    layoutW >= 1180.0)
                {
                    _inspectorDockWidth = Math.Clamp(Math.Round(layoutW * 0.42), 460.0, 680.0);
                }

                double maxAllowed = ComputeMaxInspectorDockWidth();
                if (_preserveRestoredInspectorWidthAcrossStartupLayout &&
                    _restoredInspectorDockWidth is { } restoredWidth &&
                    layoutW >= 960.0)
                {
                    _inspectorDockWidth = Math.Clamp(restoredWidth, MinInspectorDockWidth, maxAllowed);
                    _preserveRestoredInspectorWidthAcrossStartupLayout = false;
                    _restoredInspectorDockWidth = null;
                }
                double requestedWidth =
                    double.IsFinite(_inspectorDockWidth) && _inspectorDockWidth > 0.0
                        ? _inspectorDockWidth
                        : DefaultInspectorDockWidth;
                double clamped = Math.Clamp(requestedWidth, MinInspectorDockWidth, maxAllowed);

                bool preserveAcrossNarrowLayout =
                    _preserveRestoredInspectorWidthAcrossStartupLayout &&
                    layoutW > 0.0 &&
                    layoutW < 960.0;
                if (!preserveAcrossNarrowLayout &&
                    (!_sidebarAutoCollapsedForNarrowInspector || _isDraggingInspectorSplitter))
                {
                    _inspectorDockWidth = clamped;
                    _preserveRestoredInspectorWidthAcrossStartupLayout = false;
                }

                RootLayoutGrid.ColumnDefinitions[2].Width = new GridLength(6.0, GridUnitType.Pixel);
                RootLayoutGrid.ColumnDefinitions[3].MinWidth = MinInspectorDockWidth;
                RootLayoutGrid.ColumnDefinitions[3].MaxWidth = maxAllowed;
                RootLayoutGrid.ColumnDefinitions[3].Width = new GridLength(clamped, GridUnitType.Pixel);
            }
            else
            {
                RootLayoutGrid.ColumnDefinitions[2].Width = new GridLength(0.0, GridUnitType.Pixel);
                RootLayoutGrid.ColumnDefinitions[3].MinWidth = 0.0;
                RootLayoutGrid.ColumnDefinitions[3].MaxWidth = double.PositiveInfinity;
                RootLayoutGrid.ColumnDefinitions[3].Width = new GridLength(0.0, GridUnitType.Pixel);
            }
        }

        if (InspectorSplitter is not null)
            InspectorSplitter.IsVisible = isOpen;

        WorkspaceHeaderButton?.Classes.Set("active", isOpen);
        SyncMarginVinesVisibility();

        UpdateAutomationMirrorTimerState();
        ScheduleAutomationViewportRefit();
        if (isOpen && _docPreviewModel?.Format == ArtifactFormat.Pdf)
        {
            RecomputeAndApplyPdfZoomOnUi();
            Dispatcher.UIThread.Post(() => RecomputeAndApplyPdfZoomOnUi(), DispatcherPriority.Loaded);
        }
    }

    private void OnInspectorSplitterPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (WorkspaceInspectorPane?.IsVisible != true || InspectorSplitter is null || _closing)
            return;

        var props = e.GetCurrentPoint(InspectorSplitter).Properties;
        if (!props.IsLeftButtonPressed)
            return;

        _preserveRestoredInspectorWidthAcrossStartupLayout = false;
        _restoredInspectorDockWidth = null;
        _isDraggingInspectorSplitter = true;
        _splitterDragStartWindowX = e.GetPosition(this).X;
        double currentW = GetEffectiveInspectorDockWidth();
        _splitterDragStartDockWidth = currentW > 0.0 ? currentW : _inspectorDockWidth;
        e.Pointer.Capture(InspectorSplitter);
        InspectorSplitter.Focus();
        e.Handled = true;
    }

    private void OnInspectorSplitterPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingInspectorSplitter || WorkspaceInspectorPane?.IsVisible != true || _closing)
            return;

        double currentX = e.GetPosition(this).X;
        double delta = _splitterDragStartWindowX - currentX;
        _hasExplicitInspectorWidth = true;
        _inspectorDockWidth = Math.Clamp(
            _splitterDragStartDockWidth + delta,
            MinInspectorDockWidth,
            ComputeMaxInspectorDockWidth());
        SyncInspectorSplitterVisibility();
        e.Handled = true;
    }

    private void OnInspectorSplitterPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDraggingInspectorSplitter)
            return;

        _isDraggingInspectorSplitter = false;
        e.Pointer.Capture(null);
        SyncInspectorSplitterVisibility();
        _ = SaveWorkDockStateAsync();
        e.Handled = true;
    }

    private void OnInspectorSplitterPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isDraggingInspectorSplitter)
            return;

        _isDraggingInspectorSplitter = false;
        SyncInspectorSplitterVisibility();
        _ = SaveWorkDockStateAsync();
    }

    private void OnInspectorSplitterKeyDown(object? sender, KeyEventArgs e)
    {
        if (WorkspaceInspectorPane?.IsVisible != true || _closing)
            return;

        if (e.Key is not (Key.Left or Key.Right))
            return;

        _preserveRestoredInspectorWidthAcrossStartupLayout = false;
        _restoredInspectorDockWidth = null;
        double step = e.Key == Key.Left ? 24.0 : -24.0;
        double baseW = GetEffectiveInspectorDockWidth() > 0.0 ? GetEffectiveInspectorDockWidth() : _inspectorDockWidth;
        _hasExplicitInspectorWidth = true;
        _inspectorDockWidth = Math.Clamp(baseW + step, MinInspectorDockWidth, ComputeMaxInspectorDockWidth());
        SyncInspectorSplitterVisibility();
        _ = SaveWorkDockStateAsync();
        e.Handled = true;
    }

    internal async Task<WorkUiPanelState?> SetInspectorDockWidthInUiAsync(
        double requestedWidth,
        bool? isOpen = null,
        string? activeTab = null)
    {
        if (WorkspaceInspectorPane is null)
            return null;

        _hasExplicitInspectorWidth = true;
        double maxAllowed = ComputeMaxInspectorDockWidth();
        double requested = double.IsFinite(requestedWidth) ? requestedWidth : DefaultInspectorDockWidth;
        double layoutWidth = ResolveEffectiveLayoutWidth();
        double clamped;
        if (layoutWidth > 0.0 && layoutWidth < 960.0)
        {
            clamped = Math.Max(MinInspectorDockWidth, requested);
            _preserveRestoredInspectorWidthAcrossStartupLayout = true;
            _restoredInspectorDockWidth = clamped;
        }
        else
        {
            clamped = Math.Clamp(requested, MinInspectorDockWidth, maxAllowed);
            _preserveRestoredInspectorWidthAcrossStartupLayout = false;
            _restoredInspectorDockWidth = null;
        }

        bool wasOpen = WorkspaceInspectorPane.IsVisible;
        string prevTab = GetActiveInspectorTabTag();
        string prevSubmode = _activeFilesSubmode;

        _inspectorDockWidth = clamped;
        if (!string.IsNullOrWhiteSpace(activeTab))
            SelectInspectorTabByTag(activeTab);
        if (isOpen is { } openFlag)
            WorkspaceInspectorPane.IsVisible = openFlag;

        SyncInspectorSplitterVisibility();

        if (WorkspaceInspectorPane.IsVisible &&
            (!wasOpen ||
             (!string.IsNullOrWhiteSpace(activeTab) &&
              (!string.Equals(prevTab, GetActiveInspectorTabTag(), StringComparison.Ordinal) ||
               !string.Equals(prevSubmode, _activeFilesSubmode, StringComparison.Ordinal))) ||
             (GetActiveInspectorTabTag() == "files" && _currentExplorerEntries.Count == 0 && _activeProject?.RootPath is { Length: > 0 })))
        {
            await RefreshActiveWorkDockTabAsync();
        }

        return await SaveWorkDockStateAsync();
    }

    internal async Task RestoreWorkDockStateAsync()
    {
        if (_workspaceStore is null || WorkspaceInspectorPane is null)
            return;

        string scopeKey = CurrentDockScopeKey;
        var saved = await InStorageAsync(() =>
            _workspaceStore.GetWorkUiPanelState(scopeKey)
            ?? (scopeKey != "__global__" ? _workspaceStore.GetWorkUiPanelState("__global__") : null));

        if (_closing || saved is null)
        {
            SyncInspectorSplitterVisibility();
            return;
        }

        _hasExplicitInspectorWidth = true;
        _preserveRestoredInspectorWidthAcrossStartupLayout = true;
        double restoredInspectorDockWidth = Math.Max(MinInspectorDockWidth, saved.DockWidth);
        _restoredInspectorDockWidth = restoredInspectorDockWidth;
        double restoredLayoutWidth = ResolveEffectiveLayoutWidth();
        if (restoredLayoutWidth >= 960.0)
        {
            _inspectorDockWidth = Math.Clamp(restoredInspectorDockWidth, MinInspectorDockWidth, ComputeMaxInspectorDockWidth());
            _preserveRestoredInspectorWidthAcrossStartupLayout = false;
            _restoredInspectorDockWidth = null;
        }
        else
        {
            _inspectorDockWidth = restoredInspectorDockWidth;
        }
        if (!string.IsNullOrWhiteSpace(saved.ActiveTab))
            SelectInspectorTabByTag(saved.ActiveTab);
        WorkspaceInspectorPane.IsVisible = saved.IsDockOpen;
        SyncInspectorSplitterVisibility();

        if (saved.IsDockOpen)
        {
            await RefreshExplorerAsync();
            await RefreshActiveWorkDockTabAsync();
        }
    }

    internal async Task<WorkUiPanelState?> SaveWorkDockStateAsync()
    {
        if (_workspaceStore is null || WorkspaceInspectorPane is null || _closing)
            return null;

        double rawWidth = double.IsFinite(_inspectorDockWidth) && _inspectorDockWidth > 0.0
            ? _inspectorDockWidth
            : GetEffectiveInspectorDockWidth();
        if (!double.IsFinite(rawWidth) || rawWidth <= 0.0)
            rawWidth = DefaultInspectorDockWidth;
        bool preserveAcrossNarrowStartupLayout =
            _preserveRestoredInspectorWidthAcrossStartupLayout &&
            ResolveEffectiveLayoutWidth() is > 0.0 and < 960.0;
        double clamped = preserveAcrossNarrowStartupLayout
            ? rawWidth
            : Math.Clamp(rawWidth, MinInspectorDockWidth, ComputeMaxInspectorDockWidth());
        if (!preserveAcrossNarrowStartupLayout)
            _inspectorDockWidth = clamped;

        string activeTab = GetActiveInspectorTabTag();
        bool isOpen = WorkspaceInspectorPane.IsVisible;
        string scopeKey = CurrentDockScopeKey;

        return await InStorageAsync(() =>
        {
            var state = new WorkUiPanelState(
                ScopeKey: scopeKey,
                DockWidth: clamped,
                ActiveTab: activeTab,
                IsDockOpen: isOpen,
                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var persisted = _workspaceStore.UpsertWorkUiPanelState(state);
            if (scopeKey != "__global__")
            {
                _ = _workspaceStore.UpsertWorkUiPanelState(state with { ScopeKey = "__global__" });
            }
            return persisted;
        });
    }

    internal string GetActiveInspectorTabTag()
    {
        if (InspectorTabs?.SelectedItem is TabItem { Tag: string tag } && !string.IsNullOrWhiteSpace(tag))
            return WorkspaceStore.NormalizeInspectorView(tag);

        return InspectorTabs?.SelectedIndex switch
        {
            0 => "preview",
            1 => "files",
            2 => "changes",
            3 => "activity",
            _ => "files"
        };
    }

    private void SelectInspectorTabByTag(string tabTag)
    {
        if (InspectorTabs is null || string.IsNullOrWhiteSpace(tabTag))
            return;

        string raw = tabTag.Trim().ToLowerInvariant();
        if (raw is "explorer" or "folder")
            SetFilesViewSubmode("folder");
        else if (raw == "tree")
            SetFilesViewSubmode("tree");
        else if (raw == "search")
            SetFilesViewSubmode("search");
        else if (raw == "library")
            SetFilesViewSubmode("library");

        string norm = WorkspaceStore.NormalizeInspectorView(raw);
        for (int i = 0; i < InspectorTabs.Items.Count; i++)
        {
            if (InspectorTabs.Items[i] is TabItem ti)
            {
                string itemTag = WorkspaceStore.NormalizeInspectorView(ti.Tag as string ?? ti.Header?.ToString());
                if (itemTag == norm)
                {
                    InspectorTabs.SelectedIndex = i;
                    return;
                }
            }
        }
    }

    internal async Task OpenWorkDockTabAsync(string tabTag)
    {
        if (WorkspaceInspectorPane is null || InspectorTabs is null)
            return;

        SelectInspectorTabByTag(tabTag);
        if (!WorkspaceInspectorPane.IsVisible)
        {
            WorkspaceInspectorPane.IsVisible = true;
        }
        SyncInspectorSplitterVisibility();

        await RefreshActiveWorkDockTabAsync();
        _ = SaveWorkDockStateAsync();
        RefreshControls();
    }

    private async Task RefreshActiveWorkDockTabAsync()
    {
        UpdateAutomationMirrorTimerState();
        string tag = GetActiveInspectorTabTag();
        switch (tag)
        {
            case "preview":
                ScheduleAutomationViewportRefit();
                await RefreshDocumentPreviewArtifactPickerAsync();
                break;
            case "files":
                await RefreshAllActiveAssetsAsync();
                await RefreshExplorerAsync();
                await RefreshWorkTreePanelAsync();
                break;
            case "changes":
                await RefreshWorkChangesPanelAsync();
                await RefreshWorkDiffPanelAsync();
                break;
            case "activity":
                RenderTerminalAndAttentionOnUi();
                RenderAgentsPanelOnUi();
                break;
        }
    }

    // ==================== Agents & Thinking Inspector (m5-subagents) ====================

    private void AgentsRefreshClicked(object? sender, RoutedEventArgs e) =>
        StartAction(() => RefreshWorkSurfaceAsync(preferTaskId: _selectedWorkTask?.Id));

    internal async Task<WorkAgentRunRecord> StartSubagentInUiAsync(WorkSubagentRequest request, bool background = false)
    {
        var runner = EnsureWorkAgentRunner();
        if (runner is null)
            throw new WorkspaceValidationException("invalid_state", "WorkAgentRunner is not initialized.");

        WorkAgentRunRecord record;
        if (background)
        {
            record = await Task.Run(() => runner.StartSubagentInBackground(request));
        }
        else
        {
            record = await Task.Run(() => runner.DelegateSubagentAsync(request));
        }

        _selectedAgentRunId = record.Id;
        if (!_closing)
            await RefreshWorkSurfaceAsync(preferTaskId: request.TaskId ?? _selectedWorkTask?.Id);
        return record;
    }

    internal async Task<bool> StopAgentRunInUiAsync(string agentRunId)
    {
        if (_workAgentRunner is null || string.IsNullOrWhiteSpace(agentRunId))
            return false;

        var (stopped, _, _) = await Task.Run(() => _workAgentRunner.StopAgentRunDetailedAsync(agentRunId));
        if (!_closing)
            await RefreshWorkSurfaceAsync(preferTaskId: _selectedWorkTask?.Id);
        return stopped;
    }

    private void SelectedAgentStopClicked(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_selectedAgentRunId))
        {
            string id = _selectedAgentRunId!;
            _ = StopAgentRunInUiAsync(id);
        }
    }

    private void RenderAgentsPanelOnUi()
    {
        if (AgentsHierarchyPanel is null || AgentsEmptyLabel is null || AgentsSummaryLabel is null)
            return;

        var runs = _activeProjectAgentRuns;
        int activeCount = runs.Count(static r => r.Status is WorkAgentRunStatus.Running or WorkAgentRunStatus.WaitingApproval);
        int completedCount = runs.Count(static r => r.Status == WorkAgentRunStatus.Completed);
        AgentsSummaryLabel.Text = $"{runs.Count} agent run{(runs.Count == 1 ? "" : "s")} · {activeCount} active · {completedCount} completed";

        AgentsHierarchyPanel.Children.Clear();
        bool emptyAgents = runs.Count == 0;
        AgentsEmptyLabel.IsVisible = emptyAgents;
        if (AgentsEmptyKittenAccent is not null)
            AgentsEmptyKittenAccent.IsVisible = emptyAgents;

        if (runs.Count == 0)
        {
            if (SelectedAgentInspectorPanel is not null)
                SelectedAgentInspectorPanel.IsVisible = false;
            return;
        }

        var runById = runs.ToDictionary(static r => r.Id, StringComparer.Ordinal);
        var childrenByParent = new Dictionary<string, List<WorkAgentRunRecord>>(StringComparer.Ordinal);
        var roots = new List<WorkAgentRunRecord>();

        foreach (var run in runs.OrderBy(static r => r.StartedUtc))
        {
            if (!string.IsNullOrWhiteSpace(run.ParentAgentRunId) && runById.ContainsKey(run.ParentAgentRunId!))
            {
                if (!childrenByParent.TryGetValue(run.ParentAgentRunId!, out var kids))
                {
                    kids = [];
                    childrenByParent[run.ParentAgentRunId!] = kids;
                }
                kids.Add(run);
            }
            else
            {
                roots.Add(run);
            }
        }

        if (string.IsNullOrWhiteSpace(_selectedAgentRunId) || !runById.ContainsKey(_selectedAgentRunId!))
            _selectedAgentRunId = runs[^1].Id;

        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            AppendAgentHierarchyRowsRecursive(root, depth: 0, childrenByParent, visited);
        }

        // Render selected agent details
        if (SelectedAgentInspectorPanel is not null &&
            _selectedAgentRunId is not null &&
            runById.TryGetValue(_selectedAgentRunId, out var selected))
        {
            SelectedAgentInspectorPanel.IsVisible = true;
            if (SelectedAgentTitleLabel is not null)
                SelectedAgentTitleLabel.Text = $"{selected.RoleName} · [{WorkAgentFormatters.FormatAgentRunStatus(selected.Status)}]";
            if (SelectedAgentMetaLabel is not null)
            {
                SelectedAgentMetaLabel.Text =
                    $"Model: {selected.Provider}:{selected.Model} · Policy: {WorkAgentFormatters.FormatExecutionPolicy(selected.Policy)}\n" +
                    $"Objective: {selected.Objective}" +
                    (string.IsNullOrWhiteSpace(selected.ParentAgentRunId) ? "" : $"\nParent run: {selected.ParentAgentRunId}");
            }
            if (SelectedAgentTokensLabel is not null)
            {
                SelectedAgentTokensLabel.Text =
                    $"Tokens · Input: {selected.InputTokens.ToString(CultureInfo.InvariantCulture)} · " +
                    $"Output: {selected.OutputTokens.ToString(CultureInfo.InvariantCulture)} · " +
                    $"Total: {selected.TotalTokens.ToString(CultureInfo.InvariantCulture)}";
            }
            if (SelectedAgentStopButton is not null)
            {
                bool canStop = selected.Status is WorkAgentRunStatus.Running or WorkAgentRunStatus.WaitingApproval;
                SelectedAgentStopButton.IsVisible = canStop;
                SelectedAgentStopButton.IsEnabled = canStop && !_closing;
            }
            if (SelectedAgentReasoningViewer is not null)
            {
                SelectedAgentReasoningViewer.Text = string.IsNullOrWhiteSpace(selected.ReasoningTrace)
                    ? "(No reasoning trace recorded yet)"
                    : selected.ReasoningTrace;
            }
            if (SelectedAgentToolOutputViewer is not null)
            {
                var toolSb = new StringBuilder();
                if (!string.IsNullOrWhiteSpace(selected.ToolOutputSummary))
                    toolSb.AppendLine(selected.ToolOutputSummary.TrimEnd());

                var agentActivities = _workStreamActivities
                    .Where(a => string.Equals(a.AgentRunId, selected.Id, StringComparison.Ordinal))
                    .ToArray();
                foreach (var act in agentActivities)
                {
                    toolSb.AppendLine($"[{WorkAgentFormatters.FormatActivityKind(act.Kind)}] {act.Title} — {act.Summary}");
                }

                SelectedAgentToolOutputViewer.Text = toolSb.Length > 0
                    ? toolSb.ToString().TrimEnd()
                    : "(No tool outputs recorded yet)";
            }
        }
    }

    private void AppendAgentHierarchyRowsRecursive(
        WorkAgentRunRecord run,
        int depth,
        Dictionary<string, List<WorkAgentRunRecord>> childrenByParent,
        HashSet<string> visited)
    {
        if (!visited.Add(run.Id) || AgentsHierarchyPanel is null)
            return;

        childrenByParent.TryGetValue(run.Id, out var kids);
        bool hasKids = kids is { Count: > 0 };
        bool isCollapsed = _collapsedAgentRunIds.Contains(run.Id);
        bool isSelected = string.Equals(run.Id, _selectedAgentRunId, StringComparison.Ordinal);
        bool isRunning = run.Status is WorkAgentRunStatus.Running or WorkAgentRunStatus.WaitingApproval;

        bool isFailed = run.Status == WorkAgentRunStatus.Failed;
        var leftGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*"),
            ColumnSpacing = 5,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (hasKids)
        {
            var chevronBtn = new Button
            {
                Content = isCollapsed ? "▸" : "▾",
                FontSize = 11,
                Padding = new Thickness(4, 1),
                MinHeight = 22
            };
            chevronBtn.Classes.Add("quiet");
            string cid = run.Id;
            chevronBtn.Click += (_, _) =>
            {
                if (!_collapsedAgentRunIds.Add(cid))
                    _collapsedAgentRunIds.Remove(cid);
                RenderAgentsPanelOnUi();
            };
            leftGrid.Children.Add(chevronBtn);
        }

        var statusDot = new TextBlock
        {
            Text = "●",
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Palette(isFailed ? "StatusDangerInk" : (isRunning ? "AccentRose" : "MutedReadableInk"))
        };
        Grid.SetColumn(statusDot, 1);
        leftGrid.Children.Add(statusDot);

        var selectBtn = new Button
        {
            Content = run.RoleName,
            FontSize = 12,
            FontWeight = isSelected ? FontWeight.SemiBold : FontWeight.Medium,
            Padding = new Thickness(5, 2),
            MinHeight = 24
        };
        selectBtn.Classes.Add("quiet");
        string sid = run.Id;
        AutomationProperties.SetName(selectBtn, $"Inspect agent {run.RoleName} ({run.Id})");
        selectBtn.Click += (_, _) =>
        {
            _selectedAgentRunId = sid;
            RenderAgentsPanelOnUi();
        };
        Grid.SetColumn(selectBtn, 2);
        leftGrid.Children.Add(selectBtn);

        string statusLabel = WorkAgentFormatters.FormatAgentRunStatus(run.Status);
        var metaLine = new TextBlock
        {
            Text = $"{run.Provider}:{run.Model} · {statusLabel} · {run.TotalTokens.ToString("N0", CultureInfo.InvariantCulture)} tok",
            FontSize = 11,
            Foreground = Palette("SecondaryInk"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        metaLine.Classes.Add("tabular");
        ToolTip.SetTip(metaLine, metaLine.Text);
        Grid.SetColumn(metaLine, 3);
        leftGrid.Children.Add(metaLine);

        var rowGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 6
        };
        rowGrid.Children.Add(leftGrid);

        if (isRunning)
        {
            var stopBtn = new Button
            {
                Content = "Stop",
                FontSize = 11,
                MinHeight = 23,
                Padding = new Thickness(8, 2)
            };
            stopBtn.Classes.Add("accent");
            string stopId = run.Id;
            AutomationProperties.SetName(stopBtn, $"Stop agent {run.Id}");
            stopBtn.Click += (_, _) => _ = StopAgentRunInUiAsync(stopId);
            Grid.SetColumn(stopBtn, 1);
            rowGrid.Children.Add(stopBtn);
        }

        var rowBorder = new Border
        {
            Tag = run,
            Margin = new Thickness(depth * 14, 0, 0, 0),
            Background = Palette(isSelected ? "Blush" : "Paper"),
            BorderBrush = Palette(isSelected ? "AccentRose" : "Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 4),
            Child = rowGrid
        };
        AgentsHierarchyPanel.Children.Add(rowBorder);

        if (hasKids && !isCollapsed)
        {
            foreach (var kid in kids!)
            {
                AppendAgentHierarchyRowsRecursive(kid, depth + 1, childrenByParent, visited);
            }
        }
    }

    // ==================== Tree Side Panel (m5-tree-panel) ====================

    private void TreeFilterInputChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_ready || _closing)
            return;

        _ = RefreshWorkTreePanelAsync();
    }

    private void TreeExpandAllClicked(object? sender, RoutedEventArgs e)
    {
        _collapsedTreeDirs.Clear();
        RenderProjectTreeNodesOnUi();
    }

    private void TreeCollapseAllClicked(object? sender, RoutedEventArgs e)
    {
        if (_currentProjectTree is not null)
            CollectDirectoryPathsRecursive(_currentProjectTree.Nodes, _collapsedTreeDirs);
        RenderProjectTreeNodesOnUi();
    }

    private void TreeRefreshClicked(object? sender, RoutedEventArgs e) =>
        StartAction(RefreshWorkTreePanelAsync);

    private static void CollectDirectoryPathsRecursive(IReadOnlyList<WorkProjectTreeNode> nodes, HashSet<string> sink)
    {
        foreach (var node in nodes)
        {
            if (node.IsDirectory)
            {
                sink.Add(node.RelativePath);
                CollectDirectoryPathsRecursive(node.Children, sink);
            }
        }
    }

    internal async Task<bool> ToggleTreeDirectoryExpandedInUiAsync(string relativeDirPath)
    {
        string norm = relativeDirPath.Replace('\\', '/').Trim('/');
        bool isNowExpanded;
        if (_collapsedTreeDirs.Contains(norm))
        {
            _collapsedTreeDirs.Remove(norm);
            isNowExpanded = true;
        }
        else
        {
            _collapsedTreeDirs.Add(norm);
            isNowExpanded = false;
        }

        if (_currentProjectTree is null)
            await RefreshWorkTreePanelAsync();
        else
            RenderProjectTreeNodesOnUi();

        return isNowExpanded;
    }

    internal async Task<WorkProjectTreeResult?> RefreshWorkTreePanelAsync()
    {
        if (_workCoordinator is null || ProjectTreeItemsPanel is null || ProjectTreeEmptyLabel is null)
            return null;

        if (_activeProject is not { RootPath.Length: > 0 } proj)
        {
            _currentProjectTree = null;
            ProjectTreeItemsPanel.ClearVirtualizedItems();
            ProjectTreeEmptyLabel.IsVisible = true;
            if (TreeSummaryLabel is not null)
                TreeSummaryLabel.Text = "No active project workspace folder.";
            if (TreeQuickPreviewBox is not null)
                TreeQuickPreviewBox.IsVisible = false;
            return null;
        }

        string? filter = string.IsNullOrWhiteSpace(TreeFilterInput?.Text) ? null : TreeFilterInput!.Text.Trim();

        WorkProjectTreeResult tree;
        try
        {
            tree = await InStorageAsync(() =>
                _workCoordinator.FileTools.BuildProjectTree(proj.Id, taskId: null, filter: filter, maxDepth: 6));
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "work_tree", ex.ErrorCode);
            return null;
        }

        if (_closing || _activeProject?.Id != proj.Id)
            return tree;

        _currentProjectTree = tree;
        RenderProjectTreeNodesOnUi();
        return tree;
    }

    internal int GetProjectTreeItemCount() => ProjectTreeItemsPanel?.VirtualItemCount ?? 0;
    internal int GetRealizedProjectTreeContainerCount() => ProjectTreeItemsPanel?.RealizedCount ?? 0;

    private void RenderProjectTreeNodesOnUi()
    {
        if (ProjectTreeItemsPanel is null || ProjectTreeEmptyLabel is null)
            return;

        if (_currentProjectTree is null || _currentProjectTree.Nodes.Count == 0)
        {
            ProjectTreeItemsPanel.ClearVirtualizedItems();
            ProjectTreeEmptyLabel.IsVisible = true;
            if (ProjectTreeEmptyKittenAccent is not null)
                ProjectTreeEmptyKittenAccent.IsVisible = true;
            ProjectTreeEmptyLabel.Text = _activeProject?.RootPath is { Length: > 0 }
                ? "No matching scoped files in project workspace."
                : "Select a project with a workspace folder to browse live read and modified file indicators.";
            if (TreeSummaryLabel is not null)
                TreeSummaryLabel.Text = "0 files";
            return;
        }

        ProjectTreeEmptyLabel.IsVisible = false;
        if (ProjectTreeEmptyKittenAccent is not null)
            ProjectTreeEmptyKittenAccent.IsVisible = false;
        int totalFiles = 0;
        int readFiles = 0;
        int modifiedFiles = 0;
        CountTreeStatsRecursive(_currentProjectTree.Nodes, ref totalFiles, ref readFiles, ref modifiedFiles);

        if (TreeSummaryLabel is not null)
            TreeSummaryLabel.Text = $"{totalFiles:N0} file{(totalFiles == 1 ? "" : "s")} · {readFiles:N0} read · {modifiedFiles:N0} modified";

        var entries = new List<VirtualStreamEntry>(Math.Min(4096, totalFiles + 32));
        BuildProjectTreeEntriesRecursive(_currentProjectTree.Nodes, depth: 0, entries);
        ProjectTreeItemsPanel.SetVirtualizedItems(entries);
    }

    private static void CountTreeStatsRecursive(
        IReadOnlyList<WorkProjectTreeNode> nodes,
        ref int totalFiles,
        ref int readFiles,
        ref int modifiedFiles)
    {
        foreach (var n in nodes)
        {
            if (n.IsDirectory)
            {
                CountTreeStatsRecursive(n.Children, ref totalFiles, ref readFiles, ref modifiedFiles);
            }
            else
            {
                totalFiles++;
                if (n.WasRead)
                    readFiles++;
                if (!string.Equals(n.ChangeState, "none", StringComparison.OrdinalIgnoreCase))
                    modifiedFiles++;
            }
        }
    }

    private void BuildProjectTreeEntriesRecursive(
        IReadOnlyList<WorkProjectTreeNode> nodes,
        int depth,
        List<VirtualStreamEntry> sink)
    {
        foreach (var node in nodes)
        {
            string normPath = node.RelativePath.Replace('\\', '/');
            bool isCollapsed = node.IsDirectory && _collapsedTreeDirs.Contains(normPath);
            int capturedDepth = depth;
            var capturedNode = node;

            sink.Add(new VirtualStreamEntry(
                Key: $"tree:{normPath}",
                PoolKey: "",
                EstimatedHeight: 28.0,
                CreateControl: () => CreateProjectTreeRowControl(capturedNode, normPath, capturedDepth, isCollapsed),
                Data: capturedNode));

            if (node.IsDirectory && !isCollapsed)
            {
                BuildProjectTreeEntriesRecursive(node.Children, depth + 1, sink);
            }
        }
    }

    private Control CreateProjectTreeRowControl(
        WorkProjectTreeNode node,
        string normPath,
        int depth,
        bool isCollapsed)
    {
        bool isSelected = !node.IsDirectory && string.Equals(normPath, _selectedTreeRelativePath, StringComparison.OrdinalIgnoreCase);

        var leftWrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (node.IsDirectory)
        {
            var dirBtn = new Button
            {
                Content = $"{(isCollapsed ? "▸" : "▾")} {node.Name}/",
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Padding = new Thickness(6, 2),
                MinHeight = 24
            };
            dirBtn.Classes.Add("quiet");
            AutomationProperties.SetName(dirBtn, $"Folder {normPath}");
            dirBtn.Click += (_, _) => _ = ToggleTreeDirectoryExpandedInUiAsync(normPath);
            leftWrap.Children.Add(dirBtn);
        }
        else
        {
            var fileBtn = new Button
            {
                Content = node.Name,
                FontSize = 12,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                FontWeight = isSelected ? FontWeight.SemiBold : FontWeight.Normal,
                Padding = new Thickness(6, 2),
                MinHeight = 24,
                Margin = new Thickness(0, 0, 4, 0)
            };
            fileBtn.Classes.Add("quiet");
            AutomationProperties.SetName(fileBtn, $"Preview file {normPath}");
            fileBtn.Click += (_, _) => StartAction(() => PreviewTreeNodeInUiAsync(normPath));
            leftWrap.Children.Add(fileBtn);

            if (node.WasRead)
            {
                leftWrap.Children.Add(WorkspaceDialogs.CreateBadge("Read"));
            }

            if (!string.Equals(node.ChangeState, "none", StringComparison.OrdinalIgnoreCase))
            {
                leftWrap.Children.Add(WorkspaceDialogs.CreateBadge(
                    node.ChangeState,
                    highlight: string.Equals(node.ChangeState, "staged", StringComparison.OrdinalIgnoreCase)));
            }

            if (node.LinesAdded > 0 || node.LinesRemoved > 0)
            {
                leftWrap.Children.Add(CreateDiffDeltaBadge(node.LinesAdded, node.LinesRemoved));
            }
        }

        var rowGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 4
        };
        rowGrid.Children.Add(leftWrap);

        if (!node.IsDirectory)
        {
            var rightActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
            var mentionBtn = new Button
            {
                Content = "@",
                FontSize = 11,
                Padding = new Thickness(6, 1),
                MinHeight = 22
            };
            mentionBtn.Classes.Add("quiet");
            AutomationProperties.SetName(mentionBtn, $"Mention {normPath}");
            ToolTip.SetTip(mentionBtn, $"Insert @{normPath} into composer");
            mentionBtn.Click += (_, _) => StartAction(() => SafeInsertProjectMentionInUiAsync(normPath));
            rightActions.Children.Add(mentionBtn);

            Grid.SetColumn(rightActions, 1);
            rowGrid.Children.Add(rightActions);
        }

        return new Border
        {
            Tag = node,
            Margin = new Thickness(depth * 14, 0, 0, 0),
            Background = isSelected ? Palette("Blush") : Brushes.Transparent,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(4, 1),
            Child = rowGrid
        };
    }

    internal async Task<WorkProjectFilePreview?> PreviewTreeNodeInUiAsync(string relativePath)
    {
        if (_activeProject is not { RootPath.Length: > 0 } proj || _workCoordinator is null)
            return null;

        var preview = await InStorageAsync(() =>
            _workCoordinator.FileTools.PreviewProjectFile(proj.Id, relativePath));

        _selectedTreeRelativePath = preview.RelativePath;
        RenderProjectTreeNodesOnUi();

        if (string.Equals(preview.PreviewKind, "image", StringComparison.OrdinalIgnoreCase))
        {
            if (WorkspaceInspectorPane is { IsVisible: false })
            {
                WorkspaceInspectorPane.IsVisible = true;
                SyncInspectorSplitterVisibility();
            }
            // Route raster images through OpenWorkspacePathPreviewAsync so the 32 MiB MaxRasterPreviewBytes guard is enforced!
            await OpenWorkspacePathPreviewAsync(proj.RootPath!, preview.RelativePath);
            return preview;
        }

        if (TreeQuickPreviewBox is not null && TreeQuickPreviewTitle is not null && TreeQuickPreviewViewer is not null)
        {
            TreeQuickPreviewBox.IsVisible = true;
            TreeQuickPreviewTitle.Text =
                $"{preview.RelativePath} · {ChatAttachmentValidator.FormatSize(preview.ByteLength)}" +
                (preview.IsTruncated ? " (truncated)" : "");
            TreeQuickPreviewViewer.Text = string.Equals(preview.PreviewKind, "text", StringComparison.OrdinalIgnoreCase)
                ? preview.TextPreview
                : $"(Binary file · {preview.MediaType} · sha256 {preview.Sha256[..Math.Min(12, preview.Sha256.Length)]})";
        }

        return preview;
    }

    private void InsertSelectedTreeMentionClicked(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_selectedTreeRelativePath))
        {
            string rel = _selectedTreeRelativePath!;
            StartAction(() => SafeInsertProjectMentionInUiAsync(rel));
        }
    }

    private void OpenFullPreviewFromTreeClicked(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_selectedTreeRelativePath) && _activeProject?.RootPath is { Length: > 0 } root)
        {
            string rel = _selectedTreeRelativePath!;
            StartAction(async () =>
            {
                if (IsDocumentPreviewEligibleFileName(rel))
                    await OpenWorkspaceFileInDocumentPreviewAsync(root, rel);
                else
                    _ = await OpenWorkspacePathPreviewAsync(root, rel);
            });
        }
    }

    // ==================== Changes Side Panel (m5-changes-panel) ====================

    private void ChangesRefreshClicked(object? sender, RoutedEventArgs e) =>
        StartAction(RefreshWorkChangesPanelAsync);

    private void ApplyAllChangesClicked(object? sender, RoutedEventArgs e) =>
        StartAction(ApplyAllChangesInUiAsync);

    private void RevertAllChangesClicked(object? sender, RoutedEventArgs e) =>
        StartAction(RevertAllChangesInUiAsync);

    internal async Task<WorkChangesSummary?> RefreshWorkChangesPanelAsync()
    {
        if (_workCoordinator is null)
            return null;

        if (_activeProject is not { RootPath.Length: > 0 } proj)
        {
            _activeChangesSummary = null;
            RenderWorkChangesPanelOnUi(null);
            return null;
        }

        var summary = await InStorageAsync(() =>
            _workCoordinator.FileTools.GetProjectChangesSummary(proj.Id, taskId: null));

        if (_closing || _activeProject?.Id != proj.Id)
            return summary;

        _activeChangesSummary = summary;
        RenderWorkChangesPanelOnUi(summary);
        return summary;
    }

    private void RenderWorkChangesPanelOnUi(WorkChangesSummary? summary)
    {
        if (ChangesFilesListPanel is null || ChangesEmptyLabel is null ||
            ChangesSummaryLabel is null || ChangesProjectKindLabel is null)
        {
            return;
        }

        ChangesFilesListPanel.Children.Clear();

        if (summary is null)
        {
            ChangesProjectKindLabel.Text = "Coding";
            ChangesSummaryLabel.Text = "0 files changed (+0 −0)";
            ChangesEmptyLabel.IsVisible = true;
            if (ChangesEmptyKittenAccent is not null)
                ChangesEmptyKittenAccent.IsVisible = true;
            if (ApplyAllChangesButton is not null) ApplyAllChangesButton.IsEnabled = false;
            if (RevertAllChangesButton is not null) RevertAllChangesButton.IsEnabled = false;
            return;
        }

        ChangesProjectKindLabel.Text = summary.ProjectKind switch
        {
            WorkDiffPresentationKind.Document => "Document",
            WorkDiffPresentationKind.Binary => "Binary",
            _ => "Coding"
        };
        ChangesSummaryLabel.Text =
            $"{summary.TouchedFilesCount.ToString(CultureInfo.InvariantCulture)} file{(summary.TouchedFilesCount == 1 ? "" : "s")} changed " +
            $"(+{summary.TotalLinesAdded.ToString(CultureInfo.InvariantCulture)} −{summary.TotalLinesRemoved.ToString(CultureInfo.InvariantCulture)})";

        bool anyStaged = summary.Changes.Any(static c => string.Equals(c.Status, "staged", StringComparison.OrdinalIgnoreCase));
        bool anyRevertible = summary.Changes.Any(static c =>
            string.Equals(c.Status, "staged", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.Status, "committed", StringComparison.OrdinalIgnoreCase));

        if (ApplyAllChangesButton is not null)
            ApplyAllChangesButton.IsEnabled = anyStaged && !_closing;
        if (RevertAllChangesButton is not null)
            RevertAllChangesButton.IsEnabled = anyRevertible && !_closing;

        bool emptyChanges = summary.Changes.Count == 0;
        ChangesEmptyLabel.IsVisible = emptyChanges;
        if (ChangesEmptyKittenAccent is not null)
            ChangesEmptyKittenAccent.IsVisible = emptyChanges;
        foreach (var item in summary.Changes)
        {
            var leftStack = new StackPanel { Spacing = 3 };
            var badges = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            badges.Children.Add(new SelectableTextBlock
            {
                Text = item.RelativePath,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                FontFamily = new FontFamily("Consolas, monospace"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            });
            badges.Children.Add(WorkspaceDialogs.CreateBadge(
                item.Status,
                highlight: string.Equals(item.Status, "staged", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(item.Status, "conflict", StringComparison.OrdinalIgnoreCase)));
            badges.Children.Add(WorkspaceDialogs.CreateBadge(item.ChangeKind));
            badges.Children.Add(CreateDiffDeltaBadge(item.LinesAdded, item.LinesRemoved));
            leftStack.Children.Add(badges);

            var actions = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            string relPath = item.RelativePath;
            string cid = item.ChangeId;

            actions.Children.Add(CreateCompactStreamButton("Diff", () => StartAction(() => OpenDiffForFileInUiAsync(relPath))));

            if (string.Equals(item.Status, "staged", StringComparison.OrdinalIgnoreCase))
            {
                actions.Children.Add(CreateCompactStreamButton("Apply", () => StartAction(() => ApplyChangeInUiAsync(cid)), primary: true));
            }
            if (string.Equals(item.Status, "staged", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(item.Status, "committed", StringComparison.OrdinalIgnoreCase))
            {
                actions.Children.Add(CreateCompactStreamButton("Revert", () => StartAction(() => RevertChangeInUiAsync(cid))));
            }

            var rowGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 6
            };
            rowGrid.Children.Add(leftStack);
            Grid.SetColumn(actions, 1);
            rowGrid.Children.Add(actions);

            var card = new Border
            {
                Tag = item,
                Background = Palette("Paper"),
                BorderBrush = Palette("Rule"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6),
                Child = rowGrid
            };
            AutomationProperties.SetName(card, $"Change {item.RelativePath} ({item.Status})");
            ChangesFilesListPanel.Children.Add(card);
        }
    }

    private static (string? GrantId, bool CreatedAutoOnceGrant) EnsureUiApplyWriteGrantIfNotDenied(
        WorkFileTools fileTools,
        string projectId,
        WorkStagedChange sc)
    {
        if (sc.Status != WorkStagedChangeStatus.Staged ||
            !string.Equals(sc.ProjectId, projectId, StringComparison.Ordinal))
        {
            return (null, false);
        }

        var check = fileTools.CheckGrant(
            projectId: projectId,
            capability: WorkCapability.Write,
            targetPath: sc.RelativePath,
            operationId: sc.OperationId,
            taskId: sc.TaskId,
            stepId: sc.StepId);

        if (check.Grant?.Decision == WorkGrantDecision.Deny)
            return (null, false);

        if (check.Allowed)
            return (check.Grant?.Id, false);

        var created = fileTools.RecordGrant(
            projectId: projectId,
            capability: WorkCapability.Write,
            scopeKind: WorkGrantScopeKind.Once,
            decision: WorkGrantDecision.Allow,
            scopePath: sc.RelativePath,
            operationId: sc.OperationId,
            taskId: sc.TaskId,
            stepId: sc.StepId,
            reason: "Approved via Changes panel Apply");
        return (created.Id, true);
    }

    private static void RevokeUiUnconsumedAutoGrantBestEffort(
        WorkspaceStore store,
        WorkFileTools fileTools,
        string? grantId)
    {
        if (string.IsNullOrWhiteSpace(grantId))
            return;

        try
        {
            if (store.GetWorkGrant(grantId) is { Consumed: false, Revoked: false })
            {
                _ = fileTools.RevokeGrant(grantId);
            }
        }
        catch
        {
            // Best-effort cleanup; never mask the primary apply exception.
        }
    }

    internal async Task<WorkChangeMutationResult?> ApplyChangeInUiAsync(string changeId)
    {
        if (_closing || _activeProject is not { } proj || _workCoordinator is not { } coord)
            return null;

        try
        {
            var (res, targetPath) = await InStorageAsync(() =>
            {
                var sc = coord.Store.RequireWorkStagedChange(changeId);
                string? autoCreatedGrantId = null;
                try
                {
                    var (grantId, createdAutoOnceGrant) = EnsureUiApplyWriteGrantIfNotDenied(coord.FileTools, proj.Id, sc);
                    if (createdAutoOnceGrant)
                        autoCreatedGrantId = grantId;

                    var applied = coord.FileTools.ApplyStagedChangeById(proj.Id, sc.Id, grantId, throwOnError: true);
                    var after = coord.Store.RequireWorkStagedChange(sc.Id);
                    return (applied, after.TargetPath);
                }
                finally
                {
                    RevokeUiUnconsumedAutoGrantBestEffort(coord.Store, coord.FileTools, autoCreatedGrantId);
                }
            });

            if (_closing)
                return res;

            InvalidateUiWorkPreviewPaths(targetPath);
            await LoadActiveProjectAssetsAsync();
            if (WorkspaceInspectorPane?.IsVisible == true)
                await RefreshExplorerAsync();
            ClearNotice();
            await RefreshWorkSurfaceAsync(preferTaskId: _selectedWorkTask?.Id, preferStagedChangeId: changeId);
            return res;
        }
        catch (ObjectDisposedException) when (_closing)
        {
            return null;
        }
        catch (WorkspaceException ex)
        {
            if (!_closing)
                ShowNotice(ex.Message, "work_changes", ex.ErrorCode);
            return null;
        }
    }

    internal async Task<WorkChangeMutationResult?> RevertChangeInUiAsync(string changeId)
    {
        if (_closing || _activeProject is not { } proj || _workCoordinator is not { } coord)
            return null;

        try
        {
            var (res, targetPath) = await InStorageAsync(() =>
            {
                var sc = coord.Store.RequireWorkStagedChange(changeId);
                var reverted = coord.FileTools.RevertChangeById(proj.Id, sc.Id, throwOnError: true);
                return (reverted, sc.TargetPath);
            });

            if (_closing)
                return res;

            InvalidateUiWorkPreviewPaths(targetPath);
            await LoadActiveProjectAssetsAsync();
            if (WorkspaceInspectorPane?.IsVisible == true)
                await RefreshExplorerAsync();
            ClearNotice();
            await RefreshWorkSurfaceAsync(preferTaskId: _selectedWorkTask?.Id, preferStagedChangeId: changeId);
            return res;
        }
        catch (ObjectDisposedException) when (_closing)
        {
            return null;
        }
        catch (WorkspaceException ex)
        {
            if (!_closing)
            {
                ShowNotice(ex.Message, "work_changes", ex.ErrorCode);
                await RefreshWorkSurfaceAsync(preferTaskId: _selectedWorkTask?.Id);
            }
            return null;
        }
    }

    internal async Task ApplyAllChangesInUiAsync()
    {
        if (_closing || _activeProject is not { } proj || _workCoordinator is not { } coord)
            return;

        string? taskId = _selectedWorkTask?.Id;
        try
        {
            var paths = await InStorageAsync(() =>
            {
                List<string> autoCreatedGrantIds = new();
                try
                {
                    foreach (var pending in coord.Store.ListWorkStagedChanges(proj.Id, taskId: null)
                                 .Where(static s => s.Status == WorkStagedChangeStatus.Staged))
                    {
                        var (grantId, createdAutoOnceGrant) = EnsureUiApplyWriteGrantIfNotDenied(coord.FileTools, proj.Id, pending);
                        if (createdAutoOnceGrant && !string.IsNullOrWhiteSpace(grantId))
                            autoCreatedGrantIds.Add(grantId);
                    }

                    _ = coord.FileTools.ApplyAllStagedChanges(proj.Id, taskId: null);
                    return coord.Store.ListWorkStagedChanges(proj.Id, taskId: null)
                        .Select(static s => s.TargetPath)
                        .ToArray();
                }
                finally
                {
                    foreach (var gid in autoCreatedGrantIds)
                    {
                        RevokeUiUnconsumedAutoGrantBestEffort(coord.Store, coord.FileTools, gid);
                    }
                }
            });

            if (_closing)
                return;

            foreach (string p in paths)
                InvalidateUiWorkPreviewPaths(p);

            await LoadActiveProjectAssetsAsync();
            if (WorkspaceInspectorPane?.IsVisible == true)
                await RefreshExplorerAsync();
            ClearNotice();
            await RefreshWorkSurfaceAsync(preferTaskId: taskId);
        }
        catch (ObjectDisposedException) when (_closing)
        {
        }
        catch (WorkspaceException ex)
        {
            if (!_closing)
            {
                await RefreshWorkSurfaceAsync(preferTaskId: taskId);
                ShowNotice(ex.Message, "work_changes", ex.ErrorCode);
            }
        }
    }

    internal async Task RevertAllChangesInUiAsync()
    {
        if (_closing || _activeProject is not { } proj || _workCoordinator is not { } coord)
            return;

        try
        {
            string? taskId = _selectedWorkTask?.Id;
            var paths = await InStorageAsync(() =>
            {
                var prior = coord.Store.ListWorkStagedChanges(proj.Id, taskId: null)
                    .Select(static s => s.TargetPath)
                    .ToArray();
                _ = coord.FileTools.RevertAllChanges(proj.Id, taskId: null);
                return prior;
            });

            if (_closing)
                return;

            foreach (string p in paths)
                InvalidateUiWorkPreviewPaths(p);

            await LoadActiveProjectAssetsAsync();
            if (WorkspaceInspectorPane?.IsVisible == true)
                await RefreshExplorerAsync();
            ClearNotice();
            await RefreshWorkSurfaceAsync(preferTaskId: taskId);
        }
        catch (ObjectDisposedException) when (_closing)
        {
        }
        catch (WorkspaceException ex)
        {
            if (!_closing)
                ShowNotice(ex.Message, "work_changes", ex.ErrorCode);
        }
    }

    // ==================== Version Diff Side Panel (m5-version-diff) ====================

    internal async Task OpenDiffForFileInUiAsync(string relativePath, string? leftSpec = null, string? rightSpec = null)
    {
        _selectedDiffFilePath = relativePath.Replace('\\', '/');
        if (!string.IsNullOrWhiteSpace(leftSpec))
            _selectedDiffLeftSpec = leftSpec!;
        if (!string.IsNullOrWhiteSpace(rightSpec))
            _selectedDiffRightSpec = rightSpec!;

        await OpenWorkDockTabAsync("changes");
    }

    private void DiffRefreshClicked(object? sender, RoutedEventArgs e) =>
        StartAction(RefreshWorkDiffPanelAsync);

    private void DiffFilePickerSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _updatingDiffPickers || _closing)
            return;

        if (DiffFilePicker?.SelectedItem is ComboBoxItem { Tag: string relPath } &&
            !string.Equals(relPath, _selectedDiffFilePath, StringComparison.OrdinalIgnoreCase))
        {
            _selectedDiffFilePath = relPath;
            _selectedDiffLeftSpec = "baseline";
            _selectedDiffRightSpec = "disk";
            StartAction(RefreshWorkDiffPanelAsync);
        }
    }

    private void DiffSelectorChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _updatingDiffPickers || _closing)
            return;

        if (DiffLeftSpecPicker?.SelectedItem is ComboBoxItem { Tag: string left })
            _selectedDiffLeftSpec = left;
        if (DiffRightSpecPicker?.SelectedItem is ComboBoxItem { Tag: string right })
            _selectedDiffRightSpec = right;
        if (DiffLayoutPicker?.SelectedItem is ComboBoxItem { Tag: WorkDiffLayoutKind layout })
            _selectedDiffLayout = layout;
        if (DiffPresentationPicker?.SelectedItem is ComboBoxItem { Tag: string pres })
            _selectedDiffPresentationOverride = WorkAgentFormatters.ParseOptionalDiffPresentationKind(pres);

        StartAction(RefreshWorkDiffPanelAsync);
    }

    internal async Task<WorkRevisionDiffResult?> CompareRevisionsInUiAsync(
        string relativePath,
        string leftSpec,
        string rightSpec,
        WorkDiffLayoutKind layout = WorkDiffLayoutKind.Unified,
        WorkDiffPresentationKind? presentationOverride = null)
    {
        _selectedDiffFilePath = relativePath.Replace('\\', '/');
        _selectedDiffLeftSpec = leftSpec;
        _selectedDiffRightSpec = rightSpec;
        _selectedDiffLayout = layout;
        _selectedDiffPresentationOverride = presentationOverride;
        return await RefreshWorkDiffPanelAsync();
    }

    internal async Task<WorkRevisionDiffResult?> RefreshWorkDiffPanelAsync()
    {
        if (_workCoordinator is null || DiffFilePicker is null)
            return null;

        if (_activeProject is not { RootPath.Length: > 0 } proj)
        {
            _lastRevisionDiffResult = null;
            ClearVersionDiffViewersOnUi("Select a project with a workspace folder to compare file revisions.");
            return null;
        }

        var candidateFiles = await InStorageAsync(() =>
        {
            var list = new List<string>();
            var summary = _workCoordinator.FileTools.GetProjectChangesSummary(proj.Id);
            foreach (var c in summary.Changes)
            {
                if (!list.Contains(c.RelativePath, StringComparer.OrdinalIgnoreCase))
                    list.Add(c.RelativePath);
            }

            var tree = _workCoordinator.FileTools.BuildProjectTree(proj.Id, maxDepth: 4);
            var treeFiles = new List<WorkProjectTreeNode>();
            CollectMentionCandidateFiles(tree.Nodes, treeFiles, maxItems: 60);
            foreach (var f in treeFiles)
            {
                if (!list.Contains(f.RelativePath, StringComparer.OrdinalIgnoreCase))
                    list.Add(f.RelativePath);
            }
            return list;
        });

        if (_closing || _activeProject?.Id != proj.Id)
            return null;

        if (candidateFiles.Count == 0)
        {
            _lastRevisionDiffResult = null;
            _updatingDiffPickers = true;
            try { DiffFilePicker.Items.Clear(); }
            finally { _updatingDiffPickers = false; }
            ClearVersionDiffViewersOnUi("No files available in workspace to compare.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(_selectedDiffFilePath) ||
            !candidateFiles.Contains(_selectedDiffFilePath!, StringComparer.OrdinalIgnoreCase))
        {
            _selectedDiffFilePath = candidateFiles[0];
        }

        string targetRel = _selectedDiffFilePath!;
        string leftSpec = _selectedDiffLeftSpec;
        string rightSpec = _selectedDiffRightSpec;
        var layout = _selectedDiffLayout;
        var presOverride = _selectedDiffPresentationOverride;

        WorkRevisionDiffResult diff;
        try
        {
            diff = await InStorageAsync(() =>
                _workCoordinator.FileTools.CompareFileRevisions(
                    proj.Id, targetRel, leftSpec, rightSpec, presOverride, layout));
        }
        catch (WorkspaceException)
        {
            // Fallback to baseline vs disk if a prior rev:N spec is not applicable to the newly selected file
            leftSpec = "baseline";
            rightSpec = "disk";
            _selectedDiffLeftSpec = leftSpec;
            _selectedDiffRightSpec = rightSpec;
            try
            {
                diff = await InStorageAsync(() =>
                    _workCoordinator.FileTools.CompareFileRevisions(
                        proj.Id, targetRel, leftSpec, rightSpec, presOverride, layout));
            }
            catch (WorkspaceException ex2)
            {
                ClearVersionDiffViewersOnUi(ex2.Message);
                return null;
            }
        }

        if (_closing || _activeProject?.Id != proj.Id)
            return diff;

        _lastRevisionDiffResult = diff;
        RenderVersionDiffResultOnUi(candidateFiles, targetRel, diff);
        return diff;
    }

    private void ClearVersionDiffViewersOnUi(string message)
    {
        if (DiffStatsMetaLabel is not null)
            DiffStatsMetaLabel.Text = message;
        if (DiffUnifiedViewer is not null) { DiffUnifiedViewer.IsVisible = false; DiffUnifiedViewer.Text = ""; }
        if (DiffDocumentViewer is not null) { DiffDocumentViewer.IsVisible = false; DiffDocumentViewer.Text = ""; }
        if (DiffSideBySideContainer is not null) DiffSideBySideContainer.IsVisible = false;
        DiffSideBySideRowsPanel?.Children.Clear();
        if (DiffBinaryFallbackPanel is not null) DiffBinaryFallbackPanel.IsVisible = false;
    }

    private void RenderVersionDiffResultOnUi(
        IReadOnlyList<string> candidateFiles,
        string selectedFile,
        WorkRevisionDiffResult diff)
    {
        _updatingDiffPickers = true;
        try
        {
            if (DiffFilePicker is not null)
            {
                DiffFilePicker.Items.Clear();
                ComboBoxItem? fileItem = null;
                foreach (string rel in candidateFiles)
                {
                    var item = PickerItem(rel, rel);
                    DiffFilePicker.Items.Add(item);
                    if (string.Equals(rel, selectedFile, StringComparison.OrdinalIgnoreCase))
                        fileItem = item;
                }
                DiffFilePicker.SelectedItem = fileItem ?? (DiffFilePicker.Items.Count > 0 ? DiffFilePicker.Items[0] : null);
            }

            if (DiffLeftSpecPicker is not null)
            {
                DiffLeftSpecPicker.Items.Clear();
                var leftChoices = new List<(string Label, string Spec)> { ("Baseline", "baseline") };
                foreach (var rev in diff.Revisions)
                {
                    leftChoices.Add(($"Rev {rev.RevisionNumber} ({rev.Sha256[..Math.Min(8, rev.Sha256.Length)]})", $"rev:{rev.RevisionNumber}"));
                }
                ComboBoxItem? leftSel = null;
                foreach (var (lbl, spec) in leftChoices)
                {
                    var item = PickerItem(lbl, spec);
                    DiffLeftSpecPicker.Items.Add(item);
                    if (string.Equals(spec, _selectedDiffLeftSpec, StringComparison.OrdinalIgnoreCase))
                        leftSel = item;
                }
                DiffLeftSpecPicker.SelectedItem = leftSel ?? DiffLeftSpecPicker.Items[0];
            }

            if (DiffRightSpecPicker is not null)
            {
                DiffRightSpecPicker.Items.Clear();
                var rightChoices = new List<(string Label, string Spec)>
                {
                    ("Current disk", "disk"),
                    ("Latest staged", "staged")
                };
                foreach (var rev in diff.Revisions)
                {
                    rightChoices.Add(($"Rev {rev.RevisionNumber} ({rev.Sha256[..Math.Min(8, rev.Sha256.Length)]})", $"rev:{rev.RevisionNumber}"));
                }
                ComboBoxItem? rightSel = null;
                foreach (var (lbl, spec) in rightChoices)
                {
                    var item = PickerItem(lbl, spec);
                    DiffRightSpecPicker.Items.Add(item);
                    if (string.Equals(spec, _selectedDiffRightSpec, StringComparison.OrdinalIgnoreCase))
                        rightSel = item;
                }
                DiffRightSpecPicker.SelectedItem = rightSel ?? DiffRightSpecPicker.Items[0];
            }

            if (DiffLayoutPicker is not null)
            {
                foreach (var obj in DiffLayoutPicker.Items)
                {
                    if (obj is ComboBoxItem { Tag: WorkDiffLayoutKind lk } li && lk == diff.Layout)
                    {
                        DiffLayoutPicker.SelectedItem = li;
                        break;
                    }
                }
            }

            if (DiffPresentationPicker is not null)
            {
                string targetPres = _selectedDiffPresentationOverride is { } po
                    ? WorkAgentFormatters.FormatDiffPresentationKind(po)
                    : "auto";
                foreach (var obj in DiffPresentationPicker.Items)
                {
                    if (obj is ComboBoxItem { Tag: string pk } pi && string.Equals(pk, targetPres, StringComparison.OrdinalIgnoreCase))
                    {
                        DiffPresentationPicker.SelectedItem = pi;
                        break;
                    }
                }
            }
        }
        finally
        {
            _updatingDiffPickers = false;
        }

        if (DiffStatsMetaLabel is not null)
        {
            string docStats = diff.PresentationKind == WorkDiffPresentationKind.Document
                ? $" · {diff.ParagraphsChanged} paragraph(s), +{diff.WordsAdded} / −{diff.WordsRemoved} words"
                : "";
            DiffStatsMetaLabel.Text =
                $"{diff.LeftLabel} → {diff.RightLabel} · [{WorkAgentFormatters.FormatDiffPresentationKind(diff.PresentationKind)}] · " +
                $"+{diff.LinesAdded.ToString(CultureInfo.InvariantCulture)} −{diff.LinesRemoved.ToString(CultureInfo.InvariantCulture)} lines{docStats}";
        }

        bool isBinary = diff.PresentationKind == WorkDiffPresentationKind.Binary;
        bool isSideBySide = !isBinary && diff.Layout == WorkDiffLayoutKind.SideBySide;
        bool isDocUnified = !isBinary && !isSideBySide && diff.PresentationKind == WorkDiffPresentationKind.Document;
        bool isCodeUnified = !isBinary && !isSideBySide && diff.PresentationKind == WorkDiffPresentationKind.Coding;

        if (DiffBinaryFallbackPanel is not null && DiffBinaryFallbackLabel is not null)
        {
            DiffBinaryFallbackPanel.IsVisible = isBinary;
            if (isBinary)
            {
                DiffBinaryFallbackLabel.Text =
                    $"Binary revision comparison for {diff.RelativePath}\n" +
                    $"Left ({diff.LeftLabel}): {(diff.LeftExists ? diff.LeftSha256 : "missing")}\n" +
                    $"Right ({diff.RightLabel}): {(diff.RightExists ? diff.RightSha256 : "missing")}";
            }
        }

        if (DiffUnifiedViewer is not null)
        {
            DiffUnifiedViewer.IsVisible = isCodeUnified;
            DiffUnifiedViewer.Text = isCodeUnified
                ? (string.IsNullOrWhiteSpace(diff.UnifiedDiffText) ? "(Revisions are identical)" : diff.UnifiedDiffText)
                : "";
        }

        if (DiffDocumentViewer is not null)
        {
            DiffDocumentViewer.IsVisible = isDocUnified;
            DiffDocumentViewer.Text = isDocUnified
                ? (!string.IsNullOrWhiteSpace(diff.DocumentReadableDiffText)
                    ? diff.DocumentReadableDiffText
                    : (string.IsNullOrWhiteSpace(diff.UnifiedDiffText) ? "(Document revisions are identical)" : diff.UnifiedDiffText))
                : "";
        }

        if (WorkDiffViewer is not null && (isBinary || isSideBySide || isDocUnified || isCodeUnified))
        {
            WorkDiffViewer.IsVisible = false;
        }

        if (DiffSideBySideContainer is not null && DiffSideBySideRowsPanel is not null)
        {
            DiffSideBySideContainer.IsVisible = isSideBySide;
            DiffSideBySideRowsPanel.Children.Clear();
            if (isSideBySide)
            {
                bool wrapProse = diff.PresentationKind == WorkDiffPresentationKind.Document;
                var font = wrapProse ? FontFamily.Default : new FontFamily("Cascadia Mono, Consolas, monospace");

                foreach (var row in diff.SideBySideRows.Take(500))
                {
                    IBrush rowBg = row.Kind switch
                    {
                        WorkDiffLineKind.Added => Palette("DiffAddedBg"),
                        WorkDiffLineKind.Removed => Palette("DiffRemovedBg"),
                        WorkDiffLineKind.Modified => Palette("Blush"),
                        _ => Palette("Paper")
                    };
                    IBrush leftFg = row.Kind == WorkDiffLineKind.Removed ? Palette("DiffRemovedInk") : Palette("Ink");
                    IBrush rightFg = row.Kind == WorkDiffLineKind.Added ? Palette("DiffAddedInk") : Palette("Ink");

                    var grid = new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("36,*,36,*"),
                        ColumnSpacing = 5,
                        Background = rowBg,
                        Margin = new Thickness(0, 0, 0, 1)
                    };
                    var leftNum = new TextBlock
                    {
                        Text = row.LeftLineNumber?.ToString(CultureInfo.InvariantCulture) ?? "",
                        FontSize = 10,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                        Foreground = Palette("MutedReadableInk"),
                        HorizontalAlignment = HorizontalAlignment.Right
                    };
                    leftNum.Classes.Add("tabular");
                    grid.Children.Add(leftNum);

                    var leftText = new SelectableTextBlock
                    {
                        Text = row.LeftText,
                        FontSize = 11,
                        FontFamily = font,
                        Foreground = leftFg,
                        TextWrapping = wrapProse ? TextWrapping.Wrap : TextWrapping.NoWrap
                    };
                    Grid.SetColumn(leftText, 1);
                    grid.Children.Add(leftText);

                    var rightNum = new TextBlock
                    {
                        Text = row.RightLineNumber?.ToString(CultureInfo.InvariantCulture) ?? "",
                        FontSize = 10,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                        Foreground = Palette("MutedReadableInk"),
                        HorizontalAlignment = HorizontalAlignment.Right
                    };
                    rightNum.Classes.Add("tabular");
                    Grid.SetColumn(rightNum, 2);
                    grid.Children.Add(rightNum);

                    var rightText = new SelectableTextBlock
                    {
                        Text = row.RightText,
                        FontSize = 11,
                        FontFamily = font,
                        Foreground = rightFg,
                        TextWrapping = wrapProse ? TextWrapping.Wrap : TextWrapping.NoWrap
                    };
                    Grid.SetColumn(rightText, 3);
                    grid.Children.Add(rightText);

                    DiffSideBySideRowsPanel.Children.Add(grid);
                }
            }
        }
    }

    // ==================== Terminal & Attention Side Panel (m5-terminal-panel) ====================

    private void OnWorkCommandLiveOutputReceived(object? sender, WorkCommandLiveDelta delta)
    {
        if (_closing || Interlocked.Exchange(ref _liveTerminalUiUpdateQueued, 1) != 0)
            return;

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await Task.Delay(35);
            }
            catch (Exception)
            {
            }
            finally
            {
                Interlocked.Exchange(ref _liveTerminalUiUpdateQueued, 0);
            }

            if (_closing || _workCoordinator is null)
                return;

            ApplyLiveCommandSnapshotToTerminalUi(delta.CommandRunId);
        });
    }

    private void ApplyLiveCommandSnapshotToTerminalUi(string? preferredCommandRunId = null)
    {
        if (_workCoordinator is null || WorkSelectedCommandPanel is null ||
            WorkCommandOutputViewer is null || StopRunningCommandButton is null)
        {
            return;
        }

        string? targetCmdId = _selectedCommandRunId ?? preferredCommandRunId;
        if (string.IsNullOrWhiteSpace(targetCmdId))
            return;

        var snap = _workCoordinator.CommandRunner.GetLiveCommandSnapshot(targetCmdId!)
                   ?? _m8AutomationRuntime?.PowerShellRunner.GetLiveSnapshot(targetCmdId!);
        if (snap is null)
            return;

        if (!string.Equals(targetCmdId, _selectedCommandRunId, StringComparison.Ordinal))
            return;

        WorkSelectedCommandPanel.IsVisible = true;
        if (WorkCommandDisplayLabel is not null && !string.IsNullOrWhiteSpace(snap.CommandDisplay))
            WorkCommandDisplayLabel.Text = snap.CommandDisplay;

        if (TerminalPidExitLabel is not null)
        {
            string pidPart = snap.Pid is { } p ? $" · PID {p.ToString(CultureInfo.InvariantCulture)}" : "";
            string exitPart = snap.ExitCode is { } ec ? $" · Exit {ec.ToString(CultureInfo.InvariantCulture)}" : "";
            TerminalPidExitLabel.Text = $"Status: {WorkFormatters.FormatCommandStatus(snap.Status)}{pidPart}{exitPart}";
        }

        bool isTruncated = snap.OutputTruncated || snap.StdoutTruncated || snap.StderrTruncated;
        if (TerminalTruncationBanner is not null)
            TerminalTruncationBanner.IsVisible = isTruncated;

        StopRunningCommandButton.IsVisible = snap.IsRunning;
        StopRunningCommandButton.IsEnabled = snap.IsRunning && !_closing;
        if (RunPreviewedCommandButton is not null)
            RunPreviewedCommandButton.IsVisible = !snap.IsRunning;

        if (snap.IsRunning || !string.IsNullOrEmpty(snap.StdoutText) || !string.IsNullOrEmpty(snap.StderrText) ||
            snap.Status != WorkCommandStatus.Previewed)
        {
            WorkCommandOutputViewer.IsVisible = true;
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(snap.StdoutText))
                sb.AppendLine(snap.StdoutText.TrimEnd());
            if (!string.IsNullOrEmpty(snap.StderrText))
            {
                if (sb.Length > 0)
                    sb.AppendLine("--- stderr ---");
                sb.AppendLine(snap.StderrText.TrimEnd());
            }
            if (sb.Length == 0)
                sb.Append($"(No stdout/stderr · status: {WorkFormatters.FormatCommandStatus(snap.Status)})");
            WorkCommandOutputViewer.Text = sb.ToString();
        }
    }

    private void RenderTerminalAndAttentionOnUi()
    {
        ApplyLiveCommandSnapshotToTerminalUi();

        if (WorkAttentionQueuePanel is null || TerminalAttentionEmptyLabel is null || TerminalAttentionCountLabel is null)
            return;

        WorkAttentionQueuePanel.Children.Clear();

        var pendingApprovals = (_selectedWorkTask?.Approvals ?? [])
            .Concat(_activeProjectTasks.SelectMany(static t => t.Approvals))
            .Where(static a => a.Status == WorkApprovalStatus.Pending)
            .GroupBy(static a => a.Id, StringComparer.Ordinal)
            .Select(static g => g.First())
            .OrderBy(static a => a.CreatedUtc)
            .ToList();

        int count = pendingApprovals.Count + (_pendingGrantPrompt is not null ? 1 : 0);
        TerminalAttentionCountLabel.Text = count > 0 ? $"{count} pending" : "";
        TerminalAttentionEmptyLabel.IsVisible = count == 0;

        if (_pendingGrantPrompt is { } prompt)
        {
            var stack = new StackPanel { Spacing = 4 };
            var badges = new WrapPanel { Orientation = Orientation.Horizontal };
            badges.Children.Add(WorkspaceDialogs.CreateBadge("grant", highlight: true));
            badges.Children.Add(WorkspaceDialogs.CreateBadge(WorkFormatters.FormatCapability(prompt.Capability)));
            stack.Children.Add(badges);
            stack.Children.Add(new SelectableTextBlock
            {
                Text = $"Target: {prompt.TargetPath} · op: {prompt.OperationId}",
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap
            });
            var btns = new WrapPanel { Orientation = Orientation.Horizontal };
            btns.Children.Add(CreateCompactStreamButton(
                "Allow once",
                () => StartAction(() => ResolvePendingGrantBannerAsync(WorkGrantScopeKind.Once, WorkGrantDecision.Allow)),
                primary: true));
            btns.Children.Add(CreateCompactStreamButton(
                "Allow in project",
                () => StartAction(() => ResolvePendingGrantBannerAsync(WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow))));
            btns.Children.Add(CreateCompactStreamButton(
                "Deny",
                () => StartAction(() => ResolvePendingGrantBannerAsync(WorkGrantScopeKind.Once, WorkGrantDecision.Deny))));
            stack.Children.Add(btns);

            WorkAttentionQueuePanel.Children.Add(new Border
            {
                Background = Palette("Blush"),
                BorderBrush = Palette("AccentRose"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6),
                Child = stack
            });
        }

        foreach (var approval in pendingApprovals)
        {
            string kindTag = WorkAgentRunner.FormatCliApprovalKind(approval);
            var stack = new StackPanel { Spacing = 4 };
            var badges = new WrapPanel { Orientation = Orientation.Horizontal };
            badges.Children.Add(WorkspaceDialogs.CreateBadge(kindTag, highlight: true));
            badges.Children.Add(WorkspaceDialogs.CreateBadge("pending"));
            stack.Children.Add(badges);

            if (IsM8ApprovalKindTag(kindTag))
            {
                stack.Children.Add(BuildM8ApprovalDetailsAndActionsControl(approval, includeActionButtons: true));
            }
            else
            {
                string detail = !string.IsNullOrWhiteSpace(approval.Command)
                    ? $"Command: {approval.Command}"
                    : !string.IsNullOrWhiteSpace(approval.GrantRoot)
                        ? $"Target: {approval.GrantRoot}"
                        : (approval.Reason ?? approval.RequestIdKey);
                if (!string.IsNullOrWhiteSpace(approval.Reason) && detail != approval.Reason)
                    detail += $" · {approval.Reason}";

                stack.Children.Add(new SelectableTextBlock
                {
                    Text = detail,
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap
                });

                var actions = new WrapPanel { Orientation = Orientation.Horizontal };
                string aid = approval.Id;
                if (approval.Source == WorkApprovalSource.CodexNative)
                {
                    actions.Children.Add(CreateCompactStreamButton("Accept", () => RunApprovalButtonActionOnUi(actions, aid, () => SafeResolvePendingWorkApprovalInUiAsync(aid, CodexApprovalDecision.Accept)), primary: true));
                    actions.Children.Add(CreateCompactStreamButton("Accept session", () => RunApprovalButtonActionOnUi(actions, aid, () => SafeResolvePendingWorkApprovalInUiAsync(aid, CodexApprovalDecision.AcceptForSession))));
                    actions.Children.Add(CreateCompactStreamButton("Decline", () => RunApprovalButtonActionOnUi(actions, aid, () => SafeResolvePendingWorkApprovalInUiAsync(aid, CodexApprovalDecision.Decline))));
                    actions.Children.Add(CreateCompactStreamButton("Cancel", () => RunApprovalButtonActionOnUi(actions, aid, () => SafeResolvePendingWorkApprovalInUiAsync(aid, CodexApprovalDecision.Cancel))));
                }
                else
                {
                    bool isPlan = kindTag == "plan";
                    actions.Children.Add(CreateCompactStreamButton(
                        isPlan ? "Approve plan" : "Allow once",
                        () => RunApprovalButtonActionOnUi(actions, aid, () => SafeResolveWorkPolicyApprovalInUiAsync(aid, "allow_once", autoResume: true)),
                        primary: true));
                    if (!isPlan)
                    {
                        actions.Children.Add(CreateCompactStreamButton(
                            "Allow for this task",
                            () => RunApprovalButtonActionOnUi(actions, aid, () => SafeResolveWorkPolicyApprovalInUiAsync(aid, "allow_task", autoResume: true))));
                    }
                    actions.Children.Add(CreateCompactStreamButton(
                        "Allow in project",
                        () => RunApprovalButtonActionOnUi(actions, aid, () => SafeResolveWorkPolicyApprovalInUiAsync(aid, "allow_project", autoResume: true))));
                    actions.Children.Add(CreateCompactStreamButton(
                        "Deny",
                        () => RunApprovalButtonActionOnUi(actions, aid, () => SafeResolveWorkPolicyApprovalInUiAsync(aid, "deny", autoResume: false))));
                }
                stack.Children.Add(actions);
            }

            var card = new Border
            {
                Tag = approval,
                Background = Palette("Blush"),
                BorderBrush = Palette("AccentRose"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6),
                Child = stack
            };
            AutomationProperties.SetName(card, $"Pending {kindTag} approval {approval.Id}");
            WorkAttentionQueuePanel.Children.Add(card);
        }
    }
}
