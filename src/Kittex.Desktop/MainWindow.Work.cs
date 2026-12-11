using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kittex.Core;

namespace Kittex.Desktop;

public partial class MainWindow
{
    private WorkCoordinator? _workCoordinator;
    private WorkSurfaceMode _activeSurfaceMode = WorkSurfaceMode.Chat;
    private bool _chatHasTurns;
    private bool _restoringModeState;
    private bool _updatingWorkPickers;
    private bool _windowOpened;
    private double _lastKnownChatScrollOffsetY;
    private double _lastKnownWorkScrollOffsetY;
    private long _chatScrollRestoreGen;
    private long _workScrollRestoreGen;
    private string? _rememberedExplorerSelectionPath;
    private string? _rememberedProjectAssetSelectionId;
    private IReadOnlyList<WorkTask> _activeProjectTasks = [];
    private WorkTask? _selectedWorkTask;
    private string? _selectedWorkStepId;
    private IReadOnlyList<WorkGrantRecord> _activeProjectGrants = [];
    private IReadOnlyList<WorkStagedChange> _activeStagedChanges = [];
    private string? _selectedStagedChangeId;
    private IReadOnlyList<WorkCommandRun> _activeCommandRuns = [];
    private string? _selectedCommandRunId;
    private PendingUiGrantPrompt? _pendingGrantPrompt;
    private ActiveWorkOperation? _activeWorkOp;

    internal WorkSurfaceMode ActiveSurfaceMode => _activeSurfaceMode;
    internal IReadOnlyList<WorkTask> CurrentProjectTasksForSelfCheck => _activeProjectTasks;
    internal IReadOnlyList<WorkGrantRecord> ActiveProjectGrantsForSelfCheck => _activeProjectGrants;
    internal WorkTask? SelectedWorkTask => _selectedWorkTask;
    internal string? SelectedWorkStepId => _selectedWorkStepId;
    internal IReadOnlyList<WorkApprovalRecord> SelectedTaskApprovals => _selectedWorkTask?.Approvals ?? [];
    internal int PendingWorkApprovalCount =>
        _selectedWorkTask?.Approvals.Count(static a => a.Status == WorkApprovalStatus.Pending) ?? 0;

    private sealed record PendingUiGrantPrompt(
        string ProjectId,
        WorkCapability Capability,
        string TargetPath,
        string OperationId,
        string? TaskId,
        string? StepId,
        Func<Task>? RetryAfterAllow);

    private sealed class ActiveWorkOperation(string? taskId, string? commandRunId)
    {
        private int _cancelDisposed;

        public string? TaskId { get; } = taskId;
        public string? CommandRunId { get; } = commandRunId;
        public CancellationTokenSource Cancel { get; } = new();
        public Task Completion { get; set; } = Task.CompletedTask;

        public void TryCancel()
        {
            if (Volatile.Read(ref _cancelDisposed) != 0)
                return;

            try
            {
                Cancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void DisposeCancel()
        {
            if (Interlocked.Exchange(ref _cancelDisposed, 1) != 0)
                return;

            Cancel.Dispose();
        }
    }

    private void InitializeWorkSubsystem()
    {
        Opened += (_, _) => _windowOpened = true;

        if (ExplorerList is not null)
        {
            ExplorerList.SelectionChanged += (_, _) =>
            {
                if (_restoringModeState)
                    return;
                if (SelectedExplorerEntry is { } entry)
                    _rememberedExplorerSelectionPath = entry.RelativePath;
            };
        }

        if (ProjectAssetsList is not null)
        {
            ProjectAssetsList.SelectionChanged += (_, _) =>
            {
                if (_restoringModeState)
                    return;
                if (SelectedProjectAsset is { } asset)
                    _rememberedProjectAssetSelectionId = asset.Id;
            };
        }

        InitializeWorkAgenticUiSubsystem();
        SyncModeToggleUi();
        SyncSurfaceVisibility();
    }

    private async Task StopAndDisposeWorkSubsystemAsync()
    {
        if (_activeWorkOp is { } op)
        {
            op.TryCancel();
            try
            {
                await op.Completion;
            }
            catch (Exception)
            {
            }
        }

        await DisposeWorkAgentRunnerAsync();
        await DisposeM8AutomationSubsystemAsync();

        if (_workCoordinator is { } coord)
        {
            _workCoordinator = null;
            await coord.DisposeAsync();
        }
    }

    // ==================== Surface Mode Toggle & Lossless State Preservation (m5-mode-switch) ====================

    private void ChatModeButtonClicked(object? sender, RoutedEventArgs e) =>
        StartAction(() => SwitchSurfaceModeAsync(WorkSurfaceMode.Chat));

    private void WorkModeButtonClicked(object? sender, RoutedEventArgs e) =>
        StartAction(() => SwitchSurfaceModeAsync(WorkSurfaceMode.Work));

    internal Task ToggleSurfaceModeAsync() =>
        SwitchSurfaceModeAsync(_activeSurfaceMode == WorkSurfaceMode.Chat ? WorkSurfaceMode.Work : WorkSurfaceMode.Chat);

    internal async Task SwitchSurfaceModeAsync(WorkSurfaceMode targetMode)
    {
        if (_closing)
            return;

        if (_activeSurfaceMode == WorkSurfaceMode.Chat && Transcript is { IsVisible: true })
            _lastKnownChatScrollOffsetY = Math.Max(0, Transcript.Offset.Y);
        else if (_activeSurfaceMode == WorkSurfaceMode.Work && WorkScrollViewer is { IsVisible: true })
            _lastKnownWorkScrollOffsetY = Math.Max(0, WorkScrollViewer.Offset.Y);

        string draft = Composer?.Text ?? "";
        int selStart = Math.Max(0, Composer?.SelectionStart ?? 0);
        int selEnd = Math.Max(0, Composer?.SelectionEnd ?? 0);
        int caret = Math.Max(0, Composer?.CaretIndex ?? selEnd);
        string[] selectedTurnAssets = _selectedTurnAssetIds.ToArray();
        string? explorerRelPath = SelectedExplorerEntry?.RelativePath ?? _rememberedExplorerSelectionPath;
        string? selectedAssetId = SelectedProjectAsset?.Id ?? _rememberedProjectAssetSelectionId;
        string? selectedTaskId = _selectedWorkTask?.Id;
        string? selectedStepId = _selectedWorkStepId;

        _restoringModeState = true;
        try
        {
            _activeSurfaceMode = targetMode;
            SyncModeToggleUi();
            SyncSurfaceVisibility();
        }
        finally
        {
            _restoringModeState = false;
        }

        RestoreComposerState(draft, selStart, selEnd, caret);

        if (_thread is { } thread && _store is not null && _workCoordinator is not null)
        {
            _draftTimer.Stop();
            _draftDirty = false;
            _thread = thread with { Draft = draft };
            var update = BuildModeStateUpdateSnapshot(
                threadId: thread.Id,
                activeMode: targetMode,
                draft: draft,
                selStart: selStart,
                selEnd: selEnd,
                caret: caret,
                chatScrollY: _lastKnownChatScrollOffsetY,
                workScrollY: _lastKnownWorkScrollOffsetY,
                selectedTaskId: selectedTaskId,
                selectedStepId: selectedStepId,
                selectedAssetIds: selectedTurnAssets,
                explorerRelPath: explorerRelPath);

            while (!_draftSave.IsCompleted)
                await _draftSave;

            if (_closing || _store is null || _workCoordinator is null)
                return;

            await InStorageAsync(() =>
                _workCoordinator.SwitchThreadModeState(update, _store, requireKnownThread: false));
        }

        if (targetMode == WorkSurfaceMode.Work)
        {
            await RefreshWorkSurfaceAsync(
                preferTaskId: selectedTaskId,
                preferStepId: selectedStepId,
                preserveScrollOffsetY: _lastKnownWorkScrollOffsetY);
            RestoreScrollViewerOffset(WorkScrollViewer, _lastKnownWorkScrollOffsetY, isChat: false);
        }
        else if (_chatHasTurns)
        {
            RestoreScrollViewerOffset(Transcript, _lastKnownChatScrollOffsetY, isChat: true);
        }

        RestoreExplorerAndAssetListSelections(explorerRelPath, selectedAssetId);
        RefreshControls();
    }

    private void SyncSurfaceVisibility()
    {
        if (Transcript is null || Welcome is null || WorkScrollViewer is null)
            return;

        bool prevRestoring = _restoringModeState;
        _restoringModeState = true;
        try
        {
            bool isChat = _activeSurfaceMode == WorkSurfaceMode.Chat;
            Transcript.IsVisible = isChat && _chatHasTurns;
            Welcome.IsVisible = isChat && !_chatHasTurns;
            if (WorkSurfaceRoot is not null)
                WorkSurfaceRoot.IsVisible = !isChat;
            WorkScrollViewer.IsVisible = !isChat;
            if (TasksPopoverButton is not null)
                TasksPopoverButton.IsVisible = !isChat;
            if (isChat)
                TasksPopoverFlyout?.Hide();
        }
        finally
        {
            _restoringModeState = prevRestoring;
        }
    }

    private void SyncModeToggleUi()
    {
        if (ChatModeButton is null || WorkModeButton is null)
            return;

        bool isChat = _activeSurfaceMode == WorkSurfaceMode.Chat;

        ChatModeButton.Content = "Chat";
        ChatModeButton.Classes.Set("active", isChat);

        WorkModeButton.Content = "Work";
        WorkModeButton.Classes.Set("active", !isChat);
    }

    internal void SyncMarginVinesVisibility()
    {
        if (CenterLeftMarginVine is null && CenterRightMarginVine is null)
            return;

        double effectiveWindowWidth = ResolveEffectiveLayoutWidth();
        if (effectiveWindowWidth <= 0.0)
        {
            effectiveWindowWidth = Bounds.Width > 0.0
                ? Bounds.Width
                : (double.IsFinite(Width) && Width > 0.0 ? Width : 1220.0);
        }

        double sidebarWidth = LeftSidebarBorder?.IsVisible == false
            ? 0.0
            : (RootLayoutGrid is not null &&
               RootLayoutGrid.ColumnDefinitions.Count > 0 &&
               RootLayoutGrid.ColumnDefinitions[0].ActualWidth > 1.0
                ? RootLayoutGrid.ColumnDefinitions[0].ActualWidth
                : 264.0);

        bool inspectorOpen = WorkspaceInspectorPane?.IsVisible == true;
        double splitterWidth = inspectorOpen ? 6.0 : 0.0;
        double inspectorWidth = inspectorOpen ? GetEffectiveInspectorDockWidth() : 0.0;
        double effectiveCenterColumnWidth = Math.Max(0.0, effectiveWindowWidth - sidebarWidth - splitterWidth - inspectorWidth);

        bool showVines = !App.IsHighContrastVariant(ActualThemeVariant) &&
                         effectiveWindowWidth >= 960.0 &&
                         effectiveCenterColumnWidth >= 820.0;

        if (CenterLeftMarginVine is not null)
            CenterLeftMarginVine.IsVisible = showVines;
        if (CenterRightMarginVine is not null)
            CenterRightMarginVine.IsVisible = showVines;
    }

    private void TranscriptScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_restoringModeState || Transcript is not { IsVisible: true } || Math.Abs(e.OffsetDelta.Y) <= 0.001)
            return;

        double nextY = Math.Max(0, Transcript.Offset.Y);
        if (MessageCards is not null && Math.Abs(MessageCards.Offset.Y - nextY) > 0.5)
            MessageCards.SetVerticalOffsetImmediate(nextY);
        if (Math.Abs(nextY - _lastKnownChatScrollOffsetY) > 0.5)
            _chatScrollRestoreGen++;

        _lastKnownChatScrollOffsetY = nextY;
    }

    private void WorkScrollViewerScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_restoringModeState || WorkScrollViewer is not { IsVisible: true } || Math.Abs(e.OffsetDelta.Y) <= 0.001)
            return;

        double nextY = Math.Max(0, WorkScrollViewer.Offset.Y);
        if (WorkStreamItemsPanel is not null && Math.Abs(WorkStreamItemsPanel.Offset.Y - nextY) > 0.5)
            WorkStreamItemsPanel.SetVerticalOffsetImmediate(nextY);
        if (Math.Abs(nextY - _lastKnownWorkScrollOffsetY) > 0.5)
            _workScrollRestoreGen++;

        _lastKnownWorkScrollOffsetY = nextY;
    }

    internal void EnsureLayoutForScrollRestore()
    {
        double w = Bounds.Width > 0 ? Bounds.Width : (double.IsNaN(Width) || Width <= 0 ? 1160 : Width);
        double h = Bounds.Height > 0 ? Bounds.Height : (double.IsNaN(Height) || Height <= 0 ? 760 : Height);

        if (!_windowOpened || !IsLoaded || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            InvalidateVisualSubtree(this);
            Measure(new Size(w, h));
            Arrange(new Rect(0, 0, w, h));
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
            InvalidateVisualSubtree(this);
            Measure(new Size(w, h));
            Arrange(new Rect(0, 0, w, h));
        }

        UpdateLayout();
    }

    internal void ForceLayoutForSelfCheck(double width, double height)
    {
        _inForceLayoutForSelfCheck = true;
        try
        {
            _forcedSelfCheckLayoutWidth = width;
            var targetSize = new Size(width, height);
            var targetRect = new Rect(0, 0, width, height);
            double? restoredWidthAtLayoutStart =
                _preserveRestoredInspectorWidthAcrossStartupLayout
                    ? _restoredInspectorDockWidth
                    : null;

            ScrollViewer? expSv = ExplorerList is { IsVisible: true }
                ? ExplorerList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault()
                : null;
            bool expWasPinnedAtBottom = expSv is not null &&
                                        expSv.Extent.Height > expSv.Viewport.Height &&
                                        expSv.Offset.Y >= expSv.Extent.Height - expSv.Viewport.Height - 4.0;

            Width = width;
            Height = height;
            if (IsVisible)
            {
                ClientSize = targetSize;
            }

            InvalidateVisualSubtree(this);
            UpdateLayout();

            SyncInspectorSplitterVisibility();
            Measure(targetSize);
            Arrange(targetRect);
            if (RootLayoutGrid is not null)
            {
                RootLayoutGrid.Measure(targetSize);
                RootLayoutGrid.Arrange(targetRect);
            }
            SyncMarginVinesVisibility();

            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
            SyncInspectorSplitterVisibility();
            UpdateLayout();

            Measure(targetSize);
            Arrange(targetRect);
            if (RootLayoutGrid is not null)
            {
                RootLayoutGrid.Measure(targetSize);
                RootLayoutGrid.Arrange(targetRect);
            }
            SyncMarginVinesVisibility();

            if (width >= 960.0 &&
                restoredWidthAtLayoutStart is { } restoredWidth)
            {
                _inspectorDockWidth = Math.Clamp(restoredWidth, MinInspectorDockWidth, ComputeMaxInspectorDockWidth());
                _preserveRestoredInspectorWidthAcrossStartupLayout = false;
                _restoredInspectorDockWidth = null;
                SyncInspectorSplitterVisibility();
                UpdateLayout();
                if (RootLayoutGrid is not null &&
                    RootLayoutGrid.ColumnDefinitions.Count >= 4 &&
                    WorkspaceInspectorPane?.IsVisible == true)
                {
                    RootLayoutGrid.ColumnDefinitions[3].Width =
                        new GridLength(_inspectorDockWidth, GridUnitType.Pixel);
                }
            }

            if (ExplorerList is { IsVisible: true } && RootLayoutGrid is not null)
            {
                expSv ??= ExplorerList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
                if (expSv is not null)
                {
                    for (int pass = 0; pass < 8; pass++)
                    {
                        if (expWasPinnedAtBottom)
                        {
                            double maxOff = Math.Max(0.0, expSv.Extent.Height - expSv.Viewport.Height);
                            if (Math.Abs(expSv.Offset.Y - maxOff) > 0.5)
                            {
                                expSv.Offset = new Vector(expSv.Offset.X, maxOff);
                            }
                        }

                        InvalidateVisualSubtree(ExplorerList);
                        InvalidateLayoutChainUpTo(ExplorerList, RootLayoutGrid);
                        RootLayoutGrid.Measure(targetSize);
                        RootLayoutGrid.Arrange(targetRect);

                        if (!expWasPinnedAtBottom)
                            break;

                        double updatedMaxOff = Math.Max(0.0, expSv.Extent.Height - expSv.Viewport.Height);
                        if (Math.Abs(expSv.Offset.Y - updatedMaxOff) <= 0.5)
                            break;
                    }

                    InvalidateVisualSubtree(ExplorerList);
                    InvalidateLayoutChainUpTo(ExplorerList, RootLayoutGrid);
                    RootLayoutGrid.Measure(targetSize);
                    RootLayoutGrid.Arrange(targetRect);
                }
            }
        }
        finally
        {
            _inForceLayoutForSelfCheck = false;
        }
    }

    private static void InvalidateLayoutChainUpTo(Visual? leaf, Visual? stopAtInclusive)
    {
        Visual? cur = leaf;
        while (cur is not null)
        {
            if (cur is Layoutable layoutable)
            {
                layoutable.InvalidateMeasure();
                layoutable.InvalidateArrange();
            }
            if (ReferenceEquals(cur, stopAtInclusive))
                break;
            cur = cur.GetVisualParent();
        }
    }

    private static void InvalidateVisualSubtree(Visual? root)
    {
        if (root is null)
            return;

        var stack = new Stack<Visual>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is Layoutable layoutable)
            {
                layoutable.ApplyTemplate();
                if (current is ContentPresenter presenter)
                    presenter.UpdateChild();

                layoutable.InvalidateMeasure();
                layoutable.InvalidateArrange();
            }

            foreach (var child in current.GetVisualChildren())
            {
                stack.Push(child);
            }
        }
    }

    private void RestoreScrollViewerOffset(ScrollViewer? viewer, double targetOffsetY, bool isChat)
    {
        if (viewer is null)
            return;

        double clampedTarget = double.IsFinite(targetOffsetY) && targetOffsetY > 0 ? targetOffsetY : 0;
        long restoreGen;
        if (isChat)
        {
            _lastKnownChatScrollOffsetY = clampedTarget;
            restoreGen = ++_chatScrollRestoreGen;
        }
        else
        {
            _lastKnownWorkScrollOffsetY = clampedTarget;
            restoreGen = ++_workScrollRestoreGen;
        }

        if (!viewer.IsVisible)
            return;

        double appliedY;
        bool prev = _restoringModeState;
        _restoringModeState = true;
        try
        {
            EnsureLayoutForScrollRestore();
            if (isChat)
                MessageCards?.SetVerticalOffsetImmediate(clampedTarget);
            else
                WorkStreamItemsPanel?.SetVerticalOffsetImmediate(clampedTarget);
            viewer.Offset = new Vector(viewer.Offset.X, clampedTarget);
            appliedY = viewer.Offset.Y;
        }
        finally
        {
            _restoringModeState = prev;
        }

        Dispatcher.UIThread.Post(() =>
        {
            long currentGen = isChat ? _chatScrollRestoreGen : _workScrollRestoreGen;
            if (_closing || !viewer.IsVisible || currentGen != restoreGen || Math.Abs(viewer.Offset.Y - appliedY) > 0.5)
                return;

            bool postPrev = _restoringModeState;
            _restoringModeState = true;
            try
            {
                viewer.Offset = new Vector(viewer.Offset.X, clampedTarget);
            }
            finally
            {
                _restoringModeState = postPrev;
            }
        }, DispatcherPriority.Loaded);
    }

    private static string ResolveEffectiveThreadDraft(ChatThread thread, ThreadModeState? modeState) =>
        modeState is not null ? modeState.Draft : thread.Draft;

    private void RestoreComposerState(string draft, int selectionStart, int selectionEnd, int caretIndex)
    {
        if (Composer is null)
            return;

        string safeDraft = draft ?? "";
        int clampedStart = ClampSafeUtf16Index(safeDraft, selectionStart);
        int clampedEnd = ClampSafeUtf16Index(safeDraft, selectionEnd);
        int clampedCaret = ClampSafeUtf16Index(safeDraft, caretIndex);

        _loadingDraft = true;
        try
        {
            if (!string.Equals(Composer.Text ?? "", safeDraft, StringComparison.Ordinal))
                Composer.Text = safeDraft;

            if (clampedStart != clampedEnd)
            {
                Composer.SelectionStart = clampedStart;
                Composer.SelectionEnd = clampedEnd;
            }
            else
            {
                Composer.CaretIndex = clampedCaret;
                Composer.SelectionStart = clampedCaret;
                Composer.SelectionEnd = clampedCaret;
            }

            _draftDirty = false;
        }
        finally
        {
            _loadingDraft = false;
        }
    }

    private static int ClampSafeUtf16Index(string text, int index)
    {
        if (index <= 0 || text.Length == 0)
            return 0;
        if (index >= text.Length)
            return text.Length;

        if (char.IsLowSurrogate(text[index]) && char.IsHighSurrogate(text[index - 1]))
            return index - 1;

        return index;
    }

    private void RestoreWorkspaceSelectionsFromModeState(ThreadModeState? modeState)
    {
        _rememberedExplorerSelectionPath = modeState?.SelectedExplorerRelativePath;

        var validAssetIds = new HashSet<string>(_activeProjectAssets.Select(static a => a.Id), StringComparer.Ordinal);
        _selectedTurnAssetIds.Clear();
        if (modeState?.SelectedAssetIds is { Count: > 0 } savedAssets)
        {
            foreach (string id in savedAssets)
            {
                if (validAssetIds.Contains(id))
                    _selectedTurnAssetIds.Add(id);
            }
        }

        RenderSelectedTurnAssetsUi();
        RefreshAssetButtons();

        string? preferAssetId = _selectedTurnAssetIds.FirstOrDefault() ?? _rememberedProjectAssetSelectionId;
        RestoreExplorerAndAssetListSelections(_rememberedExplorerSelectionPath, preferAssetId);
    }

    private void RestoreExplorerAndAssetListSelections(string? explorerRelativePath, string? projectAssetId)
    {
        bool prev = _restoringModeState;
        _restoringModeState = true;
        try
        {
            if (!string.IsNullOrWhiteSpace(explorerRelativePath) && ExplorerList is not null)
            {
                foreach (var obj in ExplorerList.Items)
                {
                    var entry = obj as ExplorerEntry ?? (obj as ListBoxItem)?.Tag as ExplorerEntry;
                    if (entry is not null &&
                        string.Equals(entry.RelativePath, explorerRelativePath, StringComparison.OrdinalIgnoreCase))
                    {
                        ExplorerList.SelectedItem = obj;
                        _rememberedExplorerSelectionPath = entry.RelativePath;
                        break;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(projectAssetId) && ProjectAssetsList is not null)
            {
                foreach (var obj in ProjectAssetsList.Items)
                {
                    if (obj is ListBoxItem { Tag: WorkspaceAsset asset } item &&
                        string.Equals(asset.Id, projectAssetId, StringComparison.Ordinal))
                    {
                        ProjectAssetsList.SelectedItem = item;
                        _rememberedProjectAssetSelectionId = asset.Id;
                        break;
                    }
                }
            }
        }
        finally
        {
            _restoringModeState = prev;
        }

        RefreshExplorerActionButtons();
        RefreshAssetButtons();
    }

    private ThreadModeStateUpdate BuildModeStateUpdateSnapshot(
        string threadId,
        WorkSurfaceMode activeMode,
        string draft,
        int selStart,
        int selEnd,
        int caret,
        double chatScrollY,
        double workScrollY,
        string? selectedTaskId,
        string? selectedStepId,
        IReadOnlyList<string> selectedAssetIds,
        string? explorerRelPath)
    {
        return new ThreadModeStateUpdate(
            ThreadId: threadId,
            ActiveMode: activeMode,
            ProjectId: _activeProject?.Id,
            Draft: draft,
            SelectionStart: Math.Max(0, selStart),
            SelectionEnd: Math.Max(0, selEnd),
            CaretIndex: Math.Max(0, caret),
            ChatScrollOffsetY: double.IsFinite(chatScrollY) && chatScrollY > 0 ? chatScrollY : 0,
            WorkScrollOffsetY: double.IsFinite(workScrollY) && workScrollY > 0 ? workScrollY : 0,
            SelectedTaskId: selectedTaskId ?? "",
            ClearSelectedTaskId: string.IsNullOrWhiteSpace(selectedTaskId),
            SelectedStepId: selectedStepId ?? "",
            ClearSelectedStepId: string.IsNullOrWhiteSpace(selectedStepId),
            SelectedAssetIds: selectedAssetIds,
            SelectedExplorerRelativePath: explorerRelPath ?? "",
            ClearSelectedExplorerRelativePath: string.IsNullOrWhiteSpace(explorerRelPath));
    }

    private void QueueModeAndDraftSave(bool forceModeSnapshot)
    {
        _draftTimer.Stop();
        if (_thread is not { } thread || _store is null)
            return;

        if (_activeSurfaceMode == WorkSurfaceMode.Chat && Transcript is { IsVisible: true })
            _lastKnownChatScrollOffsetY = Math.Max(0, Transcript.Offset.Y);
        else if (_activeSurfaceMode == WorkSurfaceMode.Work && WorkScrollViewer is { IsVisible: true })
            _lastKnownWorkScrollOffsetY = Math.Max(0, WorkScrollViewer.Offset.Y);

        string draft = Composer?.Text ?? "";
        if (!forceModeSnapshot && !_draftDirty && string.Equals(draft, thread.Draft, StringComparison.Ordinal))
            return;

        int selStart = Math.Max(0, Composer?.SelectionStart ?? 0);
        int selEnd = Math.Max(0, Composer?.SelectionEnd ?? 0);
        int caret = Math.Max(0, Composer?.CaretIndex ?? selEnd);
        var modeUpdate = BuildModeStateUpdateSnapshot(
            threadId: thread.Id,
            activeMode: _activeSurfaceMode,
            draft: draft,
            selStart: selStart,
            selEnd: selEnd,
            caret: caret,
            chatScrollY: _lastKnownChatScrollOffsetY,
            workScrollY: _lastKnownWorkScrollOffsetY,
            selectedTaskId: _selectedWorkTask?.Id,
            selectedStepId: _selectedWorkStepId,
            selectedAssetIds: _selectedTurnAssetIds.ToArray(),
            explorerRelPath: SelectedExplorerEntry?.RelativePath ?? _rememberedExplorerSelectionPath);

        _draftDirty = false;
        _thread = thread with { Draft = draft };
        _draftSave = SaveDraftAndModeAsync(_draftSave, thread.Id, draft, modeUpdate);
    }

    private async Task<bool> SaveDraftAndModeAsync(
        Task<bool> previous,
        string threadId,
        string draft,
        ThreadModeStateUpdate modeUpdate)
    {
        await previous;
        try
        {
            await InStorageAsync(() =>
            {
                if (_store is null)
                    return;

                _store.SaveDraft(threadId, draft);
                if (_workspaceStore?.GetThreadBinding(threadId) is not null)
                    _workspaceStore.UpdateThreadDraft(threadId, draft);
                _workCoordinator?.SwitchThreadModeState(modeUpdate, _store, requireKnownThread: false);
            });
            return true;
        }
        catch (Exception)
        {
            if (_thread?.Id == threadId && Composer?.Text == draft)
                _draftDirty = true;
            ShowNotice("Your draft couldn’t be saved. Your text is still in the message editor.", "draft", "write_failed");
            return false;
        }
    }

    private async Task ClearPersistedModeDraftOnSendAsync(string threadId)
    {
        if (_workCoordinator is null || _store is null)
            return;

        _draftTimer.Stop();
        while (!_draftSave.IsCompleted)
            await _draftSave;

        if (_closing || _workCoordinator is null || _store is null)
            return;

        var clearUpdate = new ThreadModeStateUpdate(
            ThreadId: threadId,
            Draft: "",
            SelectionStart: 0,
            SelectionEnd: 0,
            CaretIndex: 0,
            SelectedAssetIds: []);

        try
        {
            await InStorageAsync(() =>
                _workCoordinator.SwitchThreadModeState(clearUpdate, _store, requireKnownThread: false));
        }
        catch (Exception)
        {
        }
    }

    // ==================== Work Surface Hydration & Rendering ====================

    internal async Task RefreshWorkSurfaceAsync(
        string? preferTaskId = null,
        string? preferStepId = null,
        double? preserveScrollOffsetY = null,
        string? preferStagedChangeId = null,
        string? preferCommandRunId = null)
    {
        if (_workCoordinator is null || _workspaceStore is null || WorkSurfaceRoot is null)
            return;

        string? threadId = _thread?.Id;
        bool isProjectless = _activeProject is null;
        string expectedProjectId = _activeProject?.Id ?? WorkspaceStore.GeneralWorkProjectId;

        var snapshot = await InStorageAsync(() =>
        {
            var proj = _activeProject ?? _workspaceStore.EnsureGeneralWorkScopeProject();
            var tasks = isProjectless
                ? (string.IsNullOrWhiteSpace(threadId) ? [] : _workCoordinator.Store.ListWorkTasks(proj.Id, threadId))
                : _workCoordinator.Store.ListWorkTasks(proj.Id);
            WorkTask? chosen = null;
            string effectiveTaskPref = preferTaskId ?? _liveStreamingTaskId ?? _selectedWorkTask?.Id ?? "";
            if (!string.IsNullOrWhiteSpace(effectiveTaskPref))
                chosen = tasks.FirstOrDefault(t => string.Equals(t.Id, effectiveTaskPref, StringComparison.Ordinal));
            chosen ??= tasks.FirstOrDefault(t => !string.IsNullOrWhiteSpace(threadId) && string.Equals(t.ThreadId, threadId, StringComparison.Ordinal));
            chosen ??= tasks.FirstOrDefault();

            if (chosen is not null)
                chosen = _workCoordinator.Store.RequireWorkTask(chosen.Id);

            var grants = _workCoordinator.FileTools.ListGrants(proj.Id);
            IReadOnlyList<WorkStagedChange> staged;
            IReadOnlyList<WorkCommandRun> cmdRuns;
            if (chosen is not null)
            {
                var taskStaged = _workCoordinator.Store.ListWorkStagedChanges(proj.Id, chosen.Id);
                var allStaged = _workCoordinator.Store.ListWorkStagedChanges(proj.Id, taskId: null);
                var seenStaged = new HashSet<string>(taskStaged.Select(static s => s.Id), StringComparer.Ordinal);
                staged = taskStaged.Concat(allStaged.Where(s => seenStaged.Add(s.Id))).ToArray();

                var taskCmds = _workCoordinator.Store.ListWorkCommandRuns(proj.Id, chosen.Id);
                var allCmds = _workCoordinator.Store.ListWorkCommandRuns(proj.Id, taskId: null);
                var seenCmds = new HashSet<string>(taskCmds.Select(static c => c.CommandRunId), StringComparer.Ordinal);
                cmdRuns = taskCmds.Concat(allCmds.Where(c => seenCmds.Add(c.CommandRunId))).ToArray();
            }
            else
            {
                staged = _workCoordinator.Store.ListWorkStagedChanges(proj.Id, taskId: null);
                cmdRuns = _workCoordinator.Store.ListWorkCommandRuns(proj.Id, taskId: null);
            }
            WorkDiffInspection? diffInsp = null;
            string? targetStagedId = preferStagedChangeId ?? _selectedStagedChangeId ?? staged.FirstOrDefault()?.Id;
            if (!string.IsNullOrWhiteSpace(targetStagedId) && staged.Any(s => string.Equals(s.Id, targetStagedId, StringComparison.Ordinal)))
            {
                try
                {
                    diffInsp = _workCoordinator.FileTools.InspectStagedDiff(targetStagedId);
                }
                catch (Exception)
                {
                }
            }

            IReadOnlyList<ChatTurn> streamTurns = [];
            if (!string.IsNullOrWhiteSpace(threadId) && _store is not null)
            {
                try
                {
                    streamTurns = _store.GetTurns(threadId);
                }
                catch (Exception)
                {
                }
            }

            var mergedActivities = new List<WorkActivityItemRecord>();
            var seenActIds = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(threadId))
            {
                foreach (var act in _workCoordinator.Store.ListWorkActivityItems(proj.Id, taskId: null, threadId: threadId))
                {
                    if (seenActIds.Add(act.Id))
                        mergedActivities.Add(act);
                }
            }
            if (chosen is not null)
            {
                foreach (var act in _workCoordinator.Store.ListWorkActivityItems(proj.Id, taskId: chosen.Id))
                {
                    if (seenActIds.Add(act.Id))
                        mergedActivities.Add(act);
                }
            }
            mergedActivities.Sort(static (a, b) =>
            {
                int cmp = a.CreatedUtc.CompareTo(b.CreatedUtc);
                return cmp != 0 ? cmp : a.SequenceOrder.CompareTo(b.SequenceOrder);
            });

            var agentRuns = _workCoordinator.Store.ListWorkAgentRuns(proj.Id);
            var policy = _workCoordinator.Store.GetWorkExecutionPolicy(proj.Id, threadId);
            WorkChangesSummary? changesSummary = null;
            if (!string.IsNullOrWhiteSpace(proj.RootPath))
            {
                try
                {
                    changesSummary = _workCoordinator.FileTools.GetProjectChangesSummary(proj.Id, taskId: null);
                }
                catch (Exception)
                {
                }
            }

            return (
                Tasks: tasks,
                Chosen: chosen,
                Grants: grants,
                Staged: staged,
                CmdRuns: cmdRuns,
                DiffInsp: diffInsp,
                StreamTurns: streamTurns,
                Activities: (IReadOnlyList<WorkActivityItemRecord>)mergedActivities,
                AgentRuns: agentRuns,
                Policy: policy,
                ChangesSummary: changesSummary);
        });

        if (_closing || (_activeProject?.Id ?? WorkspaceStore.GeneralWorkProjectId) != expectedProjectId)
            return;

        _activeProjectTasks = snapshot.Tasks;
        _selectedWorkTask = snapshot.Chosen;
        _activeProjectGrants = snapshot.Grants;
        _activeStagedChanges = snapshot.Staged;
        _activeCommandRuns = snapshot.CmdRuns;
        _workStreamTurns = snapshot.StreamTurns;
        _workStreamActivities = snapshot.Activities;
        _activeProjectAgentRuns = snapshot.AgentRuns;
        _selectedWorkExecutionPolicy = snapshot.Policy;
        _activeChangesSummary = snapshot.ChangesSummary;

        RenderWorkSurfaceOnUi(
            preferStepId: preferStepId ?? _selectedWorkStepId,
            preferStagedId: preferStagedChangeId ?? _selectedStagedChangeId,
            preferCommandId: preferCommandRunId ?? _selectedCommandRunId,
            diffInspection: snapshot.DiffInsp);

        if (preserveScrollOffsetY is { } targetY && targetY > 0 && _activeSurfaceMode == WorkSurfaceMode.Work)
        {
            RestoreScrollViewerOffset(WorkScrollViewer, targetY, isChat: false);
        }

        RefreshControls();
    }

    private void ApplyHydratedWorkTaskToUi(WorkTask hydratedTask, bool selectTask)
    {
        string currentEffProjectId = _activeProject?.Id ?? WorkspaceStore.GeneralWorkProjectId;
        if (_closing || currentEffProjectId != hydratedTask.ProjectId)
            return;

        var list = _activeProjectTasks.ToList();
        int existingIdx = list.FindIndex(t => string.Equals(t.Id, hydratedTask.Id, StringComparison.Ordinal));
        if (existingIdx >= 0)
            list[existingIdx] = hydratedTask;
        else
            list.Insert(0, hydratedTask);

        _activeProjectTasks = list;
        if (selectTask || _selectedWorkTask?.Id == hydratedTask.Id || _selectedWorkTask is null)
        {
            _selectedWorkTask = hydratedTask;
            _activeStagedChanges = hydratedTask.StagedChanges;
            _activeCommandRuns = hydratedTask.CommandRuns;
        }

        RenderWorkSurfaceOnUi(
            preferStepId: _selectedWorkStepId,
            preferStagedId: _selectedStagedChangeId,
            preferCommandId: _selectedCommandRunId,
            diffInspection: null);
        RefreshControls();
    }

    private void RenderWorkSurfaceOnUi(
        string? preferStepId,
        string? preferStagedId,
        string? preferCommandId,
        WorkDiffInspection? diffInspection)
    {
        if (WorkNoProjectBanner is not null)
        {
            WorkNoProjectBanner.IsVisible = false;
        }

        if (_pendingGrantPrompt is { } activePrompt)
        {
            bool projectChanged = activePrompt.ProjectId != _activeProject?.Id;
            bool taskCancelled = !string.IsNullOrWhiteSpace(activePrompt.TaskId) &&
                ((_selectedWorkTask is { Status: WorkTaskStatus.Cancelled } selTask &&
                  string.Equals(selTask.Id, activePrompt.TaskId, StringComparison.Ordinal)) ||
                 _activeProjectTasks.Any(t =>
                     string.Equals(t.Id, activePrompt.TaskId, StringComparison.Ordinal) &&
                     t.Status == WorkTaskStatus.Cancelled));
            bool stepCancelled = !string.IsNullOrWhiteSpace(activePrompt.StepId) &&
                ((_selectedWorkTask?.Steps.Any(s =>
                      string.Equals(s.Id, activePrompt.StepId, StringComparison.Ordinal) &&
                      s.Status == WorkStepStatus.Cancelled) == true) ||
                 _activeProjectTasks.SelectMany(static t => t.Steps).Any(s =>
                     string.Equals(s.Id, activePrompt.StepId, StringComparison.Ordinal) &&
                     s.Status == WorkStepStatus.Cancelled));

            if (projectChanged || taskCancelled || stepCancelled)
                _pendingGrantPrompt = null;
        }

        if (WorkPendingGrantBanner is not null && WorkPendingGrantDetails is not null)
        {
            WorkPendingGrantBanner.IsVisible = _pendingGrantPrompt is not null;
            if (_pendingGrantPrompt is { } prompt)
            {
                WorkPendingGrantDetails.Text =
                    $"Capability: {WorkFormatters.FormatCapability(prompt.Capability)} · Target: {prompt.TargetPath} · Operation ID: {prompt.OperationId}";
            }
        }

        SyncSelectedWorkStepId(_selectedWorkTask, preferStepId);
        RenderTasksPopoverOnUi();
        RenderWorkStagedChangesUi(preferStagedId, diffInspection);
        RenderWorkCommandRunsUi(preferCommandId);
        RenderWorkHistoryAndApprovalsUi(_selectedWorkTask);
        RenderUnifiedWorkStreamOnUi();
        RenderWorkChangesPanelOnUi(_activeChangesSummary);
        RenderTerminalAndAttentionOnUi();
        RenderAgentsPanelOnUi();

        if (WorkspaceInspectorPane?.IsVisible == true)
        {
            string activeDockTab = GetActiveInspectorTabTag();
            if (activeDockTab == "files")
                _ = RefreshWorkTreePanelAsync();
            else if (activeDockTab == "changes")
                _ = RefreshWorkDiffPanelAsync();
        }
    }

    private void SyncSelectedWorkStepId(WorkTask? task, string? preferStepId)
    {
        var steps = task?.Steps ?? [];
        if (steps.Count == 0)
        {
            _selectedWorkStepId = null;
            return;
        }

        if (!string.IsNullOrWhiteSpace(preferStepId) &&
            steps.Any(s => string.Equals(s.Id, preferStepId, StringComparison.Ordinal)))
        {
            _selectedWorkStepId = preferStepId;
            return;
        }

        if (!string.IsNullOrWhiteSpace(_selectedWorkStepId) &&
            steps.Any(s => string.Equals(s.Id, _selectedWorkStepId, StringComparison.Ordinal)))
        {
            return;
        }

        _selectedWorkStepId = steps[0].Id;
    }

    private WorkStep? GetSelectedWorkStep()
    {
        if (_selectedWorkTask is not { Steps.Count: > 0 } task)
            return null;

        if (!string.IsNullOrWhiteSpace(_selectedWorkStepId))
        {
            var matched = task.Steps.FirstOrDefault(s => string.Equals(s.Id, _selectedWorkStepId, StringComparison.Ordinal));
            if (matched is not null)
                return matched;
        }

        return task.Steps[0];
    }

    internal void SelectWorkStepInUi(string? stepId)
    {
        SyncSelectedWorkStepId(_selectedWorkTask, stepId);
        RefreshControls();
        if (_ready)
            QueueModeAndDraftSave(forceModeSnapshot: true);
    }

    internal void SelectWorkStepIndexInUi(int index)
    {
        if (_selectedWorkTask is not { Steps.Count: > 0 } task || index < 0 || index >= task.Steps.Count)
            return;

        SelectWorkStepInUi(task.Steps[index].Id);
    }

    private bool IsWorkTaskActivelyRunning(WorkTask task) =>
        task.Status == WorkTaskStatus.Running ||
        (!string.IsNullOrWhiteSpace(_liveStreamingTaskId) && string.Equals(_liveStreamingTaskId, task.Id, StringComparison.Ordinal)) ||
        (!string.IsNullOrWhiteSpace(_activeWorkOp?.TaskId) && string.Equals(_activeWorkOp!.TaskId, task.Id, StringComparison.Ordinal));

    private void TasksPopoverFlyoutOpened(object? sender, EventArgs e) =>
        RenderTasksPopoverOnUi();

    private void RenderTasksPopoverOnUi()
    {
        if (TasksPopoverButton is null || TasksPopoverListPanel is null)
            return;

        bool isWork = _activeSurfaceMode == WorkSurfaceMode.Work;
        TasksPopoverButton.IsVisible = isWork;
        int totalCount = _activeProjectTasks.Count;
        int runningCount = _activeProjectTasks.Count(IsWorkTaskActivelyRunning);

        TasksPopoverButton.Content = totalCount == 0
            ? "Tasks"
            : runningCount > 0
                ? $"● Tasks · Running ({totalCount})"
                : $"Tasks · {totalCount}";
        TasksPopoverButton.Foreground = Palette(runningCount > 0 ? "AccentRose" : "Ink");
        TasksPopoverButton.FontWeight = runningCount > 0 ? FontWeight.SemiBold : FontWeight.Normal;

        TasksPopoverListPanel.Children.Clear();
        if (totalCount == 0)
        {
            TasksPopoverListPanel.Children.Add(new TextBlock
            {
                Text = _activeProject is null
                    ? "Select a project workspace to track Work tasks."
                    : "No running or past Work tasks yet. Send a Work prompt to start a task.",
                FontSize = 12,
                Foreground = Palette("SecondaryInk"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8, 6)
            });
            return;
        }

        foreach (var task in _activeProjectTasks
            .OrderByDescending(IsWorkTaskActivelyRunning)
            .ThenByDescending(static t => t.UpdatedUtc))
        {
            bool isRunning = IsWorkTaskActivelyRunning(task);
            bool isSelected = _selectedWorkTask is not null && string.Equals(_selectedWorkTask.Id, task.Id, StringComparison.Ordinal);
            string statusLabel = isRunning
                ? "Running"
                : task.Status switch
                {
                    WorkTaskStatus.AwaitingApproval => "Awaiting approval",
                    WorkTaskStatus.Completed => "Completed",
                    WorkTaskStatus.Paused => "Paused",
                    WorkTaskStatus.Interrupted => "Interrupted",
                    WorkTaskStatus.Cancelled => "Cancelled",
                    WorkTaskStatus.Failed => "Failed",
                    _ => "Pending"
                };

            var badges = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            badges.Children.Add(WorkspaceDialogs.CreateBadge(
                statusLabel,
                highlight: isRunning || task.Status is WorkTaskStatus.AwaitingApproval or WorkTaskStatus.Failed or WorkTaskStatus.Interrupted));
            if (task.Steps.Count > 0)
            {
                int doneSteps = task.Steps.Count(static s => s.Status == WorkStepStatus.Completed);
                badges.Children.Add(WorkspaceDialogs.CreateBadge($"{doneSteps}/{task.Steps.Count} steps"));
            }

            var textStack = new StackPanel { Spacing = 3 };
            textStack.Children.Add(new TextBlock
            {
                Text = isSelected ? $"● {task.Title}" : task.Title,
                FontSize = 12,
                FontWeight = isSelected || isRunning ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = Palette("Ink"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            textStack.Children.Add(badges);

            string capturedTaskId = task.Id;
            var selectBtn = new Button
            {
                Tag = "task-select:" + capturedTaskId,
                Content = textStack,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(9, 6),
                Background = isSelected ? Palette("Blossom") : Brushes.Transparent
            };
            selectBtn.Classes.Add("quiet");
            AutomationProperties.SetName(selectBtn, $"Select task {task.Title} ({statusLabel})");
            selectBtn.Click += (_, _) => StartAction(async () =>
            {
                TasksPopoverFlyout?.Hide();
                await SelectWorkTaskFromPopoverAsync(capturedTaskId);
            });

            if (isRunning)
            {
                var rowGrid = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    ColumnSpacing = 6
                };
                rowGrid.Children.Add(selectBtn);

                var stopBtn = new Button
                {
                    Tag = "task-stop:" + capturedTaskId,
                    Content = "Stop",
                    FontSize = 11,
                    MinHeight = 26,
                    Padding = new Thickness(8, 3),
                    VerticalAlignment = VerticalAlignment.Center
                };
                stopBtn.Classes.Add("quiet");
                AutomationProperties.SetName(stopBtn, $"Stop running task {task.Title}");
                stopBtn.Click += (_, _) => _ = StopWorkTaskByIdAsync(capturedTaskId);
                Grid.SetColumn(stopBtn, 1);
                rowGrid.Children.Add(stopBtn);
                TasksPopoverListPanel.Children.Add(rowGrid);
            }
            else
            {
                TasksPopoverListPanel.Children.Add(selectBtn);
            }
        }
    }

    internal async Task<WorkTask?> SelectWorkTaskFromPopoverAsync(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId) || _closing)
            return _selectedWorkTask;

        await RefreshWorkSurfaceAsync(preferTaskId: taskId);
        if (_ready)
            QueueModeAndDraftSave(forceModeSnapshot: true);
        return _selectedWorkTask;
    }

    internal async Task<WorkCancelResult?> StopWorkTaskByIdAsync(string taskId)
    {
        if (_workCoordinator is not { } coord || string.IsNullOrWhiteSpace(taskId))
            return null;

        try
        {
            if (_pendingGrantPrompt is { } prompt &&
                string.Equals(prompt.TaskId, taskId, StringComparison.Ordinal))
            {
                _pendingGrantPrompt = null;
            }

            if (_stream is { } liveStream &&
                (string.Equals(_liveStreamingTaskId, taskId, StringComparison.Ordinal) ||
                 string.Equals(_selectedWorkTask?.Id, taskId, StringComparison.Ordinal)))
            {
                liveStream.Cancel.Cancel();
            }

            var cancelResult = await Task.Run(() => coord.CancelTaskAsync(taskId));

            if (_activeWorkOp is { } activeOp &&
                string.Equals(activeOp.TaskId, taskId, StringComparison.Ordinal))
            {
                activeOp.TryCancel();
                try
                {
                    await activeOp.Completion;
                }
                catch (Exception)
                {
                }
            }

            if (!_closing)
            {
                await RefreshWorkSurfaceAsync(preferTaskId: _selectedWorkTask?.Id ?? taskId);
                RefreshControls();
            }

            return cancelResult;
        }
        catch (WorkspaceException ex)
        {
            if (!_closing)
            {
                ShowNotice(ex.Message, "work_cancel", ex.ErrorCode);
                await RefreshWorkSurfaceAsync(preferTaskId: _selectedWorkTask?.Id ?? taskId);
                RefreshControls();
            }
            return null;
        }
    }

    private WorkStagedChange? GetSelectedStagedChange() =>
        (WorkStagedChangesPicker?.SelectedItem as ComboBoxItem)?.Tag as WorkStagedChange;

    private void RenderWorkStagedChangesUi(string? preferStagedId, WorkDiffInspection? preloadedInspection)
    {
        if (WorkStagedChangesPicker is null || WorkSelectedDiffPanel is null ||
            WorkDiffMetaLabel is null || WorkDiffViewer is null)
        {
            return;
        }

        _updatingWorkPickers = true;
        WorkStagedChange? chosen = null;
        try
        {
            WorkStagedChangesPicker.Items.Clear();
            ComboBoxItem? toSelect = null;
            foreach (var sc in _activeStagedChanges)
            {
                string label = $"{sc.RelativePath} · [{WorkFormatters.FormatStagedChangeStatus(sc.Status)}] · op {sc.OperationId[..Math.Min(8, sc.OperationId.Length)]}";
                var item = PickerItem(label, sc);
                WorkStagedChangesPicker.Items.Add(item);
                if (!string.IsNullOrWhiteSpace(preferStagedId) && string.Equals(sc.Id, preferStagedId, StringComparison.Ordinal))
                    toSelect = item;
            }

            if (toSelect is null && WorkStagedChangesPicker.Items.Count > 0)
                toSelect = WorkStagedChangesPicker.Items[0] as ComboBoxItem;

            WorkStagedChangesPicker.SelectedItem = toSelect;
            chosen = toSelect?.Tag as WorkStagedChange;
            _selectedStagedChangeId = chosen?.Id;
        }
        finally
        {
            _updatingWorkPickers = false;
        }

        if (chosen is null)
        {
            WorkSelectedDiffPanel.IsVisible = false;
            WorkDiffMetaLabel.Text = "";
            WorkDiffViewer.IsVisible = false;
            WorkDiffViewer.Text = "";
            return;
        }

        WorkSelectedDiffPanel.IsVisible = true;
        string srcDesc = chosen.SourceExists
            ? $"source sha {chosen.SourceSha256?[..Math.Min(12, chosen.SourceSha256.Length)]}" +
              (chosen.SourceRevisionNumber is { } rn ? $" (v{rn})" : "")
            : "new file";
        string conflictTag = preloadedInspection is { StagedChange.Id: var inspId, LiveMatchesSource: false } &&
                             string.Equals(inspId, chosen.Id, StringComparison.Ordinal) &&
                             chosen.Status == WorkStagedChangeStatus.Staged
            ? " · WARNING: live workspace file diverged from source revision"
            : "";
        string commitTag = chosen.CommittedRevisionNumber is { } crn ? $" · committed v{crn}" : "";
        WorkDiffMetaLabel.Text =
            $"{chosen.RelativePath} · status: {WorkFormatters.FormatStagedChangeStatus(chosen.Status)} · {srcDesc}{commitTag}{conflictTag}";
        WorkDiffViewer.Text = chosen.DiffText;
        bool otherDiffVisible = DiffUnifiedViewer?.IsVisible == true ||
                                DiffDocumentViewer?.IsVisible == true ||
                                DiffSideBySideContainer?.IsVisible == true ||
                                DiffBinaryFallbackPanel?.IsVisible == true;
        WorkDiffViewer.IsVisible = !otherDiffVisible;
    }

    private WorkCommandRun? GetSelectedCommandRun() =>
        (WorkCommandRunsPicker?.SelectedItem as ComboBoxItem)?.Tag as WorkCommandRun;

    private void RenderWorkCommandRunsUi(string? preferCommandId)
    {
        if (WorkCommandRunsPicker is null || WorkSelectedCommandPanel is null ||
            WorkCommandDisplayLabel is null || WorkCommandPreviewMetaLabel is null ||
            WorkCommandOutputViewer is null || StopRunningCommandButton is null)
        {
            return;
        }

        _updatingWorkPickers = true;
        WorkCommandRun? chosen = null;
        try
        {
            WorkCommandRunsPicker.Items.Clear();
            ComboBoxItem? toSelect = null;
            foreach (var run in _activeCommandRuns)
            {
                string label = $"{run.CommandDisplay} · [{WorkFormatters.FormatCommandStatus(run.Status)}]";
                var item = PickerItem(label, run);
                WorkCommandRunsPicker.Items.Add(item);
                if (!string.IsNullOrWhiteSpace(preferCommandId) && string.Equals(run.CommandRunId, preferCommandId, StringComparison.Ordinal))
                    toSelect = item;
            }

            if (toSelect is null && WorkCommandRunsPicker.Items.Count > 0)
                toSelect = WorkCommandRunsPicker.Items[0] as ComboBoxItem;

            WorkCommandRunsPicker.SelectedItem = toSelect;
            chosen = toSelect?.Tag as WorkCommandRun;
            _selectedCommandRunId = chosen?.CommandRunId;
        }
        finally
        {
            _updatingWorkPickers = false;
        }

        if (chosen is null)
        {
            WorkSelectedCommandPanel.IsVisible = false;
            WorkCommandDisplayLabel.Text = "";
            WorkCommandPreviewMetaLabel.Text = "";
            if (TerminalPidExitLabel is not null) TerminalPidExitLabel.Text = "";
            if (TerminalTruncationBanner is not null) TerminalTruncationBanner.IsVisible = false;
            WorkCommandOutputViewer.IsVisible = false;
            WorkCommandOutputViewer.Text = "";
            return;
        }

        WorkSelectedCommandPanel.IsVisible = true;
        WorkCommandDisplayLabel.Text = chosen.CommandDisplay;
        var liveSnap = _workCoordinator?.CommandRunner.GetLiveCommandSnapshot(chosen.CommandRunId)
                       ?? _m8AutomationRuntime?.PowerShellRunner.GetLiveSnapshot(chosen.CommandRunId);
        int? effectivePid = liveSnap?.Pid ?? chosen.Pid;
        int? effectiveExit = liveSnap?.ExitCode ?? chosen.ExitCode;
        bool effectiveTruncated = (liveSnap?.OutputTruncated ?? false) || chosen.OutputTruncated;

        if (TerminalPidExitLabel is not null)
        {
            string pStr = effectivePid is { } pv ? $" · PID {pv.ToString(CultureInfo.InvariantCulture)}" : "";
            string eStr = effectiveExit is { } ev ? $" · Exit {ev.ToString(CultureInfo.InvariantCulture)}" : "";
            TerminalPidExitLabel.Text = $"Status: {WorkFormatters.FormatCommandStatus(liveSnap?.Status ?? chosen.Status)}{pStr}{eStr}";
        }
        if (TerminalTruncationBanner is not null)
            TerminalTruncationBanner.IsVisible = effectiveTruncated;

        string pidTag = effectivePid is { } pid ? $" · pid: {pid}" : "";
        string exitTag = effectiveExit is { } ec ? $" · exit: {ec}" : "";
        string truncTag = effectiveTruncated ? " · output truncated to limit" : "";
        WorkCommandPreviewMetaLabel.Text =
            $"Working directory: {chosen.WorkingDirectory}\n" +
            $"Expected effects: {chosen.ExpectedEffects}\n" +
            $"Limits: timeout {chosen.TimeoutMs} ms · max output {ChatAttachmentValidator.FormatSize(chosen.MaxOutputBytes)} · " +
            $"status: {WorkFormatters.FormatCommandStatus(chosen.Status)} · runs: {chosen.ExecutionCount}{pidTag}{exitTag}{truncTag}";

        bool hasOutput = !string.IsNullOrEmpty(chosen.Stdout) || !string.IsNullOrEmpty(chosen.Stderr);
        WorkCommandOutputViewer.IsVisible = hasOutput || chosen.Status != WorkCommandStatus.Previewed;
        if (WorkCommandOutputViewer.IsVisible)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(chosen.Stdout))
                sb.AppendLine(chosen.Stdout.TrimEnd());
            if (!string.IsNullOrEmpty(chosen.Stderr))
            {
                if (sb.Length > 0)
                    sb.AppendLine("--- stderr ---");
                sb.AppendLine(chosen.Stderr.TrimEnd());
            }
            if (sb.Length == 0)
                sb.Append($"(No stdout/stderr · status: {WorkFormatters.FormatCommandStatus(chosen.Status)})");
            WorkCommandOutputViewer.Text = sb.ToString();
        }
    }

    private void RenderWorkHistoryAndApprovalsUi(WorkTask? task)
    {
        if (WorkApprovalsPanel is null || WorkJournalEventsPanel is null ||
            WorkHistoryEmptyLabel is null || WorkHistoryCountLabel is null)
        {
            return;
        }

        // R2.2 (m5-stream-chronology-grouping): All pending approvals render inline at their chronological
        // stream position inside WorkStreamItemsPanel (and in Activity's attention queue). Keep top panel hidden.
        WorkApprovalsPanel.Children.Clear();
        WorkApprovalsPanel.IsVisible = false;
        WorkJournalEventsPanel.Children.Clear();

        var approvals = task?.Approvals ?? [];
        var events = task?.History ?? [];
        WorkHistoryCountLabel.Text = approvals.Count + events.Count > 0
            ? $"{approvals.Count} approval(s) · {events.Count} event(s)"
            : "";
        WorkHistoryEmptyLabel.IsVisible = approvals.Count == 0 && events.Count == 0;

        foreach (var ev in events)
        {
            var header = new WrapPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(WorkspaceDialogs.CreateBadge(ev.EventKind));
            header.Children.Add(WorkspaceDialogs.CreateBadge(
                ev.Status,
                highlight: ev.Status is "failed" or "permission_denied" or "concurrent_modification" or "awaiting_approval"));
            if (!string.IsNullOrWhiteSpace(ev.OperationId))
                header.Children.Add(WorkspaceDialogs.CreateBadge($"op: {ev.OperationId[..Math.Min(10, ev.OperationId.Length)]}"));

            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(header);
            stack.Children.Add(new SelectableTextBlock
            {
                Text = ev.Summary,
                FontSize = 11,
                Foreground = Palette("Ink"),
                TextWrapping = TextWrapping.Wrap
            });

            WorkJournalEventsPanel.Children.Add(new Border
            {
                Background = Palette("Paper"),
                BorderBrush = Palette("Rule"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 6),
                Child = stack
            });
        }
    }

    private void RefreshWorkControls(bool available, bool threadAvailable, bool streaming)
    {
        if (ChatModeButton is null || WorkModeButton is null)
            return;

        bool workOpRunning = _activeWorkOp is not null;
        var task = _selectedWorkTask;

        ChatModeButton.IsEnabled = threadAvailable;
        WorkModeButton.IsEnabled = threadAvailable;
        SyncModeToggleUi();

        if (TasksPopoverButton is not null)
        {
            TasksPopoverButton.IsVisible = _activeSurfaceMode == WorkSurfaceMode.Work;
            TasksPopoverButton.IsEnabled = !_closing && threadAvailable;
            RenderTasksPopoverOnUi();
        }

        var chosenStaged = GetSelectedStagedChange();
        bool stagedTaskActive = chosenStaged is not null &&
            (task is null || !string.Equals(chosenStaged.TaskId, task.Id, StringComparison.Ordinal) || task.Status != WorkTaskStatus.Cancelled);
        if (CommitStagedChangeButton is not null)
            CommitStagedChangeButton.IsEnabled = available && !workOpRunning && chosenStaged is { Status: WorkStagedChangeStatus.Staged } && stagedTaskActive;
        if (DenyStagedChangeButton is not null)
            DenyStagedChangeButton.IsEnabled = available && !workOpRunning && chosenStaged is { Status: WorkStagedChangeStatus.Staged } && stagedTaskActive;
        if (UndoCommittedChangeButton is not null)
            UndoCommittedChangeButton.IsEnabled = available && !workOpRunning && chosenStaged is { Status: WorkStagedChangeStatus.Committed };

        var chosenCmd = GetSelectedCommandRun();
        bool cmdTaskActive = chosenCmd is not null &&
            (task is null || !string.Equals(chosenCmd.TaskId, task.Id, StringComparison.Ordinal) || task.Status != WorkTaskStatus.Cancelled);
        bool cmdIsRunning = chosenCmd is { Status: WorkCommandStatus.Running } ||
                            (_activeWorkOp?.CommandRunId is { } activeCid && chosenCmd?.CommandRunId == activeCid);
        if (RunPreviewedCommandButton is not null)
        {
            RunPreviewedCommandButton.IsVisible = !cmdIsRunning;
            RunPreviewedCommandButton.IsEnabled = available && !workOpRunning && chosenCmd is { Status: WorkCommandStatus.Previewed or WorkCommandStatus.Interrupted } && cmdTaskActive;
        }
        if (StopRunningCommandButton is not null)
        {
            StopRunningCommandButton.IsVisible = cmdIsRunning;
            StopRunningCommandButton.IsEnabled = cmdIsRunning && !_closing;
        }

        _ = streaming;
    }

    private bool CancelActiveWorkExecutionFromEscape()
    {
        if (_activeWorkOp is not null)
        {
            _ = StopSelectedWorkTaskOrCommandsAsync();
            return true;
        }

        if (_activeSurfaceMode == WorkSurfaceMode.Work && _selectedWorkTask is { Status: WorkTaskStatus.Running })
        {
            _ = StopSelectedWorkTaskOrCommandsAsync();
            return true;
        }

        return false;
    }

    // ==================== Work Task & Step Actions (m5-plan, m5-journal, m5-resume, m5-cancel) ====================

    private void WorkConfigureProjectClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (_activeProject is null)
            await EnsureActiveProjectForInspectorActionAsync();
        else if (EditProjectButton is not null)
            EditProjectClicked(sender, e);
    });

    internal async Task<WorkTask> CreateWorkTaskInUiAsync(
        string title,
        bool bindToCurrentThread = true,
        IReadOnlyList<WorkStepDraft>? initialSteps = null)
    {
        var proj = _activeProject ?? throw new WorkspaceValidationException("project_not_found", "Select an active project first.");
        string? threadId = bindToCurrentThread ? _thread?.Id : null;
        var created = await InStorageAsync(() =>
            _workCoordinator!.Store.CreateWorkTask(proj.Id, threadId, title, initialSteps));

        await RefreshWorkSurfaceAsync(preferTaskId: created.Id, preferStepId: created.Steps.FirstOrDefault()?.Id);
        QueueModeAndDraftSave(forceModeSnapshot: true);
        return _selectedWorkTask ?? created;
    }

    internal async Task<WorkStep> AddWorkStepInUiAsync(string taskId, WorkStepDraft draft)
    {
        var (step, _) = await InStorageAsync(() =>
            _workCoordinator!.Store.AddWorkStep(taskId, draft));
        await RefreshWorkSurfaceAsync(preferTaskId: taskId, preferStepId: step.Id);
        QueueModeAndDraftSave(forceModeSnapshot: true);
        return step;
    }

    internal async Task<WorkStep> UpdateWorkStepInUiAsync(
        string stepId,
        string? title = null,
        string? description = null,
        string? targetPath = null,
        bool clearTargetPath = false,
        WorkStepKind? kind = null,
        string? argumentsJson = null)
    {
        var (step, task) = await InStorageAsync(() =>
            _workCoordinator!.Store.UpdateWorkStep(stepId, title, description, targetPath, clearTargetPath, kind, argumentsJson));
        await RefreshWorkSurfaceAsync(preferTaskId: task.Id, preferStepId: step.Id);
        return step;
    }

    internal async Task<IReadOnlyList<WorkStep>> MoveSelectedWorkStepAsync(int delta)
    {
        if (_selectedWorkTask is not { } task || GetSelectedWorkStep() is not { } selected)
            return [];

        var ids = task.Steps.Select(static s => s.Id).ToList();
        int idx = ids.FindIndex(id => string.Equals(id, selected.Id, StringComparison.Ordinal));
        int targetIdx = idx + delta;
        if (idx < 0 || targetIdx < 0 || targetIdx >= ids.Count)
            return task.Steps;

        (ids[idx], ids[targetIdx]) = (ids[targetIdx], ids[idx]);
        var (reordered, _) = await InStorageAsync(() =>
            _workCoordinator!.Store.ReorderWorkSteps(task.Id, ids));
        await RefreshWorkSurfaceAsync(preferTaskId: task.Id, preferStepId: selected.Id);
        return reordered;
    }

    internal async Task<WorkTask> RemoveWorkStepInUiAsync(string stepId)
    {
        var updatedTask = await InStorageAsync(() =>
            _workCoordinator!.Store.RemoveWorkStep(stepId));
        await RefreshWorkSurfaceAsync(preferTaskId: updatedTask.Id);
        QueueModeAndDraftSave(forceModeSnapshot: true);
        return updatedTask;
    }

    internal async Task<WorkTask?> PauseSelectedWorkTaskAsync()
    {
        if (_selectedWorkTask is not { } task || _workCoordinator is null)
            return null;

        try
        {
            var paused = await InStorageAsync(() => _workCoordinator.PauseTask(task.Id));
            await RefreshWorkSurfaceAsync(preferTaskId: paused.Id);
            return paused;
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "work_pause", ex.ErrorCode);
            return null;
        }
    }

    internal async Task<WorkReconciliationReport?> ReconcileSelectedWorkTaskAsync()
    {
        if (_selectedWorkTask is not { } task || _workCoordinator is null)
            return null;

        try
        {
            var report = await InStorageAsync(() => _workCoordinator.ReconcileTask(task.Id));
            await LoadActiveProjectAssetsAsync();
            InvalidateCommittedTaskPreviewPaths(report.Task);
            if (WorkspaceInspectorPane?.IsVisible == true)
                await RefreshExplorerAsync();
            await RefreshWorkSurfaceAsync(preferTaskId: report.TaskId);
            ShowNotice(
                $"Reconciled task: {report.AlreadyCompletedStepIds.Count} already completed, {report.ReconciledFromDiskStepIds.Count} recovered from disk, {report.PendingRetryStepIds.Count} pending retry.",
                "work_reconcile",
                "ok");
            return report;
        }
        catch (WorkspaceException ex)
        {
            if (!_closing)
            {
                ShowNotice(ex.Message, "work_reconcile", ex.ErrorCode);
                await RefreshWorkSurfaceAsync(preferTaskId: task.Id);
            }
            return null;
        }
    }

    internal async Task<WorkResumeResult?> ResumeSelectedWorkTaskAsync()
    {
        if (_selectedWorkTask is not { } task || _workCoordinator is null || _activeWorkOp is not null)
            return null;

        var op = new ActiveWorkOperation(task.Id, null);
        _activeWorkOp = op;
        RefreshControls();

        var tcs = new TaskCompletionSource<WorkResumeResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        op.Completion = tcs.Task;
        WorkResumeResult? outcome = null;

        try
        {
            var result = await Task.Run(() => _workCoordinator.ResumeTaskAsync(task.Id, op.Cancel.Token));
            outcome = result;

            if (!_closing)
            {
                await LoadActiveProjectAssetsAsync();
                InvalidateCommittedTaskPreviewPaths(result.Task);
                if (WorkspaceInspectorPane?.IsVisible == true)
                    await RefreshExplorerAsync();

                if (result.HaltedStepId is { } haltedId &&
                    result.Task.Steps.FirstOrDefault(s => string.Equals(s.Id, haltedId, StringComparison.Ordinal)) is
                        { Status: WorkStepStatus.AwaitingApproval } haltedStep &&
                    _activeProject is { } proj)
                {
                    WorkCapability neededCap = haltedStep.Kind switch
                    {
                        WorkStepKind.Read => WorkCapability.Read,
                        WorkStepKind.Search => WorkCapability.Search,
                        WorkStepKind.Write => WorkCapability.Write,
                        _ => WorkCapability.Command
                    };
                    _pendingGrantPrompt = new PendingUiGrantPrompt(
                        ProjectId: proj.Id,
                        Capability: neededCap,
                        TargetPath: string.IsNullOrWhiteSpace(haltedStep.TargetPath) ? "." : haltedStep.TargetPath,
                        OperationId: haltedStep.OperationId,
                        TaskId: result.Task.Id,
                        StepId: haltedStep.Id,
                        RetryAfterAllow: () => ResumeSelectedWorkTaskAsync());
                }

                await RefreshWorkSurfaceAsync(preferTaskId: result.Task.Id, preferStepId: result.HaltedStepId);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            if (!_closing)
                await RefreshWorkSurfaceAsync(preferTaskId: task.Id);
            return null;
        }
        catch (WorkspaceException ex)
        {
            if (!_closing)
            {
                ShowNotice(ex.Message, "work_resume", ex.ErrorCode);
                await RefreshWorkSurfaceAsync(preferTaskId: task.Id);
            }
            return null;
        }
        finally
        {
            if (ReferenceEquals(_activeWorkOp, op))
                _activeWorkOp = null;
            op.DisposeCancel();
            if (!_closing)
                RefreshControls();
            tcs.TrySetResult(outcome);
        }
    }

    internal async Task<WorkCancelResult?> StopSelectedWorkTaskOrCommandsAsync()
    {
        if (_workCoordinator is not { } coord)
            return null;

        if (_stream is { } liveStream && _activeSurfaceMode == WorkSurfaceMode.Work)
        {
            liveStream.Cancel.Cancel();
        }

        var activeOp = _activeWorkOp;
        string? taskId = _selectedWorkTask?.Id ?? activeOp?.TaskId;
        string? cmdId = activeOp?.CommandRunId ?? GetSelectedCommandRun()?.CommandRunId;

        try
        {
            WorkCancelResult? cancelResult = null;
            if (!string.IsNullOrWhiteSpace(taskId))
            {
                if (_pendingGrantPrompt is { } prompt &&
                    string.Equals(prompt.TaskId, taskId, StringComparison.Ordinal))
                {
                    _pendingGrantPrompt = null;
                }

                cancelResult = await Task.Run(() => coord.CancelTaskAsync(taskId));
            }

            if (!string.IsNullOrWhiteSpace(cmdId) &&
                (string.IsNullOrWhiteSpace(taskId) || !string.Equals(activeOp?.TaskId, taskId, StringComparison.Ordinal)))
            {
                await Task.Run(() => coord.CommandRunner.CancelAsync(cmdId));
            }

            if (activeOp is not null)
            {
                activeOp.TryCancel();
                try
                {
                    await activeOp.Completion;
                }
                catch (Exception)
                {
                }
            }

            if (!_closing)
            {
                await RefreshWorkSurfaceAsync(preferTaskId: taskId, preferCommandRunId: cmdId);
                RefreshControls();
            }

            return cancelResult;
        }
        catch (WorkspaceException ex)
        {
            if (!_closing)
            {
                ShowNotice(ex.Message, "work_cancel", ex.ErrorCode);
                await RefreshWorkSurfaceAsync(preferTaskId: taskId, preferCommandRunId: cmdId);
                RefreshControls();
            }
            return null;
        }
    }

    internal (string? TaskId, string? StepId) GetEditableSelectedTaskAndStepIds()
    {
        string? taskId = _selectedWorkTask is { Status: not WorkTaskStatus.Cancelled } activeTask
            ? activeTask.Id
            : null;
        string? stepId = taskId is not null &&
            GetSelectedWorkStep() is { Status: not (WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled) } editableStep
            ? editableStep.Id
            : null;
        return (taskId, stepId);
    }

    // ==================== Scoped Read, Search & Permission Grants (m5-reads, m5-grants) ====================

    private void GrantAllowOnceClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        try
        {
            await ResolvePendingGrantBannerAsync(WorkGrantScopeKind.Once, WorkGrantDecision.Allow);
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "work_grant", ex.ErrorCode);
            await RefreshWorkSurfaceAsync(preferTaskId: _selectedWorkTask?.Id, preferStepId: _selectedWorkStepId);
        }
    });

    private void GrantAllowProjectClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        try
        {
            await ResolvePendingGrantBannerAsync(WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow);
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "work_grant", ex.ErrorCode);
            await RefreshWorkSurfaceAsync(preferTaskId: _selectedWorkTask?.Id, preferStepId: _selectedWorkStepId);
        }
    });

    private void GrantDenyClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        try
        {
            await ResolvePendingGrantBannerAsync(WorkGrantScopeKind.Once, WorkGrantDecision.Deny);
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "work_grant", ex.ErrorCode);
            await RefreshWorkSurfaceAsync(preferTaskId: _selectedWorkTask?.Id, preferStepId: _selectedWorkStepId);
        }
    });

    internal async Task<WorkGrantRecord?> ResolvePendingGrantBannerAsync(
        WorkGrantScopeKind scopeKind,
        WorkGrantDecision decision)
    {
        if (_pendingGrantPrompt is not { } prompt || _activeProject?.Id != prompt.ProjectId)
            return null;

        _pendingGrantPrompt = null;
        string scopePath = scopeKind == WorkGrantScopeKind.ProjectScope ? "." : prompt.TargetPath;
        var recorded = await RecordWorkGrantInUiAsync(
            capability: prompt.Capability,
            scopeKind: scopeKind,
            decision: decision,
            scopePath: scopePath,
            operationId: prompt.OperationId,
            taskId: prompt.TaskId,
            stepId: prompt.StepId,
            reason: decision == WorkGrantDecision.Allow ? "Approved in Work surface" : "Denied in Work surface");

        if (decision == WorkGrantDecision.Allow && prompt.RetryAfterAllow is not null)
        {
            await prompt.RetryAfterAllow();
        }

        return recorded;
    }

    internal async Task<WorkGrantRecord> RecordWorkGrantInUiAsync(
        WorkCapability capability,
        WorkGrantScopeKind scopeKind,
        WorkGrantDecision decision,
        string? scopePath = ".",
        string? operationId = null,
        string? taskId = null,
        string? stepId = null,
        string? reason = null)
    {
        var proj = _activeProject ?? throw new WorkspaceValidationException("project_not_found", "Select an active project first.");
        var grant = await InStorageAsync(() =>
            _workCoordinator!.FileTools.RecordGrant(
                projectId: proj.Id,
                capability: capability,
                scopeKind: scopeKind,
                decision: decision,
                scopePath: scopePath,
                operationId: operationId,
                taskId: taskId,
                stepId: stepId,
                reason: reason));

        await RefreshWorkSurfaceAsync(preferTaskId: taskId ?? _selectedWorkTask?.Id, preferStepId: stepId ?? _selectedWorkStepId);
        return grant;
    }

    internal async Task<WorkGrantRecord> RevokeWorkGrantInUiAsync(string grantId)
    {
        var revoked = await InStorageAsync(() => _workCoordinator!.FileTools.RevokeGrant(grantId));
        await RefreshWorkSurfaceAsync();
        return revoked;
    }

    internal async Task<WorkReadResult?> ExecuteWorkReadInUiAsync(
        string path,
        string mode = "file",
        string? taskId = null,
        string? stepId = null,
        string? operationId = null,
        bool throwOnError = false)
    {
        if (_activeProject is not { } proj || _workCoordinator is null)
            return null;

        string effectiveOpId = string.IsNullOrWhiteSpace(operationId)
            ? "op-read-" + Guid.NewGuid().ToString("N")[..12]
            : operationId.Trim();

        try
        {
            var res = await InStorageAsync(() =>
                _workCoordinator.FileTools.ReadProjectPath(
                    projectId: proj.Id,
                    path: path,
                    mode: mode,
                    taskId: taskId,
                    stepId: stepId,
                    operationId: effectiveOpId));

            _pendingGrantPrompt = null;
            ClearNotice();
            await RefreshWorkSurfaceAsync(preferTaskId: taskId ?? _selectedWorkTask?.Id, preferStepId: stepId ?? _selectedWorkStepId);
            return res;
        }
        catch (WorkspaceException ex) when (ex.ErrorCode == "permission_denied")
        {
            _pendingGrantPrompt = new PendingUiGrantPrompt(
                ProjectId: proj.Id,
                Capability: WorkCapability.Read,
                TargetPath: string.IsNullOrWhiteSpace(path) ? "." : path,
                OperationId: effectiveOpId,
                TaskId: taskId,
                StepId: stepId,
                RetryAfterAllow: () => ExecuteWorkReadInUiAsync(path, mode, taskId, stepId, effectiveOpId));
            await RefreshWorkSurfaceAsync(preferTaskId: taskId ?? _selectedWorkTask?.Id, preferStepId: stepId ?? _selectedWorkStepId);
            if (throwOnError)
                throw;
            return null;
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "work_read", ex.ErrorCode);
            await RefreshWorkSurfaceAsync(preferTaskId: taskId ?? _selectedWorkTask?.Id, preferStepId: stepId ?? _selectedWorkStepId);
            if (throwOnError)
                throw;
            return null;
        }
    }

    internal async Task<WorkSearchResult?> ExecuteWorkSearchInUiAsync(
        string query,
        string? pathPrefix = ".",
        string? taskId = null,
        string? stepId = null,
        string? operationId = null,
        bool throwOnError = false)
    {
        if (_activeProject is not { } proj || _workCoordinator is null)
            return null;

        string effectivePrefix = string.IsNullOrWhiteSpace(pathPrefix) ? "." : pathPrefix.Trim();
        string effectiveOpId = string.IsNullOrWhiteSpace(operationId)
            ? "op-search-" + Guid.NewGuid().ToString("N")[..12]
            : operationId.Trim();

        try
        {
            var res = await InStorageAsync(() =>
                _workCoordinator.FileTools.SearchProjectAsync(
                    projectId: proj.Id,
                    query: query,
                    pathPrefix: effectivePrefix,
                    taskId: taskId,
                    stepId: stepId,
                    operationId: effectiveOpId).GetAwaiter().GetResult());

            _pendingGrantPrompt = null;
            ClearNotice();
            await RefreshWorkSurfaceAsync(preferTaskId: taskId ?? _selectedWorkTask?.Id, preferStepId: stepId ?? _selectedWorkStepId);
            return res;
        }
        catch (WorkspaceException ex) when (ex.ErrorCode == "permission_denied")
        {
            _pendingGrantPrompt = new PendingUiGrantPrompt(
                ProjectId: proj.Id,
                Capability: WorkCapability.Search,
                TargetPath: effectivePrefix,
                OperationId: effectiveOpId,
                TaskId: taskId,
                StepId: stepId,
                RetryAfterAllow: () => ExecuteWorkSearchInUiAsync(query, effectivePrefix, taskId, stepId, effectiveOpId));
            await RefreshWorkSurfaceAsync(preferTaskId: taskId ?? _selectedWorkTask?.Id, preferStepId: stepId ?? _selectedWorkStepId);
            if (throwOnError)
                throw;
            return null;
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "work_search", ex.ErrorCode);
            await RefreshWorkSurfaceAsync(preferTaskId: taskId ?? _selectedWorkTask?.Id, preferStepId: stepId ?? _selectedWorkStepId);
            if (throwOnError)
                throw;
            return null;
        }
    }

    // ==================== Staged Diff, Commit, Deny & Undo (m5-diff, m5-commit) ====================

    private void WorkStagedChangePickerSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingWorkPickers || _closing)
            return;

        if (GetSelectedStagedChange() is { } chosen && chosen.Id != _selectedStagedChangeId)
        {
            _selectedStagedChangeId = chosen.Id;
            StartAction(() => RefreshWorkSurfaceAsync(preferStagedChangeId: chosen.Id));
        }
    }

    internal async Task<WorkStagedChange> StageWorkFileChangeInUiAsync(
        string path,
        string proposedContent,
        string? taskId = null,
        string? stepId = null,
        string? operationId = null)
    {
        var proj = _activeProject ?? throw new WorkspaceValidationException("project_not_found", "Select an active project first.");
        var staged = await InStorageAsync(() =>
            _workCoordinator!.FileTools.StageFileChange(
                projectId: proj.Id,
                path: path,
                content: proposedContent,
                taskId: taskId,
                stepId: stepId,
                operationId: operationId));

        await RefreshWorkSurfaceAsync(
            preferTaskId: taskId ?? _selectedWorkTask?.Id,
            preferStepId: stepId ?? _selectedWorkStepId,
            preferStagedChangeId: staged.Id);
        return staged;
    }

    private void CommitStagedChangeClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () => _ = await CommitSelectedStagedChangeAsync(throwOnError: false));

    internal async Task<WorkCommitResult?> CommitSelectedStagedChangeAsync(bool throwOnError = false)
    {
        if (GetSelectedStagedChange() is not { } staged || _activeProject is not { } proj || _workCoordinator is null)
            return null;

        try
        {
            var (res, assetResolvedPath) = await InStorageAsync(() =>
            {
                var committed = _workCoordinator.FileTools.CommitStagedChange(staged.Id);
                string? canonicalAssetPath = !string.IsNullOrWhiteSpace(committed.AssetId)
                    ? _workCoordinator.Store.GetAsset(committed.AssetId)?.ResolvedPath
                    : null;
                return (committed, canonicalAssetPath);
            });
            _pendingGrantPrompt = null;
            InvalidateUiWorkPreviewPaths(res.TargetPath, assetResolvedPath, staged.TargetPath);
            await LoadActiveProjectAssetsAsync(preferSelectAssetId: res.AssetId);
            if (WorkspaceInspectorPane?.IsVisible == true)
                await RefreshExplorerAsync();
            ClearNotice();
            await RefreshWorkSurfaceAsync(
                preferTaskId: staged.TaskId ?? _selectedWorkTask?.Id,
                preferStepId: staged.StepId ?? _selectedWorkStepId,
                preferStagedChangeId: staged.Id);
            return res;
        }
        catch (WorkspaceException ex) when (ex.ErrorCode == "permission_denied")
        {
            _pendingGrantPrompt = new PendingUiGrantPrompt(
                ProjectId: proj.Id,
                Capability: WorkCapability.Write,
                TargetPath: staged.RelativePath,
                OperationId: staged.OperationId,
                TaskId: staged.TaskId,
                StepId: staged.StepId,
                RetryAfterAllow: () => CommitSelectedStagedChangeAsync(throwOnError: false));
            await RefreshWorkSurfaceAsync(preferStagedChangeId: staged.Id);
            if (throwOnError)
                throw;
            return null;
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "work_commit", ex.ErrorCode);
            await RefreshWorkSurfaceAsync(preferStagedChangeId: staged.Id);
            if (throwOnError)
                throw;
            return null;
        }
    }

    private void DenyStagedChangeClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        try
        {
            _ = await DenySelectedStagedChangeAsync("Denied in Work diff viewer");
            ClearNotice();
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "work_deny", ex.ErrorCode);
            await RefreshWorkSurfaceAsync(preferStagedChangeId: _selectedStagedChangeId);
        }
    });

    internal async Task<WorkDenyResult?> DenySelectedStagedChangeAsync(string? reason = null)
    {
        if (GetSelectedStagedChange() is not { } staged || _workCoordinator is null)
            return null;

        var res = await InStorageAsync(() => _workCoordinator.FileTools.DenyStagedChange(staged.Id, reason));
        await RefreshWorkSurfaceAsync(
            preferTaskId: staged.TaskId ?? _selectedWorkTask?.Id,
            preferStepId: staged.StepId ?? _selectedWorkStepId,
            preferStagedChangeId: staged.Id);
        return res;
    }

    private void UndoCommittedChangeClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () => _ = await UndoSelectedCommittedChangeAsync(throwOnError: false));

    internal async Task<WorkUndoResult?> UndoSelectedCommittedChangeAsync(bool throwOnError = false)
    {
        if (GetSelectedStagedChange() is not { } staged || _workCoordinator is null)
            return null;

        try
        {
            var (res, priorAssetPath, currentAssetPath) = await InStorageAsync(() =>
            {
                string? assetId = staged.CommittedAssetId;
                string? beforePath = !string.IsNullOrWhiteSpace(assetId)
                    ? _workCoordinator.Store.GetAsset(assetId)?.ResolvedPath
                    : null;
                var undone = _workCoordinator.FileTools.UndoCommittedChange(staged.Id);
                string? afterPath = !string.IsNullOrWhiteSpace(assetId)
                    ? _workCoordinator.Store.GetAsset(assetId)?.ResolvedPath
                    : null;
                return (undone, beforePath, afterPath);
            });
            InvalidateUiWorkPreviewPaths(res.TargetPath, priorAssetPath, currentAssetPath ?? staged.TargetPath);
            await LoadActiveProjectAssetsAsync();
            if (WorkspaceInspectorPane?.IsVisible == true)
                await RefreshExplorerAsync();
            ClearNotice();
            await RefreshWorkSurfaceAsync(
                preferTaskId: staged.TaskId ?? _selectedWorkTask?.Id,
                preferStepId: staged.StepId ?? _selectedWorkStepId,
                preferStagedChangeId: staged.Id);
            return res;
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "work_undo", ex.ErrorCode);
            await RefreshWorkSurfaceAsync(preferStagedChangeId: staged.Id);
            if (throwOnError)
                throw;
            return null;
        }
    }

    private void InvalidateCommittedTaskPreviewPaths(WorkTask task)
    {
        foreach (var sc in task.StagedChanges)
        {
            if (sc.Status is not (WorkStagedChangeStatus.Committed or WorkStagedChangeStatus.Undone))
                continue;

            string? canonicalAssetPath = !string.IsNullOrWhiteSpace(sc.CommittedAssetId)
                ? _activeProjectAssets.FirstOrDefault(a => string.Equals(a.Id, sc.CommittedAssetId, StringComparison.Ordinal))?.ResolvedPath
                : null;
            InvalidateUiWorkPreviewPaths(sc.TargetPath, canonicalAssetPath);
        }
    }

    private void InvalidateUiWorkPreviewPaths(
        string? targetPath,
        string? extraPath1 = null,
        string? extraPath2 = null)
    {
        InvalidateSinglePreviewPathAndPhysicalAlias(targetPath);
        InvalidateSinglePreviewPathAndPhysicalAlias(extraPath1);
        InvalidateSinglePreviewPathAndPhysicalAlias(extraPath2);
    }

    private void InvalidateSinglePreviewPathAndPhysicalAlias(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        _previewLoader.Invalidate(path);
        _previewLoader.Invalidate(ScopedFileExplorer.ResolvePhysicalPathSegmentWise(path));
    }

    // ==================== Bounded Command Preview, Execution & Cancellation (m5-command, m5-cancel) ====================

    private void WorkCommandRunPickerSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingWorkPickers || _closing)
            return;

        if (GetSelectedCommandRun() is { } chosen && chosen.CommandRunId != _selectedCommandRunId)
        {
            _selectedCommandRunId = chosen.CommandRunId;
            RenderWorkCommandRunsUi(chosen.CommandRunId);
            RefreshControls();
        }
    }

    internal async Task<WorkCommandRun> CreateCommandPreviewInUiAsync(
        string executable,
        IReadOnlyList<string>? arguments,
        string? workingDirectory,
        string expectedEffects,
        int timeoutMs = WorkCommandRunner.DefaultTimeoutMs,
        int maxOutputBytes = WorkCommandRunner.DefaultMaxOutputBytes,
        string? taskId = null,
        string? stepId = null,
        string? operationId = null)
    {
        var proj = _activeProject ?? throw new WorkspaceValidationException("project_not_found", "Select an active project first.");
        var preview = await InStorageAsync(() =>
            _workCoordinator!.CommandRunner.CreatePreview(
                projectId: proj.Id,
                executable: executable,
                arguments: arguments,
                workingDirectory: workingDirectory,
                expectedEffects: expectedEffects,
                timeoutMs: timeoutMs,
                maxOutputBytes: maxOutputBytes,
                taskId: taskId,
                stepId: stepId,
                operationId: operationId));

        await RefreshWorkSurfaceAsync(
            preferTaskId: taskId ?? _selectedWorkTask?.Id,
            preferStepId: stepId ?? _selectedWorkStepId,
            preferCommandRunId: preview.CommandRunId);
        return preview;
    }

    private void RunPreviewedCommandClicked(object? sender, RoutedEventArgs e)
    {
        if (GetSelectedCommandRun() is { } cmd)
            _ = StartCommandPreviewInUiAsync(cmd.CommandRunId);
    }

    internal async Task<WorkCommandStartResult?> StartCommandPreviewInUiAsync(string commandRunId, bool throwOnError = false)
    {
        if (_workCoordinator is null || _activeProject is not { } proj || _activeWorkOp is not null)
            return null;

        WorkCommandRun previewRecord;
        try
        {
            previewRecord = await InStorageAsync(() => _workCoordinator.Store.RequireWorkCommandRun(commandRunId));
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "work_command", ex.ErrorCode);
            if (throwOnError)
                throw;
            return null;
        }

        var op = new ActiveWorkOperation(previewRecord.TaskId, previewRecord.CommandRunId);
        _activeWorkOp = op;
        EnsureWorkCommandOutputSubscription();
        var monitorDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        op.Completion = monitorDone.Task;
        bool monitorStarted = false;

        try
        {
            var started = await InStorageAsync(() => _workCoordinator.CommandRunner.Start(commandRunId));
            _ = MonitorStartedUiCommandAsync(op, started.CommandRunId, previewRecord.TaskId, monitorDone);
            monitorStarted = true;

            _pendingGrantPrompt = null;
            await RefreshWorkSurfaceAsync(
                preferTaskId: previewRecord.TaskId ?? _selectedWorkTask?.Id,
                preferStepId: previewRecord.StepId ?? _selectedWorkStepId,
                preferCommandRunId: started.CommandRunId);
            RefreshControls();

            return started;
        }
        catch (WorkspaceException ex) when (ex.ErrorCode == "permission_denied")
        {
            if (ReferenceEquals(_activeWorkOp, op))
                _activeWorkOp = null;
            op.DisposeCancel();

            _pendingGrantPrompt = new PendingUiGrantPrompt(
                ProjectId: proj.Id,
                Capability: WorkCapability.Command,
                TargetPath: string.IsNullOrWhiteSpace(previewRecord.WorkingDirectory) ? "." : previewRecord.WorkingDirectory,
                OperationId: previewRecord.OperationId,
                TaskId: previewRecord.TaskId,
                StepId: previewRecord.StepId,
                RetryAfterAllow: () => StartCommandPreviewInUiAsync(commandRunId, throwOnError: false));
            await RefreshWorkSurfaceAsync(preferCommandRunId: commandRunId);
            RefreshControls();
            monitorDone.TrySetResult(false);
            if (throwOnError)
                throw;
            return null;
        }
        catch (WorkspaceException ex)
        {
            if (ReferenceEquals(_activeWorkOp, op))
                _activeWorkOp = null;
            op.DisposeCancel();

            ShowNotice(ex.Message, "work_command", ex.ErrorCode);
            await RefreshWorkSurfaceAsync(preferCommandRunId: commandRunId);
            RefreshControls();
            monitorDone.TrySetResult(false);
            if (throwOnError)
                throw;
            return null;
        }
        catch (Exception ex) when (!monitorStarted)
        {
            if (ReferenceEquals(_activeWorkOp, op))
                _activeWorkOp = null;
            op.DisposeCancel();

            ShowNotice(ex.Message, "work_command", "command_execution_error");
            RefreshControls();
            monitorDone.TrySetResult(false);
            if (throwOnError)
                throw;
            return null;
        }
    }

    private async Task MonitorStartedUiCommandAsync(
        ActiveWorkOperation op,
        string commandRunId,
        string? taskId,
        TaskCompletionSource<bool> monitorDone)
    {
        try
        {
            while (!op.Cancel.IsCancellationRequested && !_closing && _workCoordinator is { } coord)
            {
                var status = await InStorageAsync(() => coord.CommandRunner.GetStatus(commandRunId)).ConfigureAwait(false);
                if (!status.IsRunning && status.CommandRun.Status != WorkCommandStatus.Running)
                    break;

                await Task.Delay(25, op.Cancel.Token).ConfigureAwait(false);
            }

            if (!_closing && op.Cancel.IsCancellationRequested && _workCoordinator is { } cancelCoord)
            {
                await cancelCoord.CommandRunner.CancelAsync(commandRunId).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            if (!_closing && _workCoordinator is { } cancelCoord)
            {
                try
                {
                    await cancelCoord.CommandRunner.CancelAsync(commandRunId).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            try
            {
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (ReferenceEquals(_activeWorkOp, op))
                        _activeWorkOp = null;
                    op.DisposeCancel();

                    if (!_closing)
                    {
                        await RefreshWorkSurfaceAsync(
                            preferTaskId: taskId ?? _selectedWorkTask?.Id,
                            preferCommandRunId: commandRunId);
                        RefreshControls();
                    }
                });
            }
            catch (Exception)
            {
                op.DisposeCancel();
            }
            finally
            {
                monitorDone.TrySetResult(true);
            }
        }
    }

    internal Task WaitForActiveWorkOperationForSelfCheckAsync() =>
        _activeWorkOp?.Completion ?? Task.CompletedTask;

    private void StopRunningCommandClicked(object? sender, RoutedEventArgs e)
    {
        if (GetSelectedCommandRun() is { } cmd)
            _ = StopRunningCommandInUiAsync(cmd.CommandRunId);
    }

    internal async Task<WorkCommandCancelResult?> StopRunningCommandInUiAsync(string commandRunId)
    {
        if (_workCoordinator is not { } coord)
            return null;

        var activeOp = _activeWorkOp;
        try
        {
            if (_m8AutomationRuntime?.PowerShellRunner.GetLiveSnapshot(commandRunId) is { } psSnap &&
                _workCoordinator.CommandRunner.GetLiveCommandSnapshot(commandRunId) is not { IsRunning: true })
            {
                var psStopped = await Task.Run(() => _m8AutomationRuntime.PowerShellRunner.StopAsync(commandRunId, "stopped"));
                if (!_closing)
                {
                    await RefreshWorkSurfaceAsync(preferCommandRunId: commandRunId);
                    RefreshControls();
                }

                var mirrored = psStopped.MirroredCommandRun
                               ?? _workCoordinator.Store.GetWorkCommandRun(commandRunId);
                return mirrored is not null
                    ? new WorkCommandCancelResult(mirrored, StoppedProcess: psSnap.IsRunning)
                    : null;
            }

            var cancelled = await Task.Run(() => coord.CommandRunner.CancelAsync(commandRunId));
            if (_pendingGrantPrompt is { } prompt &&
                !string.IsNullOrWhiteSpace(cancelled.CommandRun.StepId) &&
                string.Equals(prompt.StepId, cancelled.CommandRun.StepId, StringComparison.Ordinal))
            {
                _pendingGrantPrompt = null;
            }

            if (activeOp?.CommandRunId == commandRunId)
            {
                activeOp.TryCancel();
                try
                {
                    await activeOp.Completion;
                }
                catch (Exception)
                {
                }
            }

            if (!_closing)
            {
                await RefreshWorkSurfaceAsync(preferCommandRunId: commandRunId);
                RefreshControls();
            }

            return cancelled;
        }
        catch (WorkspaceException ex)
        {
            if (!_closing)
            {
                ShowNotice(ex.Message, "work_cancel", ex.ErrorCode);
                await RefreshWorkSurfaceAsync(preferCommandRunId: commandRunId);
                RefreshControls();
            }
            return null;
        }
    }

    // ==================== CodexChatProvider Work-Mode Native Approval Bridge (m5-approvals) ====================

    private async Task<IChatProvider?> PrepareEffectiveProviderAsync(ChatConnection connection)
    {
        if (_activeSurfaceMode != WorkSurfaceMode.Work ||
            connection.Provider != "codex" ||
            _workCoordinator is null)
        {
            return await PrepareProviderAsync(connection);
        }

        if (connection.LifecycleState != SessionLifecycleState.Active)
        {
            ShowNotice(
                connection.LifecycleState == SessionLifecycleState.QuotaExhausted
                    ? "This subscription session reached its usage limit. Choose another active account in the picker to continue."
                    : $"The selected account session is {ChatStore.FormatLifecycleState(connection.LifecycleState)}. Sign in again or switch accounts in Connections.",
                "connection",
                "session_inactive");
            return null;
        }

        if (string.IsNullOrWhiteSpace(connection.Model))
        {
            ShowNotice("Inspect your Codex account and select a Codex model in Connections or Client status before sending.");
            return null;
        }

        string? customExe = _codexCustomExecutables.GetValueOrDefault(connection.Id);
        string? effectiveWorkspace = _activeProject?.RootPath ?? connection.WorkspaceId;

        Func<CodexApprovalRequest, CancellationToken, Task<CodexApprovalDecision>> workApprovalHandler =
            (request, ct) => HandleWorkModeCodexApprovalAsync(request, ct);

        var baseClientFactory = _codexClientFactoryOverride;
        Func<CancellationToken, Task<CodexAppServerClient>>? effectiveClientFactory = baseClientFactory is null
            ? null
            : async ct =>
            {
                var client = await baseClientFactory(ct).ConfigureAwait(false);
                client.SetApprovalHandler(workApprovalHandler);
                return client;
            };

        return new CodexChatProvider(
            customExecutablePath: customExe,
            workingDirectory: effectiveWorkspace,
            approvalPolicy: "untrusted",
            approvalHandler: workApprovalHandler,
            onSessionMetadata: (account, limits) =>
            {
                string? entitlement = account.IsSignedIn ? account.FormatEntitlementBadge() : null;
                string? limitsSummary = limits?.FormatSummary();
                bool quotaExhausted = limits is { IsQuotaExhausted: true };

                Dispatcher.UIThread.Post(() =>
                {
                    if (_closing || _store is null)
                        return;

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
                        if (_closing || _store is null)
                            return;

                        var latest = _store.GetConnection(connection.Id);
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
                            Dispatcher.UIThread.Post(() =>
                            {
                                if (_closing || _store is null)
                                    return;

                                RememberConnection(saved);
                                RefreshControls();
                            });
                        }
                    });
                }
            },
            onApprovalResolved: (_, decision) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_closing)
                        return;

                    RecordDiagnostic("codex_approval", decision.ToString());
                });
            },
            customClientFactory: effectiveClientFactory);
    }

    private async Task<CodexApprovalDecision> HandleWorkModeCodexApprovalAsync(
        CodexApprovalRequest request,
        CancellationToken cancellationToken)
    {
        var (projId, threadId, preferredTaskId, preferredStepId, autoApprover) = await Dispatcher.UIThread.InvokeAsync(() =>
            (_activeProject?.Id,
             _thread?.Id,
             _selectedWorkTask?.Id,
             _selectedWorkStepId,
             _codexApprovalApprover));

        if (string.IsNullOrWhiteSpace(projId) || _workCoordinator is not { } coord)
            return CodexApprovalDecision.Decline;

        var (pending, hydratedTask) = await InStorageAsync(() =>
        {
            WorkTask? targetTask = null;
            if (!string.IsNullOrWhiteSpace(preferredTaskId))
            {
                var candidate = coord.Store.GetWorkTask(preferredTaskId);
                if (candidate is not null &&
                    candidate.Status != WorkTaskStatus.Cancelled &&
                    string.Equals(candidate.ProjectId, projId, StringComparison.Ordinal))
                {
                    targetTask = candidate;
                }
            }

            if (targetTask is null)
            {
                var tasks = coord.Store.ListWorkTasks(projId);
                targetTask = (!string.IsNullOrWhiteSpace(threadId)
                        ? tasks.FirstOrDefault(t =>
                            t.Status != WorkTaskStatus.Cancelled &&
                            string.Equals(t.ThreadId, threadId, StringComparison.Ordinal))
                        : tasks.FirstOrDefault(t => t.Status != WorkTaskStatus.Cancelled))
                    ?? coord.Store.CreateWorkTask(projId, threadId, "Codex Work session");
            }

            string? validStepId = null;
            if (!string.IsNullOrWhiteSpace(preferredStepId) &&
                targetTask.Steps.Any(s =>
                    string.Equals(s.Id, preferredStepId, StringComparison.Ordinal) &&
                    s.Status != WorkStepStatus.Cancelled))
            {
                validStepId = preferredStepId;
            }

            var createdApproval = coord.CreatePendingApproval(
                projectId: projId,
                taskId: targetTask.Id,
                stepId: validStepId,
                request: request,
                source: WorkApprovalSource.CodexNative);
            var refreshed = coord.Store.RequireWorkTask(targetTask.Id);
            return (createdApproval, refreshed);
        }).ConfigureAwait(false);

        await Dispatcher.UIThread.InvokeAsync(() =>
            ApplyHydratedWorkTaskToUi(hydratedTask, selectTask: true));

        CodexApprovalDecision decision;
        if (autoApprover is not null)
        {
            decision = await autoApprover(request, cancellationToken).ConfigureAwait(false);
            var afterAuto = await InStorageAsync(() =>
            {
                try
                {
                    coord.DecideApproval(pending.Id, decision);
                }
                catch (WorkspaceValidationException ex) when (ex.ErrorCode == "invalid_step_state")
                {
                    decision = CodexApprovalDecision.Cancel;
                }

                return coord.Store.RequireWorkTask(hydratedTask.Id);
            }).ConfigureAwait(false);

            await Dispatcher.UIThread.InvokeAsync(() =>
                ApplyHydratedWorkTaskToUi(afterAuto, selectTask: true));
            return decision;
        }

        decision = await coord.WaitForApprovalDecisionAsync(pending.Id, cancellationToken).ConfigureAwait(false);
        var afterManual = await InStorageAsync(() =>
            coord.Store.RequireWorkTask(hydratedTask.Id)).ConfigureAwait(false);

        await Dispatcher.UIThread.InvokeAsync(() =>
            ApplyHydratedWorkTaskToUi(afterManual, selectTask: true));
        return decision;
    }

    internal async Task<WorkApprovalRecord?> ResolvePendingWorkApprovalAsync(
        string approvalId,
        CodexApprovalDecision decision)
    {
        if (_workCoordinator is not { } coord)
            return null;

        var (resolved, updatedTask) = await InStorageAsync(() =>
        {
            var rec = coord.DecideApproval(approvalId, decision);
            var task = coord.Store.RequireWorkTask(rec.TaskId);
            return (rec, task);
        });

        ApplyHydratedWorkTaskToUi(updatedTask, selectTask: true);
        return resolved;
    }
}
