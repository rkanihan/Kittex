using System.Collections.Concurrent;
using System.Diagnostics;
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
    private const string WorkUserCardPoolKey = "work-user-turn-card";
    private const string WorkAssistantCardPoolKey = "work-assistant-turn-card";

    private WorkAgentRunner? _workAgentRunner;
    private bool _workCommandOutputHooked;
    private Func<ChatConnection, string?, CancellationToken, Task<ICodexRpcTransport>>? _codexWorkTransportFactoryOverride;
    private WorkExecutionPolicy _selectedWorkExecutionPolicy = WorkExecutionPolicy.AskBeforeEditsAndCommands;
    private bool _updatingPolicyPicker;
    private MessageCard? _latestWorkAssistantMessageCard;
    private string? _latestWorkAssistantTurnId;
    private int _latestWorkAssistantEntryIndex = -1;
    private int _latestWorkAssistantTurnListIndex = -1;
    private IReadOnlyList<ConversationArtifactCard>? _latestWorkAssistantCards;
    private IReadOnlyList<ExternalCitationRecord>? _latestWorkAssistantCitations;
    private List<ChatTurn>? _mutableWorkStreamTurns;
    private readonly object _workLiveCoalesceGate = new();
    private readonly StringBuilder _pendingWorkTextDelta = new();
    private WorkActivityItemRecord? _pendingWorkThinkingActivity;
    private bool _pendingWorkStructuralRefresh;
    private readonly ConcurrentDictionary<string, byte> _inFlightApprovalIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedActivityIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedStepGroupIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _activityToParentGroupKey = new(StringComparer.Ordinal);
    private readonly List<string> _currentStepGroupKeys = [];
    private IReadOnlyList<ChatTurn> _workStreamTurns = [];
    private IReadOnlyList<WorkActivityItemRecord> _workStreamActivities = [];
    private IReadOnlyList<WorkAgentRunRecord> _activeProjectAgentRuns = [];
    private WorkChangesSummary? _activeChangesSummary;
    private int _workLiveRefreshQueued;
    private string? _liveStreamingTaskId;
    private int _mentionQueryGeneration;

    internal WorkExecutionPolicy SelectedWorkExecutionPolicy => _selectedWorkExecutionPolicy;
    internal IReadOnlyList<WorkActivityItemRecord> CurrentWorkStreamActivities => _workStreamActivities;
    internal IReadOnlyList<WorkAgentRunRecord> CurrentProjectAgentRuns => _activeProjectAgentRuns;
    internal WorkChangesSummary? CurrentWorkChangesSummary => _activeChangesSummary;
    internal IReadOnlyList<string> CurrentWorkStepGroupKeys => _currentStepGroupKeys;
    internal bool IsWorkRunnerInitialized => _workAgentRunner is not null;
    internal WorkAgentRunner? WorkRunnerForSelfCheck => EnsureWorkAgentRunner();

    internal int WorkStreamItemCount => WorkStreamItemsPanel?.VirtualItemCount ?? 0;
    internal int GetRealizedWorkContainerCount() => WorkStreamItemsPanel?.RealizedCount ?? 0;
    internal double GetWorkScrollOffsetY() => WorkStreamItemsPanel?.Offset.Y ?? WorkScrollViewer?.Offset.Y ?? 0.0;
    internal void SetWorkScrollOffsetY(double offsetY)
    {
        _workScrollRestoreGen++;
        WorkStreamItemsPanel?.SetVerticalOffsetImmediate(offsetY);
        double effectiveY = WorkStreamItemsPanel?.Offset.Y ?? Math.Max(0.0, offsetY);
        _lastKnownWorkScrollOffsetY = effectiveY;
        if (WorkScrollViewer is not null)
        {
            bool prevRestoring = _restoringModeState;
            _restoringModeState = true;
            try
            {
                if (!IsVisible && WorkScrollViewer.Bounds.Width > 0 && WorkScrollViewer.Bounds.Height > 0 &&
                    WorkStreamItemsPanel is not null && Math.Abs(WorkScrollViewer.Extent.Height - WorkStreamItemsPanel.Extent.Height) > 0.5)
                {
                    WorkScrollViewer.Measure(WorkScrollViewer.Bounds.Size);
                    WorkScrollViewer.Arrange(new Rect(WorkScrollViewer.Bounds.Size));
                    WorkStreamItemsPanel.SetVerticalOffsetImmediate(effectiveY);
                }

                if (WorkStreamItemsPanel is null ||
                    WorkScrollViewer.Extent.Height >= WorkStreamItemsPanel.Extent.Height - 1.0 ||
                    effectiveY <= Math.Max(0.0, WorkScrollViewer.Extent.Height - WorkScrollViewer.Viewport.Height))
                {
                    WorkScrollViewer.Offset = new Vector(WorkScrollViewer.Offset.X, effectiveY);
                }
            }
            finally
            {
                _restoringModeState = prevRestoring;
            }
        }
    }
    internal void ScrollWorkStreamToBottom()
    {
        if (WorkStreamItemsPanel is null)
            return;

        WorkStreamItemsPanel.ScrollToBottomImmediate();
        if (WorkScrollViewer is not null)
        {
            bool prevRestoring = _restoringModeState;
            _restoringModeState = true;
            try
            {
                if (!IsVisible && WorkScrollViewer.Bounds.Width > 0 && WorkScrollViewer.Bounds.Height > 0 &&
                    Math.Abs(WorkScrollViewer.Extent.Height - WorkStreamItemsPanel.Extent.Height) > 0.5)
                {
                    WorkScrollViewer.Measure(WorkScrollViewer.Bounds.Size);
                    WorkScrollViewer.Arrange(new Rect(WorkScrollViewer.Bounds.Size));
                    WorkStreamItemsPanel.ScrollToBottomImmediate();
                }

                if (WorkScrollViewer.Extent.Height >= WorkStreamItemsPanel.Extent.Height - 1.0)
                {
                    WorkScrollViewer.Offset = new Vector(WorkScrollViewer.Offset.X, WorkStreamItemsPanel.Offset.Y);
                }
            }
            finally
            {
                _restoringModeState = prevRestoring;
            }
        }
        _lastKnownWorkScrollOffsetY = WorkStreamItemsPanel.Offset.Y;
    }

    internal void ClearNoticeInUi() => ClearNotice();
    internal (string Action, string Status)? LastDiagnosticForSelfCheck =>
        _diagnostics.Count > 0 ? (_diagnostics[^1].Action, _diagnostics[^1].Status) : null;

    internal void ConfigureCodexWorkTransportForSelfCheck(
        Func<ChatConnection, string?, CancellationToken, Task<ICodexRpcTransport>>? transportFactory)
    {
        _codexWorkTransportFactoryOverride = transportFactory;
    }

    private void InitializeWorkAgenticUiSubsystem()
    {
        if (WorkPolicyPicker is not null)
        {
            _updatingPolicyPicker = true;
            try
            {
                WorkPolicyPicker.Items.Clear();
                WorkPolicyPicker.Items.Add(PickerItem("Plan first", WorkExecutionPolicy.PlanFirst));
                var askItem = PickerItem("Ask before edits and commands", WorkExecutionPolicy.AskBeforeEditsAndCommands);
                WorkPolicyPicker.Items.Add(askItem);
                WorkPolicyPicker.Items.Add(PickerItem("Auto within project scope", WorkExecutionPolicy.AutoWithinProjectScope));
                WorkPolicyPicker.SelectedItem = askItem;
            }
            finally
            {
                _updatingPolicyPicker = false;
            }
        }

        Composer?.AddHandler(KeyDownEvent, HandleComposerTunnelKeyDown, RoutingStrategies.Tunnel);
        InitializeWorkPanelsSubsystem();
    }

    private void EnsureWorkCommandOutputSubscription()
    {
        if (_workCommandOutputHooked || _workCoordinator is null)
            return;

        _workCoordinator.CommandRunner.LiveOutputReceived += OnWorkCommandLiveOutputReceived;
        _workCommandOutputHooked = true;
    }

    internal WorkAgentRunner? EnsureWorkAgentRunner()
    {
        if (_closing || _workspaceStore is null || _workCoordinator is null)
            return null;

        if (_workAgentRunner is not null)
            return _workAgentRunner;

        EnsureWorkCommandOutputSubscription();
        var docWorker = EnsureDocumentWorkerClient();
        var connRuntime = EnsureConnectorRuntime();
        var autoRuntime = EnsureAutomationRuntime();

        _workAgentRunner = new WorkAgentRunner(
            store: _workspaceStore,
            chatStore: _store,
            coordinator: _workCoordinator,
            codexTransportFactory: (conn, workDir, ct) =>
            {
                if (_codexWorkTransportFactoryOverride is not null)
                    return _codexWorkTransportFactoryOverride(conn, workDir, ct);

                return Task.FromResult<ICodexRpcTransport>(CodexProcessTransport.Start(
                    customExecutablePath: _codexCustomExecutables.GetValueOrDefault(conn.Id),
                    workingDirectory: workDir));
            },
            httpClient: _http,
            readApiKey: id => _credentialStore.ReadKey(id),
            interactiveCodexApprovalResolver: (approval, ct) =>
            {
                if (_codexApprovalApprover is not null)
                {
                    var req = new CodexApprovalRequest(
                        approval.RequestIdKey,
                        approval.Kind,
                        _thread?.Id ?? "",
                        "",
                        approval.ProviderItemId ?? "",
                        approval.Command,
                        approval.WorkingDirectory,
                        approval.Reason,
                        approval.GrantRoot);
                    return _codexApprovalApprover(req, ct);
                }

                return _workCoordinator.WaitForApprovalDecisionAsync(approval.Id, ct);
            },
            documentWorker: docWorker,
            connectorRuntime: connRuntime,
            automationRuntime: autoRuntime,
            ownsAutomationRuntime: false);

        return _workAgentRunner;
    }

    private async Task DisposeWorkAgentRunnerAsync()
    {
        if (_workCommandOutputHooked && _workCoordinator is not null)
        {
            _workCoordinator.CommandRunner.LiveOutputReceived -= OnWorkCommandLiveOutputReceived;
            _workCommandOutputHooked = false;
        }

        if (_workAgentRunner is { } runner)
        {
            _workAgentRunner = null;
            try
            {
                await runner.DisposeAsync();
            }
            catch (Exception)
            {
            }
        }
    }

    // ==================== WorkPolicyPicker ====================

    private void SyncWorkComposerPickersOnUi(bool available, bool streaming)
    {
        bool isWork = _activeSurfaceMode == WorkSurfaceMode.Work;
        bool hasProjectRoot = _activeProject?.RootPath is { Length: > 0 };

        if (WorkPolicyPicker is not null)
        {
            WorkPolicyPicker.IsVisible = isWork;
            WorkPolicyPicker.IsEnabled = available && !streaming;
            SelectWorkPolicyInPickerWithoutEvent(_selectedWorkExecutionPolicy);
        }

        if (!hasProjectRoot && MentionAutocompletePopup is not null)
            MentionAutocompletePopup.IsVisible = false;
    }

    private void SelectWorkPolicyInPickerWithoutEvent(WorkExecutionPolicy policy)
    {
        if (WorkPolicyPicker is null)
            return;

        _updatingPolicyPicker = true;
        try
        {
            foreach (var obj in WorkPolicyPicker.Items)
            {
                if (obj is ComboBoxItem { Tag: WorkExecutionPolicy p } item && p == policy)
                {
                    WorkPolicyPicker.SelectedItem = item;
                    ToolTip.SetTip(WorkPolicyPicker, FormatPolicyDisplayLabel(policy));
                    break;
                }
            }
        }
        finally
        {
            _updatingPolicyPicker = false;
        }
    }

    internal static string FormatPolicyDisplayLabel(WorkExecutionPolicy policy) => policy switch
    {
        WorkExecutionPolicy.PlanFirst => "Plan first (pause before edits & commands)",
        WorkExecutionPolicy.AskBeforeEditsAndCommands => "Ask before edits and commands",
        WorkExecutionPolicy.AutoWithinProjectScope => "Auto within project scope",
        _ => WorkAgentFormatters.FormatExecutionPolicy(policy)
    };

    private void WorkPolicyPickerSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _updatingPolicyPicker || _closing)
            return;

        if (WorkPolicyPicker?.SelectedItem is ComboBoxItem { Tag: WorkExecutionPolicy picked } &&
            picked != _selectedWorkExecutionPolicy)
        {
            StartAction(() => SetWorkExecutionPolicyInUiAsync(picked));
        }
    }

    internal async Task<WorkExecutionPolicy> SetWorkExecutionPolicyInUiAsync(WorkExecutionPolicy policy)
    {
        _selectedWorkExecutionPolicy = policy;
        SelectWorkPolicyInPickerWithoutEvent(policy);

        if (_workspaceStore is not null)
        {
            string? threadId = _thread?.Id;
            await InStorageAsync(() =>
            {
                var proj = _activeProject ?? _workspaceStore.EnsureGeneralWorkScopeProject();
                _workspaceStore.SetWorkExecutionPolicy(proj.Id, policy);
                if (!string.IsNullOrWhiteSpace(threadId))
                    _workspaceStore.SetWorkExecutionPolicy(proj.Id, policy, threadId);
            });
        }

        RefreshControls();
        return _selectedWorkExecutionPolicy;
    }

    // ==================== @-Mention Insertion & Autocomplete ====================

    private void InsertMentionQuickClicked(object? sender, RoutedEventArgs e)
    {
        if (Composer is null || _activeProject?.RootPath is not { Length: > 0 })
            return;

        string current = Composer.Text ?? "";
        int caret = ClampSafeUtf16Index(current, Composer.CaretIndex);
        bool needsSpace = caret > 0 && !char.IsWhiteSpace(current[caret - 1]) && current[caret - 1] != '@';
        string insert = needsSpace ? " @" : "@";
        string next = current[..caret] + insert + current[caret..];
        int nextCaret = caret + insert.Length;

        Composer.Text = next;
        Composer.CaretIndex = nextCaret;
        Composer.SelectionStart = nextCaret;
        Composer.SelectionEnd = nextCaret;
        Composer.Focus();
        _ = RefreshMentionAutocompleteAsync();
    }

    private void UpdateMentionAutocompleteOnDraftChange()
    {
        if (_loadingDraft || _closing || _activeProject?.RootPath is not { Length: > 0 })
        {
            if (MentionAutocompletePopup is not null)
                MentionAutocompletePopup.IsVisible = false;
            return;
        }

        _ = RefreshMentionAutocompleteAsync();
    }

    private static bool TryExtractActiveMentionTokenBeforeCaret(string text, int caretIndex, out string query)
    {
        query = "";
        if (string.IsNullOrEmpty(text))
            return false;

        int safeCaret = ClampSafeUtf16Index(text, caretIndex);
        if (safeCaret == 0)
            return false;

        int scan = safeCaret - 1;
        while (scan >= 0 && !char.IsWhiteSpace(text[scan]))
            scan--;

        int tokenStart = scan + 1;
        if (tokenStart >= safeCaret || text[tokenStart] != '@')
            return false;

        if (tokenStart > 0 && (char.IsLetterOrDigit(text[tokenStart - 1]) || text[tokenStart - 1] == '@'))
            return false;

        query = text[(tokenStart + 1)..safeCaret];
        return true;
    }

    private async Task RefreshMentionAutocompleteAsync()
    {
        if (Composer is null || MentionAutocompletePopup is null || MentionSuggestionsList is null ||
            _activeProject is not { RootPath.Length: > 0 } proj || _workCoordinator is null)
        {
            if (MentionAutocompletePopup is not null)
                MentionAutocompletePopup.IsVisible = false;
            return;
        }

        string draft = Composer.Text ?? "";
        int caret = Composer.CaretIndex;
        if (!TryExtractActiveMentionTokenBeforeCaret(draft, caret, out string query))
        {
            MentionAutocompletePopup.IsVisible = false;
            MentionSuggestionsList.Items.Clear();
            return;
        }

        int gen = ++_mentionQueryGeneration;
        IReadOnlyList<WorkProjectTreeNode> flatFiles;
        try
        {
            string? filter = string.IsNullOrWhiteSpace(query) ? null : query;
            var tree = await InStorageAsync(() =>
                _workCoordinator.FileTools.BuildProjectTree(proj.Id, _selectedWorkTask?.Id, filter: filter, maxDepth: 5));
            var list = new List<WorkProjectTreeNode>();
            CollectMentionCandidateFiles(tree.Nodes, list, maxItems: 20);
            flatFiles = list;
        }
        catch (Exception)
        {
            return;
        }

        if (gen != _mentionQueryGeneration || _closing || _activeProject?.Id != proj.Id)
            return;

        MentionSuggestionsList.Items.Clear();
        foreach (var node in flatFiles)
        {
            string meta = node.ChangeState != "none" ? $" · {node.ChangeState}" : (node.WasRead ? " · read" : "");
            var item = new ListBoxItem
            {
                Tag = node.RelativePath,
                Content = new TextBlock
                {
                    Text = $"@{node.RelativePath}{meta}",
                    FontSize = 12,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            };
            AutomationProperties.SetName(item, $"Mention {node.RelativePath}");
            MentionSuggestionsList.Items.Add(item);
        }

        if (MentionSuggestionsList.Items.Count > 0)
        {
            MentionSuggestionsList.SelectedIndex = 0;
            MentionAutocompletePopup.IsVisible = true;
        }
        else
        {
            MentionAutocompletePopup.IsVisible = false;
        }
    }

    private static void CollectMentionCandidateFiles(
        IReadOnlyList<WorkProjectTreeNode> nodes,
        List<WorkProjectTreeNode> sink,
        int maxItems)
    {
        foreach (var node in nodes)
        {
            if (sink.Count >= maxItems)
                return;

            if (!node.IsDirectory)
                sink.Add(node);

            if (node.Children.Count > 0)
                CollectMentionCandidateFiles(node.Children, sink, maxItems);
        }
    }

    private void HandleComposerTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (MentionAutocompletePopup is not { IsVisible: true } || MentionSuggestionsList is null || MentionSuggestionsList.Items.Count == 0)
            return;

        if (e.Key == Key.Down)
        {
            MentionSuggestionsList.SelectedIndex = (MentionSuggestionsList.SelectedIndex + 1) % MentionSuggestionsList.Items.Count;
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            int next = MentionSuggestionsList.SelectedIndex - 1;
            if (next < 0)
                next = MentionSuggestionsList.Items.Count - 1;
            MentionSuggestionsList.SelectedIndex = next;
            e.Handled = true;
        }
        else if (e.Key is Key.Tab || (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None))
        {
            if (MentionSuggestionsList.SelectedItem is ListBoxItem { Tag: string relPath })
            {
                _ = SafeInsertProjectMentionInUiAsync(relPath);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Escape)
        {
            MentionAutocompletePopup.IsVisible = false;
            e.Handled = true;
        }
    }

    private void MentionSuggestionDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (MentionSuggestionsList?.SelectedItem is ListBoxItem { Tag: string relPath })
        {
            _ = SafeInsertProjectMentionInUiAsync(relPath);
        }
    }

    internal async Task SafeInsertProjectMentionInUiAsync(string relativePath)
    {
        if (_closing)
            return;

        try
        {
            _ = await InsertProjectMentionInUiAsync(relativePath);
        }
        catch (ObjectDisposedException) when (_closing)
        {
        }
        catch (WorkspaceException ex)
        {
            if (!_closing)
                ShowNotice(ex.Message, "work_mention", ex.ErrorCode);
        }
    }

    internal async Task<(string MentionToken, string UpdatedDraft, int NewCaretIndex)> InsertProjectMentionInUiAsync(string relativePath)
    {
        var proj = _activeProject ?? throw new WorkspaceValidationException("project_not_found", "Select an active project first.");
        if (_workCoordinator is not { } coord || Composer is null)
            throw new WorkspaceValidationException("invalid_state", "Work coordinator is not initialized.");

        string currentDraft = Composer.Text ?? "";
        int caret = ClampSafeUtf16Index(currentDraft, Composer.CaretIndex);

        if (TryExtractActiveMentionTokenBeforeCaret(currentDraft, caret, out string partialQuery) && partialQuery.Length > 0)
        {
            int tokenStart = caret - partialQuery.Length - 1;
            currentDraft = currentDraft[..(tokenStart + 1)] + currentDraft[caret..];
            caret = tokenStart + 1;
        }

        var res = await InStorageAsync(() =>
            coord.FileTools.InsertProjectMention(proj.Id, relativePath, currentDraft, caret));

        if (_closing)
            return res;

        if (MentionAutocompletePopup is not null)
            MentionAutocompletePopup.IsVisible = false;

        _loadingDraft = true;
        try
        {
            Composer.Text = res.UpdatedDraft;
            int clamped = ClampSafeUtf16Index(res.UpdatedDraft, res.NewCaretIndex);
            Composer.CaretIndex = clamped;
            Composer.SelectionStart = clamped;
            Composer.SelectionEnd = clamped;
        }
        finally
        {
            _loadingDraft = false;
        }

        _draftDirty = true;
        _draftTimer.Stop();
        _draftTimer.Start();
        RefreshControls();
        return res;
    }

    // ==================== Work-Mode Conversational Agent Loop (StartReplyAsync Integration) ====================

    private bool ShouldUseLegacyCodexSelfCheckBridge(ChatConnection connection) =>
        _activeSurfaceMode == WorkSurfaceMode.Work &&
        string.Equals(connection.Provider, "codex", StringComparison.OrdinalIgnoreCase) &&
        _codexClientFactoryOverride is not null;

    private async Task StartWorkAgentReplyInUiAsync(
        ChatThread thread,
        string promptText,
        ChatConnection connection,
        bool regenerate)
    {
        if (_workspaceStore is null || _store is null)
            return;

        var proj = _activeProject ?? await InStorageAsync(() => _workspaceStore.EnsureGeneralWorkScopeProject());

        var runner = EnsureWorkAgentRunner();
        if (runner is null)
            return;

        if (connection.Provider != "local")
        {
            if (connection.LifecycleState == SessionLifecycleState.QuotaExhausted)
            {
                ShowNotice(
                    $"Subscription allowance on “{connection.DisplayName}” is exhausted. Paid API fallback is paused — explicitly select a paid API profile in the picker to continue.",
                    "session",
                    "quota_exhausted");
                return;
            }

            if (connection.LifecycleState != SessionLifecycleState.Active)
            {
                ShowNotice(
                    $"Connection “{connection.DisplayName}” is {ChatStore.FormatLifecycleState(connection.LifecycleState)}. Reactivate or sign in through Connections before sending.",
                    "session",
                    "session_inactive");
                return;
            }

            if (!IsConnectionReadyToSend(connection))
            {
                ShowNotice(
                    $"Configure credentials and model for “{connection.DisplayName}” in Connections before running Work prompts.",
                    "settings",
                    "not_configured");
                return;
            }
        }

        var stagedAssetConversions = new List<ValidatedAttachment>();
        if (!regenerate && _selectedTurnAssetIds.Count > 0)
        {
            var selectedAssets = _activeProjectAssets.Where(a => _selectedTurnAssetIds.Contains(a.Id)).ToArray();
            if (_draftAttachments.Count + selectedAssets.Length > ChatAttachmentValidator.MaxAttachmentsPerTurn)
            {
                ShowNotice($"Attach at most {ChatAttachmentValidator.MaxAttachmentsPerTurn} files per message.", "attachment", "limit");
                return;
            }

            var targetCaps = ChatContextInspector.GetCapabilities(connection);
            foreach (var asset in selectedAssets)
            {
                var converted = ValidateOrConvertWorkspaceAssetForWire(asset);
                if (!converted.IsValid)
                {
                    ShowNotice(converted.Error!, "attachment", "unsupported_input");
                    return;
                }

                var tempAtt = ChatAttachment.CreateInline(
                    "stage-" + asset.Id,
                    converted.Attachment!.FileName,
                    converted.Attachment.MediaType,
                    converted.Attachment.Kind,
                    converted.Attachment.Bytes);
                if (CheckUiAttachmentCompatibility(connection, targetCaps, tempAtt) is { } compatIssue)
                {
                    ShowNotice(compatIssue, "context", "blocked_before_send");
                    return;
                }

                stagedAssetConversions.Add(converted.Attachment);
            }
        }

        var candidateAttachmentsForEval = _draftAttachments
            .Concat(stagedAssetConversions.Select((v, idx) =>
                ChatAttachment.CreateInline($"work-eval-{idx}", v.FileName, v.MediaType, v.Kind, v.Bytes)))
            .ToArray();
        var evaluation = regenerate
            ? await InStorageAsync(() => EvaluateUiContext(
                connection,
                WindowRecentHistoryForContext(connection, _store.GetPromptHistory(thread.Id), keepAtLeastLastTurn: true),
                "",
                []))
            : EvaluateUiContext(connection, GetWindowedCompletedHistory(connection), promptText, candidateAttachmentsForEval);
        if (evaluation.HasBlockingIssues)
        {
            ShowNotice(string.Join("\n", evaluation.BlockingIssues), "context", "blocked_before_send");
            return;
        }

        _draftTimer.Stop();
        bool approved = false;
        try
        {
            approved = await ApproveReplyAsync(thread.Id, connection, regenerate, evaluation);
        }
        finally
        {
            if (!approved && _draftDirty && !_closing)
                _draftTimer.Start();
        }

        if (!approved || _closing || !await FlushDraftAsync() || _closing)
            return;

        if (!regenerate && stagedAssetConversions.Count > 0)
        {
            foreach (var validated in stagedAssetConversions)
            {
                var savedAtt = await InStorageAsync(() => _store.AddDraftAttachment(thread.Id, validated));
                _draftAttachments.Add(savedAtt);
            }
        }

        List<ChatAttachment>? inlineAttachmentsSnapshot = null;
        if (!regenerate && _draftAttachments.Count > 0)
        {
            inlineAttachmentsSnapshot = new List<ChatAttachment>(_draftAttachments.Count);
            foreach (var att in _draftAttachments)
            {
                byte[] bytes = await att.ReadBytesAsync();
                inlineAttachmentsSnapshot.Add(ChatAttachment.CreateInline(att.Id, att.FileName, att.MediaType, att.Kind, bytes));
            }
        }

        var selectedTurnCitations = !regenerate ? ResolveSelectedTurnCitationsSnapshot() : [];
        string effectivePrompt = promptText;
        if (regenerate)
        {
            var lastUser = await InStorageAsync(() =>
                _store.GetTurns(thread.Id).LastOrDefault(static t => t.Role == "user"));
            if (lastUser is null || (string.IsNullOrWhiteSpace(lastUser.Text) && lastUser.Attachments.Count == 0))
                return;
            effectivePrompt = string.IsNullOrWhiteSpace(lastUser.Text)
                ? "Inspect and summarize the attached documents."
                : lastUser.Text;
        }
        else if (string.IsNullOrWhiteSpace(effectivePrompt))
        {
            effectivePrompt = selectedTurnCitations.Count > 0
                ? $"Inspect and summarize the cited external resource(s): {string.Join(", ", selectedTurnCitations.Select(static c => c.Title))}."
                : "Inspect and summarize the attached documents.";
        }

        ClearNotice();
        if (!regenerate)
        {
            _draftDirty = false;
            _draftAttachments.Clear();
            _selectedTurnAssetIds.Clear();
            _selectedTurnCitationIds.Clear();
            RenderSelectedTurnAssetsUi();
            RenderDraftAttachments();
            _thread = thread with { Draft = "" };
            _loadingDraft = true;
            try
            {
                Composer.Clear();
            }
            finally
            {
                _loadingDraft = false;
            }

            if (MentionAutocompletePopup is not null)
                MentionAutocompletePopup.IsVisible = false;

            await ClearPersistedModeDraftOnSendAsync(thread.Id);
        }

        if (!regenerate && selectedTurnCitations.Count > 0)
        {
            await InStorageAsync(() => BindCitationsToUserTurn(proj.Id, thread.Id, userTurnId: null, selectedTurnCitations));
        }

        string? reusableDraftTaskId =
            _selectedWorkTask is { Status: WorkTaskStatus.Pending, Steps.Count: 0, Approvals.Count: 0 } emptyDraft &&
            string.Equals(emptyDraft.ProjectId, proj.Id, StringComparison.Ordinal)
                ? emptyDraft.Id
                : null;

        var stream = new ReplyStream("work-" + Guid.NewGuid().ToString("N"));
        _stream = stream;
        if (_closing)
            stream.Cancel.Cancel();

        stream.Work = RunWorkAgentPromptCoreAsync(
            stream: stream,
            project: proj,
            threadId: thread.Id,
            prompt: effectivePrompt,
            connection: connection,
            explicitTaskId: reusableDraftTaskId,
            policy: _selectedWorkExecutionPolicy,
            approvePlan: false,
            resume: false,
            attachments: inlineAttachmentsSnapshot);

        RefreshControls();
        FocusComposer();
    }

    private async Task RunWorkAgentPromptCoreAsync(
        ReplyStream stream,
        WorkspaceProject project,
        string threadId,
        string? prompt,
        ChatConnection connection,
        string? explicitTaskId,
        WorkExecutionPolicy policy,
        bool approvePlan,
        bool resume,
        IReadOnlyList<ChatAttachment>? attachments = null,
        IReadOnlyList<string>? assetIds = null,
        IReadOnlyList<string>? libraryItemIds = null)
    {
        var runner = EnsureWorkAgentRunner();
        if (runner is null)
            return;

        string? latestTaskId = explicitTaskId;
        long lastWorkUiRenderTs = 0;
        _liveStreamingTaskId = explicitTaskId;
        lock (_workLiveCoalesceGate)
        {
            _pendingWorkTextDelta.Clear();
            _pendingWorkThinkingActivity = null;
            _pendingWorkStructuralRefresh = false;
        }

        void EnsureWorkLivePumpScheduled()
        {
            if (Interlocked.Exchange(ref _workLiveRefreshQueued, 1) != 0)
                return;

            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    while (!_closing && (_activeProject?.Id ?? WorkspaceStore.GeneralWorkProjectId) == project.Id)
                    {
                        bool hasStructural;
                        lock (_workLiveCoalesceGate)
                        {
                            hasStructural = _pendingWorkStructuralRefresh;
                        }

                        double elapsedMs = lastWorkUiRenderTs == 0
                            ? double.MaxValue
                            : Stopwatch.GetElapsedTime(lastWorkUiRenderTs).TotalMilliseconds;

                        int coalesceDelayMs = hasStructural && lastWorkUiRenderTs == 0
                            ? 4
                            : (elapsedMs < MarkdownMessagePresenter.StreamingCoalesceIntervalMs
                                ? Math.Max(1, (int)Math.Ceiling(MarkdownMessagePresenter.StreamingCoalesceIntervalMs - elapsedMs))
                                : 0);

                        if (coalesceDelayMs > 0)
                        {
                            try
                            {
                                await Task.Delay(coalesceDelayMs);
                            }
                            catch (Exception)
                            {
                            }
                        }

                        if (_closing || (_activeProject?.Id ?? WorkspaceStore.GeneralWorkProjectId) != project.Id)
                            break;

                        bool structural;
                        string deltaChunk;
                        WorkActivityItemRecord? thinkAct;
                        lock (_workLiveCoalesceGate)
                        {
                            structural = _pendingWorkStructuralRefresh;
                            deltaChunk = _pendingWorkTextDelta.Length > 0 ? _pendingWorkTextDelta.ToString() : "";
                            _pendingWorkTextDelta.Clear();
                            thinkAct = _pendingWorkThinkingActivity;
                            _pendingWorkThinkingActivity = null;
                            _pendingWorkStructuralRefresh = false;
                        }

                        if (!structural && string.IsNullOrEmpty(deltaChunk) && thinkAct is null)
                            break;

                        if (!structural && TryApplyLiveWorkCoalescedDeltasInPlaceOnUi(deltaChunk, thinkAct))
                        {
                            lastWorkUiRenderTs = Stopwatch.GetTimestamp();
                        }
                        else
                        {
                            await RefreshWorkSurfaceAsync(preferTaskId: latestTaskId);
                            if (!string.IsNullOrEmpty(deltaChunk) || thinkAct is not null)
                            {
                                _ = TryApplyLiveWorkCoalescedDeltasInPlaceOnUi(deltaChunk, thinkAct);
                            }
                            lastWorkUiRenderTs = Stopwatch.GetTimestamp();
                        }

                        lock (_workLiveCoalesceGate)
                        {
                            if (!_pendingWorkStructuralRefresh &&
                                _pendingWorkTextDelta.Length == 0 &&
                                _pendingWorkThinkingActivity is null)
                            {
                                Interlocked.Exchange(ref _workLiveRefreshQueued, 0);
                                break;
                            }
                        }
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _workLiveRefreshQueued, 0);
                    bool morePending;
                    lock (_workLiveCoalesceGate)
                    {
                        morePending = !_closing &&
                                      (_activeProject?.Id ?? WorkspaceStore.GeneralWorkProjectId) == project.Id &&
                                      (_pendingWorkStructuralRefresh ||
                                       _pendingWorkTextDelta.Length > 0 ||
                                       _pendingWorkThinkingActivity is not null);
                    }
                    if (morePending)
                    {
                        EnsureWorkLivePumpScheduled();
                    }
                }
            });
        }

        void HandleLiveProgress(WorkLiveStreamUpdate update)
        {
            if (!string.IsNullOrWhiteSpace(update.TaskId))
            {
                latestTaskId = update.TaskId;
                _liveStreamingTaskId = update.TaskId;
            }

            lock (_workLiveCoalesceGate)
            {
                if (string.Equals(update.EventType, "text_delta", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(update.DeltaText))
                {
                    _pendingWorkTextDelta.Append(update.DeltaText);
                }
                else if (string.Equals(update.EventType, "thinking_delta", StringComparison.OrdinalIgnoreCase) &&
                         update.Activity is not null)
                {
                    _pendingWorkThinkingActivity = update.Activity;
                }
                else
                {
                    _pendingWorkStructuralRefresh = true;
                }
            }

            EnsureWorkLivePumpScheduled();
        }

        string? noticeMessage = null;
        string noticeAction = "work_prompt";
        string noticeCode = "";

        try
        {
            // R2.1 (m5-continuous-approval-resume): WaitForLiveApproval: true keeps the active WorkAgentRunRecord
            // alive across inline approvals so user decisions wake the SAME run in-place without spawning duplicate runs.
            var req = new WorkPromptRequest(
                ProjectId: project.Id,
                Prompt: prompt,
                ThreadId: threadId,
                TaskId: explicitTaskId,
                Connection: connection,
                ConnectionId: connection.Id,
                Model: connection.Model,
                Policy: policy,
                ApprovePlan: approvePlan,
                Resume: resume,
                Attachments: attachments,
                AssetIds: assetIds,
                LibraryItemIds: libraryItemIds,
                WaitForLiveApproval: true);

            var result = await Task.Run(() =>
                runner.RunPromptAsync(req, HandleLiveProgress, stream.Cancel.Token));
            latestTaskId = result.TaskId;
            RecordDiagnostic("work_prompt", WorkFormatters.FormatTaskStatus(result.TaskStatus));
        }
        catch (OperationCanceledException) when (stream.Cancel.IsCancellationRequested)
        {
            RecordDiagnostic("work_prompt", "interrupted");
        }
        catch (WorkspaceException ex)
        {
            noticeMessage = ex.Message;
            noticeCode = ex.ErrorCode;
        }
        catch (ProviderServiceException error)
        {
            noticeMessage = error.Message;
            noticeCode = error.Kind.ToString();
            if (error.Kind == ProviderErrorKind.QuotaExhausted &&
                connection.AccessKind == ConnectionAccessKind.SubscriptionSession &&
                _store is not null)
            {
                try
                {
                    var exhausted = await InStorageAsync(() =>
                        _store.UpdateConnectionLifecycle(connection.Id, SessionLifecycleState.QuotaExhausted));
                    RememberConnection(exhausted);
                }
                catch (Exception)
                {
                }
            }
        }
        catch (OpenAiChatException error)
        {
            noticeMessage = error.Message;
            noticeCode = error.Category.ToString();
        }
        catch (Exception ex)
        {
            noticeMessage = ex.Message;
            noticeCode = "operation_failed";
        }
        finally
        {
            lock (_workLiveCoalesceGate)
            {
                _pendingWorkTextDelta.Clear();
                _pendingWorkThinkingActivity = null;
                _pendingWorkStructuralRefresh = false;
            }
            _liveStreamingTaskId = null;

            if (!_closing && _store is not null)
            {
                try
                {
                    var snapshot = await InStorageAsync(() =>
                        (Thread: _store.ListThreads().FirstOrDefault(t => t.Id == threadId),
                         Turns: _store.GetTurns(threadId)));
                    if (snapshot.Thread is not null && _thread?.Id == threadId)
                    {
                        _thread = snapshot.Thread;
                        ThreadHeading.Text = snapshot.Thread.Title;
                        RenderTurns(snapshot.Turns, scrollToEnd: false);
                    }
                    await RefreshThreadListAsync();
                }
                catch (Exception)
                {
                }

                await LoadActiveProjectAssetsAsync();
                if (WorkspaceInspectorPane?.IsVisible == true)
                    await RefreshExplorerAsync();

                await RefreshWorkSurfaceAsync(preferTaskId: latestTaskId ?? _selectedWorkTask?.Id);
                await RefreshDocumentPreviewArtifactPickerAsync();
                if (!string.IsNullOrWhiteSpace(latestTaskId) && _selectedWorkTask is not null)
                {
                    InvalidateCommittedTaskPreviewPaths(_selectedWorkTask);
                    QueueModeAndDraftSave(forceModeSnapshot: true);
                }
            }

            if (noticeMessage is not null && !_closing)
                ShowNotice(noticeMessage, noticeAction, noticeCode);

            _stream = null;
            stream.Cancel.Dispose();
            if (!_closing)
                RefreshControls();
        }
    }

    // ==================== Inline Approval Resolution ====================

    private void ApprovePlanBannerClicked(object? sender, RoutedEventArgs e)
    {
        var pendingPlan = _selectedWorkTask?.Approvals.FirstOrDefault(static a =>
            a.Status == WorkApprovalStatus.Pending &&
            a.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase));
        if (pendingPlan is not null)
        {
            _ = SafeResolveWorkPolicyApprovalInUiAsync(pendingPlan.Id, "allow_once", autoResume: true);
        }
    }

    internal async Task SafeResolveWorkPolicyApprovalInUiAsync(
        string approvalId,
        string decision,
        bool autoResume = true)
    {
        try
        {
            await ResolveWorkPolicyApprovalInUiAsync(approvalId, decision, autoResume);
        }
        catch (WorkspaceException ex)
        {
            if (!_closing)
                ShowNotice(ex.Message, "work_approval", ex.ErrorCode);
        }
    }

    internal async Task SafeResolvePendingWorkApprovalInUiAsync(
        string approvalId,
        CodexApprovalDecision decision)
    {
        try
        {
            await ResolvePendingWorkApprovalAsync(approvalId, decision);
            ClearNotice();
        }
        catch (WorkspaceException ex)
        {
            if (!_closing)
            {
                ShowNotice(ex.Message, "work_approval", ex.ErrorCode);
                await RefreshWorkSurfaceAsync(preferTaskId: _selectedWorkTask?.Id);
            }
        }
        catch (Exception)
        {
            if (!_closing)
                ShowNotice("Could not submit approval decision.", "work_approval", "operation_failed");
        }
    }

    internal void RunApprovalButtonActionOnUi(Panel buttonContainer, string approvalId, Func<Task> action)
    {
        if (string.IsNullOrWhiteSpace(approvalId) || _closing)
            return;

        if (!_inFlightApprovalIds.TryAdd(approvalId, 1))
            return;

        buttonContainer.IsEnabled = false;
        foreach (var childBtn in buttonContainer.Children.OfType<Button>())
            childBtn.IsEnabled = false;

        _ = ExecuteGuardedApprovalButtonActionAsync(buttonContainer, approvalId, action);
    }

    private async Task ExecuteGuardedApprovalButtonActionAsync(Panel buttonContainer, string approvalId, Func<Task> action)
    {
        bool faulted = false;
        try
        {
            await action();
        }
        catch (Exception)
        {
            faulted = true;
        }
        finally
        {
            _inFlightApprovalIds.TryRemove(approvalId, out _);
            if (faulted && !_closing && TopLevel.GetTopLevel(buttonContainer) is not null)
            {
                buttonContainer.IsEnabled = true;
                foreach (var childBtn in buttonContainer.Children.OfType<Button>())
                    childBtn.IsEnabled = true;
            }
        }
    }

    internal async Task<WorkApprovalRecord?> ResolveWorkPolicyApprovalInUiAsync(
        string approvalId,
        string decision,
        bool autoResume = true)
    {
        if (_workCoordinator is null || _workspaceStore is null)
            return null;

        var proj = _activeProject ?? await InStorageAsync(() => _workspaceStore.EnsureGeneralWorkScopeProject());

        var existing = await InStorageAsync(() => _workCoordinator.Store.RequireWorkApproval(approvalId));
        if (existing.Status != WorkApprovalStatus.Pending)
            return existing;

        if (existing.Source == WorkApprovalSource.CodexNative)
        {
            var (codexDec, _) = WorkAgentRunner.ParseCliApprovalDecision(decision);
            return await ResolvePendingWorkApprovalAsync(approvalId, codexDec);
        }

        var runner = EnsureWorkAgentRunner();
        if (runner is null)
            return null;

        // R2.1 (m5-continuous-approval-resume): Attempt in-place live waiter resolution FIRST so an active
        // WorkAgentRunner wakes seamlessly on the same WorkAgentRunRecord without spawning a duplicate run.
        if (runner.TrySubmitLiveApprovalDecision(proj.Id, approvalId, decision, out var liveResolved))
        {
            ClearNotice();
            await RefreshWorkSurfaceAsync(preferTaskId: liveResolved.Approval.TaskId);
            if (WorkspaceInspectorPane?.IsVisible == true)
                await RefreshExplorerAsync();
            RefreshControls();
            return liveResolved.Approval;
        }

        var latestCheck = await InStorageAsync(() => _workCoordinator.Store.RequireWorkApproval(approvalId));
        if (latestCheck.Status != WorkApprovalStatus.Pending)
        {
            await RefreshWorkSurfaceAsync(preferTaskId: latestCheck.TaskId);
            RefreshControls();
            return latestCheck;
        }

        var (resolved, normalizedDecision, grantId) = await InStorageAsync(() =>
            runner.ResolveApprovalWithGrant(proj.Id, approvalId, decision));

        ClearNotice();
        await RefreshWorkSurfaceAsync(preferTaskId: resolved.TaskId);

        if (autoResume &&
            await TryExecuteStandaloneConnectorApprovalInUiAsync(proj, resolved, normalizedDecision, grantId))
        {
            return resolved;
        }

        if (autoResume &&
            await TryExecuteStandaloneM8ApprovalInUiAsync(proj, resolved, normalizedDecision, grantId))
        {
            return resolved;
        }

        bool hasColdCheckpoint = !string.IsNullOrWhiteSpace(resolved.TaskId) &&
                                 await InStorageAsync(() => _workspaceStore?.GetWorkAgentCheckpoint(resolved.TaskId!) is not null);
        bool shouldResumeRunner = (autoResume && normalizedDecision != "deny") ||
                                  (normalizedDecision == "deny" && hasColdCheckpoint);

        if (shouldResumeRunner &&
            _stream is null &&
            !_closing &&
            _thread is { } thread)
        {
            bool isPlanApproval = normalizedDecision != "deny" &&
                                  (resolved.RequestIdKey ?? "").StartsWith("plan:", StringComparison.OrdinalIgnoreCase);
            var stream = new ReplyStream("work-resume-" + Guid.NewGuid().ToString("N"));
            _stream = stream;
            RefreshControls();

            stream.Work = RunWorkAgentPromptCoreAsync(
                stream: stream,
                project: proj,
                threadId: thread.Id,
                prompt: null,
                connection: SelectedConnection,
                explicitTaskId: resolved.TaskId,
                policy: _selectedWorkExecutionPolicy,
                approvePlan: isPlanApproval,
                resume: true);
        }

        return resolved;
    }

    // ==================== Unified Chronological & Grouped Work Stream Rendering ====================

    internal bool IsActivityBlockExpanded(string activityId)
    {
        var item = _workStreamActivities.FirstOrDefault(a => string.Equals(a.Id, activityId, StringComparison.Ordinal));
        if (item is null)
            return _expandedActivityIds.Contains(activityId);

        return item.IsCollapsedByDefault
            ? _expandedActivityIds.Contains(item.Id)
            : !_expandedActivityIds.Contains("collapsed:" + item.Id);
    }

    internal bool ToggleStepGroupExpandedInUi(string groupKey)
    {
        bool expanded;
        if (!_expandedStepGroupIds.Add(groupKey))
        {
            _expandedStepGroupIds.Remove(groupKey);
            expanded = false;
        }
        else
        {
            expanded = true;
        }

        RenderUnifiedWorkStreamOnUi();
        return expanded;
    }

    internal bool ToggleActivityBlockExpandedInUi(string activityId)
    {
        var item = _workStreamActivities.FirstOrDefault(a => string.Equals(activityId, a.Id, StringComparison.Ordinal));
        bool nextExpanded;
        if (item is null || item.IsCollapsedByDefault)
        {
            if (!_expandedActivityIds.Add(activityId))
            {
                _expandedActivityIds.Remove(activityId);
                nextExpanded = false;
            }
            else
            {
                nextExpanded = true;
            }
        }
        else
        {
            string collapseKey = "collapsed:" + activityId;
            if (_expandedActivityIds.Add(collapseKey))
                nextExpanded = false;
            else
            {
                _expandedActivityIds.Remove(collapseKey);
                nextExpanded = true;
            }
        }

        // R2.2 (SPEC §3.2.C.5): Auto-expand parent step group if a grouped child activity is expanded directly.
        if (nextExpanded && _activityToParentGroupKey.TryGetValue(activityId, out string? parentGroupKey))
        {
            _expandedStepGroupIds.Add(parentGroupKey);
        }

        RenderUnifiedWorkStreamOnUi();
        return nextExpanded;
    }

    private static string NormalizeTextForStreamDedup(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        var sb = new StringBuilder(raw.Length);
        bool lastWasSpace = true;
        foreach (char c in raw)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!lastWasSpace)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                lastWasSpace = false;
            }
        }

        return sb.ToString().Trim();
    }

    private static string FormatSynthesizedApprovalTitle(WorkApprovalRecord approval)
    {
        string kindTag = WorkAgentRunner.FormatCliApprovalKind(approval);
        return kindTag switch
        {
            "plan" => "Plan ready for approval",
            "codex_native" => string.IsNullOrWhiteSpace(approval.Command)
                ? "Codex permission request"
                : $"Codex command approval · {approval.Command}",
            "browser_submit" => "Confirm browser form submission",
            "browser_handoff" => "Browser handoff required",
            "computer_use" => "Desktop Computer Use approval",
            "host_file" => "Host folder access approval",
            "host_destructive" => "Confirm destructive host action",
            "powershell" => "PowerShell execution approval",
            _ => !string.IsNullOrWhiteSpace(approval.Command)
                ? $"Approve command · {approval.Command}"
                : !string.IsNullOrWhiteSpace(approval.GrantRoot)
                    ? $"Approve access · {approval.GrantRoot}"
                    : "Permission required"
        };
    }

    private static bool IsCompletedGroupableToolActivity(WorkActivityItemRecord act)
    {
        if (act.Kind is not (WorkActivityKind.Thinking or WorkActivityKind.Read or WorkActivityKind.Search or WorkActivityKind.Command))
            return false;

        if (!string.IsNullOrWhiteSpace(act.ApprovalId))
            return false;

        string status = (act.Status ?? "").Trim();
        return status.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("complete", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("succeeded", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("ok", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatStepGroupSummary(IReadOnlyList<WorkActivityItemRecord> group)
    {
        int thoughts = 0;
        int reads = 0;
        int searches = 0;
        int commands = 0;
        int actions = 0;

        foreach (var item in group)
        {
            switch (item.Kind)
            {
                case WorkActivityKind.Thinking:
                    thoughts++;
                    break;
                case WorkActivityKind.Read:
                    reads++;
                    break;
                case WorkActivityKind.Search:
                    searches++;
                    break;
                case WorkActivityKind.Command:
                    if (!string.IsNullOrWhiteSpace(item.CommandRunId))
                        commands++;
                    else
                        actions++;
                    break;
                default:
                    actions++;
                    break;
            }
        }

        var parts = new List<string>(4);
        if (thoughts > 0)
            parts.Add(thoughts == 1 ? "thought" : $"{thoughts} thoughts");
        if (reads > 0)
            parts.Add(reads == 1 ? "read 1 file" : $"read {reads} files");
        if (searches > 0)
            parts.Add(searches == 1 ? "1 search" : $"{searches} searches");
        if (commands > 0)
            parts.Add(commands == 1 ? "ran 1 command" : $"ran {commands} commands");
        if (actions > 0)
            parts.Add(actions == 1 ? "1 tool step" : $"{actions} tool steps");

        string detail = parts.Count > 0 ? $" · {string.Join(", ", parts)}" : "";
        return $"Completed {group.Count} steps{detail}";
    }

    private static bool IsSyntheticApprovalPlaceholderText(string? text, bool hasApprovals)
    {
        if (!hasApprovals || string.IsNullOrWhiteSpace(text))
            return false;

        string trimmed = text.Trim();
        return (trimmed.StartsWith("Approve ", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Waiting for approval", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Action paused awaiting approval", StringComparison.OrdinalIgnoreCase)) &&
               trimmed.Length <= 220;
    }

    private void RenderUnifiedWorkStreamOnUi()
    {
        if (WorkStreamItemsPanel is null)
            return;

        var taskApprovals = _selectedWorkTask?.Approvals ?? [];
        bool hasPendingPlanGate = taskApprovals.Any(static a =>
            a.Status == WorkApprovalStatus.Pending &&
            (a.RequestIdKey ?? "").StartsWith("plan:", StringComparison.OrdinalIgnoreCase));
        if (WorkPlanApprovalBanner is not null)
            WorkPlanApprovalBanner.IsVisible = hasPendingPlanGate;
        if (ApprovePlanBannerButton is not null)
            ApprovePlanBannerButton.IsVisible = hasPendingPlanGate;

        _latestWorkAssistantMessageCard = null;
        _latestWorkAssistantTurnId = null;
        _latestWorkAssistantEntryIndex = -1;
        _latestWorkAssistantTurnListIndex = -1;
        _latestWorkAssistantCards = null;
        _latestWorkAssistantCitations = null;
        _activityToParentGroupKey.Clear();
        _currentStepGroupKeys.Clear();

        _mutableWorkStreamTurns = _workStreamTurns as List<ChatTurn> ?? [.. _workStreamTurns];
        _workStreamTurns = _mutableWorkStreamTurns;
        var turns = _mutableWorkStreamTurns;
        var rawActivities = _workStreamActivities;

        // R2.2 (SPEC §3.2.C.1): Synthesize inline approval stream records for ALL pending/Codex/standalone approvals
        // that do not already have a WorkActivityKind.Approval record, anchored at approval.CreatedUtc.
        var existingApprovalIds = new HashSet<string>(
            rawActivities
                .Where(static a => a.Kind == WorkActivityKind.Approval && !string.IsNullOrWhiteSpace(a.ApprovalId))
                .Select(static a => a.ApprovalId!),
            StringComparer.Ordinal);

        var combinedActivities = new List<WorkActivityItemRecord>(rawActivities.Count + taskApprovals.Count);
        combinedActivities.AddRange(rawActivities);

        foreach (var approval in taskApprovals)
        {
            if (existingApprovalIds.Contains(approval.Id))
                continue;

            if (approval.Status != WorkApprovalStatus.Pending &&
                approval.Source != WorkApprovalSource.CodexNative)
            {
                continue;
            }

            combinedActivities.Add(new WorkActivityItemRecord(
                Id: "syn_approval_" + approval.Id,
                ProjectId: approval.ProjectId,
                TaskId: approval.TaskId,
                ThreadId: _thread?.Id,
                TurnId: null,
                AgentRunId: null,
                SequenceOrder: int.MaxValue - 500,
                Kind: WorkActivityKind.Approval,
                Title: FormatSynthesizedApprovalTitle(approval),
                Summary: approval.Reason ?? approval.GrantRoot ?? approval.Command ?? "",
                BodyText: approval.Command ?? approval.GrantRoot ?? approval.Reason ?? "",
                TargetPath: approval.GrantRoot,
                LinesAdded: 0,
                LinesRemoved: 0,
                Status: approval.Status == WorkApprovalStatus.Pending
                    ? "pending"
                    : WorkFormatters.FormatApprovalStatus(approval.Status),
                IsCollapsedByDefault: approval.Status != WorkApprovalStatus.Pending,
                StagedChangeId: null,
                CommandRunId: null,
                ApprovalId: approval.Id,
                CreatedUtc: approval.CreatedUtc,
                UpdatedUtc: approval.ResolvedUtc ?? approval.CreatedUtc));
        }

        // R2.2 (SPEC §3.2.C.3): Strict monotonic (CreatedUtc, SequenceOrder) ordering (never UpdatedUtc).
        combinedActivities.Sort(static (a, b) =>
        {
            int cmp = a.CreatedUtc.CompareTo(b.CreatedUtc);
            if (cmp != 0)
                return cmp;
            cmp = a.SequenceOrder.CompareTo(b.SequenceOrder);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Id, b.Id);
        });

        var allArtifactCards = new List<ConversationArtifactCard>();
        var cardsByTurn = new Dictionary<string, List<ConversationArtifactCard>>(StringComparer.Ordinal);
        if (_workspaceStore is not null && !_closing)
        {
            try
            {
                var seenCardIds = new HashSet<string>(StringComparer.Ordinal);
                if (_thread is { } curThread)
                {
                    foreach (var c in _workspaceStore.ListConversationArtifactCards(threadId: curThread.Id))
                    {
                        if (seenCardIds.Add(c.Id))
                            allArtifactCards.Add(c);
                    }
                }
                if (_selectedWorkTask is { } curTask)
                {
                    foreach (var c in _workspaceStore.ListConversationArtifactCards(projectId: _activeProject?.Id, taskId: curTask.Id))
                    {
                        if (seenCardIds.Add(c.Id))
                            allArtifactCards.Add(c);
                    }
                }
                foreach (var c in allArtifactCards)
                {
                    if (!string.IsNullOrWhiteSpace(c.TurnId))
                    {
                        if (!cardsByTurn.TryGetValue(c.TurnId!, out var cList))
                        {
                            cList = [];
                            cardsByTurn[c.TurnId!] = cList;
                        }
                        cList.Add(c);
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        var renderedCardIds = new HashSet<string>(StringComparer.Ordinal);
        var citationsByTurn = BuildThreadCitationsByTurn(_activeProject?.Id, _thread?.Id, out var unlinkedCitations);
        string? lastWorkAssistantTurnId = turns.LastOrDefault(static t => t.Role == "assistant")?.Id;
        bool hasUserTurn = turns.Any(static t => t.Role == "user");
        bool canRegenLatest = _ready && !_busy && !_closing && _stream is null && hasUserTurn;

        // Build deduplication lookups for ChatTurn user prompts & assistant messages
        var userTurnIds = new HashSet<string>(StringComparer.Ordinal);
        var userNormalizedPrompts = new HashSet<string>(StringComparer.Ordinal);
        var assistantTurnIdsWithContent = new HashSet<string>(StringComparer.Ordinal);
        var assistantNormalizedTexts = new HashSet<string>(StringComparer.Ordinal);

        foreach (var t in turns)
        {
            if (t.Role == "user")
            {
                userTurnIds.Add(t.Id);
                string norm = NormalizeTextForStreamDedup(t.Text);
                if (norm.Length > 0)
                    userNormalizedPrompts.Add(norm);
            }
            else if (t.Role == "assistant" && !string.IsNullOrWhiteSpace(t.Text))
            {
                assistantTurnIdsWithContent.Add(t.Id);
                string norm = NormalizeTextForStreamDedup(t.Text);
                if (norm.Length > 0)
                    assistantNormalizedTexts.Add(norm);
            }
        }

        // Partition activities into turn-bound buckets vs unattached chronological items
        var knownTurnIdSet = new HashSet<string>(turns.Select(static t => t.Id), StringComparer.Ordinal);
        var activitiesByTurn = new Dictionary<string, List<WorkActivityItemRecord>>(StringComparer.Ordinal);
        var unattachedActivities = new List<WorkActivityItemRecord>();

        foreach (var act in combinedActivities)
        {
            if (!string.IsNullOrWhiteSpace(act.TurnId) && knownTurnIdSet.Contains(act.TurnId!))
            {
                if (!activitiesByTurn.TryGetValue(act.TurnId!, out var bucket))
                {
                    bucket = [];
                    activitiesByTurn[act.TurnId!] = bucket;
                }
                bucket.Add(act);
            }
            else
            {
                unattachedActivities.Add(act);
            }
        }

        // Estimate turn timestamps from linked activities so unattached items (e.g. standalone/Codex approvals)
        // interleave at their exact chronological position between turns rather than piling at the end.
        var turnMaxTimeByIndex = new long[turns.Count];
        var turnMinTimeByIndex = new long[turns.Count];
        for (int i = 0; i < turns.Count; i++)
        {
            if (activitiesByTurn.TryGetValue(turns[i].Id, out var b) && b.Count > 0)
            {
                turnMinTimeByIndex[i] = b.Min(static a => a.CreatedUtc);
                turnMaxTimeByIndex[i] = b.Max(static a => a.CreatedUtc);
            }
            else if (turns[i].Role == "user" && i + 1 < turns.Count &&
                     turns[i + 1].Role == "assistant" &&
                     activitiesByTurn.TryGetValue(turns[i + 1].Id, out var nextB) && nextB.Count > 0)
            {
                long startTs = nextB.Min(static a => a.CreatedUtc);
                turnMinTimeByIndex[i] = startTs;
                turnMaxTimeByIndex[i] = startTs;
            }
        }

        // Propagate monotonic bounds for turns without linked activity timestamps
        long runningTs = 0;
        for (int i = 0; i < turns.Count; i++)
        {
            if (turnMinTimeByIndex[i] <= 0)
                turnMinTimeByIndex[i] = runningTs;
            if (turnMaxTimeByIndex[i] < turnMinTimeByIndex[i])
                turnMaxTimeByIndex[i] = turnMinTimeByIndex[i];
            runningTs = Math.Max(runningTs, turnMaxTimeByIndex[i]);
        }
        // Backfill leading zero-timestamp turns using earliest future non-zero turn timestamp
        long nextKnownTs = long.MaxValue;
        for (int i = turns.Count - 1; i >= 0; i--)
        {
            if (turnMinTimeByIndex[i] > 0)
                nextKnownTs = turnMinTimeByIndex[i];
            else if (nextKnownTs < long.MaxValue)
            {
                turnMinTimeByIndex[i] = nextKnownTs - 1;
                turnMaxTimeByIndex[i] = nextKnownTs - 1;
            }
        }

        var virtualEntries = new List<VirtualStreamEntry>(turns.Count + combinedActivities.Count + 4);
        int unattachedIdx = 0;
        int latestAssistantEntryIndex = -1;
        bool hasAnyApprovals = taskApprovals.Count > 0;

        void FlushUnattachedBefore(long cutoffTimestampInclusive)
        {
            var slice = new List<WorkActivityItemRecord>();
            while (unattachedIdx < unattachedActivities.Count &&
                   unattachedActivities[unattachedIdx].CreatedUtc <= cutoffTimestampInclusive)
            {
                slice.Add(unattachedActivities[unattachedIdx]);
                unattachedIdx++;
            }

            if (slice.Count > 0)
            {
                AppendActivitySequenceEntries(
                    slice,
                    userTurnIds,
                    userNormalizedPrompts,
                    assistantTurnIdsWithContent,
                    assistantNormalizedTexts,
                    hasAnyApprovals,
                    allArtifactCards,
                    emitInlineEditsSummary: true,
                    virtualEntries);
            }
        }

        for (int i = 0; i < turns.Count; i++)
        {
            var turn = turns[i];
            long turnStartTs = turnMinTimeByIndex[i];
            if (turnStartTs > 0)
                FlushUnattachedBefore(turnStartTs - 1);

            if (turn.Role == "user")
            {
                List<ExternalCitationRecord>? userCites = null;
                if (citationsByTurn is not null && citationsByTurn.TryGetValue(turn.Id, out var matchedUserCites))
                    userCites = matchedUserCites;

                virtualEntries.Add(CreateWorkUserTurnVirtualEntry(turn, userCites));
                continue;
            }

            if (activitiesByTurn.TryGetValue(turn.Id, out var linkedActivities) && linkedActivities.Count > 0)
            {
                AppendActivitySequenceEntries(
                    linkedActivities,
                    userTurnIds,
                    userNormalizedPrompts,
                    assistantTurnIdsWithContent,
                    assistantNormalizedTexts,
                    hasAnyApprovals,
                    allArtifactCards,
                    emitInlineEditsSummary: true,
                    virtualEntries);
            }

            // Flush any standalone activities that occurred during this assistant turn window before its final prose
            if (turnMaxTimeByIndex[i] > 0 && (i + 1 >= turns.Count || turnMinTimeByIndex[i + 1] > turnMaxTimeByIndex[i]))
            {
                FlushUnattachedBefore(turnMaxTimeByIndex[i]);
            }

            cardsByTurn.TryGetValue(turn.Id, out var linkedCards);
            List<ExternalCitationRecord>? assistantCites = null;
            if (citationsByTurn is not null && citationsByTurn.TryGetValue(turn.Id, out var matchedAstCites))
                assistantCites = [.. matchedAstCites];
            if (unlinkedCitations is { Count: > 0 } && turn.Id == lastWorkAssistantTurnId)
            {
                assistantCites ??= [];
                assistantCites.AddRange(unlinkedCitations);
                unlinkedCitations = null;
            }

            if (!string.IsNullOrWhiteSpace(turn.Text) || turn.Status is "streaming" or "failed" or "interrupted")
            {
                if (linkedCards is not null)
                {
                    foreach (var card in linkedCards)
                        renderedCardIds.Add(card.Id);
                }

                bool isLatestAst = turn.Id == lastWorkAssistantTurnId;
                if (isLatestAst)
                {
                    _latestWorkAssistantTurnId = turn.Id;
                    _latestWorkAssistantTurnListIndex = i;
                    _latestWorkAssistantCards = linkedCards;
                    _latestWorkAssistantCitations = assistantCites;
                }
                latestAssistantEntryIndex = virtualEntries.Count;
                virtualEntries.Add(CreateWorkAssistantTurnVirtualEntry(
                    turn,
                    linkedCards,
                    assistantCites,
                    showRegenerate: isLatestAst && canRegenLatest,
                    canRegenerate: isLatestAst && canRegenLatest));
            }

            if (linkedCards is not null)
            {
                foreach (var card in linkedCards)
                {
                    if (renderedCardIds.Add(card.Id))
                    {
                        var capturedCard = card;
                        virtualEntries.Add(new VirtualStreamEntry(
                            Key: "artcard:" + capturedCard.Id,
                            PoolKey: "",
                            EstimatedHeight: 68.0,
                            CreateControl: () => MessageCard.BuildArtifactCardControl(
                                capturedCard,
                                QueueOpenArtifactCardInPreviewAsync),
                            Data: capturedCard));
                    }
                }
            }
        }

        // Flush any remaining standalone activities after the last turn
        if (unattachedIdx < unattachedActivities.Count)
        {
            var tailSlice = unattachedActivities.GetRange(unattachedIdx, unattachedActivities.Count - unattachedIdx);
            AppendActivitySequenceEntries(
                tailSlice,
                userTurnIds,
                userNormalizedPrompts,
                assistantTurnIdsWithContent,
                assistantNormalizedTexts,
                hasAnyApprovals,
                allArtifactCards,
                emitInlineEditsSummary: true,
                virtualEntries);
        }

        if (virtualEntries.Count > 0 &&
            _activeChangesSummary is { TouchedFilesCount: > 0 } summary &&
            !combinedActivities.Any(static a => a.Kind == WorkActivityKind.Edit))
        {
            if (HasNonZeroChangesInSummary(summary))
            {
                var capturedSummary = summary;
                virtualEntries.Add(new VirtualStreamEntry(
                    Key: "changes-summary:" + summary.ProjectId,
                    PoolKey: "",
                    EstimatedHeight: 84.0,
                    CreateControl: () => BuildSummaryFromChangesSummaryCard(capturedSummary) ?? new Border(),
                    Data: capturedSummary));
            }
        }

        foreach (var unrenderedCard in allArtifactCards.Where(c => !renderedCardIds.Contains(c.Id)))
        {
            renderedCardIds.Add(unrenderedCard.Id);
            var capturedCard = unrenderedCard;
            virtualEntries.Add(new VirtualStreamEntry(
                Key: "artcard:" + capturedCard.Id,
                PoolKey: "",
                EstimatedHeight: 68.0,
                CreateControl: () => MessageCard.BuildArtifactCardControl(
                    capturedCard,
                    QueueOpenArtifactCardInPreviewAsync),
                Data: capturedCard));
        }

        if (unlinkedCitations is { Count: > 0 })
        {
            var capturedCites = unlinkedCitations;
            virtualEntries.Add(new VirtualStreamEntry(
                Key: "unlinked-citations",
                PoolKey: "",
                EstimatedHeight: 36.0,
                CreateControl: () => MessageCard.BuildCitationBadgesWrap(
                    capturedCites,
                    QueueOpenCitationInPreviewAsync)));
        }

        _latestWorkAssistantEntryIndex = latestAssistantEntryIndex;
        bool followBottom = _stream is not null && IsFollowingWorkStream();
        WorkStreamItemsPanel.SetVirtualizedItems(virtualEntries, scrollToEnd: followBottom);
        if (followBottom)
            ScrollWorkStreamToBottom();

        if (latestAssistantEntryIndex >= 0 &&
            WorkStreamItemsPanel.TryGetRealizedControl(latestAssistantEntryIndex) is MessageCard realizedAst &&
            string.Equals(realizedAst.TurnId, _latestWorkAssistantTurnId, StringComparison.Ordinal))
        {
            _latestWorkAssistantMessageCard = realizedAst;
            _latestWorkAssistantMessageCard.SetCanRegenerate(canRegenLatest);
        }
    }

    private void UpdateLatestWorkCardCanRegenerate(bool canRegenerate)
    {
        if (_latestWorkAssistantEntryIndex >= 0 &&
            _latestWorkAssistantTurnListIndex >= 0 &&
            _mutableWorkStreamTurns is not null &&
            _latestWorkAssistantTurnListIndex < _mutableWorkStreamTurns.Count)
        {
            var latestTurn = _mutableWorkStreamTurns[_latestWorkAssistantTurnListIndex];
            WorkStreamItemsPanel?.UpdateVirtualizedEntryData(
                _latestWorkAssistantEntryIndex,
                CreateWorkAssistantTurnVirtualEntry(
                    latestTurn,
                    _latestWorkAssistantCards,
                    _latestWorkAssistantCitations,
                    showRegenerate: canRegenerate,
                    canRegenerate: canRegenerate));
        }

        if (_latestWorkAssistantEntryIndex >= 0 &&
            _latestWorkAssistantTurnId is not null &&
            WorkStreamItemsPanel?.TryGetRealizedControl(_latestWorkAssistantEntryIndex) is MessageCard realized &&
            string.Equals(realized.TurnId, _latestWorkAssistantTurnId, StringComparison.Ordinal))
        {
            _latestWorkAssistantMessageCard = realized;
            realized.SetCanRegenerate(canRegenerate);
        }
        else
        {
            _latestWorkAssistantMessageCard = null;
        }
    }

    private bool TryApplyLiveWorkCoalescedDeltasInPlaceOnUi(string deltaChunk, WorkActivityItemRecord? thinkAct)
    {
        if (WorkStreamItemsPanel is null)
            return false;

        bool follow = IsFollowingWorkStream();

        if (thinkAct is not null)
        {
            if (!WorkStreamItemsPanel.TryFindIndexByKey("act:" + thinkAct.Id, out int thinkIdx))
                return false;

            WorkStreamItemsPanel.UpdateVirtualizedEntryData(
                thinkIdx,
                CreateWorkActivityVirtualEntry(thinkAct),
                updateEstimatedHeightIfOffscreen: true);

            if (WorkStreamItemsPanel.TryGetRealizedControl(thinkIdx) is not null)
            {
                WorkStreamItemsPanel.ReplaceRealizedControlInPlace(thinkIdx, BuildWorkActivityBlockCard(thinkAct));
            }
            WorkStreamItemsPanel.NotifyRealizedItemContentChanged(thinkIdx, keepPinnedToBottom: follow);
        }

        if (!string.IsNullOrEmpty(deltaChunk))
        {
            if (!ApplyLiveWorkAssistantDeltaOnUi(deltaChunk, follow))
                return false;
        }
        else if (follow && thinkAct is not null)
        {
            ScrollWorkStreamToBottom();
        }

        return true;
    }

    internal bool ApplyLiveWorkAssistantDeltaOnUi(string deltaText, bool? followOverride = null)
    {
        if (WorkStreamItemsPanel is null ||
            _mutableWorkStreamTurns is null ||
            _latestWorkAssistantTurnListIndex < 0 ||
            _latestWorkAssistantTurnListIndex >= _mutableWorkStreamTurns.Count ||
            _latestWorkAssistantEntryIndex < 0 ||
            _latestWorkAssistantEntryIndex >= WorkStreamItemsPanel.VirtualItemCount)
        {
            return false;
        }

        bool follow = followOverride ?? IsFollowingWorkStream();
        var prevTurn = _mutableWorkStreamTurns[_latestWorkAssistantTurnListIndex];
        if (prevTurn.Role != "assistant")
            return false;

        string nextText = (prevTurn.Text ?? "") + deltaText;
        var updatedTurn = prevTurn with
        {
            Text = nextText,
            Status = "streaming"
        };
        _mutableWorkStreamTurns[_latestWorkAssistantTurnListIndex] = updatedTurn;
        _latestWorkAssistantTurnId = updatedTurn.Id;

        WorkStreamItemsPanel.UpdateVirtualizedEntryData(
            _latestWorkAssistantEntryIndex,
            CreateWorkAssistantTurnVirtualEntry(
                updatedTurn,
                _latestWorkAssistantCards,
                _latestWorkAssistantCitations,
                showRegenerate: false,
                canRegenerate: false),
            updateEstimatedHeightIfOffscreen: true);

        if (WorkStreamItemsPanel.TryGetRealizedControl(_latestWorkAssistantEntryIndex) is MessageCard realizedCard &&
            string.Equals(realizedCard.TurnId, updatedTurn.Id, StringComparison.Ordinal))
        {
            realizedCard.Update(nextText, "streaming", updatedTurn.Usage);
        }

        WorkStreamItemsPanel.NotifyRealizedItemContentChanged(_latestWorkAssistantEntryIndex, keepPinnedToBottom: follow);
        if (follow)
            ScrollWorkStreamToBottom();

        return true;
    }

    private bool IsFollowingWorkStream() =>
        WorkStreamItemsPanel is not null
            ? (WorkStreamItemsPanel.Extent.Height - WorkStreamItemsPanel.Viewport.Height - WorkStreamItemsPanel.Offset.Y < 64.0)
            : (WorkScrollViewer is null || WorkScrollViewer.Extent.Height - WorkScrollViewer.Viewport.Height - WorkScrollViewer.Offset.Y < 64.0);

    private static bool HasNonZeroChangesInSummary(WorkChangesSummary summary) =>
        summary.Changes.Any(static c => !(c.LinesAdded == 0 && c.LinesRemoved == 0 && WorkAgentRunner.HasBinaryDocumentExtension(c.RelativePath)));

    private void AppendActivitySequenceEntries(
        IReadOnlyList<WorkActivityItemRecord> slice,
        HashSet<string> userTurnIds,
        HashSet<string> userNormalizedPrompts,
        HashSet<string> assistantTurnIdsWithContent,
        HashSet<string> assistantNormalizedTexts,
        bool hasAnyApprovals,
        IReadOnlyList<ConversationArtifactCard> allArtifactCards,
        bool emitInlineEditsSummary,
        List<VirtualStreamEntry> sink)
    {
        var pendingGroup = new List<WorkActivityItemRecord>();
        var sliceEdits = new List<WorkActivityItemRecord>();

        void FlushPendingGroup()
        {
            if (pendingGroup.Count == 0)
                return;

            if (pendingGroup.Count == 1)
            {
                var single = pendingGroup[0];
                pendingGroup.Clear();
                sink.Add(CreateWorkActivityVirtualEntry(single));
                return;
            }

            var groupSnapshot = pendingGroup.ToArray();
            pendingGroup.Clear();
            string groupKey = "step-group:" + groupSnapshot[0].Id;
            _currentStepGroupKeys.Add(groupKey);
            foreach (var member in groupSnapshot)
            {
                _activityToParentGroupKey[member.Id] = groupKey;
            }

            bool isExpanded = _expandedStepGroupIds.Contains(groupKey);
            double expandedChildBonus = isExpanded ? groupSnapshot.Count(m => IsActivityBlockExpanded(m.Id)) * 64.0 : 0.0;
            sink.Add(new VirtualStreamEntry(
                Key: groupKey,
                PoolKey: "",
                EstimatedHeight: isExpanded ? 42.0 + (groupSnapshot.Length * 46.0) + expandedChildBonus : 38.0,
                CreateControl: () => BuildCollapsibleStepGroupCard(groupKey, groupSnapshot),
                Data: groupSnapshot));
        }

        foreach (var act in slice)
        {
            // R2.2 (SPEC §3.2.C.2): Deduplicate UserPrompt & AssistantMessage against ChatTurns and synthetic placeholders
            if (act.Kind == WorkActivityKind.UserPrompt)
            {
                if ((!string.IsNullOrWhiteSpace(act.TurnId) && userTurnIds.Contains(act.TurnId!)) ||
                    userNormalizedPrompts.Contains(NormalizeTextForStreamDedup(act.BodyText)))
                {
                    continue;
                }

                FlushPendingGroup();
                var capturedPrompt = act;
                sink.Add(new VirtualStreamEntry(
                    Key: "act:" + capturedPrompt.Id,
                    PoolKey: "",
                    EstimatedHeight: 72.0,
                    CreateControl: () => BuildStandaloneUserPromptActivityCard(capturedPrompt),
                    Data: capturedPrompt));
                continue;
            }

            if (act.Kind == WorkActivityKind.AssistantMessage)
            {
                if ((!string.IsNullOrWhiteSpace(act.TurnId) && assistantTurnIdsWithContent.Contains(act.TurnId!)) ||
                    assistantNormalizedTexts.Contains(NormalizeTextForStreamDedup(act.BodyText)) ||
                    IsSyntheticApprovalPlaceholderText(act.BodyText, hasAnyApprovals))
                {
                    continue;
                }

                FlushPendingGroup();
                if (emitInlineEditsSummary && sliceEdits.Count > 0)
                {
                    var editsBeforeAst = sliceEdits.ToArray();
                    sliceEdits.Clear();
                    sink.Add(CreateInlineEditedFilesSummaryVirtualEntry(editsBeforeAst));
                }

                var capturedAst = act;
                sink.Add(new VirtualStreamEntry(
                    Key: "act:" + capturedAst.Id,
                    PoolKey: "",
                    EstimatedHeight: 84.0,
                    CreateControl: () => BuildStandaloneAssistantActivityCard(capturedAst, allArtifactCards),
                    Data: capturedAst));
                continue;
            }

            if (WorkAgentRunner.IsZeroStatBinaryArtifactEdit(act))
                continue;

            if (act.Kind == WorkActivityKind.Edit)
                sliceEdits.Add(act);

            // R2.2 (SPEC §3.2.C.4): Group consecutive completed non-approval exploratory/command tool steps
            if (IsCompletedGroupableToolActivity(act))
            {
                pendingGroup.Add(act);
                continue;
            }

            FlushPendingGroup();
            sink.Add(CreateWorkActivityVirtualEntry(act));
        }

        FlushPendingGroup();

        if (emitInlineEditsSummary && sliceEdits.Count > 0)
        {
            var remainingEdits = sliceEdits.ToArray();
            sink.Add(CreateInlineEditedFilesSummaryVirtualEntry(remainingEdits));
        }
    }

    private VirtualStreamEntry CreateWorkUserTurnVirtualEntry(
        ChatTurn turn,
        IReadOnlyList<ExternalCitationRecord>? citations)
    {
        return new VirtualStreamEntry(
            Key: "wturn:" + turn.Id,
            PoolKey: WorkUserCardPoolKey,
            EstimatedHeight: 68.0 + Math.Min(320.0, ((turn.Text?.Length ?? 0) / 72) * 20.0),
            CreateControl: () => BuildWorkUserTurnCard(turn, citations),
            RecycleControl: ctrl =>
            {
                ((MessageCard)ctrl).BindTurn(
                    turn,
                    artifactCards: null,
                    showRegenerate: false,
                    citations: citations);
            },
            Data: turn);
    }

    private VirtualStreamEntry CreateWorkAssistantTurnVirtualEntry(
        ChatTurn turn,
        IReadOnlyList<ConversationArtifactCard>? linkedCards,
        IReadOnlyList<ExternalCitationRecord>? citations,
        bool showRegenerate,
        bool canRegenerate)
    {
        return new VirtualStreamEntry(
            Key: "wturn:" + turn.Id,
            PoolKey: WorkAssistantCardPoolKey,
            EstimatedHeight: 92.0 + Math.Min(540.0, ((turn.Text?.Length ?? 0) / 72) * 20.0) + ((linkedCards?.Count ?? 0) * 60.0),
            CreateControl: () =>
            {
                bool showNow = string.Equals(turn.Id, _latestWorkAssistantTurnId, StringComparison.Ordinal) && _currentCanRegenerateLatest;
                var card = new MessageCard(
                    turn,
                    CopyReplyAsync,
                    artifactCards: linkedCards,
                    openArtifactCard: QueueOpenArtifactCardInPreviewAsync,
                    openAttachment: QueueOpenAttachmentInPreviewAsync,
                    onRegenerate: () => StartAction(() => StartReplyAsync(regenerate: true)),
                    showRegenerate: showNow || showRegenerate,
                    onSandboxLinkClick: (uri, tid) =>
                    {
                        StartAction(async () => { _ = await HandleMessageLinkClickAsync(uri, tid); });
                        return Task.CompletedTask;
                    },
                    citations: citations,
                    openCitation: QueueOpenCitationInPreviewAsync);
                card.SetCanRegenerate(showNow || canRegenerate);
                return card;
            },
            RecycleControl: ctrl =>
            {
                bool showNow = string.Equals(turn.Id, _latestWorkAssistantTurnId, StringComparison.Ordinal) && _currentCanRegenerateLatest;
                var card = (MessageCard)ctrl;
                card.BindTurn(
                    turn,
                    artifactCards: linkedCards,
                    showRegenerate: showNow,
                    citations: citations);
                card.SetCanRegenerate(showNow);
            },
            Data: turn);
    }

    private VirtualStreamEntry CreateWorkActivityVirtualEntry(WorkActivityItemRecord act)
    {
        bool expanded = IsActivityBlockExpanded(act.Id);
        double estH = act.Kind == WorkActivityKind.Approval
            ? 112.0
            : expanded ? 108.0 : 42.0;

        return new VirtualStreamEntry(
            Key: "act:" + act.Id,
            PoolKey: "",
            EstimatedHeight: estH,
            CreateControl: () => BuildWorkActivityBlockCard(act),
            Data: act);
    }

    private VirtualStreamEntry CreateInlineEditedFilesSummaryVirtualEntry(IReadOnlyList<WorkActivityItemRecord> edits)
    {
        string key = "edited-summary:" + edits[0].Id;
        return new VirtualStreamEntry(
            Key: key,
            PoolKey: "",
            EstimatedHeight: 54.0 + Math.Min(180.0, edits.Count * 22.0),
            CreateControl: () => BuildInlineEditedFilesSummaryCard(edits),
            Data: edits);
    }

    private Control BuildCollapsibleStepGroupCard(string groupKey, IReadOnlyList<WorkActivityItemRecord> groupItems)
    {
        bool expanded = _expandedStepGroupIds.Contains(groupKey);
        string chevron = expanded ? "▾" : "▸";
        string summaryLabel = FormatStepGroupSummary(groupItems);

        var toggleBtn = new Button
        {
            Content = $"{chevron}  {summaryLabel}",
            FontSize = 12,
            FontWeight = FontWeight.Medium,
            Foreground = Palette("SecondaryInk"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(8, 4),
            MinHeight = 28
        };
        toggleBtn.Classes.Add("quiet");
        toggleBtn.Classes.Add("tabular");
        AutomationProperties.SetName(toggleBtn, $"Toggle step group ({summaryLabel})");
        string capturedKey = groupKey;
        toggleBtn.Click += (_, _) => ToggleStepGroupExpandedInUi(capturedKey);

        var childrenStack = new StackPanel
        {
            Tag = "step-group-body:" + groupKey,
            IsVisible = expanded,
            Spacing = 6,
            Margin = new Thickness(8, 4, 2, 4)
        };

        // Keep child activity cards and their tags in the logical tree even when collapsed (SPEC §3.2.C.5)
        foreach (var childAct in groupItems)
        {
            childrenStack.Children.Add(BuildWorkActivityBlockCard(childAct));
        }

        var rootStack = new StackPanel
        {
            Spacing = 2,
            Children = { toggleBtn, childrenStack }
        };

        var border = new Border
        {
            Tag = groupKey,
            Background = Palette("Sidebar"),
            BorderBrush = Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4, 2),
            Child = rootStack
        };
        AutomationProperties.SetName(border, summaryLabel);
        return border;
    }

    private Control BuildWorkUserTurnCard(ChatTurn turn, IReadOnlyList<ExternalCitationRecord>? citations = null)
    {
        return new MessageCard(
            turn,
            CopyReplyAsync,
            openAttachment: QueueOpenAttachmentInPreviewAsync,
            citations: citations,
            openCitation: QueueOpenCitationInPreviewAsync);
    }

    private Control BuildStandaloneUserPromptActivityCard(WorkActivityItemRecord act)
    {
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(new TextBlock
        {
            Text = "You · Work prompt",
            FontWeight = FontWeight.SemiBold,
            FontSize = 12,
            Foreground = Palette("SecondaryInk")
        });
        stack.Children.Add(new SelectableTextBlock
        {
            Text = act.BodyText,
            FontSize = 14,
            LineHeight = 24.0,
            Padding = new Thickness(0, 1, 0, 3),
            ClipToBounds = false,
            TextWrapping = TextWrapping.Wrap
        });

        return new Border
        {
            Background = Palette("UserBubble"),
            BorderBrush = Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 10),
            Child = stack
        };
    }

    private Control BuildStandaloneAssistantActivityCard(
        WorkActivityItemRecord act,
        IReadOnlyList<ConversationArtifactCard>? artifactCards = null)
    {
        var (cleanText, sandboxLinks) = MessageCard.PrepareAssistantDisplayContent(act.BodyText, artifactCards);
        var stack = new StackPanel { Spacing = 5 };
        stack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(act.Title) ? "Work agent" : act.Title,
            FontWeight = FontWeight.SemiBold,
            FontSize = 12,
            Foreground = Palette("SecondaryInk")
        });
        if (!string.IsNullOrWhiteSpace(cleanText))
        {
            var markdownPresenter = new MarkdownMessagePresenter
            {
                CopyCodeHandler = CopyReplyAsync
            };
            markdownPresenter.SetMarkdown(cleanText, isStreaming: false);
            stack.Children.Add(markdownPresenter);
        }
        if (sandboxLinks.Count > 0)
        {
            stack.Children.Add(MessageCard.BuildSandboxLinkButtonsWrap(
                sandboxLinks,
                act.TurnId,
                (uri, tid) =>
                {
                    StartAction(async () => { _ = await HandleMessageLinkClickAsync(uri, tid); });
                    return Task.CompletedTask;
                },
                artifactCards,
                QueueOpenArtifactCardInPreviewAsync));
        }

        return new Border
        {
            Background = Palette("Card"),
            BorderBrush = Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10),
            Child = stack
        };
    }

    private static bool IsAutomationPreviewActivity(WorkActivityItemRecord act)
    {
        string title = act.Title ?? "";
        string summary = act.Summary ?? "";
        string target = act.TargetPath ?? "";
        return title.Contains("browser", StringComparison.OrdinalIgnoreCase) ||
               title.Contains("snapshot", StringComparison.OrdinalIgnoreCase) ||
               title.Contains("screen", StringComparison.OrdinalIgnoreCase) ||
               title.Contains("navigate", StringComparison.OrdinalIgnoreCase) ||
               summary.Contains("browser", StringComparison.OrdinalIgnoreCase) ||
               summary.Contains("snapshot", StringComparison.OrdinalIgnoreCase) ||
               target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
               target.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    private Control BuildWorkActivityBlockCard(WorkActivityItemRecord act)
    {
        bool expanded = IsActivityBlockExpanded(act.Id);
        string chevron = expanded ? "▾" : "▸";
        string kindBadgeText = act.Kind switch
        {
            WorkActivityKind.Thinking => "Thinking",
            WorkActivityKind.PlanUpdated => "Plan",
            WorkActivityKind.Read => "Read",
            WorkActivityKind.Search => "Search",
            WorkActivityKind.Edit => "Edit",
            WorkActivityKind.Command => !string.IsNullOrWhiteSpace(act.CommandRunId) ? "Command" : "Step",
            WorkActivityKind.Subagent => "Subagent",
            WorkActivityKind.Approval => "Approval",
            WorkActivityKind.Notice => "Notice",
            _ => WorkAgentFormatters.FormatActivityKind(act.Kind)
        };

        var headerWrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var toggleBtn = new Button
        {
            Content = $"{chevron} {act.Title}",
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Padding = new Thickness(6, 2),
            Margin = new Thickness(0, 0, 6, 0)
        };
        toggleBtn.Classes.Add("quiet");
        string capturedId = act.Id;
        AutomationProperties.SetName(toggleBtn, $"Toggle {kindBadgeText} activity {act.Title}");
        toggleBtn.Click += (_, _) => ToggleActivityBlockExpandedInUi(capturedId);
        headerWrap.Children.Add(toggleBtn);

        headerWrap.Children.Add(WorkspaceDialogs.CreateBadge(
            kindBadgeText,
            highlight: act.Kind == WorkActivityKind.Approval && string.Equals(act.Status, "pending", StringComparison.OrdinalIgnoreCase)));

        if (act.Kind == WorkActivityKind.Edit || act.LinesAdded > 0 || act.LinesRemoved > 0)
        {
            headerWrap.Children.Add(CreateDiffDeltaBadge(act.LinesAdded, act.LinesRemoved));
        }

        if (!string.IsNullOrWhiteSpace(act.Summary))
        {
            headerWrap.Children.Add(new TextBlock
            {
                Text = act.Summary,
                FontSize = 11,
                Foreground = Palette("SecondaryInk"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 340
            });
        }

        var actionBar = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        // R2.2 (SPEC §3.2.C.6): Contextual action buttons only — Terminal ONLY when CommandRunId is present!
        if (act.Kind == WorkActivityKind.Edit && !string.IsNullOrWhiteSpace(act.TargetPath))
        {
            string relPath = act.TargetPath!;
            var viewDiffBtn = CreateCompactStreamButton("View diff", () => StartAction(() => OpenDiffForFileInUiAsync(relPath)));
            actionBar.Children.Add(viewDiffBtn);

            if (!string.IsNullOrWhiteSpace(act.StagedChangeId))
            {
                string scId = act.StagedChangeId!;
                var matchedSc = _activeStagedChanges.FirstOrDefault(s => string.Equals(s.Id, scId, StringComparison.Ordinal));
                if (matchedSc is { Status: WorkStagedChangeStatus.Staged })
                {
                    actionBar.Children.Add(CreateCompactStreamButton("Apply", () => StartAction(() => ApplyChangeInUiAsync(scId)), primary: true));
                }
                if (matchedSc is { Status: WorkStagedChangeStatus.Staged or WorkStagedChangeStatus.Committed })
                {
                    actionBar.Children.Add(CreateCompactStreamButton("Revert", () => StartAction(() => RevertChangeInUiAsync(scId))));
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(act.CommandRunId))
        {
            string cmdId = act.CommandRunId!;
            actionBar.Children.Add(CreateCompactStreamButton("Terminal", () => StartAction(async () =>
            {
                _selectedCommandRunId = cmdId;
                await OpenWorkDockTabAsync("activity");
            })));

            var snap = _workCoordinator?.CommandRunner.GetLiveCommandSnapshot(cmdId)
                       ?? _m8AutomationRuntime?.PowerShellRunner.GetLiveSnapshot(cmdId);
            if (snap is { IsRunning: true })
            {
                string stopCid = cmdId;
                actionBar.Children.Add(CreateCompactStreamButton("Stop", () => _ = StopRunningCommandInUiAsync(stopCid), primary: true));
            }
        }
        else if (act.Kind == WorkActivityKind.Read && !string.IsNullOrWhiteSpace(act.TargetPath) && act.TargetPath != ".")
        {
            string relPath = act.TargetPath!;
            actionBar.Children.Add(CreateCompactStreamButton("Preview", () => StartAction(() => PreviewTreeNodeInUiAsync(relPath))));
        }
        else if (act.Kind == WorkActivityKind.Command && IsAutomationPreviewActivity(act))
        {
            actionBar.Children.Add(CreateCompactStreamButton("Preview", () => StartAction(ShowAutomationPreviewInDockAsync)));
        }
        else if (act.Kind == WorkActivityKind.Command)
        {
            actionBar.Children.Add(CreateCompactStreamButton("Activity", () => StartAction(() => OpenWorkDockTabAsync("activity"))));
        }
        else if (act.Kind == WorkActivityKind.Subagent)
        {
            string? subRunId = act.AgentRunId;
            actionBar.Children.Add(CreateCompactStreamButton("Inspect", () => StartAction(async () =>
            {
                if (!string.IsNullOrWhiteSpace(subRunId))
                    _selectedAgentRunId = subRunId;
                await OpenWorkDockTabAsync("activity");
            })));

            if (!string.IsNullOrWhiteSpace(subRunId))
            {
                var subRun = _activeProjectAgentRuns.FirstOrDefault(r => string.Equals(r.Id, subRunId, StringComparison.Ordinal));
                if (subRun is { Status: WorkAgentRunStatus.Running or WorkAgentRunStatus.WaitingApproval })
                {
                    string stopAid = subRunId!;
                    actionBar.Children.Add(CreateCompactStreamButton("Stop", () => _ = StopAgentRunInUiAsync(stopAid), primary: true));
                }
            }
        }

        var topGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8
        };
        topGrid.Children.Add(headerWrap);
        Grid.SetColumn(actionBar, 1);
        topGrid.Children.Add(actionBar);

        var outerStack = new StackPanel { Spacing = 6, Children = { topGrid } };

        // Inline Approval actions & rich M8 / Codex / Smart-Scope disclosure (always visible when pending)
        bool suppressRawBodyForM8Approval = false;
        if (act.Kind == WorkActivityKind.Approval && !string.IsNullOrWhiteSpace(act.ApprovalId))
        {
            string aid = act.ApprovalId!;
            var approvalRec = _selectedWorkTask?.Approvals.FirstOrDefault(a => string.Equals(a.Id, aid, StringComparison.Ordinal));
            if (approvalRec is not null && IsM8ApprovalKindTag(WorkAgentRunner.FormatCliApprovalKind(approvalRec)))
            {
                outerStack.Children.Add(BuildM8ApprovalDetailsAndActionsControl(
                    approvalRec,
                    includeActionButtons: approvalRec.Status == WorkApprovalStatus.Pending));
                suppressRawBodyForM8Approval = true;
            }
            else if (approvalRec is { Source: WorkApprovalSource.CodexNative })
            {
                var detailParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(approvalRec.Command))
                    detailParts.Add($"Command: {approvalRec.Command}");
                if (!string.IsNullOrWhiteSpace(approvalRec.WorkingDirectory))
                    detailParts.Add($"Working dir: {approvalRec.WorkingDirectory}");
                if (!string.IsNullOrWhiteSpace(approvalRec.Reason))
                    detailParts.Add($"Reason: {approvalRec.Reason}");

                if (detailParts.Count > 0)
                {
                    outerStack.Children.Add(new SelectableTextBlock
                    {
                        Text = string.Join(" · ", detailParts),
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap
                    });
                }

                if (approvalRec.Status == WorkApprovalStatus.Pending)
                {
                    var codexBtns = new WrapPanel { Orientation = Orientation.Horizontal };
                    codexBtns.Children.Add(CreateCompactStreamButton(
                        "Accept",
                        () => RunApprovalButtonActionOnUi(codexBtns, aid, () => SafeResolvePendingWorkApprovalInUiAsync(aid, CodexApprovalDecision.Accept)),
                        primary: true));
                    codexBtns.Children.Add(CreateCompactStreamButton(
                        "Accept for session",
                        () => RunApprovalButtonActionOnUi(codexBtns, aid, () => SafeResolvePendingWorkApprovalInUiAsync(aid, CodexApprovalDecision.AcceptForSession))));
                    codexBtns.Children.Add(CreateCompactStreamButton(
                        "Decline",
                        () => RunApprovalButtonActionOnUi(codexBtns, aid, () => SafeResolvePendingWorkApprovalInUiAsync(aid, CodexApprovalDecision.Decline))));
                    codexBtns.Children.Add(CreateCompactStreamButton(
                        "Cancel",
                        () => RunApprovalButtonActionOnUi(codexBtns, aid, () => SafeResolvePendingWorkApprovalInUiAsync(aid, CodexApprovalDecision.Cancel))));
                    outerStack.Children.Add(codexBtns);
                }

                suppressRawBodyForM8Approval = true;
            }
            else if (approvalRec is { Status: WorkApprovalStatus.Pending })
            {
                var approvalBtns = new WrapPanel { Orientation = Orientation.Horizontal };
                bool isPlan = (approvalRec.RequestIdKey ?? "").StartsWith("plan:", StringComparison.OrdinalIgnoreCase);
                approvalBtns.Children.Add(CreateCompactStreamButton(
                    isPlan ? "Approve plan" : "Allow once",
                    () => RunApprovalButtonActionOnUi(approvalBtns, aid, () => SafeResolveWorkPolicyApprovalInUiAsync(aid, "allow_once", autoResume: true)),
                    primary: true));
                if (!isPlan)
                {
                    approvalBtns.Children.Add(CreateCompactStreamButton(
                        "Allow for this task",
                        () => RunApprovalButtonActionOnUi(approvalBtns, aid, () => SafeResolveWorkPolicyApprovalInUiAsync(aid, "allow_task", autoResume: true))));
                }
                approvalBtns.Children.Add(CreateCompactStreamButton(
                    "Allow in project",
                    () => RunApprovalButtonActionOnUi(approvalBtns, aid, () => SafeResolveWorkPolicyApprovalInUiAsync(aid, "allow_project", autoResume: true))));
                approvalBtns.Children.Add(CreateCompactStreamButton(
                    "Deny",
                    () => RunApprovalButtonActionOnUi(approvalBtns, aid, () => SafeResolveWorkPolicyApprovalInUiAsync(aid, "deny", autoResume: false))));
                outerStack.Children.Add(approvalBtns);
            }
        }

        var bodyPanel = new Border
        {
            Tag = "activity-body:" + act.Id,
            IsVisible = !suppressRawBodyForM8Approval && expanded && !string.IsNullOrWhiteSpace(act.BodyText),
            Background = Palette("Paper"),
            BorderBrush = Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7),
            Child = new SelectableTextBlock
            {
                Text = act.BodyText,
                FontSize = 11,
                FontFamily = act.Kind is WorkActivityKind.Edit or WorkActivityKind.Command or WorkActivityKind.Read
                    ? new FontFamily("Cascadia Mono, Consolas, monospace")
                    : FontFamily.Default,
                TextWrapping = act.Kind == WorkActivityKind.Edit ? TextWrapping.NoWrap : TextWrapping.Wrap
            }
        };
        outerStack.Children.Add(bodyPanel);

        bool highlightBorder = act.Kind == WorkActivityKind.Approval &&
                               string.Equals(act.Status, "pending", StringComparison.OrdinalIgnoreCase);

        var card = new Border
        {
            Tag = act,
            Background = Palette(highlightBorder ? "Blush" : "Card"),
            BorderBrush = Palette(highlightBorder ? "AccentRose" : "Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7),
            Child = outerStack
        };
        AutomationProperties.SetName(card, $"{kindBadgeText}: {act.Title}");
        return card;
    }

    private Control BuildInlineEditedFilesSummaryCard(IReadOnlyList<WorkActivityItemRecord> editActivities)
    {
        int totalAdded = editActivities.Sum(static e => e.LinesAdded);
        int totalRemoved = editActivities.Sum(static e => e.LinesRemoved);
        var distinctPaths = editActivities
            .Select(static e => e.TargetPath)
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        int fileCount = Math.Max(1, distinctPaths.Length);

        var headerLeft = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        headerLeft.Children.Add(new TextBlock
        {
            Text = $"Edited {fileCount} file{(fileCount == 1 ? "" : "s")}",
            FontWeight = FontWeight.SemiBold,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        });
        headerLeft.Children.Add(CreateDiffDeltaBadge(totalAdded, totalRemoved));

        var headerRight = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        headerRight.Children.Add(CreateCompactStreamButton("View changes", () => StartAction(() => OpenWorkDockTabAsync("changes")), primary: true));
        if (distinctPaths.FirstOrDefault() is { } firstFile)
        {
            headerRight.Children.Add(CreateCompactStreamButton("Version diff", () => StartAction(() => OpenDiffForFileInUiAsync(firstFile))));
        }
        headerRight.Children.Add(CreateCompactStreamButton("Undo", () => StartAction(RevertAllChangesInUiAsync)));

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8
        };
        headerGrid.Children.Add(headerLeft);
        Grid.SetColumn(headerRight, 1);
        headerGrid.Children.Add(headerRight);

        var filesStack = new StackPanel { Spacing = 3 };
        foreach (var group in editActivities
            .Where(static e => !string.IsNullOrWhiteSpace(e.TargetPath))
            .GroupBy(static e => e.TargetPath!, StringComparer.OrdinalIgnoreCase))
        {
            int added = group.Sum(static g => g.LinesAdded);
            int removed = group.Sum(static g => g.LinesRemoved);
            string rel = group.Key;
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 8
            };
            row.Children.Add(new SelectableTextBlock
            {
                Text = rel,
                FontSize = 11,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                VerticalAlignment = VerticalAlignment.Center
            });
            var delta = CreateDiffDeltaBadge(added, removed);
            Grid.SetColumn(delta, 1);
            row.Children.Add(delta);
            filesStack.Children.Add(row);
        }

        var content = new StackPanel { Spacing = 6, Children = { headerGrid, filesStack } };
        var card = new Border
        {
            Tag = "edited-files-summary",
            Background = Palette("Sidebar"),
            BorderBrush = Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8),
            Child = content
        };
        AutomationProperties.SetName(card, $"Edited {fileCount} files (+{totalAdded} -{totalRemoved})");
        return card;
    }

    private Control? BuildSummaryFromChangesSummaryCard(WorkChangesSummary summary)
    {
        var synthetic = summary.Changes
            .Where(static c => !(c.LinesAdded == 0 && c.LinesRemoved == 0 && WorkAgentRunner.HasBinaryDocumentExtension(c.RelativePath)))
            .Select(c => new WorkActivityItemRecord(
                Id: "syn_" + c.ChangeId,
                ProjectId: summary.ProjectId,
                TaskId: _selectedWorkTask?.Id,
                ThreadId: _thread?.Id,
                TurnId: null,
                AgentRunId: null,
                SequenceOrder: 0,
                Kind: WorkActivityKind.Edit,
                Title: $"Edited {c.RelativePath}",
                Summary: c.Status,
                BodyText: "",
                TargetPath: c.RelativePath,
                LinesAdded: c.LinesAdded,
                LinesRemoved: c.LinesRemoved,
                Status: c.Status,
                IsCollapsedByDefault: true,
                StagedChangeId: c.ChangeId,
                CommandRunId: null,
                ApprovalId: null,
                CreatedUtc: 0,
                UpdatedUtc: c.UpdatedUtc))
            .ToArray();

        return synthetic.Length == 0 ? null : BuildInlineEditedFilesSummaryCard(synthetic);
    }

    internal static Border CreateDiffDeltaBadge(int linesAdded, int linesRemoved)
    {
        var label = new TextBlock
        {
            Text = $"+{linesAdded.ToString(CultureInfo.InvariantCulture)} −{linesRemoved.ToString(CultureInfo.InvariantCulture)}",
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
            Foreground = Palette(linesRemoved > linesAdded ? "DiffRemovedInk" : (linesAdded > 0 ? "DiffAddedInk" : "Ink"))
        };
        label.Classes.Add("tabular");

        return new Border
        {
            CornerRadius = new CornerRadius(999),
            BorderThickness = new Thickness(1),
            BorderBrush = Palette("Rule"),
            Background = Palette("Paper"),
            Padding = new Thickness(7, 1),
            Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label
        };
    }

    private static Button CreateCompactStreamButton(string label, Action onClick, bool primary = false)
    {
        var btn = new Button
        {
            Content = label,
            FontSize = 11,
            MinHeight = 24,
            Padding = new Thickness(8, 2),
            Margin = new Thickness(0, 0, 4, 0)
        };
        btn.Classes.Add(primary ? "primary" : "quiet");
        AutomationProperties.SetName(btn, label);
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
