using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Kittex.Core;

namespace Kittex.Desktop;

public partial class MainWindow
{
    private const string AllProjectsSentinel = "__all_conversations__";
    internal const long MaxRasterPreviewBytes = 32L * 1024 * 1024;

    private sealed class ExplorerEntryRowGrid : Grid
    {
        private readonly PathIcon _icon;
        private readonly TextBlock _nameBlock;
        private readonly TextBlock _sizeBlock;

        public ExplorerEntryRowGrid()
        {
            Height = 22;
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto");
            ColumnSpacing = 7;

            _icon = KittexIcons.Create(
                KittexIcons.File,
                size: 13.5,
                foreground: Palette("SecondaryInk"));

            _nameBlock = new TextBlock
            {
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            SetColumn(_nameBlock, 1);

            _sizeBlock = new TextBlock
            {
                FontSize = 11,
                Foreground = Palette("MutedReadableInk"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
                IsVisible = false
            };
            _sizeBlock.Classes.Add("tabular");
            SetColumn(_sizeBlock, 2);

            Children.Add(_icon);
            Children.Add(_nameBlock);
            Children.Add(_sizeBlock);

            DataContextChanged += (_, _) =>
            {
                if (DataContext is ExplorerEntry dcEntry)
                    Bind(dcEntry);
            };
            ActualThemeVariantChanged += (_, _) =>
            {
                if (DataContext is ExplorerEntry dcEntry)
                    Bind(dcEntry);
            };
        }

        public void Bind(ExplorerEntry? entry)
        {
            if (entry is null)
            {
                _nameBlock.Text = "";
                _sizeBlock.Text = "";
                _sizeBlock.IsVisible = false;
                return;
            }

            _icon.Data = entry.IsDirectory ? KittexIcons.Folder : KittexIcons.File;
            _icon.Foreground = Palette(entry.IsDirectory ? "AccentRose" : "SecondaryInk");
            _nameBlock.Text = entry.Name;
            _nameBlock.FontWeight = entry.IsDirectory ? FontWeight.Medium : FontWeight.Normal;
            _sizeBlock.IsVisible = !entry.IsDirectory;
            _sizeBlock.Text = entry.IsDirectory ? "" : ChatAttachmentValidator.FormatSize(entry.ByteLength);
        }
    }

    private sealed class ExplorerEntryRecyclingTemplate : IRecyclingDataTemplate
    {
        public bool Match(object? data) => data is ExplorerEntry;

        public Control? Build(object? data) => Build(data, null);

        public Control? Build(object? data, Control? existing)
        {
            var row = existing as ExplorerEntryRowGrid ?? new ExplorerEntryRowGrid();
            row.Bind(data as ExplorerEntry);
            return row;
        }
    }

    private readonly Dictionary<string, string> _lastThreadByScope = new(StringComparer.Ordinal);
    private readonly HashSet<string> _selectedTurnAssetIds = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _explorerFilterTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly ExternalClientManager _externalClients = new();
    private readonly WorkspacePreviewLoader _previewLoader = new();
    private readonly ExplorerEntryRecyclingTemplate _explorerRecyclingTemplate = new();
    private ScopedFileExplorer _scopedExplorer = new();
    private WorkspaceStore? _workspaceStore;
    private WorkspaceProject? _activeProject;
    private IReadOnlyList<WorkspaceProject> _projects = [];
    private IReadOnlyList<WorkspaceAsset> _activeProjectAssets = [];
    private IReadOnlyDictionary<string, int> _libraryShareCountByItemId = new Dictionary<string, int>(StringComparer.Ordinal);
    private WorkspaceAsset? _previewedAsset;
    private string? _previewedUnattachedPath;
    private string? _previewedRawFileText;
    private Bitmap? _previewBitmap;
    private IReadOnlyList<ExplorerEntry> _currentExplorerEntries = [];
    private CancellationTokenSource? _explorerFilterCts;
    private CancellationTokenSource? _explorerPageLoadCts;
    private CancellationTokenSource? _ftsSearchCts;
    private string _currentExplorerRelativePath = "";
    private bool _updatingProjectPicker;
    private bool _updatingPrivateToggle;
    private bool _currentThreadIsPrivate;
    private bool _includePersonalMemories;

    internal WorkspaceProject? ActiveProject => _activeProject;
    internal bool CurrentThreadIsPrivate => _currentThreadIsPrivate;
    internal IReadOnlyList<ExplorerEntry> CurrentExplorerEntries => _currentExplorerEntries;

    internal int GetRealizedExplorerContainerCount()
    {
        if (ExplorerList?.ItemsPanelRoot is Panel panel)
            return panel.Children.Count;
        return 0;
    }

    private void InitializeWorkspaceSubsystem(Action<System.Diagnostics.ProcessStartInfo>? customRevealLauncher = null)
    {
        _scopedExplorer = new ScopedFileExplorer(customRevealLauncher);
        _explorerFilterTimer.Tick += (_, _) =>
        {
            _explorerFilterTimer.Stop();
            _ = RunExplorerFilterInternalAsync();
        };

        if (ExplorerList is not null)
        {
            ExplorerList.ItemTemplate = _explorerRecyclingTemplate;

            ExplorerList.ContainerPrepared += (_, args) =>
            {
                if (args.Container is ListBoxItem lbi)
                {
                    var entry = lbi.DataContext as ExplorerEntry
                                ?? (args.Index >= 0 && args.Index < _currentExplorerEntries.Count
                                    ? _currentExplorerEntries[args.Index]
                                    : null);
                    if (entry is not null)
                    {
                        lbi.MinHeight = 28;
                        lbi.Padding = new Thickness(8, 3);
                        lbi.Tag = entry;
                        lbi.Content = entry;
                        lbi.ContentTemplate = _explorerRecyclingTemplate;
                        AutomationProperties.SetName(lbi, entry.RelativePath);
                        ToolTip.SetTip(lbi, entry.RelativePath);
                        lbi.ApplyTemplate();
                        if (lbi.Presenter is { } presenter)
                        {
                            presenter.ApplyTemplate();
                            presenter.UpdateChild();
                            if (presenter.Child is ExplorerEntryRowGrid rowGrid)
                                rowGrid.Bind(entry);
                        }
                    }
                }
            };
        }

        if (PreviewTextViewer is not null)
        {
            PreviewTextViewer.PropertyChanged += (_, args) =>
            {
                if (args.Property == TextBox.SelectionStartProperty || args.Property == TextBox.SelectionEndProperty)
                {
                    SyncPreviewTextSelectionToInputs(showEmptyNotice: false);
                }
            };
        }
    }

    private void ApplyPhase1ProjectsSnapshot(IReadOnlyList<WorkspaceProject> projects, WorkspaceProject? activeProject)
    {
        _projects = projects;
        _activeProject = activeProject;
    }

    private async Task CompleteDeferredProjectStartupHydrationAsync()
    {
        if (_workspaceStore is null || _closing)
            return;

        await LoadActiveProjectAssetsAsync();
        if (_closing)
            return;

        await RestoreWorkDockStateAsync();
    }

    private async Task LoadProjectsInitialAsync()
    {
        if (_workspaceStore is null)
            return;

        var (projects, activeId) = await InStorageAsync(() =>
            (_workspaceStore.ListProjects(), _workspaceStore.GetActiveProjectId()));

        _projects = projects;
        _activeProject = activeId is not null
            ? projects.FirstOrDefault(p => string.Equals(p.Id, activeId, StringComparison.Ordinal))
            : null;

        RefreshProjectPickerUi();
        await LoadActiveProjectAssetsAsync();
    }

    private void RefreshProjectPickerUi()
    {
        if (ProjectPicker is null)
            return;

        _updatingProjectPicker = true;
        try
        {
            ProjectPicker.Items.Clear();
            var allItem = PickerItem("All conversations", AllProjectsSentinel);
            ProjectPicker.Items.Add(allItem);

            ComboBoxItem selectedItem = allItem;
            foreach (var project in _projects)
            {
                var item = PickerItem(project.Name, project);
                ProjectPicker.Items.Add(item);
                if (_activeProject is not null && string.Equals(project.Id, _activeProject.Id, StringComparison.Ordinal))
                    selectedItem = item;
            }

            ProjectPicker.SelectedItem = selectedItem;
        }
        finally
        {
            _updatingProjectPicker = false;
        }

        if (EditProjectButton is not null)
            EditProjectButton.IsEnabled = _ready && !_busy && !_closing && _activeProject is not null;

        if (ThreadListHeading is not null)
            ThreadListHeading.Text = _activeProject is null ? "Conversations" : $"Conversations · {_activeProject.Name}";

        if (InspectorProjectLabel is not null)
        {
            InspectorProjectLabel.Text = _activeProject is null
                ? "Select or create a project"
                : _activeProject.RootPath is { Length: > 0 } root
                    ? $"{_activeProject.Name} · {root}"
                    : $"{_activeProject.Name} · (no folder)";
        }

        if (InspectorNoProjectBanner is not null)
            InspectorNoProjectBanner.IsVisible = _activeProject is null;
    }

    private string CurrentScopeKey => _activeProject?.Id ?? AllProjectsSentinel;

    private void ProjectSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _updatingProjectPicker || _workspaceStore is null)
            return;

        var chosenProject = (ProjectPicker.SelectedItem as ComboBoxItem)?.Tag as WorkspaceProject;
        string? targetProjectId = chosenProject?.Id;
        if (string.Equals(targetProjectId, _activeProject?.Id, StringComparison.Ordinal))
            return;

        StartAction(() => SwitchProjectContextAsync(targetProjectId));
    }

    internal async Task SwitchProjectContextAsync(string? targetProjectId)
    {
        if (_store is null || _workspaceStore is null)
            return;

        if (_thread is not null)
        {
            _lastThreadByScope[CurrentScopeKey] = _thread.Id;
            await FlushDraftAsync();
        }

        await StopStreamAsync();

        _selectedTurnAssetIds.Clear();
        _selectedTurnCitationIds.Clear();
        _currentExplorerRelativePath = "";
        ClearPreviewPane();

        if (string.IsNullOrWhiteSpace(targetProjectId))
        {
            _activeProject = null;
        }
        else
        {
            var (proj, _) = await InStorageAsync(() => _workspaceStore.SwitchProject(targetProjectId));
            _activeProject = proj;
        }

        RefreshProjectPickerUi();
        await LoadActiveProjectAssetsAsync();
        await RestoreWorkDockStateAsync();

        var nextThread = await InStorageAsync(() => ResolveOrCreateScopedThread(_activeProject?.Id));
        if (WorkspaceInspectorPane?.IsVisible == true)
        {
            _rememberedExplorerSelectionPath = null;
            await RefreshExplorerAsync();
        }
        else
        {
            RenderExplorerEntries([], "");
        }

        await LoadThreadAsync(nextThread);
        await RefreshThreadListAsync();

        RefreshControls();
    }

    private ChatThread ResolveOrCreateScopedThread(string? projectId)
    {
        var allThreads = _store!.ListThreads();
        if (string.IsNullOrWhiteSpace(projectId))
        {
            string scopeKey = AllProjectsSentinel;
            if (_lastThreadByScope.TryGetValue(scopeKey, out var rememberedId) &&
                allThreads.FirstOrDefault(t => t.Id == rememberedId) is { } remembered)
            {
                return remembered;
            }

            return allThreads.FirstOrDefault() ?? _store.CreateThread();
        }

        var boundIds = _workspaceStore!.ListProjectThreadIds(projectId);
        var boundSet = new HashSet<string>(boundIds, StringComparer.Ordinal);
        if (_lastThreadByScope.TryGetValue(projectId, out var lastProjThreadId) &&
            boundSet.Contains(lastProjThreadId) &&
            allThreads.FirstOrDefault(t => t.Id == lastProjThreadId) is { } lastThread)
        {
            return lastThread;
        }

        foreach (var tid in boundIds)
        {
            if (allThreads.FirstOrDefault(t => t.Id == tid) is { } match)
                return match;
        }

        var created = _store.CreateThread();
        _workspaceStore.BindThread(created.Id, projectId, isPrivate: false, draft: "", title: created.Title);
        return created;
    }

    private void CreateProjectClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (_workspaceStore is null)
            return;

        var input = await WorkspaceDialogs.ShowProjectEditorAsync(this, existing: null);
        if (input is null || _closing)
            return;

        try
        {
            await CreateAndActivateProjectAsync(input.Name, input.RootPath, input.Instructions);
            ClearNotice();
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "workspace", ex.ErrorCode);
        }
    });

    internal async Task<WorkspaceProject> CreateAndActivateProjectAsync(string name, string? rootPath, string instructions)
    {
        ProviderRoutingHelper.ValidateProjectRootNotFile(rootPath);
        if (_thread is not null)
        {
            _lastThreadByScope[CurrentScopeKey] = _thread.Id;
            await FlushDraftAsync();
        }

        var (created, allProjects) = await InStorageAsync(() =>
        {
            var proj = _workspaceStore!.CreateProject(name, rootPath, instructions);
            return (proj, _workspaceStore.ListProjects());
        });

        _projects = allProjects;
        _activeProject = created;
        _selectedTurnAssetIds.Clear();
        _selectedTurnCitationIds.Clear();
        _currentExplorerRelativePath = "";
        ClearPreviewPane();

        RefreshProjectPickerUi();
        await LoadActiveProjectAssetsAsync();

        var scopedThread = await InStorageAsync(() => ResolveOrCreateScopedThread(created.Id));
        await LoadThreadAsync(scopedThread);
        await RefreshThreadListAsync();
        if (WorkspaceInspectorPane?.IsVisible == true)
            await RefreshExplorerAsync();
        else
            RenderExplorerEntries([], "");

        RefreshControls();
        return created;
    }

    private void EditProjectClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (_workspaceStore is null || _activeProject is not { } existing)
            return;

        var input = await WorkspaceDialogs.ShowProjectEditorAsync(this, existing);
        if (input is null || _closing)
            return;

        if (input.DeleteRequested)
        {
            await InStorageAsync(() => _workspaceStore.DeleteProject(existing.Id));
            _projects = await InStorageAsync(() => _workspaceStore.ListProjects());
            string? fallbackProjectId = _projects.FirstOrDefault()?.Id;
            await SwitchProjectContextAsync(fallbackProjectId);
            return;
        }

        try
        {
            ProviderRoutingHelper.ValidateProjectRootNotFile(input.RootPath);
            var (updated, refreshedList) = await InStorageAsync(() =>
            {
                var u = _workspaceStore.UpdateProject(
                    existing.Id,
                    input.Name,
                    input.RootPath,
                    input.Instructions,
                    clearRootPath: string.IsNullOrWhiteSpace(input.RootPath));
                return (u, _workspaceStore.ListProjects());
            });

            _activeProject = updated;
            _projects = refreshedList;
            RefreshProjectPickerUi();
            if (WorkspaceInspectorPane?.IsVisible == true)
                await RefreshExplorerAsync();
            ClearNotice();
            RefreshControls();
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "workspace", ex.ErrorCode);
        }
    });

    private void PrivateThreadToggled(object? sender, RoutedEventArgs e)
    {
        if (!_ready || _updatingPrivateToggle || _thread is not { } thread || _workspaceStore is null)
            return;

        bool targetPrivate = PrivateThreadToggle.IsChecked == true;
        StartAction(() => SetCurrentThreadPrivateAsync(thread, targetPrivate));
    }

    internal async Task SetCurrentThreadPrivateAsync(ChatThread thread, bool isPrivate)
    {
        if (_workspaceStore is null)
            return;

        string draft = Composer?.Text ?? thread.Draft;
        await InStorageAsync(() =>
        {
            var existingBinding = _workspaceStore.GetThreadBinding(thread.Id);
            string? pid = existingBinding?.ProjectId ?? _activeProject?.Id;
            _workspaceStore.BindThread(thread.Id, pid, isPrivate, draft, thread.Title);
        });

        _currentThreadIsPrivate = isPrivate;
        SyncPrivateThreadUi();
        RefreshControls();
    }

    private void SyncPrivateThreadUi()
    {
        _updatingPrivateToggle = true;
        try
        {
            if (PrivateThreadToggle is not null)
                PrivateThreadToggle.IsChecked = _currentThreadIsPrivate;
            if (PrivateThreadBadge is not null)
                PrivateThreadBadge.IsVisible = _currentThreadIsPrivate;
        }
        finally
        {
            _updatingPrivateToggle = false;
        }
    }

    private void PersonalMemoryToggleClicked(object? sender, RoutedEventArgs e)
    {
        _includePersonalMemories = PlusPersonalMemoryToggle?.IsChecked == true;
        RefreshControls();
    }

    internal void SetIncludePersonalMemories(bool include)
    {
        if (PlusPersonalMemoryToggle is not null)
            PlusPersonalMemoryToggle.IsChecked = include;
        _includePersonalMemories = include;
        RefreshControls();
    }

    // ==================== On-Demand Workspace Inspector & Scoped Explorer ====================

    private void ToggleWorkspaceInspectorClicked(object? sender, RoutedEventArgs e) =>
        StartAction(ToggleWorkspaceInspectorAsync);

    internal async Task ToggleWorkspaceInspectorAsync()
    {
        if (WorkspaceInspectorPane is null)
            return;

        bool wasOpen = WorkspaceInspectorPane.IsVisible;
        bool focusWasInsideInspector = wasOpen && IsFocusInsideControl(WorkspaceInspectorPane);

        WorkspaceInspectorPane.IsVisible = !wasOpen;
        SyncInspectorSplitterVisibility();
        if (WorkspaceInspectorPane.IsVisible)
        {
            await RefreshAllActiveAssetsAsync();
            await RefreshExplorerAsync();
            await RefreshActiveWorkDockTabAsync();
        }
        else if (focusWasInsideInspector)
        {
            if (WorkspaceHeaderButton is { IsVisible: true, IsEnabled: true, Focusable: true })
                WorkspaceHeaderButton.Focus();
            RestoreRememberedFocus(WorkspaceHeaderButton);
        }

        _ = SaveWorkDockStateAsync();
        RefreshControls();
    }

    private bool IsFocusInsideControl(Control container)
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as StyledElement;
        while (focused is not null)
        {
            if (ReferenceEquals(focused, container))
                return true;
            focused = focused.Parent;
        }
        return false;
    }

    private void InspectorTabSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _closing || WorkspaceInspectorPane?.IsVisible != true || InspectorTabs is null)
            return;

        if (!ReferenceEquals(e.Source, InspectorTabs))
            return;

        StartAction(RefreshActiveWorkDockTabAsync);
        _ = SaveWorkDockStateAsync();
    }

    private void ExplorerUpClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (string.IsNullOrEmpty(_currentExplorerRelativePath))
            return;

        int slash = _currentExplorerRelativePath.LastIndexOf('/');
        _currentExplorerRelativePath = slash <= 0 ? "" : _currentExplorerRelativePath[..slash];
        await RefreshExplorerAsync();
    });

    private void ExplorerRefreshClicked(object? sender, RoutedEventArgs e) =>
        StartAction(RefreshExplorerAsync);

    private void ExplorerFilterChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_ready || _closing)
            return;

        _explorerFilterTimer.Stop();
        _explorerFilterTimer.Start();
    }

    private async Task RunExplorerFilterInternalAsync()
    {
        string query = (ExplorerFilterInput?.Text ?? "").Trim();
        if (query.Length == 0)
        {
            await RefreshExplorerAsync();
            return;
        }

        await FilterExplorerEntriesAsync(query);
    }

    internal async Task FilterExplorerEntriesAsync(string query)
    {
        if (_activeProject?.RootPath is not { Length: > 0 } rootPath)
        {
            RenderExplorerEntries([], "Configure a workspace folder on this project to browse files.");
            return;
        }

        _explorerFilterCts?.Cancel();
        _explorerFilterCts?.Dispose();
        var cts = new CancellationTokenSource();
        _explorerFilterCts = cts;

        try
        {
            var matched = await _scopedExplorer.FilterEntriesAsync(rootPath, query, limit: 150, cts.Token);
            if (cts.IsCancellationRequested || _closing)
                return;

            if (ExplorerPathLabel is not null)
                ExplorerPathLabel.Text = $"Filter: “{query}”";
            RenderExplorerEntries(matched, matched.Count == 0 ? "No matching files in workspace scope." : "");
        }
        catch (OperationCanceledException)
        {
        }
        catch (WorkspaceException ex)
        {
            RenderExplorerEntries([], ex.Message);
        }
    }

    internal async Task RefreshExplorerAsync()
    {
        if (ExplorerList is null)
            return;

        _explorerPageLoadCts?.Cancel();
        _explorerPageLoadCts?.Dispose();
        _explorerPageLoadCts = null;

        if (_activeProject is null)
        {
            RenderExplorerEntries([], "Select or create a project to browse its granted folder.");
            return;
        }

        if (string.IsNullOrWhiteSpace(_activeProject.RootPath))
        {
            RenderExplorerEntries([], "This project has no configured root folder. Choose Edit to grant one.");
            return;
        }

        string rootPath = _activeProject.RootPath;
        string relPath = _currentExplorerRelativePath;
        var cts = new CancellationTokenSource();
        _explorerPageLoadCts = cts;

        try
        {
            var firstPage = await _scopedExplorer.EnumerateDirectoryFirstPageAsync(
                rootPath,
                relPath,
                pageSize: 200,
                cancellationToken: cts.Token);
            if (cts.IsCancellationRequested || _closing)
                return;

            string displayPath = string.IsNullOrEmpty(relPath) ? "/" : "/" + relPath;
            if (ExplorerPathLabel is not null)
                ExplorerPathLabel.Text = firstPage.HasMore ? $"{displayPath} · loading…" : displayPath;

            RenderExplorerEntries(firstPage.Entries, firstPage.Entries.Count == 0 ? "Folder is empty." : "");

            if (firstPage.HasMore)
            {
                _ = HydrateFullDirectoryEntriesInBackgroundAsync(rootPath, relPath, displayPath, cts);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WorkspaceException ex)
        {
            RenderExplorerEntries([], ex.Message);
        }
    }

    private async Task HydrateFullDirectoryEntriesInBackgroundAsync(
        string rootPath,
        string relPath,
        string displayPath,
        CancellationTokenSource cts)
    {
        try
        {
            var fullEntries = await _scopedExplorer.EnumerateDirectoryAsync(rootPath, relPath, cts.Token);
            if (cts.IsCancellationRequested || _closing)
                return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (cts.IsCancellationRequested || _closing ||
                    !string.Equals(_activeProject?.RootPath, rootPath, StringComparison.Ordinal) ||
                    !string.Equals(_currentExplorerRelativePath, relPath, StringComparison.Ordinal))
                {
                    return;
                }

                string? selectedRelPath = SelectedExplorerEntry?.RelativePath;
                if (ExplorerPathLabel is not null)
                    ExplorerPathLabel.Text = $"{displayPath} ({fullEntries.Count:N0})";
                RenderExplorerEntries(fullEntries, fullEntries.Count == 0 ? "Folder is empty." : "");
                if (!string.IsNullOrWhiteSpace(selectedRelPath))
                    RestoreExplorerAndAssetListSelections(selectedRelPath, projectAssetId: null);
            }, DispatcherPriority.Background);
        }
        catch (Exception)
        {
        }
    }

    private void RenderExplorerEntries(IReadOnlyList<ExplorerEntry> entries, string emptyMessage)
    {
        if (ExplorerList is null || ExplorerEmptyLabel is null)
            return;

        _currentExplorerEntries = entries;
        ExplorerList.ItemsSource = entries;

        ExplorerEmptyLabel.Text = emptyMessage;
        ExplorerEmptyLabel.IsVisible = entries.Count == 0 && emptyMessage.Length > 0;

        if (ExplorerList.SelectedItem is null && !string.IsNullOrWhiteSpace(_rememberedExplorerSelectionPath))
        {
            RestoreExplorerAndAssetListSelections(_rememberedExplorerSelectionPath, projectAssetId: null);
        }

        RefreshExplorerActionButtons();
    }

    private ExplorerEntry? SelectedExplorerEntry =>
        ExplorerList?.SelectedItem as ExplorerEntry
        ?? (ExplorerList?.SelectedItem as ListBoxItem)?.Tag as ExplorerEntry;

    private void ExplorerSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        RefreshExplorerActionButtons();

    private void RefreshExplorerActionButtons()
    {
        bool hasProjectRoot = _activeProject?.RootPath is { Length: > 0 };
        var selected = SelectedExplorerEntry;
        bool hasSelection = hasProjectRoot && selected is not null;
        bool isFile = hasSelection && !selected!.IsDirectory;

        if (ExplorerUpButton is not null)
            ExplorerUpButton.IsEnabled = hasProjectRoot && _currentExplorerRelativePath.Length > 0;
        if (ExplorerOpenButton is not null)
            ExplorerOpenButton.IsEnabled = hasSelection;
        if (ExplorerDocPreviewButton is not null)
            ExplorerDocPreviewButton.IsEnabled = isFile;
        if (ExplorerImportCopyButton is not null)
            ExplorerImportCopyButton.IsEnabled = isFile;
        if (ExplorerLinkButton is not null)
            ExplorerLinkButton.IsEnabled = isFile;
        if (ExplorerLibraryButton is not null)
            ExplorerLibraryButton.IsEnabled = isFile;
        if (ExplorerRenameButton is not null)
            ExplorerRenameButton.IsEnabled = hasSelection;
        if (ExplorerMoveButton is not null)
            ExplorerMoveButton.IsEnabled = hasSelection;
        if (ExplorerTrashButton is not null)
            ExplorerTrashButton.IsEnabled = hasSelection;
        if (ExplorerRevealButton is not null)
            ExplorerRevealButton.IsEnabled = hasSelection;
    }

    private void ExplorerItemDoubleTapped(object? sender, TappedEventArgs e) =>
        ExplorerOpenClicked(sender, e);

    private void ExplorerOpenClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (SelectedExplorerEntry is not { } entry || _activeProject?.RootPath is not { } root)
            return;

        if (entry.IsDirectory)
        {
            _currentExplorerRelativePath = entry.RelativePath;
            if (ExplorerFilterInput is not null)
                ExplorerFilterInput.Text = "";
            await RefreshExplorerAsync();
            return;
        }

        try
        {
            await OpenWorkspacePathPreviewAsync(root, entry.RelativePath);
            ClearNotice();
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "explorer", ex.ErrorCode);
        }
    });

    private void ExplorerDocPreviewClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (SelectedExplorerEntry is not { IsDirectory: false } entry || _activeProject?.RootPath is not { } root)
            return;

        try
        {
            await OpenWorkspaceFileInDocumentPreviewAsync(root, entry.RelativePath);
            ClearNotice();
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "doc_preview", ex.ErrorCode);
        }
    });

    private void ExplorerImportCopyClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (SelectedExplorerEntry is { IsDirectory: false } entry && _activeProject is { } proj)
        {
            try
            {
                await ImportProjectAssetAsync(proj.Id, AssetLinkKind.ProjectCopy, entry.FullPath);
            }
            catch (WorkspaceException ex)
            {
                ShowNotice(ex.Message, "workspace", ex.ErrorCode);
            }
        }
    });

    private void ExplorerLinkClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (SelectedExplorerEntry is { IsDirectory: false } entry && _activeProject is { } proj)
        {
            try
            {
                await ImportProjectAssetAsync(proj.Id, AssetLinkKind.ExternalLink, entry.FullPath);
            }
            catch (WorkspaceException ex)
            {
                ShowNotice(ex.Message, "workspace", ex.ErrorCode);
            }
        }
    });

    private void ExplorerLibraryClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (SelectedExplorerEntry is { IsDirectory: false } entry && _activeProject is { } proj)
        {
            try
            {
                await ImportProjectAssetAsync(proj.Id, AssetLinkKind.LibraryReference, entry.FullPath);
            }
            catch (WorkspaceException ex)
            {
                ShowNotice(ex.Message, "workspace", ex.ErrorCode);
            }
        }
    });

    private void ExplorerRenameClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (SelectedExplorerEntry is not { } entry || _activeProject?.RootPath is not { } root)
            return;

        var dialog = new ChatDialog("Rename workspace item");
        var input = new TextBox { Text = entry.Name, MaxLength = 200 };
        AutomationProperties.SetName(input, "New name");
        dialog.AddField("New name", input);
        dialog.AddCancel();
        var save = dialog.AddButton("Rename", primary: true);
        save.Click += (_, _) => dialog.Close(input.Text?.Trim());
        dialog.Opened += (_, _) => { input.Focus(); input.SelectAll(); };

        if (await dialog.ShowDialog<string?>(this) is { Length: > 0 } newName)
        {
            try
            {
                await ExecuteExplorerActionInternalAsync(root, "rename", entry.RelativePath, newName);
            }
            catch (WorkspaceException)
            {
            }
        }
    });

    private void ExplorerMoveClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (SelectedExplorerEntry is not { } entry || _activeProject?.RootPath is not { } root)
            return;

        var folderEntries = await _scopedExplorer.FilterEntriesAsync(root, "", limit: 200, CancellationToken.None);
        var folders = folderEntries.Where(f => f.IsDirectory).Select(f => f.RelativePath).ToArray();

        var dialog = new ChatDialog("Move within workspace", width: 480);
        var folderCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        folderCombo.Items.Add(PickerItem("/ (Workspace root)", "."));
        foreach (var relDir in folders)
            folderCombo.Items.Add(PickerItem("/" + relDir, relDir));
        folderCombo.SelectedIndex = 0;

        var input = new TextBox
        {
            Text = string.IsNullOrEmpty(_currentExplorerRelativePath) ? "." : _currentExplorerRelativePath,
            PlaceholderText = "Destination relative folder (or '.' for workspace root)"
        };
        AutomationProperties.SetName(input, "Destination folder");
        folderCombo.SelectionChanged += (_, _) =>
        {
            if (folderCombo.SelectedItem is ComboBoxItem { Tag: string chosenDir })
                input.Text = chosenDir;
        };

        dialog.AddField("Choose existing folder", folderCombo);
        dialog.AddField("Or enter destination folder inside workspace", input);
        dialog.AddCancel();
        var move = dialog.AddButton("Move", primary: true);
        move.Click += (_, _) =>
        {
            string rawDest = WorkspaceStore.StripSurroundingQuotes(input.Text);
            dialog.Close(string.IsNullOrWhiteSpace(rawDest) ? "." : rawDest);
        };
        dialog.Opened += (_, _) => input.Focus();

        if (await dialog.ShowDialog<string?>(this) is { Length: > 0 } dest)
        {
            if (dest != ".")
            {
                try
                {
                    string canonicalRoot = ScopedFileExplorer.ValidateAndCanonicalizeRoot(root);
                    string physicalRoot = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(canonicalRoot);
                    string resolvedDestDir = ScopedFileExplorer.ResolveScopedPath(canonicalRoot, dest, allowRootItself: true, allowLeafReparsePoint: false);
                    if (ScopedFileExplorer.IsWorkspaceTrashPath(canonicalRoot, physicalRoot, resolvedDestDir))
                    {
                        throw new WorkspaceValidationException("invalid_argument", "Use the trash action to send items to workspace trash.");
                    }
                    if (!Directory.Exists(resolvedDestDir) && !File.Exists(resolvedDestDir))
                        Directory.CreateDirectory(resolvedDestDir);
                }
                catch (WorkspaceException ex)
                {
                    ShowNotice(ex.Message, "explorer", ex.ErrorCode);
                    return;
                }
            }

            try
            {
                await ExecuteExplorerActionInternalAsync(root, "move", entry.RelativePath, dest);
            }
            catch (WorkspaceException)
            {
            }
        }
    });

    private void ExplorerTrashClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (SelectedExplorerEntry is not { } entry || _activeProject?.RootPath is not { } root)
            return;

        try
        {
            await ExecuteExplorerActionInternalAsync(root, "trash", entry.RelativePath, null);
        }
        catch (WorkspaceException)
        {
        }
    });

    private void ExplorerRevealClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (SelectedExplorerEntry is not { } entry || _activeProject?.RootPath is not { } root)
            return;

        try
        {
            await Task.Run(() => _scopedExplorer.RevealEntry(root, entry.RelativePath, launchProcess: true));
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "explorer", ex.ErrorCode);
        }
    });

    internal async Task<ExplorerActionResult> ExecuteExplorerActionInternalAsync(
        string rootPath,
        string action,
        string relativeOrFullPath,
        string? target,
        bool launchReveal = false)
    {
        try
        {
            string? resolvedBefore = null;
            try
            {
                resolvedBefore = ScopedFileExplorer.ResolveScopedPath(rootPath, relativeOrFullPath, allowRootItself: false, allowLeafReparsePoint: true);
            }
            catch (Exception)
            {
            }

            var res = await Task.Run(() => _scopedExplorer.ExecuteAction(rootPath, action, relativeOrFullPath, target, launchReveal));
            if (!string.IsNullOrWhiteSpace(resolvedBefore))
                _previewLoader.Invalidate(resolvedBefore);
            if (!string.IsNullOrWhiteSpace(res.ResultPath))
                _previewLoader.Invalidate(res.ResultPath);

            await RefreshExplorerAsync();
            if (_activeProject is not null && !string.Equals(action, "reveal", StringComparison.OrdinalIgnoreCase))
            {
                await RefreshAllActiveAssetsAsync();
                if (_previewedAsset is not null)
                {
                    var latest = _activeProjectAssets.FirstOrDefault(a => a.Id == _previewedAsset.Id);
                    if (latest is not null)
                        await OpenAssetPreviewAsync(latest);
                }
            }
            ClearNotice();
            return res;
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "explorer", ex.ErrorCode);
            throw;
        }
    }

    // ==================== Assets, Shared Library, Revisions & Relink ====================

    internal async Task LoadActiveProjectAssetsAsync(string? preferSelectAssetId = null)
    {
        if (_workspaceStore is null)
        {
            _activeProjectAssets = [];
            _libraryShareCountByItemId = new Dictionary<string, int>(StringComparer.Ordinal);
            RenderProjectAssetsUi(preferSelectAssetId);
            RenderSelectedTurnAssetsUi();
            return;
        }

        if (_activeProject is not { } proj)
        {
            _activeProjectAssets = [];
            _libraryShareCountByItemId = await InStorageAsync(() =>
            {
                var overview = _workspaceStore.GetLibrarySharingOverview(maxEvents: 1);
                return (IReadOnlyDictionary<string, int>)overview.LibraryUsage.ToDictionary(
                    u => u.Item.Id,
                    u => u.ProjectIds.Count,
                    StringComparer.Ordinal);
            });
            RenderProjectAssetsUi(preferSelectAssetId);
            RenderSelectedTurnAssetsUi();
            return;
        }

        var (assets, shareCounts) = await InStorageAsync(() =>
        {
            var list = _workspaceStore.ListAssets(proj.Id);
            var overview = _workspaceStore.GetLibrarySharingOverview(maxEvents: 1);
            var map = overview.LibraryUsage.ToDictionary(u => u.Item.Id, u => u.ProjectIds.Count, StringComparer.Ordinal);
            return (list, (IReadOnlyDictionary<string, int>)map);
        });

        _activeProjectAssets = assets;
        _libraryShareCountByItemId = shareCounts;
        var validIds = new HashSet<string>(_activeProjectAssets.Select(a => a.Id), StringComparer.Ordinal);
        _selectedTurnAssetIds.RemoveWhere(id => !validIds.Contains(id));

        RenderProjectAssetsUi(preferSelectAssetId);
        RenderSelectedTurnAssetsUi();
    }

    private void RenderProjectAssetsUi(string? preferSelectAssetId = null)
    {
        if (ProjectAssetsList is null || AssetsEmptyLabel is null)
            return;

        string? selectedId = preferSelectAssetId ?? SelectedProjectAsset?.Id;
        ProjectAssetsList.Items.Clear();

        ListBoxItem? itemToSelect = null;
        foreach (var asset in _activeProjectAssets)
        {
            var badges = new WrapPanel { Orientation = Orientation.Horizontal };
            badges.Children.Add(WorkspaceDialogs.CreateBadge(asset.DisplayLabel, highlight: asset.LinkKind == AssetLinkKind.LibraryReference));
            badges.Children.Add(WorkspaceDialogs.CreateBadge($"v{asset.CurrentRevisionNumber}"));
            if (asset.HealthStatus == AssetHealthStatus.MissingExternal)
                badges.Children.Add(WorkspaceDialogs.CreateBadge("Missing external", highlight: true));
            else if (asset.HealthStatus == AssetHealthStatus.ModifiedRevision)
                badges.Children.Add(WorkspaceDialogs.CreateBadge("Revised"));

            string detailLine = asset.LinkKind switch
            {
                AssetLinkKind.ProjectCopy =>
                    $"Isolated project copy · {ChatAttachmentValidator.FormatSize(asset.ByteLength)}",
                AssetLinkKind.ExternalLink =>
                    $"Live link · {ChatAttachmentValidator.FormatSize(asset.ByteLength)} · {asset.ResolvedPath}",
                _ => asset.LibraryItemId is { } libId && _libraryShareCountByItemId.TryGetValue(libId, out int projCount) && projCount > 1
                    ? $"Shared across {projCount} projects · 0 duplicate bytes · {ChatAttachmentValidator.FormatSize(asset.ByteLength)}"
                    : $"Reusable library original · {ChatAttachmentValidator.FormatSize(asset.ByteLength)}"
            };

            var stack = new StackPanel { Spacing = 3 };
            stack.Children.Add(new TextBlock
            {
                Text = asset.FileName,
                FontWeight = FontWeight.SemiBold,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            stack.Children.Add(badges);
            stack.Children.Add(new TextBlock
            {
                Text = detailLine,
                FontSize = 11,
                Foreground = Palette("SecondaryInk"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var item = new ListBoxItem { Tag = asset, Content = stack };
            AutomationProperties.SetName(item, $"{asset.DisplayLabel} · {asset.FileName}");
            ToolTip.SetTip(item, $"{asset.DisplayLabel}\n{asset.ResolvedPath}\nSHA-256: {asset.CurrentSha256}");
            ProjectAssetsList.Items.Add(item);
            if (asset.Id == selectedId)
                itemToSelect = item;
        }

        if (itemToSelect is null && ProjectAssetsList.Items.Count > 0)
            itemToSelect = ProjectAssetsList.Items[0] as ListBoxItem;
        if (itemToSelect is not null)
            ProjectAssetsList.SelectedItem = itemToSelect;

        AssetsEmptyLabel.Text = _activeProject is null
            ? "Select or create a project workspace above to import project copies, link external files, or share library originals across projects."
            : "Import a project copy, link an external file, or attach a shared library item.";
        AssetsEmptyLabel.IsVisible = _activeProjectAssets.Count == 0;
        RefreshAssetButtons();
    }

    private WorkspaceAsset? SelectedProjectAsset =>
        (ProjectAssetsList?.SelectedItem as ListBoxItem)?.Tag as WorkspaceAsset;

    private void ProjectAssetSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        RefreshAssetButtons();

    private void ProjectAssetDoubleTapped(object? sender, TappedEventArgs e) =>
        PreviewSelectedAssetClicked(sender, e);

    private void RefreshAssetButtons()
    {
        bool hasProj = _activeProject is not null;
        var asset = SelectedProjectAsset;
        bool hasAsset = hasProj && asset is not null;

        // Keep top-row Library buttons clickable even when no project is selected so clicking prompts project selection/creation cleanly!
        if (ImportCopyAssetButton is not null) ImportCopyAssetButton.IsEnabled = _workspaceStore is not null;
        if (LinkExternalAssetButton is not null) LinkExternalAssetButton.IsEnabled = _workspaceStore is not null;
        if (ImportSharedLibraryButton is not null) ImportSharedLibraryButton.IsEnabled = _workspaceStore is not null;
        if (AttachSharedLibraryButton is not null) AttachSharedLibraryButton.IsEnabled = _workspaceStore is not null;
        if (LibraryTrialButton is not null) LibraryTrialButton.IsEnabled = _workspaceStore is not null;
        if (RefreshAssetsButton is not null) RefreshAssetsButton.IsEnabled = hasProj && _activeProjectAssets.Count > 0;
        if (PreviewAssetButton is not null) PreviewAssetButton.IsEnabled = hasAsset;
        if (OpenAssetDocPreviewButton is not null)
            OpenAssetDocPreviewButton.IsEnabled = hasAsset && asset!.HealthStatus != AssetHealthStatus.MissingExternal;
        if (ToggleTurnAssetButton is not null)
        {
            ToggleTurnAssetButton.IsEnabled = hasAsset && asset!.HealthStatus != AssetHealthStatus.MissingExternal;
            ToggleTurnAssetButton.Content = hasAsset && _selectedTurnAssetIds.Contains(asset!.Id)
                ? "Remove from turn"
                : "Include in turn";
        }
        if (AssetRevisionsButton is not null) AssetRevisionsButton.IsEnabled = hasAsset;
        if (RelinkAssetButton is not null)
            RelinkAssetButton.IsEnabled = hasAsset && asset!.LinkKind == AssetLinkKind.ExternalLink;
        if (RemoveAssetButton is not null)
            RemoveAssetButton.IsEnabled = hasAsset;
    }

    private async Task<WorkspaceProject?> EnsureActiveProjectForInspectorActionAsync()
    {
        if (_activeProject is { } current)
            return current;
        if (_workspaceStore is null)
            return null;

        if (_projects.Count > 0)
        {
            var pickDialog = new ChatDialog("Choose or create project workspace", width: 480);
            pickDialog.AddText("Select which project should receive this file, or create a new project workspace.");
            var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var p in _projects)
                combo.Items.Add(PickerItem(p.Name, p));
            combo.SelectedIndex = 0;
            pickDialog.AddField("Project workspace", combo);
            var createNewBtn = pickDialog.AddButton("+ Create new project…");
            pickDialog.AddCancel();
            var selectBtn = pickDialog.AddButton("Use project", primary: true);

            createNewBtn.Click += (_, _) => pickDialog.Close("__create_new__");
            selectBtn.Click += (_, _) => pickDialog.Close(((ComboBoxItem?)combo.SelectedItem)?.Tag is WorkspaceProject chosen ? chosen.Id : null);

            string? decision = await pickDialog.ShowDialog<string?>(this);
            if (decision is null)
                return null;
            if (decision != "__create_new__")
            {
                await SwitchProjectContextAsync(decision);
                return _activeProject;
            }
        }

        var input = await WorkspaceDialogs.ShowProjectEditorAsync(this, existing: null);
        if (input is null || _closing)
            return null;

        return await CreateAndActivateProjectAsync(input.Name, input.RootPath, input.Instructions);
    }

    private void ImportProjectCopyClicked(object? sender, RoutedEventArgs e) =>
        StartAction(() => PickAndImportAssetAsync(AssetLinkKind.ProjectCopy));

    private void LinkExternalAssetClicked(object? sender, RoutedEventArgs e) =>
        StartAction(() => PickAndImportAssetAsync(AssetLinkKind.ExternalLink));

    private void ImportSharedLibraryClicked(object? sender, RoutedEventArgs e) =>
        StartAction(() => PickAndImportAssetAsync(AssetLinkKind.LibraryReference));

    private async Task PickAndImportAssetAsync(AssetLinkKind mode)
    {
        try
        {
            var proj = await EnsureActiveProjectForInspectorActionAsync();
            if (proj is null)
                return;

            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = mode switch
                {
                    AssetLinkKind.ProjectCopy => "Import file as managed project copy",
                    AssetLinkKind.ExternalLink => "Link external file in place",
                    _ => "Import reusable original into shared library"
                },
                AllowMultiple = false
            });

            if (files.Count == 0 || files[0].TryGetLocalPath() is not { Length: > 0 } localPath)
                return;

            await ImportProjectAssetAsync(proj.Id, mode, localPath);
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "workspace", ex.ErrorCode);
        }
    }

    internal async Task<WorkspaceAsset> ImportProjectAssetAsync(
        string projectId,
        AssetLinkKind linkKind,
        string? sourcePath = null,
        string? libraryItemId = null)
    {
        var imported = await InStorageAsync(() =>
            _workspaceStore!.ImportAsset(projectId, linkKind, sourcePath, libraryItemId));
        await LoadActiveProjectAssetsAsync(preferSelectAssetId: imported.Id);
        SetFilesViewSubmode("library");
        if (InspectorTabs is not null && WorkspaceInspectorPane?.IsVisible == true)
            SelectInspectorTabByTag("files");
        ClearNotice();
        return imported;
    }

    private void AttachExistingLibraryClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (_workspaceStore is null)
            return;

        try
        {
            var proj = await EnsureActiveProjectForInspectorActionAsync();
            if (proj is null)
                return;

            var overview = await InStorageAsync(() => _workspaceStore.GetLibrarySharingOverview(maxEvents: 1));
            if (overview.LibraryUsage.Count == 0)
            {
                ShowNotice("The shared library is empty. Import a file with ‘+ Shared library…’ first.");
                return;
            }

            var chosen = await WorkspaceDialogs.PickSharedLibraryItemAsync(this, overview.LibraryUsage, proj.Id);
            if (chosen is not null)
            {
                bool existedAlready = _activeProjectAssets.Any(a =>
                    a.LinkKind == AssetLinkKind.LibraryReference &&
                    string.Equals(a.LibraryItemId, chosen.Id, StringComparison.Ordinal));
                var attached = await ImportProjectAssetAsync(proj.Id, AssetLinkKind.LibraryReference, libraryItemId: chosen.Id);
                if (existedAlready)
                    ShowNotice($"“{attached.FileName}” is already attached to {proj.Name} from the shared library (0 duplicate bytes).");
            }
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "workspace", ex.ErrorCode);
        }
    });

    private void ShowLibraryTrialClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (_workspaceStore is null)
            return;

        await WorkspaceDialogs.ShowLibrarySharingTrialDialogAsync(
            this,
            loadOverviewAsync: () => InStorageAsync(() => _workspaceStore.GetLibrarySharingOverview()),
            recordObservationAsync: note => InStorageAsync(() => _workspaceStore.RecordLibraryTrialObservation(_activeProject?.Id, note)),
            exportReportAsync: fmt => InStorageAsync(() => _workspaceStore.ExportLibraryTrialReport(fmt)),
            activeProject: _activeProject);
    });

    private void RemoveSelectedAssetClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (_workspaceStore is null || SelectedProjectAsset is not { } asset)
            return;

        string removedId = asset.Id;
        string removedName = asset.FileName;
        string removedLabel = asset.DisplayLabel;
        await InStorageAsync(() => _workspaceStore.RemoveAsset(removedId));
        _selectedTurnAssetIds.Remove(removedId);
        if (_previewedAsset?.Id == removedId)
            ClearPreviewPane();
        await LoadActiveProjectAssetsAsync();
        ShowNotice($"Removed {removedLabel.ToLowerInvariant()} “{removedName}” from this project.");
    });

    private void RefreshProjectAssetsClicked(object? sender, RoutedEventArgs e) =>
        StartAction(RefreshAllActiveAssetsAsync);

    internal async Task RefreshAllActiveAssetsAsync()
    {
        if (_workspaceStore is null || _activeProject is not { } proj)
        {
            await LoadActiveProjectAssetsAsync();
            return;
        }

        await InStorageAsync(() =>
        {
            foreach (var asset in _workspaceStore.ListAssets(proj.Id))
            {
                var refreshed = _workspaceStore.RefreshAssetStatus(asset.Id);
                _previewLoader.Invalidate(refreshed.ResolvedPath);
            }
        });

        await LoadActiveProjectAssetsAsync();
        if (_previewedAsset is not null)
        {
            var latest = _activeProjectAssets.FirstOrDefault(a => a.Id == _previewedAsset.Id);
            if (latest is not null)
            {
                _previewedAsset = latest;
                await RenderAnnotationsListAsync(latest);
            }
        }
    }

    private void ShowAssetRevisionsClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (_workspaceStore is null || SelectedProjectAsset is not { } asset)
            return;

        var (refreshed, revisions) = await InStorageAsync(() =>
            (_workspaceStore.RefreshAssetStatus(asset.Id), _workspaceStore.GetAssetRevisions(asset.Id)));
        await LoadActiveProjectAssetsAsync(preferSelectAssetId: refreshed.Id);
        await WorkspaceDialogs.ShowAssetRevisionsDialogAsync(this, refreshed, revisions);
    });

    private void RelinkSelectedAssetClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (_workspaceStore is null || SelectedProjectAsset is not { } asset)
            return;

        var chosenNewPath = await WorkspaceDialogs.ShowRelinkAssetDialogAsync(
            this,
            asset,
            scanDir => InStorageAsync(() => _workspaceStore.FindRelinkCandidates(asset.Id, scanDir)),
            defaultScanRoot: _activeProject?.RootPath);

        if (!string.IsNullOrWhiteSpace(chosenNewPath))
        {
            try
            {
                await RelinkAssetDirectAsync(asset.Id, chosenNewPath);
                ShowNotice($"Relinked “{Path.GetFileName(chosenNewPath)}” successfully.");
            }
            catch (WorkspaceException ex)
            {
                ShowNotice(ex.Message, "relink", ex.ErrorCode);
            }
        }
    });

    internal async Task<WorkspaceAsset> RelinkAssetDirectAsync(string assetId, string newPath)
    {
        var relinked = await InStorageAsync(() => _workspaceStore!.RelinkExternalAsset(assetId, newPath));
        _previewLoader.Invalidate(relinked.ResolvedPath);
        await LoadActiveProjectAssetsAsync(preferSelectAssetId: relinked.Id);
        if (_previewedAsset?.Id == assetId)
            await OpenAssetPreviewAsync(relinked);
        ClearNotice();
        return relinked;
    }

    private void ToggleSelectedAssetInTurnClicked(object? sender, RoutedEventArgs e)
    {
        if (SelectedProjectAsset is not { } asset)
            return;

        if (!_selectedTurnAssetIds.Remove(asset.Id))
            _selectedTurnAssetIds.Add(asset.Id);

        RenderSelectedTurnAssetsUi();
        RefreshAssetButtons();
        RefreshControls();
    }

    private void SelectProjectAssetsClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (_workspaceStore is null)
            return;

        if (_activeProject is { } proj)
        {
            await LoadActiveProjectAssetsAsync();
            if (_activeProjectAssets.Count == 0 && _libraryShareCountByItemId.Count > 0)
            {
                var overview = await InStorageAsync(() => _workspaceStore.GetLibrarySharingOverview(maxEvents: 1));
                if (overview.LibraryUsage.Count == 0)
                    return;

                var chosen = await WorkspaceDialogs.PickSharedLibraryItemAsync(this, overview.LibraryUsage, proj.Id);
                if (chosen is null || _closing)
                    return;

                var imported = await ImportProjectAssetAsync(proj.Id, AssetLinkKind.LibraryReference, libraryItemId: chosen.Id);
                _selectedTurnAssetIds.Add(imported.Id);
                RenderSelectedTurnAssetsUi();
                RefreshAssetButtons();
                RefreshControls();
                return;
            }

            var selectedIds = await WorkspaceDialogs.SelectProjectAssetsForTurnAsync(
                this,
                _activeProjectAssets,
                _selectedTurnAssetIds);
            if (selectedIds is null)
                return;

            _selectedTurnAssetIds.Clear();
            foreach (var id in selectedIds)
                _selectedTurnAssetIds.Add(id);

            RenderSelectedTurnAssetsUi();
            RefreshAssetButtons();
            RefreshControls();
            return;
        }

        if (_thread is not { } thread || _store is null || _stream is not null)
            return;

        var libraryOverview = await InStorageAsync(() => _workspaceStore.GetLibrarySharingOverview(maxEvents: 1));
        if (libraryOverview.LibraryUsage.Count == 0)
            return;

        var pickedLibrary = await WorkspaceDialogs.PickSharedLibraryItemAsync(this, libraryOverview.LibraryUsage, activeProjectId: null);
        if (pickedLibrary is null || _closing)
            return;

        try
        {
            string blobPath = Path.IsPathRooted(pickedLibrary.BlobPath)
                ? pickedLibrary.BlobPath
                : Path.Combine(_profileDirectory, pickedLibrary.BlobPath.Replace('/', Path.DirectorySeparatorChar));
            byte[] bytes = await File.ReadAllBytesAsync(blobPath);
            var validated = ChatAttachmentValidator.Validate(pickedLibrary.FileName, bytes);
            if (!validated.IsValid)
            {
                ShowNotice(validated.Error!, "attachment", "unsupported_input");
                return;
            }

            var saved = await InStorageAsync(() => _store.AddDraftAttachment(thread.Id, validated.Attachment!));
            _draftAttachments.Add(saved);
            RenderDraftAttachments();
            ClearNotice();
            RefreshControls();
        }
        catch (Exception ex)
        {
            ShowNotice(ex.Message, "attachment", "operation_failed");
        }
    });

    internal void SetSelectedTurnAssets(IEnumerable<string> assetIds)
    {
        _selectedTurnAssetIds.Clear();
        foreach (var id in assetIds)
            _selectedTurnAssetIds.Add(id);
        RenderSelectedTurnAssetsUi();
        RefreshAssetButtons();
        RefreshControls();
    }

    private void RenderSelectedTurnAssetsUi()
    {
        if (SelectedAssetsPanel is null)
            return;

        SelectedAssetsPanel.Children.Clear();
        var selectedAssets = _activeProjectAssets
            .Where(a => _selectedTurnAssetIds.Contains(a.Id))
            .ToArray();

        foreach (var asset in selectedAssets)
        {
            var removeBtn = new Button
            {
                Content = "×",
                FontSize = 12,
                Padding = new Thickness(5, 1),
                MinHeight = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            removeBtn.Classes.Add("quiet");
            AutomationProperties.SetName(removeBtn, $"Remove {asset.FileName}");
            string targetId = asset.Id;
            removeBtn.Click += (_, _) =>
            {
                _selectedTurnAssetIds.Remove(targetId);
                RenderSelectedTurnAssetsUi();
                RefreshAssetButtons();
                RefreshControls();
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            row.Children.Add(WorkspaceDialogs.CreateBadge(asset.DisplayLabel));
            row.Children.Add(new TextBlock
            {
                Text = asset.FileName,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 220,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            row.Children.Add(removeBtn);

            SelectedAssetsPanel.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(999),
                BorderThickness = new Thickness(1),
                BorderBrush = Palette("Rule"),
                Background = Palette("Sidebar"),
                Padding = new Thickness(8, 2, 4, 2),
                Margin = new Thickness(0, 0, 6, 4),
                Child = row
            });
        }

        AppendSelectedCitationChipsToPanel();
        SelectedAssetsPanel.IsVisible = SelectedAssetsPanel.Children.Count > 0;
    }

    // ==================== Previews & Revision-Aware Annotations ====================

    private void PreviewSelectedAssetClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (SelectedProjectAsset is { } asset)
        {
            try
            {
                await OpenAssetPreviewAsync(asset);
                ClearNotice();
            }
            catch (WorkspaceException ex)
            {
                ShowNotice(ex.Message, "workspace", ex.ErrorCode);
            }
        }
    });

    private void OpenSelectedAssetInDocPreviewClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (SelectedProjectAsset is { } asset)
        {
            try
            {
                await OpenAssetInDocumentPreviewAsync(asset);
                ClearNotice();
            }
            catch (WorkspaceException ex)
            {
                ShowNotice(ex.Message, "doc_preview", ex.ErrorCode);
            }
        }
    });

    internal async Task<WorkspacePreview> OpenWorkspacePathPreviewAsync(string rootPath, string relativePath)
    {
        var preview = await _previewLoader.LoadWorkspacePathAsync(rootPath, relativePath);
        string resolvedFull = ScopedFileExplorer.ResolveScopedPath(rootPath, relativePath, allowRootItself: false, allowLeafReparsePoint: false);

        WorkspaceAsset? matchedAsset = _activeProjectAssets.FirstOrDefault(a =>
            string.Equals(Path.GetFullPath(a.ResolvedPath), resolvedFull, StringComparison.OrdinalIgnoreCase));

        if (matchedAsset is null && File.Exists(resolvedFull) && _activeProjectAssets.Count > 0)
        {
            try
            {
                using var fs = new FileStream(resolvedFull, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                string sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(fs));
                string fname = Path.GetFileName(resolvedFull);
                matchedAsset = _activeProjectAssets.FirstOrDefault(a =>
                    string.Equals(a.FileName, fname, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(a.CurrentSha256, sha, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception)
            {
            }
        }

        _previewedAsset = matchedAsset;
        _previewedUnattachedPath = matchedAsset is null ? resolvedFull : null;

        string title = matchedAsset is not null
            ? $"{matchedAsset.FileName} · {matchedAsset.DisplayLabel}"
            : Path.GetFileName(resolvedFull);
        ApplyPreviewToUi(title, resolvedFull, preview, _previewedAsset);
        if (_previewedAsset is not null)
            await RenderAnnotationsListAsync(_previewedAsset);
        else
            AnnotationsListPanel?.Children.Clear();

        if (InspectorTabs is not null && WorkspaceInspectorPane?.IsVisible == true)
            SelectInspectorTabByTag("preview");

        return preview;
    }

    private void PreviewQuickLinkClicked(object? sender, RoutedEventArgs e) =>
        StartAction(() => QuickAttachPreviewedFileAsync(AssetLinkKind.ExternalLink));

    private void PreviewQuickCopyClicked(object? sender, RoutedEventArgs e) =>
        StartAction(() => QuickAttachPreviewedFileAsync(AssetLinkKind.ProjectCopy));

    private void PreviewQuickLibraryClicked(object? sender, RoutedEventArgs e) =>
        StartAction(() => QuickAttachPreviewedFileAsync(AssetLinkKind.LibraryReference));

    private async Task QuickAttachPreviewedFileAsync(AssetLinkKind linkKind)
    {
        if (string.IsNullOrWhiteSpace(_previewedUnattachedPath) || !File.Exists(_previewedUnattachedPath))
            return;

        try
        {
            var proj = await EnsureActiveProjectForInspectorActionAsync();
            if (proj is null || _workspaceStore is null)
                return;

            string sourcePath = _previewedUnattachedPath;
            var imported = await InStorageAsync(() =>
                _workspaceStore.ImportAsset(proj.Id, linkKind, sourcePath));
            await LoadActiveProjectAssetsAsync(preferSelectAssetId: imported.Id);
            await OpenAssetPreviewAsync(imported);
            ClearNotice();
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "workspace", ex.ErrorCode);
        }
    }

    internal async Task<WorkspacePreview> OpenAssetPreviewAsync(WorkspaceAsset asset)
    {
        var refreshed = _workspaceStore is not null
            ? await InStorageAsync(() => _workspaceStore.RefreshAssetStatus(asset.Id))
            : asset;
        _previewedAsset = refreshed;
        _previewedUnattachedPath = null;

        if (refreshed.HealthStatus == AssetHealthStatus.MissingExternal ||
            !File.Exists(refreshed.ResolvedPath) ||
            ScopedFileExplorer.ContainsTrashDirectorySegment(refreshed.ResolvedPath))
        {
            ClearPreviewPane();
            ShowRawFilePreviewSurfaceOnUi();
            _previewedAsset = refreshed;
            if (PreviewTitleLabel is not null)
                PreviewTitleLabel.Text = $"{refreshed.FileName} (Missing external file)";
            if (PreviewUnsupportedLabel is not null)
            {
                PreviewUnsupportedLabel.Text = "This linked file was moved or deleted. Switch to Library and select ‘Relink moved file…’ to restore it.";
                PreviewUnsupportedLabel.IsVisible = true;
            }
            await RenderAnnotationsListAsync(refreshed);
            if (InspectorTabs is not null && WorkspaceInspectorPane?.IsVisible == true)
                SelectInspectorTabByTag("preview");
            return new WorkspacePreview(WorkspacePreviewKind.Unsupported, refreshed.MediaType, refreshed.ByteLength, null, null, false, null, null, false);
        }

        var preview = await _previewLoader.LoadAssetAsync(refreshed);
        ApplyPreviewToUi($"{refreshed.FileName} · {refreshed.DisplayLabel}", refreshed.ResolvedPath, preview, refreshed);
        await RenderAnnotationsListAsync(refreshed);

        if (InspectorTabs is not null && WorkspaceInspectorPane?.IsVisible == true)
            SelectInspectorTabByTag("preview");

        return preview;
    }

    private void ClearPreviewPane()
    {
        _previewedAsset = null;
        _previewedUnattachedPath = null;
        _previewedRawFileText = null;
        if (PreviewImageViewer is not null)
            PreviewImageViewer.Source = null;
        _previewBitmap?.Dispose();
        _previewBitmap = null;

        if (PreviewTitleLabel is not null) PreviewTitleLabel.Text = "No file selected";
        if (PreviewMetaLabel is not null) PreviewMetaLabel.Text = "";
        if (PreviewTextViewer is not null) { PreviewTextViewer.Text = ""; PreviewTextViewer.IsVisible = false; }
        if (PreviewImageContainer is not null) PreviewImageContainer.IsVisible = false;
        if (PreviewUnsupportedLabel is not null) { PreviewUnsupportedLabel.Text = ""; PreviewUnsupportedLabel.IsVisible = false; }
        if (PreviewAttachPromptBox is not null) PreviewAttachPromptBox.IsVisible = false;
        if (AnnotationComposerBox is not null) AnnotationComposerBox.IsVisible = false;
        if (SavedAnnotationsHeading is not null) SavedAnnotationsHeading.IsVisible = false;
        AnnotationsListPanel?.Children.Clear();
    }

    internal void ApplyPreviewToUi(string title, string physicalPath, WorkspacePreview preview, WorkspaceAsset? backingAsset)
    {
        ShowRawFilePreviewSurfaceOnUi();
        if (PreviewImageViewer is not null)
            PreviewImageViewer.Source = null;
        _previewBitmap?.Dispose();
        _previewBitmap = null;

        if (PreviewTitleLabel is not null)
            PreviewTitleLabel.Text = title;

        string cacheTag = preview.FromCache ? "cached" : "loaded";
        if (PreviewMetaLabel is not null)
        {
            PreviewMetaLabel.Text = preview.Kind switch
            {
                WorkspacePreviewKind.Text =>
                    $"{preview.MediaType} · {ChatAttachmentValidator.FormatSize(preview.ByteLength)} · {preview.LineCount ?? 0} lines{(preview.Truncated ? " (truncated)" : "")} · {cacheTag}",
                WorkspacePreviewKind.Image =>
                    $"{preview.MediaType} · {preview.ImageWidth}×{preview.ImageHeight} px · {ChatAttachmentValidator.FormatSize(preview.ByteLength)} · {cacheTag}",
                _ =>
                    $"{preview.MediaType} · {ChatAttachmentValidator.FormatSize(preview.ByteLength)} · preview unsupported"
            };
        }

        _previewedRawFileText = null;
        if (preview.Kind == WorkspacePreviewKind.Text && File.Exists(physicalPath))
        {
            if (WorkspacePreviewLoader.TryReadFileText(physicalPath, maxBytes: 16 * 1024 * 1024, out string fullRawText, out _))
                _previewedRawFileText = fullRawText;
        }

        if (PreviewTextViewer is not null)
        {
            PreviewTextViewer.IsVisible = preview.Kind == WorkspacePreviewKind.Text;
            PreviewTextViewer.Text = preview.Kind == WorkspacePreviewKind.Text ? (preview.TextContent ?? "") : "";
        }

        bool isOversizedImage = false;
        if (PreviewImageContainer is not null && PreviewImageViewer is not null)
        {
            if (preview.Kind == WorkspacePreviewKind.Image && File.Exists(physicalPath))
            {
                try
                {
                    long byteLength = preview.ByteLength > 0
                        ? preview.ByteLength
                        : new FileInfo(physicalPath).Length;
                    if (byteLength > MaxRasterPreviewBytes)
                    {
                        isOversizedImage = true;
                        PreviewImageContainer.IsVisible = false;
                    }
                    else
                    {
                        byte[] imageBytes = File.ReadAllBytes(physicalPath);
                        using var ms = new MemoryStream(imageBytes);
                        _previewBitmap = new Bitmap(ms);
                        PreviewImageViewer.Source = _previewBitmap;
                        PreviewImageContainer.IsVisible = true;
                    }
                }
                catch (Exception)
                {
                    PreviewImageContainer.IsVisible = false;
                }
            }
            else
            {
                PreviewImageContainer.IsVisible = false;
            }
        }

        if (PreviewUnsupportedLabel is not null)
        {
            bool unsupported = preview.Kind == WorkspacePreviewKind.Unsupported ||
                               isOversizedImage ||
                               (preview.Kind == WorkspacePreviewKind.Image && _previewBitmap is null);
            PreviewUnsupportedLabel.IsVisible = unsupported;
            PreviewUnsupportedLabel.Text = isOversizedImage
                ? "Image file exceeds 32 MiB preview limit and cannot be rendered inline."
                : unsupported
                    ? "Binary or non-raster file format cannot be rendered inline."
                    : "";
        }

        bool isAnnotatableFormat = preview.Kind is WorkspacePreviewKind.Text or WorkspacePreviewKind.Image;
        if (PreviewAttachPromptBox is not null)
        {
            PreviewAttachPromptBox.IsVisible = backingAsset is null &&
                                               isAnnotatableFormat &&
                                               !string.IsNullOrWhiteSpace(_previewedUnattachedPath) &&
                                               File.Exists(_previewedUnattachedPath);
        }

        if (AnnotationComposerBox is not null && TextRangeInputsGrid is not null &&
            ImageRegionInputsGrid is not null && UseSelectionRangeButton is not null)
        {
            bool canAnnotate = backingAsset is not null && isAnnotatableFormat;
            AnnotationComposerBox.IsVisible = canAnnotate;
            bool isText = preview.Kind == WorkspacePreviewKind.Text;
            TextRangeInputsGrid.IsVisible = isText;
            UseSelectionRangeButton.IsVisible = isText;
            ImageRegionInputsGrid.IsVisible = !isText;
        }

        if (SavedAnnotationsHeading is not null)
            SavedAnnotationsHeading.IsVisible = backingAsset is not null;
    }

    private void BackToDocPreviewFromRawClicked(object? sender, RoutedEventArgs e) =>
        ShowDocumentPreviewSurfaceOnUi();

    private void UsePreviewTextSelectionClicked(object? sender, RoutedEventArgs e) =>
        SyncPreviewTextSelectionToInputs(showEmptyNotice: true);

    private void SyncPreviewTextSelectionToInputs(bool showEmptyNotice)
    {
        if (PreviewTextViewer is null || AnnStartInput is null || AnnEndInput is null)
            return;

        int viewerStart = Math.Min(PreviewTextViewer.SelectionStart, PreviewTextViewer.SelectionEnd);
        int viewerEnd = Math.Max(PreviewTextViewer.SelectionStart, PreviewTextViewer.SelectionEnd);
        if (viewerEnd > viewerStart)
        {
            string viewerText = PreviewTextViewer.Text ?? "";
            int mappedStart = MapViewerOffsetToFileOffset(viewerText, _previewedRawFileText, viewerStart);
            int mappedEnd = MapViewerOffsetToFileOffset(viewerText, _previewedRawFileText, viewerEnd);
            if (mappedEnd > mappedStart)
            {
                AnnStartInput.Text = mappedStart.ToString(CultureInfo.InvariantCulture);
                AnnEndInput.Text = mappedEnd.ToString(CultureInfo.InvariantCulture);
            }
        }
        else if (showEmptyNotice)
        {
            ShowNotice("Highlight text inside the preview box above first, or enter start and end character offsets.");
        }
    }

    private static int MapViewerOffsetToFileOffset(string viewerText, string? rawFileText, int viewerOffset)
    {
        int clamped = Math.Clamp(viewerOffset, 0, viewerText.Length);
        if (string.IsNullOrEmpty(rawFileText) || string.Equals(viewerText, rawFileText, StringComparison.Ordinal))
            return clamped;

        // Handle LF-normalized TextBox text vs CRLF raw file text on Windows
        int vIdx = 0;
        int rIdx = 0;
        while (vIdx < clamped && rIdx < rawFileText.Length)
        {
            if (viewerText[vIdx] == '\n' && rawFileText[rIdx] == '\r' && rIdx + 1 < rawFileText.Length && rawFileText[rIdx + 1] == '\n')
            {
                vIdx++;
                rIdx += 2;
            }
            else if (viewerText[vIdx] == '\r' && vIdx + 1 < viewerText.Length && viewerText[vIdx + 1] == '\n' && rawFileText[rIdx] == '\n')
            {
                vIdx += 2;
                rIdx++;
            }
            else
            {
                vIdx++;
                rIdx++;
            }
        }

        return Math.Clamp(rIdx, 0, rawFileText.Length);
    }

    private void SavePreviewAnnotationClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (_workspaceStore is null || _activeProject is not { } proj || _previewedAsset is not { } asset)
            return;

        string note = (AnnNoteInput?.Text ?? "").Trim();
        try
        {
            if (TextRangeInputsGrid?.IsVisible == true)
            {
                if (!int.TryParse(AnnStartInput?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int start) ||
                    !int.TryParse(AnnEndInput?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int end))
                {
                    ShowNotice("Enter valid integer start and end character offsets for the text annotation.");
                    return;
                }

                await SaveAnnotationDirectAsync(proj.Id, asset.Id, AnnotationTargetKind.TextRange, note, start, end, null);
            }
            else
            {
                if (!double.TryParse(AnnXInput?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ||
                    !double.TryParse(AnnYInput?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double y) ||
                    !double.TryParse(AnnWInput?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double w) ||
                    !double.TryParse(AnnHInput?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double h))
                {
                    ShowNotice("Enter normalized [0..1] X, Y, Width, and Height values for the image region.");
                    return;
                }

                await SaveAnnotationDirectAsync(proj.Id, asset.Id, AnnotationTargetKind.ImageRegion, note, null, null, new NormalizedRect(x, y, w, h));
            }

            if (AnnNoteInput is not null)
                AnnNoteInput.Text = "";
            ClearNotice();
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "annotation", ex.ErrorCode);
        }
    });

    internal async Task<WorkspaceAnnotation> SaveAnnotationDirectAsync(
        string projectId,
        string assetId,
        AnnotationTargetKind kind,
        string note,
        int? startOffset,
        int? endOffset,
        NormalizedRect? imageRegion)
    {
        var saved = await InStorageAsync(() =>
            _workspaceStore!.SaveAnnotation(projectId, assetId, kind, note, startOffset, endOffset, null, imageRegion));
        if (_previewedAsset?.Id == assetId)
            await RenderAnnotationsListAsync(_previewedAsset);
        return saved;
    }

    internal async Task<IReadOnlyList<WorkspaceAnnotation>> RenderAnnotationsListAsync(WorkspaceAsset asset)
    {
        if (_workspaceStore is null || AnnotationsListPanel is null)
            return [];

        var annotations = await InStorageAsync(() =>
            _workspaceStore.ListAnnotations(asset.ProjectId, asset.Id, refreshAssets: true));

        AnnotationsListPanel.Children.Clear();
        foreach (var ann in annotations)
        {
            var header = new WrapPanel { Orientation = Orientation.Horizontal };
            string targetSummary = ann.TargetKind == AnnotationTargetKind.TextRange
                ? $"Chars {ann.StartOffset}..{ann.EndOffset}"
                : $"Region ({ann.ImageRegion?.X:0.##}, {ann.ImageRegion?.Y:0.##}, {ann.ImageRegion?.Width:0.##}×{ann.ImageRegion?.Height:0.##})";
            header.Children.Add(WorkspaceDialogs.CreateBadge(targetSummary));
            if (ann.IsStale)
                header.Children.Add(WorkspaceDialogs.CreateBadge("Stale · source revised", highlight: true));

            var pinBtn = new Button { Content = "Pin as memory", FontSize = 11, Padding = new Thickness(6, 2) };
            pinBtn.Classes.Add("quiet");
            var capturedAnn = ann;
            pinBtn.Click += (_, _) => StartAction(async () =>
            {
                string fact = string.IsNullOrWhiteSpace(capturedAnn.Note)
                    ? (capturedAnn.SelectedText ?? $"Annotation on {asset.FileName}")
                    : capturedAnn.Note;
                await InStorageAsync(() => _workspaceStore.PinMemory(
                    MemoryScope.Project,
                    asset.ProjectId,
                    fact,
                    MemorySourceKind.Annotation,
                    capturedAnn.Id,
                    $"{asset.FileName} ({targetSummary})"));
                ShowNotice("Pinned annotation fact to project memory.");
            });

            var deleteAnnBtn = new Button { Content = "Delete", FontSize = 11, Padding = new Thickness(6, 2) };
            deleteAnnBtn.Classes.Add("quiet");
            deleteAnnBtn.Click += (_, _) => StartAction(async () =>
            {
                await InStorageAsync(() => _workspaceStore.DeleteAnnotation(capturedAnn.Id));
                await RenderAnnotationsListAsync(asset);
            });

            var actionsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { pinBtn, deleteAnnBtn } };

            var body = new StackPanel { Spacing = 4 };
            body.Children.Add(header);
            if (!string.IsNullOrWhiteSpace(ann.SelectedText))
            {
                body.Children.Add(new TextBlock
                {
                    Text = $"“{ann.SelectedText}”",
                    FontSize = 11,
                    Foreground = Palette("SecondaryInk"),
                    TextWrapping = TextWrapping.Wrap
                });
            }
            if (!string.IsNullOrWhiteSpace(ann.Note))
            {
                body.Children.Add(new TextBlock
                {
                    Text = ann.Note,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            body.Children.Add(actionsRow);

            AnnotationsListPanel.Children.Add(new Border
            {
                Background = Palette("Card"),
                BorderBrush = Palette(ann.IsStale ? "AccentRose" : "Rule"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 7),
                Child = body
            });
        }

        return annotations;
    }

    // ==================== Scoped SQLite FTS5 Search ====================

    private void WorkspaceSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            StartAction(() => ExecuteWorkspaceSearchAsync(WorkspaceSearchInput?.Text ?? ""));
        }
    }

    private void RunWorkspaceSearchClicked(object? sender, RoutedEventArgs e) =>
        StartAction(() => ExecuteWorkspaceSearchAsync(WorkspaceSearchInput?.Text ?? ""));

    internal async Task<IReadOnlyList<FtsSearchHit>> ExecuteWorkspaceSearchAsync(string query)
    {
        SetFilesViewSubmode("search");
        if (_workspaceStore is null || _activeProject is not { } proj)
        {
            if (WorkspaceSearchStatusLabel is not null)
            {
                WorkspaceSearchStatusLabel.Text = "Select a project first to run full-text search.";
                WorkspaceSearchStatusLabel.IsVisible = true;
            }
            return [];
        }

        _ftsSearchCts?.Cancel();
        _ftsSearchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _ftsSearchCts = cts;

        var hits = await _workspaceStore.SearchWorkspaceAsync(proj.Id, query, limit: 30, reindex: true, cts.Token);
        if (cts.IsCancellationRequested || _closing)
            return hits;

        if (WorkspaceSearchHitsList is not null)
        {
            WorkspaceSearchHitsList.Items.Clear();
            foreach (var hit in hits)
            {
                var panel = new StackPanel { Spacing = 2 };
                panel.Children.Add(new TextBlock { Text = hit.Title, FontWeight = FontWeight.SemiBold, FontSize = 12 });
                panel.Children.Add(new TextBlock
                {
                    Text = hit.Snippet,
                    FontSize = 11,
                    Foreground = Palette("SecondaryInk"),
                    TextWrapping = TextWrapping.Wrap
                });
                WorkspaceSearchHitsList.Items.Add(new ListBoxItem { Tag = hit, Content = panel });
            }
            if (WorkspaceSearchHitsList.Items.Count > 0)
                WorkspaceSearchHitsList.SelectedIndex = 0;
        }

        if (OpenSearchHitButton is not null)
            OpenSearchHitButton.IsEnabled = WorkspaceSearchHitsList?.SelectedItem is not null;

        if (WorkspaceSearchStatusLabel is not null)
        {
            WorkspaceSearchStatusLabel.Text = hits.Count == 0 ? "No matching indexed content in this project." : "";
            WorkspaceSearchStatusLabel.IsVisible = hits.Count == 0;
        }

        return hits;
    }

    private void WorkspaceSearchHitSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (OpenSearchHitButton is not null)
            OpenSearchHitButton.IsEnabled = WorkspaceSearchHitsList?.SelectedItem is not null;
    }

    private void WorkspaceSearchHitDoubleTapped(object? sender, TappedEventArgs e) =>
        OpenSelectedSearchHitClicked(sender, e);

    private void OpenSelectedSearchHitClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if ((WorkspaceSearchHitsList?.SelectedItem as ListBoxItem)?.Tag is not FtsSearchHit hit ||
            _activeProject is not { } proj)
        {
            return;
        }

        try
        {
            var matchedAsset = _activeProjectAssets.FirstOrDefault(a => string.Equals(a.Id, hit.AssetId, StringComparison.Ordinal));
            if (matchedAsset is not null)
            {
                await OpenAssetPreviewAsync(matchedAsset);
            }
            else if (!string.IsNullOrWhiteSpace(proj.RootPath))
            {
                await OpenWorkspacePathPreviewAsync(proj.RootPath, hit.AssetId);
            }
            ClearNotice();
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "workspace", ex.ErrorCode);
        }
    });

    // ==================== Source-Backed Memory Drawer/Dialog ====================

    private void OpenMemoriesClicked(object? sender, RoutedEventArgs e) =>
        StartAction(ShowMemoriesManagerAsync);

    private async Task ShowMemoriesManagerAsync()
    {
        if (_workspaceStore is null)
            return;

        var dialog = new ChatDialog("Source-backed memories", width: 600, maxHeight: 680);
        string projectSummary = _activeProject is { } activeProj
            ? $"Active project: {activeProj.Name} (Project memories stay scoped to this project; Personal memories are opt-in across projects)."
            : "No active project selected. Viewing and managing Personal memories.";
        dialog.AddText(projectSummary);

        var scopeFilter = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        if (_activeProject is not null)
            scopeFilter.Items.Add(PickerItem($"Project · {_activeProject.Name}", "project"));
        scopeFilter.Items.Add(PickerItem("Personal (opt-in)", "personal"));
        scopeFilter.SelectedIndex = 0;

        var searchBox = new TextBox { PlaceholderText = "Search memories…" };
        dialog.AddField("Memory scope", scopeFilter);
        dialog.AddField("Filter / search", searchBox);

        var listBox = new ListBox
        {
            MaxHeight = 200,
            Background = Palette("Card"),
            BorderBrush = Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6)
        };
        dialog.AddField("Pinned facts", listBox);

        var factEditor = new TextBox
        {
            PlaceholderText = "Enter or edit a source-backed fact…",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 56,
            MaxLength = 2000
        };
        var sourceLabelInput = new TextBox
        {
            PlaceholderText = "Source label (for example, Engineering Notes or Turn #1)",
            MaxLength = 200
        };
        dialog.AddField("Fact text", factEditor);
        dialog.AddField("Source attribution", sourceLabelInput);
        var statusBlock = dialog.AddText("");
        statusBlock.IsVisible = false;

        string SelectedScopeTag() => (string)((ComboBoxItem)scopeFilter.SelectedItem!).Tag!;

        async Task ReloadListAsync()
        {
            string scopeTag = SelectedScopeTag();
            MemoryScope scope = scopeTag == "project" ? MemoryScope.Project : MemoryScope.Personal;
            string? pid = scope == MemoryScope.Project ? _activeProject?.Id : null;
            string q = (searchBox.Text ?? "").Trim();

            var records = await InStorageAsync(() => q.Length > 0
                ? _workspaceStore.SearchMemories(q, pid, scope)
                : _workspaceStore.ListMemories(pid, scope));

            listBox.Items.Clear();
            foreach (var rec in records)
            {
                var stack = new StackPanel { Spacing = 2 };
                stack.Children.Add(new TextBlock { Text = rec.FactText, FontWeight = FontWeight.SemiBold, FontSize = 12, TextWrapping = TextWrapping.Wrap });
                stack.Children.Add(new TextBlock
                {
                    Text = $"{WorkspaceFormatters.FormatMemoryScope(rec.Scope)} · {WorkspaceFormatters.FormatMemorySourceKind(rec.SourceKind)} · {rec.SourceLabel}",
                    FontSize = 11,
                    Foreground = Palette("SecondaryInk")
                });
                listBox.Items.Add(new ListBoxItem { Tag = rec, Content = stack });
            }
        }

        listBox.SelectionChanged += (_, _) =>
        {
            if ((listBox.SelectedItem as ListBoxItem)?.Tag is MemoryRecord rec)
            {
                factEditor.Text = rec.FactText;
                sourceLabelInput.Text = rec.SourceLabel;
            }
        };
        scopeFilter.SelectionChanged += async (_, _) => await ReloadListAsync();
        searchBox.TextChanged += async (_, _) => await ReloadListAsync();

        var pinBtn = dialog.AddButton("Pin new", primary: true);
        var updateBtn = dialog.AddButton("Save edit");
        var forgetBtn = dialog.AddButton("Forget");
        var exportJsonBtn = dialog.AddButton("Export JSON…");
        var exportMdBtn = dialog.AddButton("Export Markdown…");
        dialog.AddCancel("Close");

        pinBtn.Click += async (_, _) =>
        {
            string fact = (factEditor.Text ?? "").Trim();
            if (fact.Length == 0)
            {
                statusBlock.Text = "Enter fact text before pinning.";
                statusBlock.IsVisible = true;
                return;
            }

            MemoryScope scope = SelectedScopeTag() == "project" ? MemoryScope.Project : MemoryScope.Personal;
            string? pid = scope == MemoryScope.Project ? _activeProject?.Id : null;
            string srcId = _thread?.Id ?? "manual-note";
            MemorySourceKind srcKind = _thread is not null ? MemorySourceKind.ConversationTurn : MemorySourceKind.ManualNote;
            string srcLabel = string.IsNullOrWhiteSpace(sourceLabelInput.Text)
                ? (_thread?.Title ?? "Manual note")
                : sourceLabelInput.Text.Trim();

            await InStorageAsync(() => _workspaceStore.PinMemory(scope, pid, fact, srcKind, srcId, srcLabel));
            factEditor.Clear();
            statusBlock.Text = "Memory pinned.";
            statusBlock.IsVisible = true;
            await ReloadListAsync();
        };

        updateBtn.Click += async (_, _) =>
        {
            if ((listBox.SelectedItem as ListBoxItem)?.Tag is not MemoryRecord rec)
                return;
            string fact = (factEditor.Text ?? "").Trim();
            if (fact.Length == 0)
                return;
            await InStorageAsync(() => _workspaceStore.EditMemory(rec.Id, fact, sourceLabelInput.Text));
            statusBlock.Text = "Memory updated.";
            statusBlock.IsVisible = true;
            await ReloadListAsync();
        };

        forgetBtn.Click += async (_, _) =>
        {
            if ((listBox.SelectedItem as ListBoxItem)?.Tag is not MemoryRecord rec)
                return;
            await InStorageAsync(() => _workspaceStore.ForgetMemory(rec.Id));
            factEditor.Clear();
            statusBlock.Text = "Memory forgotten and purged from search index.";
            statusBlock.IsVisible = true;
            await ReloadListAsync();
        };

        async Task ExportAsync(string format, string ext)
        {
            MemoryScope scope = SelectedScopeTag() == "project" ? MemoryScope.Project : MemoryScope.Personal;
            string? pid = scope == MemoryScope.Project ? _activeProject?.Id : null;
            string exported = await InStorageAsync(() => _workspaceStore.ExportMemories(format, pid, scope));

            var saveFile = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = $"Export memories ({format})",
                SuggestedFileName = $"kittex-memories.{ext}",
                DefaultExtension = ext
            });
            if (saveFile is not null)
            {
                await using var stream = await saveFile.OpenWriteAsync();
                stream.SetLength(0);
                byte[] bytes = Encoding.UTF8.GetBytes(exported);
                await stream.WriteAsync(bytes);
                statusBlock.Text = $"Exported memories as {format.ToUpperInvariant()}.";
                statusBlock.IsVisible = true;
            }
        }

        exportJsonBtn.Click += async (_, _) => await ExportAsync("json", "json");
        exportMdBtn.Click += async (_, _) => await ExportAsync("markdown", "md");

        dialog.Opened += async (_, _) => await ReloadListAsync();
        await dialog.ShowDialog(this);
    }

    // ==================== Outbound Request Context Preview & Turn Preparation ====================

    private void PreviewOutboundContextClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        var preview = await BuildCurrentOutboundPreviewAsync();
        if (preview is not null)
            await ConnectorDialogs.ShowOutboundContextPreviewWithCitationsDialogAsync(this, preview);
    });

    internal async Task<OutboundContextPreview?> BuildCurrentOutboundPreviewAsync()
    {
        if (_workspaceStore is null || _thread is not { } thread)
            return null;

        var connection = SelectedConnection;
        string prompt = Composer?.Text ?? "";
        var explicitAttachmentSnapshot = _draftAttachments.ToArray();
        var selectedAssetIdsSnapshot = _selectedTurnAssetIds.ToArray();
        var selectedCitationIdsSnapshot = _selectedTurnCitationIds.ToArray();
        bool includePersonal = _includePersonalMemories;

        return await InStorageAsync(() =>
        {
            var binding = _workspaceStore.GetThreadBinding(thread.Id);
            WorkspaceProject? project = binding?.ProjectId is { Length: > 0 } pid
                ? _workspaceStore.GetProject(pid)
                : _activeProject;
            bool isPrivate = binding?.IsPrivate ?? _currentThreadIsPrivate;

            var selectedAssets = new List<WorkspaceAsset>();
            foreach (var aid in selectedAssetIdsSnapshot)
            {
                if (project is not null &&
                    _workspaceStore.GetAsset(aid) is { } asset &&
                    string.Equals(asset.ProjectId, project.Id, StringComparison.Ordinal))
                {
                    selectedAssets.Add(_workspaceStore.RefreshAssetStatus(asset.Id));
                }
            }

            var selectedCitations = new List<ExternalCitationRecord>();
            foreach (var cid in selectedCitationIdsSnapshot)
            {
                if (project is not null &&
                    _workspaceStore.GetExternalCitation(cid) is { } cite &&
                    string.Equals(cite.ProjectId, project.Id, StringComparison.Ordinal))
                {
                    selectedCitations.Add(cite);
                }
            }

            List<string>? ambientConnectors = null;
            if (project is not null)
            {
                ambientConnectors = [];
                foreach (var s in _workspaceStore.ListEnabledMcpServersForProject(project.Id))
                    ambientConnectors.Add($"MCP · {s.DisplayName}");
                foreach (var p in _workspaceStore.ListEnabledPluginsForProject(project.Id))
                    ambientConnectors.Add($"Plugin · {p.DisplayName}");
                foreach (var c in _workspaceStore.ListEnabledConnectorsForProject(project.Id))
                    ambientConnectors.Add($"Cloud · {c.DisplayName}");
            }

            var candidateMemories = new List<MemoryRecord>();
            if (project is not null)
                candidateMemories.AddRange(_workspaceStore.ListMemories(project.Id, MemoryScope.Project));
            candidateMemories.AddRange(_workspaceStore.ListMemories(null, MemoryScope.Personal));

            return OutboundContextAssembler.Assemble(
                project: project,
                isPrivateThread: isPrivate,
                userPrompt: prompt,
                explicitSelectedAssets: selectedAssets,
                explicitAttachments: explicitAttachmentSnapshot,
                targetConnection: connection,
                candidateMemories: candidateMemories,
                includePersonalMemories: includePersonal,
                explicitExternalResources: selectedCitations,
                ambientProjectConnectors: ambientConnectors);
        });
    }

    internal static AttachmentValidationResult ValidateOrConvertWorkspaceAssetForWire(WorkspaceAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (ScopedFileExplorer.ContainsTrashDirectorySegment(asset.ResolvedPath))
            return new(null, $"Workspace file “{asset.FileName}” is missing at {asset.ResolvedPath}.");

        FileInfo info;
        try
        {
            info = new FileInfo(asset.ResolvedPath);
            if (!info.Exists)
                return new(null, $"Workspace file “{asset.FileName}” is missing at {asset.ResolvedPath}.");
        }
        catch (Exception)
        {
            return new(null, $"Kittex couldn’t inspect workspace file “{asset.FileName}”.");
        }

        if (info.Length == 0)
            return new(null, $"“{asset.FileName}” is empty. Choose a file with content before sending.");

        if (string.Equals(asset.MediaType, "image/bmp", StringComparison.OrdinalIgnoreCase) ||
            asset.FileName.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase) ||
            asset.FileName.EndsWith(".dib", StringComparison.OrdinalIgnoreCase))
        {
            if (info.Length > MaxRasterPreviewBytes)
            {
                return new(null, $"“{asset.FileName}” ({ChatAttachmentValidator.FormatSize(info.Length)}) exceeds the 32 MiB BMP transcoding limit.");
            }

            try
            {
                byte[] bmpBytes = File.ReadAllBytes(asset.ResolvedPath);
                using var inputStream = new MemoryStream(bmpBytes);
                using var bitmap = new Bitmap(inputStream);
                using var pngStream = new MemoryStream();
                bitmap.Save(pngStream, new PngBitmapEncoderOptions());
                string convertedName = Path.ChangeExtension(asset.FileName, ".png");
                return ChatAttachmentValidator.Validate(convertedName, pngStream.ToArray());
            }
            catch (Exception)
            {
                return new(null, $"“{asset.FileName}” is a BMP image that could not be transcoded to PNG for wire dispatch.");
            }
        }

        bool isOfficeDoc = ChatAttachmentValidator.IsOfficeOpenXmlExtension(asset.FileName) ||
                           ChatAttachmentValidator.IsOfficeOpenXmlMediaType(asset.MediaType);
        bool isTextExtension = !isOfficeDoc && ChatAttachmentValidator.IsKnownTextExtension(asset.FileName);
        long maxRawBytes = isTextExtension
            ? ChatAttachmentValidator.MaxTextBytes * 2
            : Math.Max(ChatAttachmentValidator.MaxImageBytes, ChatAttachmentValidator.MaxDocumentBytes);
        if (info.Length > maxRawBytes)
        {
            string kindLabel = isTextExtension ? "1 MiB text attachment" : "20 MiB attachment";
            return new(null, $"“{asset.FileName}” ({ChatAttachmentValidator.FormatSize(info.Length)}) exceeds Kittex’s {kindLabel} limit.");
        }

        byte[] rawBytes;
        try
        {
            rawBytes = File.ReadAllBytes(asset.ResolvedPath);
        }
        catch (Exception)
        {
            return new(null, $"Kittex couldn’t read “{asset.FileName}”. Check that the file is accessible.");
        }

        if (rawBytes.Length >= 2 &&
            ((rawBytes[0] == 0xFF && rawBytes[1] == 0xFE) ||
             (rawBytes[0] == 0xFE && rawBytes[1] == 0xFF)))
        {
            if (!ChatAttachmentValidator.TryDecodeUtf16BomText(rawBytes, out string decoded))
                return new(null, $"“{asset.FileName}” contains invalid UTF-16 text encoding.");

            return ChatAttachmentValidator.Validate(asset.FileName, Encoding.UTF8.GetBytes(decoded));
        }

        return ChatAttachmentValidator.Validate(asset.FileName, rawBytes);
    }
}
