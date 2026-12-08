using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kittex.Core;

namespace Kittex.Desktop;

public partial class RemoteControlWindow : Window
{
    private readonly RemoteControlSessionHost? _sessionHost;
    private readonly KittexRemoteControlServer? _server;
    private readonly Func<IReadOnlyList<WorkspaceProject>> _getAllHostProjects;
    private readonly Action? _onClosedFocusRestore;

    private const int MaxLiveCommandOutputChars = 65_536;
    private const int MaxTrackedCommandBuffers = 64;

    private readonly Dictionary<string, StringBuilder> _liveStreamingTextByThread = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StringBuilder> _liveThinkingTextByThread = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StringBuilder> _liveCommandOutputByRunId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _commandRunIdsByThread = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedActivityIds = new(StringComparer.Ordinal);

    private DispatcherTimer? _liveDeltaTimer;
    private DispatcherTimer? _feedbackTimer;
    private bool _pendingLiveDeltaRender;
    private bool _isPairingTabActive;
    private bool _updatingThreadsList;
    private bool _updatingPolicyControls;
    private bool _isClosed;

    private string? _selectedThreadId;
    private RemoteThreadDetail? _selectedThreadDetail;
    private WorkApprovalRecord? _activePendingApproval;
    private MessageCard? _activeStreamingMessageCard;
    private MarkdownMessagePresenter? _activeWorkStreamingPresenter;

    internal Func<string, Task>? CustomClipboardSetterForSelfCheck { get; set; }
    internal string? CustomArtifactExportPathForSelfCheck { get; set; }
    internal string? LastCopiedTextForSelfCheck { get; private set; }
    internal string? LastExportedArtifactPathForSelfCheck { get; private set; }
    internal bool IsPairingTabActiveForSelfCheck => _isPairingTabActive;
    internal string? SelectedRemoteThreadIdForSelfCheck => _selectedThreadId;
    internal int LiveCommandBufferCountForSelfCheck => _liveCommandOutputByRunId.Count;

    public RemoteControlWindow()
        : this(null, null, null, null)
    {
    }

    internal RemoteControlWindow(
        RemoteControlSessionHost? sessionHost,
        KittexRemoteControlServer? server,
        Func<IReadOnlyList<WorkspaceProject>>? getAllHostProjects = null,
        Action? onClosedFocusRestore = null)
    {
        _sessionHost = sessionHost;
        _server = server;
        _getAllHostProjects = getAllHostProjects ?? (static () => []);
        _onClosedFocusRestore = onClosedFocusRestore;

        InitializeComponent();
        InitializePolicyPickerItems();

        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        ActualThemeVariantChanged += OnWindowThemeVariantChanged;

        if (_sessionHost is not null)
        {
            _sessionHost.LiveEventPublished += OnRemoteLiveEventPublished;
        }

        if (_server is not null)
        {
            _server.StatusChanged += OnServerStatusChanged;
        }

        Closed += OnRemoteWindowClosed;

        if (_sessionHost is not null)
        {
            RefreshAllOnUi(selectNewestIfNone: true);
        }
    }

    internal void ForceLayoutForSelfCheck(double width = 1040, double height = 700)
    {
        var targetSize = new Size(width, height);
        var targetRect = new Rect(0, 0, width, height);

        Width = width;
        Height = height;
        if (IsVisible)
        {
            ClientSize = targetSize;
        }

        UpdateLayout();
        Measure(targetSize);
        Arrange(targetRect);
        if (RemoteRootGrid is not null)
        {
            RemoteRootGrid.Measure(targetSize);
            RemoteRootGrid.Arrange(targetRect);
        }

        Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
        UpdateLayout();
        Measure(targetSize);
        Arrange(targetRect);
        if (RemoteRootGrid is not null)
        {
            RemoteRootGrid.Measure(targetSize);
            RemoteRootGrid.Arrange(targetRect);
        }
    }

    internal void SwitchTabInUi(bool showPairingTab)
    {
        _isPairingTabActive = showPairingTab;
        RemoteSessionsTabButton?.Classes.Set("active", !showPairingTab);
        RemotePairingTabButton?.Classes.Set("active", showPairingTab);

        if (RemoteSessionsViewGrid is not null)
            RemoteSessionsViewGrid.IsVisible = !showPairingTab;
        if (RemotePairingViewScrollViewer is not null)
            RemotePairingViewScrollViewer.IsVisible = showPairingTab;

        if (showPairingTab)
        {
            RefreshStatusAndPairingOnUi();
        }
        else
        {
            RefreshThreadsAndTranscriptOnUi(selectNewestIfNone: true);
        }
    }

    internal Task RefreshNowForSelfCheckAsync()
    {
        RefreshAllOnUi(selectNewestIfNone: true);
        return Task.CompletedTask;
    }

    // ==================== Lifecycle & Keyboard ====================

    private void OnRemoteWindowClosed(object? sender, EventArgs e)
    {
        if (_isClosed)
            return;

        _isClosed = true;
        _liveDeltaTimer?.Stop();
        _feedbackTimer?.Stop();
        _liveStreamingTextByThread.Clear();
        _liveThinkingTextByThread.Clear();
        _liveCommandOutputByRunId.Clear();
        _commandRunIdsByThread.Clear();
        ActualThemeVariantChanged -= OnWindowThemeVariantChanged;

        if (_sessionHost is not null)
        {
            _sessionHost.LiveEventPublished -= OnRemoteLiveEventPublished;
        }

        if (_server is not null)
        {
            _server.StatusChanged -= OnServerStatusChanged;
        }

        _onClosedFocusRestore?.Invoke();
    }

    private void OnWindowThemeVariantChanged(object? sender, EventArgs e)
    {
        if (_isClosed || _sessionHost is null)
            return;

        RefreshAllOnUi(selectNewestIfNone: false);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        if (RemoteCapabilityCeilingPicker is { IsDropDownOpen: true })
        {
            RemoteCapabilityCeilingPicker.IsDropDownOpen = false;
            e.Handled = true;
            return;
        }

        if (RemoteApprovalPolicyPicker is { IsDropDownOpen: true })
        {
            RemoteApprovalPolicyPicker.IsDropDownOpen = false;
            e.Handled = true;
            return;
        }

        e.Handled = true;
        Close();
    }

    // ==================== Live Event Subscriptions ====================

    private void OnServerStatusChanged(RemoteServerStatusSnapshot snapshot)
    {
        if (_isClosed)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_isClosed)
                return;

            ApplyStatusSnapshotOnUi(snapshot);
            if (_isPairingTabActive)
            {
                RefreshAuditLogOnUi();
            }
        });
    }

    private void OnRemoteLiveEventPublished(RemoteLiveEvent liveEvent)
    {
        if (_isClosed)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_isClosed || _sessionHost is null)
                return;

            HandleLiveEventOnUi(liveEvent);
        });
    }

    private void HandleLiveEventOnUi(RemoteLiveEvent ev)
    {
        string? threadId = ev.ThreadId;

        switch (ev.EventName)
        {
            case "turn_started":
            case "task_started":
            {
                if (!string.IsNullOrWhiteSpace(threadId))
                {
                    EvictLiveThreadBuffers(threadId);
                    _liveStreamingTextByThread[threadId!] = new StringBuilder();
                    if (string.IsNullOrWhiteSpace(_selectedThreadId))
                    {
                        _selectedThreadId = threadId;
                    }
                }

                RefreshThreadsAndTranscriptOnUi(selectNewestIfNone: true);
                break;
            }

            case "text_delta":
            {
                string delta = TryExtractPayloadString(ev.Payload, "delta") ?? "";
                if (!string.IsNullOrEmpty(delta) && !string.IsNullOrWhiteSpace(threadId))
                {
                    if (!_liveStreamingTextByThread.TryGetValue(threadId!, out var sb))
                    {
                        sb = new StringBuilder();
                        _liveStreamingTextByThread[threadId!] = sb;
                    }
                    sb.Append(delta);

                    if (string.IsNullOrWhiteSpace(_selectedThreadId))
                    {
                        _selectedThreadId = threadId;
                        RefreshThreadsAndTranscriptOnUi(selectNewestIfNone: true);
                        return;
                    }

                    if (string.Equals(_selectedThreadId, threadId, StringComparison.Ordinal))
                    {
                        ScheduleOrApplyLiveDeltaUpdateOnUi();
                    }
                }
                break;
            }

            case "thinking_delta":
            {
                string delta = TryExtractPayloadString(ev.Payload, "delta") ?? "";
                if (!string.IsNullOrEmpty(delta) && !string.IsNullOrWhiteSpace(threadId))
                {
                    if (!_liveThinkingTextByThread.TryGetValue(threadId!, out var sb))
                    {
                        sb = new StringBuilder();
                        _liveThinkingTextByThread[threadId!] = sb;
                    }
                    sb.Append(delta);

                    if (string.Equals(_selectedThreadId, threadId, StringComparison.Ordinal))
                    {
                        ScheduleOrApplyLiveDeltaUpdateOnUi();
                    }
                }
                break;
            }

            case "command_delta":
            {
                string? cmdRunId = TryExtractPayloadString(ev.Payload, "commandRunId");
                string delta = TryExtractPayloadString(ev.Payload, "delta") ?? "";
                if (!string.IsNullOrWhiteSpace(cmdRunId) && !string.IsNullOrEmpty(delta))
                {
                    string trimmedCmdId = cmdRunId.Trim();
                    if (!string.IsNullOrWhiteSpace(threadId))
                    {
                        string trimmedThreadId = threadId.Trim();
                        if (!_commandRunIdsByThread.TryGetValue(trimmedThreadId, out var runSet))
                        {
                            runSet = new HashSet<string>(StringComparer.Ordinal);
                            _commandRunIdsByThread[trimmedThreadId] = runSet;
                        }
                        runSet.Add(trimmedCmdId);
                    }

                    if (!_liveCommandOutputByRunId.TryGetValue(trimmedCmdId, out var sb))
                    {
                        if (_liveCommandOutputByRunId.Count >= MaxTrackedCommandBuffers)
                        {
                            string? oldestKey = _liveCommandOutputByRunId.Keys.FirstOrDefault();
                            if (oldestKey is not null)
                                EvictCommandRunBuffer(oldestKey);
                        }

                        sb = new StringBuilder();
                        _liveCommandOutputByRunId[trimmedCmdId] = sb;
                    }

                    AppendBoundedLiveCommandOutput(sb, delta);

                    if (string.Equals(_selectedThreadId, threadId, StringComparison.Ordinal))
                    {
                        ScheduleOrApplyLiveDeltaUpdateOnUi();
                    }
                }
                break;
            }

            case "approval_required":
            {
                if (!string.IsNullOrWhiteSpace(threadId))
                {
                    bool currentHasPending = _activePendingApproval is not null;
                    if (string.IsNullOrWhiteSpace(_selectedThreadId) || !currentHasPending)
                    {
                        _selectedThreadId = threadId;
                    }
                }

                FlushLiveDeltaTimer();
                RefreshThreadsAndTranscriptOnUi(selectNewestIfNone: true);
                if (_isPairingTabActive)
                {
                    RefreshAuditLogOnUi();
                }
                break;
            }

            case "chat_completed":
            case "work_completed":
            case "run_cancelled":
            case "chat_error":
            case "work_error":
            {
                if (!string.IsNullOrWhiteSpace(threadId))
                {
                    EvictLiveThreadBuffers(threadId);
                }
                else
                {
                    _liveCommandOutputByRunId.Clear();
                    _commandRunIdsByThread.Clear();
                }

                FlushLiveDeltaTimer();
                RefreshThreadsAndTranscriptOnUi(selectNewestIfNone: true);
                RefreshStatusAndPairingOnUi();
                break;
            }

            case "threads_changed":
            {
                string? action = TryExtractPayloadString(ev.Payload, "action");
                if (string.Equals(action, "cleared", StringComparison.OrdinalIgnoreCase))
                {
                    _liveStreamingTextByThread.Clear();
                    _liveThinkingTextByThread.Clear();
                    _liveCommandOutputByRunId.Clear();
                    _commandRunIdsByThread.Clear();
                }
                else if (string.Equals(action, "deleted", StringComparison.OrdinalIgnoreCase))
                {
                    EvictLiveThreadBuffers(threadId ?? TryExtractPayloadString(ev.Payload, "threadId"));
                }

                FlushLiveDeltaTimer();
                RefreshThreadsAndTranscriptOnUi(selectNewestIfNone: true);
                if (_isPairingTabActive)
                {
                    RefreshAuditLogOnUi();
                }
                break;
            }

            default:
            {
                FlushLiveDeltaTimer();
                RefreshThreadsAndTranscriptOnUi(selectNewestIfNone: true);
                if (_isPairingTabActive)
                {
                    RefreshAuditLogOnUi();
                }
                break;
            }
        }
    }

    private void ScheduleOrApplyLiveDeltaUpdateOnUi()
    {
        if (KittexBrandAccents.IsReducedMotionEnabled())
        {
            ApplyPendingLiveDeltaOnUi();
            return;
        }

        _pendingLiveDeltaRender = true;
        if (_liveDeltaTimer is null)
        {
            _liveDeltaTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            _liveDeltaTimer.Tick += (_, _) => FlushLiveDeltaTimer();
        }

        if (!_liveDeltaTimer.IsEnabled)
        {
            ApplyPendingLiveDeltaOnUi();
            _liveDeltaTimer.Start();
        }
    }

    private void FlushLiveDeltaTimer()
    {
        _liveDeltaTimer?.Stop();
        if (_pendingLiveDeltaRender)
        {
            ApplyPendingLiveDeltaOnUi();
        }
    }

    private void ApplyPendingLiveDeltaOnUi()
    {
        _pendingLiveDeltaRender = false;
        if (string.IsNullOrWhiteSpace(_selectedThreadId))
            return;

        if (_liveStreamingTextByThread.TryGetValue(_selectedThreadId!, out var textSb))
        {
            string currentText = textSb.ToString();
            if (_activeStreamingMessageCard is not null)
            {
                _activeStreamingMessageCard.Update(currentText, "streaming", null);
                ScrollTranscriptToBottomIfNearEnd();
                return;
            }

            if (_activeWorkStreamingPresenter is not null)
            {
                _activeWorkStreamingPresenter.SetMarkdown(currentText, isStreaming: true);
                ScrollTranscriptToBottomIfNearEnd();
                return;
            }
        }

        RenderSelectedThreadDetailOnUi(_selectedThreadId);
    }

    // ==================== Full & Targeted UI Refresh ====================

    private void InitializePolicyPickerItems()
    {
        _updatingPolicyControls = true;
        try
        {
            if (RemoteCapabilityCeilingPicker is not null)
            {
                RemoteCapabilityCeilingPicker.Items.Clear();
                RemoteCapabilityCeilingPicker.Items.Add(CreateComboItem(
                    RemoteControlFormatters.FormatCapabilityCeilingDisplay(RemoteCapabilityCeiling.ChatOnly),
                    RemoteCapabilityCeiling.ChatOnly));
                RemoteCapabilityCeilingPicker.Items.Add(CreateComboItem(
                    RemoteControlFormatters.FormatCapabilityCeilingDisplay(RemoteCapabilityCeiling.WorkspaceWork),
                    RemoteCapabilityCeiling.WorkspaceWork));
                RemoteCapabilityCeilingPicker.Items.Add(CreateComboItem(
                    RemoteControlFormatters.FormatCapabilityCeilingDisplay(RemoteCapabilityCeiling.FullHostControl),
                    RemoteCapabilityCeiling.FullHostControl));
            }

            if (RemoteApprovalPolicyPicker is not null)
            {
                RemoteApprovalPolicyPicker.Items.Clear();
                RemoteApprovalPolicyPicker.Items.Add(CreateComboItem(
                    RemoteControlFormatters.FormatApprovalPolicyDisplay(RemoteApprovalPolicy.RemoteOrHost),
                    RemoteApprovalPolicy.RemoteOrHost));
                RemoteApprovalPolicyPicker.Items.Add(CreateComboItem(
                    RemoteControlFormatters.FormatApprovalPolicyDisplay(RemoteApprovalPolicy.RequireHostApproval),
                    RemoteApprovalPolicy.RequireHostApproval));
            }
        }
        finally
        {
            _updatingPolicyControls = false;
        }
    }

    private static ComboBoxItem CreateComboItem(string label, object value)
    {
        var item = new ComboBoxItem
        {
            Content = label,
            Tag = value
        };
        AutomationProperties.SetName(item, label);
        return item;
    }

    private void RefreshAllOnUi(bool selectNewestIfNone)
    {
        if (_sessionHost is null || _isClosed)
            return;

        RefreshStatusAndPairingOnUi();
        RefreshThreadsAndTranscriptOnUi(selectNewestIfNone);
    }

    private void RefreshStatusAndPairingOnUi()
    {
        if (_sessionHost is null || _isClosed)
            return;

        RemoteServerStatusSnapshot snapshot = _server is not null
            ? _server.GetStatusSnapshot()
            : BuildFallbackStatusSnapshot(_sessionHost.ControlStore.GetSettings());

        ApplyStatusSnapshotOnUi(snapshot);
        RebuildSharedProjectsPanelOnUi(snapshot);
        RefreshAuditLogOnUi();
    }

    private static RemoteServerStatusSnapshot BuildFallbackStatusSnapshot(RemoteControlSettingsRecord settings) =>
        new(
            State: RemoteServerLifecycleState.Stopped,
            ConfiguredPort: settings.Port,
            BoundPort: null,
            AuthorizedPeerIp: RemoteControlStore.ExclusiveAuthorizedPeerIp,
            TlsProtocolSummary: "TLS 1.3 / 1.2",
            CertificateFingerprint: settings.CertificateFingerprintSha256,
            CertificateNotAfterUtcMs: settings.CertificateNotAfterUtcMs,
            TokenHint: settings.TokenHint,
            TokenRevision: settings.TokenRevision,
            CapabilityCeiling: settings.CapabilityCeiling,
            ApprovalPolicy: settings.ApprovalPolicy,
            AutoShareProjects: settings.AutoShareProjects,
            SharedProjectIds: settings.SharedProjectIds,
            ActiveSseConnections: 0,
            StatusMessage: $"Configured on TCP {settings.Port} · Authorized peer: {RemoteControlStore.ExclusiveAuthorizedPeerIp}",
            UpdatedUtcMs: settings.UpdatedUtcMs);

    private void ApplyStatusSnapshotOnUi(RemoteServerStatusSnapshot snapshot)
    {
        int effectivePort = snapshot.BoundPort ?? snapshot.ConfiguredPort;

        // Top-right read-only status badge
        if (RemoteLiveStatusBadge is not null && RemoteLiveStatusBadgeText is not null)
        {
            (string badgeText, string bgKey, string borderKey, string inkKey) = snapshot.State switch
            {
                RemoteServerLifecycleState.Listening => (
                    $"Always on · TCP {effectivePort} · Peer {snapshot.AuthorizedPeerIp}",
                    "StatusSuccessBg", "StatusSuccessBorder", "StatusSuccessInk"),
                RemoteServerLifecycleState.PortInUse => (
                    $"Port {snapshot.ConfiguredPort} in use (secondary instance) · Peer {snapshot.AuthorizedPeerIp}",
                    "StatusWarningBg", "StatusWarningBorder", "StatusWarningInk"),
                RemoteServerLifecycleState.Starting => (
                    $"Starting · TCP {snapshot.ConfiguredPort} · Peer {snapshot.AuthorizedPeerIp}",
                    "Blush", "Rule", "Ink"),
                RemoteServerLifecycleState.Faulted => (
                    $"Listener fault on TCP {snapshot.ConfiguredPort} · Peer {snapshot.AuthorizedPeerIp}",
                    "StatusDangerBg", "StatusDangerBorder", "StatusDangerInk"),
                _ => (
                    $"TCP {effectivePort} · Peer {snapshot.AuthorizedPeerIp}",
                    "Blush", "Rule", "Ink")
            };

            RemoteLiveStatusBadge.Background = App.ResolveBrush(bgKey);
            RemoteLiveStatusBadge.BorderBrush = App.ResolveBrush(borderKey);
            RemoteLiveStatusBadgeText.Foreground = App.ResolveBrush(inkKey);
            RemoteLiveStatusBadgeText.Text = badgeText;
            AutomationProperties.SetName(RemoteLiveStatusBadge, badgeText);
        }

        // Pairing & Access summary card
        if (RemoteEndpointStatusText is not null)
        {
            string activeStreamsSuffix = snapshot.ActiveSseConnections > 0
                ? $" · {snapshot.ActiveSseConnections} active stream(s)"
                : "";
            RemoteEndpointStatusText.Text = snapshot.State switch
            {
                RemoteServerLifecycleState.Listening =>
                    $"Listening on TCP {effectivePort} · TLS 1.3 · Authorized peer: {snapshot.AuthorizedPeerIp}{activeStreamsSuffix}",
                RemoteServerLifecycleState.PortInUse =>
                    $"TCP {snapshot.ConfiguredPort} already bound by primary Kittex instance · TLS 1.3 · Authorized peer: {snapshot.AuthorizedPeerIp}",
                _ =>
                    $"{snapshot.StatusMessage} · Authorized peer: {snapshot.AuthorizedPeerIp}"
            };
        }

        if (RemoteCertFingerprintText is not null)
        {
            string expiryText = snapshot.CertificateNotAfterUtcMs > 0
                ? $" · valid until {DateTimeOffset.FromUnixTimeMilliseconds(snapshot.CertificateNotAfterUtcMs):yyyy-MM-dd}"
                : "";
            RemoteCertFingerprintText.Text = $"{snapshot.CertificateFingerprint}{expiryText}";
        }

        if (RemoteTokenHintText is not null)
        {
            RemoteTokenHintText.Text = $"{snapshot.TokenHint} · rev {snapshot.TokenRevision}";
        }

        // Sync Policy Pickers without triggering mutation loop
        _updatingPolicyControls = true;
        try
        {
            if (RemoteCapabilityCeilingPicker is not null)
            {
                foreach (var obj in RemoteCapabilityCeilingPicker.Items)
                {
                    if (obj is ComboBoxItem { Tag: RemoteCapabilityCeiling cap } item && cap == snapshot.CapabilityCeiling)
                    {
                        RemoteCapabilityCeilingPicker.SelectedItem = item;
                        break;
                    }
                }
            }

            if (RemoteApprovalPolicyPicker is not null)
            {
                foreach (var obj in RemoteApprovalPolicyPicker.Items)
                {
                    if (obj is ComboBoxItem { Tag: RemoteApprovalPolicy pol } item && pol == snapshot.ApprovalPolicy)
                    {
                        RemoteApprovalPolicyPicker.SelectedItem = item;
                        break;
                    }
                }
            }

            if (RemoteAutoShareProjectsCheckBox is not null)
            {
                RemoteAutoShareProjectsCheckBox.IsChecked = snapshot.AutoShareProjects;
            }
        }
        finally
        {
            _updatingPolicyControls = false;
        }
    }

    private void RebuildSharedProjectsPanelOnUi(RemoteServerStatusSnapshot snapshot)
    {
        if (RemoteSharedProjectsPanel is null || _sessionHost is null)
            return;

        RemoteSharedProjectsPanel.Children.Clear();
        IReadOnlyList<WorkspaceProject> hostProjects;
        try
        {
            hostProjects = _getAllHostProjects() ?? [];
        }
        catch
        {
            hostProjects = [];
        }

        if (hostProjects.Count == 0)
        {
            RemoteSharedProjectsPanel.Children.Add(new TextBlock
            {
                Text = "No workspace projects configured in Kittex yet. Create a project in the main window to share it with 44.64.0.24.",
                FontSize = 12,
                Foreground = App.ResolveBrush("SecondaryInk"),
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        var sharedSet = new HashSet<string>(snapshot.SharedProjectIds, StringComparer.Ordinal);
        foreach (var proj in hostProjects)
        {
            string projectId = proj.Id;
            string rootSuffix = string.IsNullOrWhiteSpace(proj.RootPath)
                ? " (no folder)"
                : $" · {proj.RootPath}";
            string label = $"{proj.Name}{rootSuffix}";

            var cb = new CheckBox
            {
                Content = label,
                IsChecked = snapshot.AutoShareProjects || sharedSet.Contains(projectId),
                IsEnabled = !snapshot.AutoShareProjects,
                Tag = projectId
            };
            AutomationProperties.SetName(cb, $"Share project {proj.Name}");
            cb.Click += (_, _) => OnProjectShareCheckBoxToggled();
            RemoteSharedProjectsPanel.Children.Add(cb);
        }
    }

    private void RefreshAuditLogOnUi()
    {
        if (RemoteAuditLogList is null || _sessionHost is null)
            return;

        RemoteAuditLogList.Children.Clear();
        IReadOnlyList<RemoteAuditEventRecord> events;
        try
        {
            events = _sessionHost.ControlStore.ListAuditEvents(limit: 40);
        }
        catch
        {
            events = [];
        }

        if (events.Count == 0)
        {
            RemoteAuditLogList.Children.Add(new TextBlock
            {
                Text = "No security audit events recorded yet.",
                FontSize = 12,
                Foreground = App.ResolveBrush("SecondaryInk")
            });
            return;
        }

        foreach (var ev in events)
        {
            string timestamp = DateTimeOffset.FromUnixTimeMilliseconds(ev.CreatedUtcMs)
                .ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

            bool isSecurityAlert = ev.EventKind is "peer_ip_rejected" or "auth_failed" or "auth_rate_limited" or "tls_handshake_failed" or "approval_blocked_host_required";
            string badgeBg = isSecurityAlert ? "StatusDangerBg" : "Card";
            string badgeBorder = isSecurityAlert ? "StatusDangerBorder" : "Rule";
            string badgeInk = isSecurityAlert ? "StatusDangerInk" : "SecondaryInk";

            var kindBadge = new Border
            {
                Background = App.ResolveBrush(badgeBg),
                BorderBrush = App.ResolveBrush(badgeBorder),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = ev.EventKind,
                    FontSize = 11,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = App.ResolveBrush(badgeInk)
                }
            };

            var metaText = new SelectableTextBlock
            {
                Text = $"{timestamp} · peer {ev.PeerIp}",
                FontSize = 11,
                Foreground = App.ResolveBrush("SecondaryInk"),
                VerticalAlignment = VerticalAlignment.Center
            };
            metaText.Classes.Add("tabular");

            var headerRow = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    kindBadge,
                    new Border { Width = 8 },
                    metaText
                }
            };

            var summaryBlock = new SelectableTextBlock
            {
                Text = ev.Summary,
                FontSize = 12,
                Foreground = App.ResolveBrush("Ink"),
                TextWrapping = TextWrapping.Wrap
            };

            var itemBorder = new Border
            {
                Background = App.ResolveBrush("Card"),
                BorderBrush = App.ResolveBrush("Rule"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7),
                Child = new StackPanel
                {
                    Spacing = 3,
                    Children = { headerRow, summaryBlock }
                }
            };

            RemoteAuditLogList.Children.Add(itemBorder);
        }
    }

    private void RefreshThreadsAndTranscriptOnUi(bool selectNewestIfNone)
    {
        if (_sessionHost is null || _isClosed || RemoteThreadsListBox is null)
            return;

        IReadOnlyList<RemoteThreadSummaryDto> threads;
        try
        {
            threads = _sessionHost.ListRemoteThreads();
        }
        catch
        {
            threads = [];
        }

        if (threads.Count == 0)
        {
            _selectedThreadId = null;
        }
        else if (string.IsNullOrWhiteSpace(_selectedThreadId) ||
                 !threads.Any(t => string.Equals(t.Id, _selectedThreadId, StringComparison.Ordinal)))
        {
            _selectedThreadId = selectNewestIfNone ? threads[0].Id : null;
        }

        _updatingThreadsList = true;
        try
        {
            RemoteThreadsListBox.Items.Clear();
            ListBoxItem? selectedContainer = null;

            foreach (var thread in threads)
            {
                var item = BuildRemoteThreadListBoxItem(thread);
                RemoteThreadsListBox.Items.Add(item);
                if (string.Equals(thread.Id, _selectedThreadId, StringComparison.Ordinal))
                {
                    selectedContainer = item;
                }
            }

            RemoteThreadsListBox.SelectedItem = selectedContainer;
        }
        finally
        {
            _updatingThreadsList = false;
        }

        if (RemoteNoSessionsPanel is not null)
        {
            RemoteNoSessionsPanel.IsVisible = threads.Count == 0;
        }

        if (DeleteRemoteThreadButton is not null)
        {
            DeleteRemoteThreadButton.IsEnabled = _selectedThreadId is not null;
        }

        if (ClearRemoteHistoryButton is not null)
        {
            ClearRemoteHistoryButton.IsEnabled = threads.Count > 0;
        }

        RenderSelectedThreadDetailOnUi(_selectedThreadId);
    }

    private static ListBoxItem BuildRemoteThreadListBoxItem(RemoteThreadSummaryDto thread)
    {
        bool isWork = string.Equals(thread.Mode, "work", StringComparison.OrdinalIgnoreCase);
        string modeLabel = isWork ? "Work" : "Chat";
        string statusLabel = FormatLiveStatusDisplay(thread.LiveStatus, thread.PendingApprovalCount);
        string timeLabel = thread.UpdatedUtcMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(thread.UpdatedUtcMs).ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)
            : "";

        bool hasPending = thread.PendingApprovalCount > 0 ||
                          string.Equals(thread.LiveStatus, "waiting_approval", StringComparison.OrdinalIgnoreCase);
        bool isRunning = string.Equals(thread.LiveStatus, "streaming", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(thread.LiveStatus, "running", StringComparison.OrdinalIgnoreCase);

        var titleBlock = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(thread.Title) ? "Remote session" : thread.Title,
            FontSize = 12.5,
            FontWeight = FontWeight.Medium,
            Foreground = App.ResolveBrush("Ink"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var modeBadge = new Border
        {
            Background = App.ResolveBrush(isWork ? "Blush" : "Card"),
            BorderBrush = App.ResolveBrush(isWork ? "AccentRose" : "Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = modeLabel,
                FontSize = 10.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = App.ResolveBrush(isWork ? "AccentRose" : "SecondaryInk")
            }
        };

        string statusInkKey = hasPending ? "StatusWarningInk" : isRunning ? "AccentRose" : "SecondaryInk";
        var metaBlock = new TextBlock
        {
            Text = string.IsNullOrEmpty(timeLabel) ? statusLabel : $"{statusLabel} · {timeLabel}",
            FontSize = 11,
            Foreground = App.ResolveBrush(statusInkKey),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        metaBlock.Classes.Add("tabular");

        var metaRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 6,
            Children = { modeBadge }
        };
        Grid.SetColumn(metaBlock, 1);
        metaRow.Children.Add(metaBlock);

        var item = new ListBoxItem
        {
            Tag = thread.Id,
            Content = new StackPanel
            {
                Spacing = 3,
                Children = { titleBlock, metaRow }
            }
        };

        string a11yName = $"{titleBlock.Text} ({modeLabel}, {statusLabel})";
        AutomationProperties.SetName(item, a11yName);
        ToolTip.SetTip(item, a11yName);
        return item;
    }

    private static string FormatLiveStatusDisplay(string? liveStatus, int pendingApprovalCount)
    {
        if (pendingApprovalCount > 0)
            return $"Waiting approval ({pendingApprovalCount})";

        return (liveStatus ?? "idle").ToLowerInvariant() switch
        {
            "streaming" => "Streaming",
            "running" => "Running",
            "waiting_approval" => "Waiting approval",
            "completed" => "Completed",
            "interrupted" => "Interrupted",
            "cancelled" => "Cancelled",
            "failed" => "Failed",
            _ => "Idle"
        };
    }

    private void RenderSelectedThreadDetailOnUi(string? threadId)
    {
        _activeStreamingMessageCard = null;
        _activeWorkStreamingPresenter = null;

        if (_sessionHost is null || RemoteTranscriptItemsPanel is null)
            return;

        RemoteTranscriptItemsPanel.Children.Clear();

        if (string.IsNullOrWhiteSpace(threadId))
        {
            _selectedThreadDetail = null;
            _activePendingApproval = null;

            if (RemoteSelectedThreadHeading is not null)
                RemoteSelectedThreadHeading.Text = "Isolated Remote Session Viewer";
            if (RemoteSelectedThreadSubheading is not null)
                RemoteSelectedThreadSubheading.Text = "Authorized peer 44.64.0.24 · Zero remote chats or tasks ever enter your main Kittex window";
            if (StopRemoteRunButton is not null)
                StopRemoteRunButton.IsEnabled = false;
            if (ExportRemoteArtifactButton is not null)
                ExportRemoteArtifactButton.IsEnabled = false;
            if (RemotePendingApprovalBanner is not null)
                RemotePendingApprovalBanner.IsVisible = false;

            var emptyCard = new Border
            {
                Margin = new Thickness(0, 24, 0, 0),
                Padding = new Thickness(24, 24),
                Background = App.ResolveBrush("Card"),
                BorderBrush = App.ResolveBrush("Rule"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                Child = new StackPanel
                {
                    Spacing = 10,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    MaxWidth = 500,
                    Children =
                    {
                        KittexBrandAccents.CreateEmptyStateSprig(width: 128, height: 46),
                        new TextBlock
                        {
                            Text = "Ready for encrypted sessions from 44.64.0.24",
                            FontFamily = ResolveFont("DisplayFont"),
                            FontSize = 20,
                            FontWeight = FontWeight.Medium,
                            Foreground = App.ResolveBrush("Ink"),
                            TextAlignment = TextAlignment.Center,
                            TextWrapping = TextWrapping.Wrap
                        },
                        new TextBlock
                        {
                            Text = "Start a Chat or Work turn from your Ubuntu VM (kittex-remote repl, chat, work, or the HTTPS Web Console). Live transcripts, tool steps, approval overrides, and artifacts appear here automatically.",
                            FontSize = 13,
                            LineHeight = 20,
                            Foreground = App.ResolveBrush("SecondaryInk"),
                            TextAlignment = TextAlignment.Center,
                            TextWrapping = TextWrapping.Wrap
                        },
                        CreateOpenPairingShortcutButton()
                    }
                }
            };
            RemoteTranscriptItemsPanel.Children.Add(emptyCard);
            return;
        }

        RemoteThreadDetail detail;
        try
        {
            detail = _sessionHost.GetRemoteThreadDetail(threadId!);
        }
        catch
        {
            _selectedThreadDetail = null;
            _activePendingApproval = null;
            if (RemotePendingApprovalBanner is not null)
                RemotePendingApprovalBanner.IsVisible = false;
            return;
        }

        _selectedThreadDetail = detail;
        var summary = detail.Thread;

        if (RemoteSelectedThreadHeading is not null)
        {
            RemoteSelectedThreadHeading.Text = string.IsNullOrWhiteSpace(summary.Title)
                ? "Remote session"
                : summary.Title;
        }

        if (RemoteSelectedThreadSubheading is not null)
        {
            string modeText = string.Equals(summary.Mode, "work", StringComparison.OrdinalIgnoreCase) ? "Work" : "Chat";
            string projPart = !string.IsNullOrWhiteSpace(summary.ProjectName) ? $" · Project: {summary.ProjectName}" : "";
            string modelPart = !string.IsNullOrWhiteSpace(summary.Model) ? $" · {summary.Model}" : "";
            string statusPart = FormatLiveStatusDisplay(summary.LiveStatus, summary.PendingApprovalCount);
            RemoteSelectedThreadSubheading.Text = $"{modeText} · {statusPart}{projPart}{modelPart} · Peer 44.64.0.24";
        }

        bool isRunActive = summary.LiveStatus is "streaming" or "running" or "waiting_approval";
        if (StopRemoteRunButton is not null)
            StopRemoteRunButton.IsEnabled = isRunActive;
        if (ExportRemoteArtifactButton is not null)
            ExportRemoteArtifactButton.IsEnabled = detail.Artifacts.Count > 0;

        // Pending Approval Banner
        if (detail.PendingApprovals.Count > 0)
        {
            _activePendingApproval = detail.PendingApprovals[0];
            bool requiresHost = _sessionHost.ControlStore.GetSettings().ApprovalPolicy == RemoteApprovalPolicy.RequireHostApproval;
            if (RemotePendingApprovalPolicyHintText is not null)
            {
                RemotePendingApprovalPolicyHintText.Text = requiresHost
                    ? "Host approval required"
                    : "Host or Remote can approve";
            }

            if (RemotePendingApprovalDetailsText is not null)
            {
                RemotePendingApprovalDetailsText.Text = FormatApprovalSummaryText(_activePendingApproval);
            }

            if (RemotePendingApprovalBanner is not null)
            {
                RemotePendingApprovalBanner.IsVisible = true;
            }
        }
        else
        {
            _activePendingApproval = null;
            if (RemotePendingApprovalBanner is not null)
            {
                RemotePendingApprovalBanner.IsVisible = false;
            }
        }

        // Group artifacts by turnId
        var cardsByTurn = new Dictionary<string, List<ConversationArtifactCard>>(StringComparer.Ordinal);
        var unlinkedCards = new List<ConversationArtifactCard>();
        foreach (var card in detail.Artifacts)
        {
            if (!string.IsNullOrWhiteSpace(card.TurnId))
            {
                if (!cardsByTurn.TryGetValue(card.TurnId!, out var list))
                {
                    list = [];
                    cardsByTurn[card.TurnId!] = list;
                }
                list.Add(card);
            }
            else
            {
                unlinkedCards.Add(card);
            }
        }

        // 1. Render ChatTurns via MessageCard
        for (int i = 0; i < detail.Turns.Count; i++)
        {
            var turn = detail.Turns[i];
            bool isLastTurn = i == detail.Turns.Count - 1;
            if (isLastTurn &&
                turn.Role == "assistant" &&
                turn.Status == "streaming" &&
                _liveStreamingTextByThread.TryGetValue(summary.Id, out var liveSb) &&
                liveSb.Length > (turn.Text?.Length ?? 0))
            {
                turn = turn with { Text = liveSb.ToString() };
            }

            cardsByTurn.TryGetValue(turn.Id, out var turnCards);
            var msgCard = new MessageCard(
                turn: turn,
                copyReply: CopyTextToClipboardAsync,
                artifactCards: turnCards,
                openArtifactCard: card => ExportArtifactByIdAsync(card.ArtifactId),
                showRegenerate: false);

            if (isLastTurn && turn.Role == "assistant" && turn.Status == "streaming")
            {
                _activeStreamingMessageCard = msgCard;
            }

            RemoteTranscriptItemsPanel.Children.Add(msgCard);
        }

        // 2. Render Work Task & Activity Stream Cards
        if (detail.Task is not null || detail.Activities.Count > 0)
        {
            var workSectionPanel = new StackPanel { Spacing = 8 };
            string taskTitle = detail.Task is not null
                ? $"Work Task · {detail.Task.Title} ({WorkFormatters.FormatTaskStatus(detail.Task.Status)})"
                : "Work Activity Stream";

            workSectionPanel.Children.Add(new TextBlock
            {
                Text = taskTitle,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = App.ResolveBrush("SecondaryInk"),
                Margin = new Thickness(2, 4, 0, 0)
            });

            foreach (var act in detail.Activities)
            {
                workSectionPanel.Children.Add(BuildWorkActivityCard(act));
            }

            if (_liveThinkingTextByThread.TryGetValue(summary.Id, out var thinkSb) && thinkSb.Length > 0)
            {
                workSectionPanel.Children.Add(new Border
                {
                    Background = App.ResolveBrush("Sidebar"),
                    BorderBrush = App.ResolveBrush("Rule"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12, 8),
                    Child = new SelectableTextBlock
                    {
                        Text = $"Thinking: {thinkSb}",
                        FontSize = 12,
                        FontStyle = FontStyle.Italic,
                        Foreground = App.ResolveBrush("SecondaryInk"),
                        TextWrapping = TextWrapping.Wrap
                    }
                });
            }

            if (_activeStreamingMessageCard is null &&
                _liveStreamingTextByThread.TryGetValue(summary.Id, out var workLiveSb) &&
                workLiveSb.Length > 0)
            {
                var presenter = new MarkdownMessagePresenter();
                presenter.SetMarkdown(workLiveSb.ToString(), isStreaming: true);
                _activeWorkStreamingPresenter = presenter;

                workSectionPanel.Children.Add(new Border
                {
                    Classes = { "surface-card" },
                    Padding = new Thickness(14, 12),
                    Child = presenter
                });
            }

            RemoteTranscriptItemsPanel.Children.Add(workSectionPanel);
        }

        // 3. Render any unlinked artifacts (e.g., created by Work steps)
        if (unlinkedCards.Count > 0)
        {
            var artPanel = new StackPanel { Spacing = 6 };
            artPanel.Children.Add(new TextBlock
            {
                Text = "Generated Artifacts",
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = App.ResolveBrush("SecondaryInk")
            });

            foreach (var card in unlinkedCards)
            {
                string artifactId = card.ArtifactId;
                var exportBtn = new Button
                {
                    Content = "Export…",
                    FontSize = 12,
                    Padding = new Thickness(10, 4),
                    VerticalAlignment = VerticalAlignment.Center
                };
                exportBtn.Classes.Add("secondary");
                KittexIcons.SetIcon(exportBtn, KittexIcons.File);
                AutomationProperties.SetName(exportBtn, $"Export {card.FileName}");
                exportBtn.Click += async (_, _) => await ExportArtifactByIdAsync(artifactId);

                var rowGrid = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    ColumnSpacing = 10,
                    Children =
                    {
                        new StackPanel
                        {
                            Spacing = 2,
                            VerticalAlignment = VerticalAlignment.Center,
                            Children =
                            {
                                new TextBlock
                                {
                                    Text = $"{card.Title} ({card.FileName} · v{card.RevisionNumber})",
                                    FontSize = 12.5,
                                    FontWeight = FontWeight.SemiBold,
                                    Foreground = App.ResolveBrush("Ink"),
                                    TextTrimming = TextTrimming.CharacterEllipsis
                                },
                                new TextBlock
                                {
                                    Text = card.Summary,
                                    FontSize = 11.5,
                                    Foreground = App.ResolveBrush("SecondaryInk"),
                                    TextTrimming = TextTrimming.CharacterEllipsis
                                }
                            }
                        }
                    }
                };
                Grid.SetColumn(exportBtn, 1);
                rowGrid.Children.Add(exportBtn);

                artPanel.Children.Add(new Border
                {
                    Background = App.ResolveBrush("Card"),
                    BorderBrush = App.ResolveBrush("Rule"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12, 9),
                    Child = rowGrid
                });
            }

            RemoteTranscriptItemsPanel.Children.Add(artPanel);
        }

        if (RemoteTranscriptItemsPanel.Children.Count == 0)
        {
            RemoteTranscriptItemsPanel.Children.Add(new TextBlock
            {
                Text = "Session created by 44.64.0.24 — no messages or tool steps recorded yet.",
                FontSize = 12.5,
                Foreground = App.ResolveBrush("SecondaryInk"),
                Margin = new Thickness(4, 12, 4, 0)
            });
        }
    }

    private Button CreateOpenPairingShortcutButton()
    {
        var btn = new Button
        {
            Content = "View Pairing & Access",
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0)
        };
        btn.Classes.Add("secondary");
        KittexIcons.SetIcon(btn, KittexIcons.Key);
        AutomationProperties.SetName(btn, "View Pairing and Access");
        btn.Click += (_, _) => SwitchTabInUi(showPairingTab: true);
        return btn;
    }

    private Control BuildWorkActivityCard(WorkActivityItemRecord act)
    {
        StreamGeometry iconGeom = act.Kind switch
        {
            WorkActivityKind.Command => KittexIcons.Terminal,
            WorkActivityKind.Edit => KittexIcons.Diff,
            WorkActivityKind.Approval => KittexIcons.Shield,
            WorkActivityKind.Subagent => KittexIcons.Spark,
            _ => KittexIcons.File
        };

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            ColumnSpacing = 8
        };

        var icon = KittexIcons.Create(iconGeom, size: 13.5, foreground: App.ResolveBrush("AccentRose"));
        icon.VerticalAlignment = VerticalAlignment.Center;
        headerGrid.Children.Add(icon);

        string titleWithTarget = !string.IsNullOrWhiteSpace(act.TargetPath) &&
                                 !act.Title.Contains(act.TargetPath!, StringComparison.OrdinalIgnoreCase)
            ? $"{act.Title} · {act.TargetPath}"
            : act.Title;

        var titleBlock = new TextBlock
        {
            Text = titleWithTarget,
            FontSize = 12.5,
            FontWeight = FontWeight.Medium,
            Foreground = App.ResolveBrush("Ink"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(titleBlock, 1);
        headerGrid.Children.Add(titleBlock);

        if (act.LinesAdded > 0 || act.LinesRemoved > 0)
        {
            var diffStats = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (act.LinesAdded > 0)
            {
                var addTb = new TextBlock
                {
                    Text = $"+{act.LinesAdded}",
                    FontSize = 11.5,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = App.ResolveBrush("DiffAddedInk")
                };
                addTb.Classes.Add("tabular");
                diffStats.Children.Add(addTb);
            }
            if (act.LinesRemoved > 0)
            {
                var remTb = new TextBlock
                {
                    Text = $"-{act.LinesRemoved}",
                    FontSize = 11.5,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = App.ResolveBrush("DiffRemovedInk")
                };
                remTb.Classes.Add("tabular");
                diffStats.Children.Add(remTb);
            }
            Grid.SetColumn(diffStats, 2);
            headerGrid.Children.Add(diffStats);
        }

        var statusBadge = new Border
        {
            Classes = { "badge" },
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = act.Status,
                FontSize = 11,
                Foreground = App.ResolveBrush("SecondaryInk")
            }
        };
        Grid.SetColumn(statusBadge, 3);
        headerGrid.Children.Add(statusBadge);

        var bodyStack = new StackPanel { Spacing = 6, Children = { headerGrid } };

        if (!string.IsNullOrWhiteSpace(act.Summary))
        {
            bodyStack.Children.Add(new SelectableTextBlock
            {
                Text = act.Summary,
                FontSize = 12,
                Foreground = App.ResolveBrush("SecondaryInk"),
                TextWrapping = TextWrapping.Wrap
            });
        }

        string? detailBody = act.BodyText;
        if (!string.IsNullOrWhiteSpace(act.CommandRunId))
        {
            string cmdId = act.CommandRunId.Trim();
            if (!string.IsNullOrWhiteSpace(detailBody) || IsTerminalActivityStatus(act.Status))
            {
                EvictCommandRunBuffer(cmdId);
            }
            else if (_liveCommandOutputByRunId.TryGetValue(cmdId, out var cmdSb) && cmdSb.Length > 0)
            {
                detailBody = cmdSb.ToString();
            }
        }

        if (!string.IsNullOrWhiteSpace(detailBody))
        {
            bool startExpanded = _expandedActivityIds.Contains(act.Id) || !act.IsCollapsedByDefault;
            var codeBorder = new Border
            {
                IsVisible = startExpanded,
                Background = App.ResolveBrush("CodeSurface"),
                BorderBrush = App.ResolveBrush("Rule"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8),
                MaxHeight = 220,
                Child = new ScrollViewer
                {
                    VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                    Content = new SelectableTextBlock
                    {
                        Text = detailBody.Trim(),
                        FontFamily = ResolveFont("MonoFont"),
                        FontSize = 11.5,
                        Foreground = App.ResolveBrush("Ink"),
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            };

            var toggleBtn = new Button
            {
                Content = startExpanded ? "Hide details" : "Show details",
                FontSize = 11,
                MinHeight = 22,
                Padding = new Thickness(7, 2),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            toggleBtn.Classes.Add("quiet");
            string actId = act.Id;
            toggleBtn.Click += (_, _) =>
            {
                bool nextVisible = !codeBorder.IsVisible;
                codeBorder.IsVisible = nextVisible;
                toggleBtn.Content = nextVisible ? "Hide details" : "Show details";
                if (nextVisible)
                    _expandedActivityIds.Add(actId);
                else
                    _expandedActivityIds.Remove(actId);
            };

            bodyStack.Children.Add(toggleBtn);
            bodyStack.Children.Add(codeBorder);
        }

        return new Border
        {
            Background = App.ResolveBrush("Card"),
            BorderBrush = App.ResolveBrush("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 9),
            Child = bodyStack
        };
    }

    private static string FormatApprovalSummaryText(WorkApprovalRecord approval)
    {
        var sb = new StringBuilder();
        string kind = WorkAgentRunner.FormatCliApprovalKind(approval);
        sb.Append($"Action: {kind}");
        if (!string.IsNullOrWhiteSpace(approval.Command))
            sb.Append($"\nTarget / Command: {approval.Command}");
        if (!string.IsNullOrWhiteSpace(approval.WorkingDirectory))
            sb.Append($"\nWorking directory: {approval.WorkingDirectory}");
        else if (!string.IsNullOrWhiteSpace(approval.GrantRoot))
            sb.Append($"\nScope: {approval.GrantRoot}");
        if (!string.IsNullOrWhiteSpace(approval.Reason))
            sb.Append($"\nReason: {approval.Reason}");
        return sb.ToString();
    }

    private void ScrollTranscriptToBottomIfNearEnd()
    {
        if (RemoteTranscriptScrollViewer is null)
            return;

        double maxOff = Math.Max(0.0, RemoteTranscriptScrollViewer.Extent.Height - RemoteTranscriptScrollViewer.Viewport.Height);
        if (maxOff - RemoteTranscriptScrollViewer.Offset.Y < 96.0)
        {
            RemoteTranscriptScrollViewer.Offset = new Vector(0.0, maxOff);
        }
    }

    // ==================== UI Event Handlers ====================

    private void SelectSessionsTabClicked(object? sender, RoutedEventArgs e) =>
        SwitchTabInUi(showPairingTab: false);

    private void SelectPairingTabClicked(object? sender, RoutedEventArgs e) =>
        SwitchTabInUi(showPairingTab: true);

    private void DismissFeedbackClicked(object? sender, RoutedEventArgs e)
    {
        _feedbackTimer?.Stop();
        if (RemoteFeedbackBanner is not null)
            RemoteFeedbackBanner.IsVisible = false;
    }

    private void RefreshRemoteSessionsClicked(object? sender, RoutedEventArgs e) =>
        RefreshThreadsAndTranscriptOnUi(selectNewestIfNone: true);

    private void RefreshRemoteAuditLogClicked(object? sender, RoutedEventArgs e) =>
        RefreshAuditLogOnUi();

    private void RemoteThreadsSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingThreadsList)
            return;

        if (RemoteThreadsListBox?.SelectedItem is ListBoxItem { Tag: string threadId })
        {
            _selectedThreadId = threadId;
            RenderSelectedThreadDetailOnUi(_selectedThreadId);
            if (DeleteRemoteThreadButton is not null)
                DeleteRemoteThreadButton.IsEnabled = true;
        }
    }

    private async void DeleteRemoteThreadClicked(object? sender, RoutedEventArgs e)
    {
        if (_sessionHost is null || string.IsNullOrWhiteSpace(_selectedThreadId))
            return;

        string targetId = _selectedThreadId!;
        try
        {
            _ = await _sessionHost.DeleteRemoteThreadAsync(targetId, actor: "host");
            EvictLiveThreadBuffers(targetId);
            if (string.Equals(_selectedThreadId, targetId, StringComparison.Ordinal))
                _selectedThreadId = null;

            RefreshThreadsAndTranscriptOnUi(selectNewestIfNone: true);
            ShowFeedback("Deleted isolated remote session.");
        }
        catch (Exception ex)
        {
            ShowFeedback($"Could not delete remote session: {ex.Message}", isError: true);
        }
    }

    private async void ClearRemoteHistoryClicked(object? sender, RoutedEventArgs e)
    {
        if (_sessionHost is null)
            return;

        try
        {
            await _sessionHost.ClearAllRemoteHistoryAsync(actor: "host");
            _liveStreamingTextByThread.Clear();
            _liveThinkingTextByThread.Clear();
            _liveCommandOutputByRunId.Clear();
            _commandRunIdsByThread.Clear();
            _selectedThreadId = null;
            RefreshThreadsAndTranscriptOnUi(selectNewestIfNone: false);
            ShowFeedback("Cleared all isolated remote session history.");
        }
        catch (Exception ex)
        {
            ShowFeedback($"Could not clear remote history: {ex.Message}", isError: true);
        }
    }

    private async void StopRemoteRunClicked(object? sender, RoutedEventArgs e)
    {
        if (_sessionHost is null || string.IsNullOrWhiteSpace(_selectedThreadId))
            return;

        string targetId = _selectedThreadDetail?.Task?.Id ?? _selectedThreadId!;
        try
        {
            bool stopped = await _sessionHost.StopRemoteRunAsync(targetId, actor: "host");
            RefreshThreadsAndTranscriptOnUi(selectNewestIfNone: false);
            ShowFeedback(stopped ? "Stopped active remote run." : "No active remote run to stop.");
        }
        catch (Exception ex)
        {
            ShowFeedback($"Could not stop remote run: {ex.Message}", isError: true);
        }
    }

    private async void ExportRemoteArtifactClicked(object? sender, RoutedEventArgs e)
    {
        if (_selectedThreadDetail is null || _selectedThreadDetail.Artifacts.Count == 0)
            return;

        var latestCard = _selectedThreadDetail.Artifacts[^1];
        await ExportArtifactByIdAsync(latestCard.ArtifactId);
    }

    private async Task ExportArtifactByIdAsync(string artifactId)
    {
        if (_sessionHost is null || string.IsNullOrWhiteSpace(artifactId))
            return;

        byte[] bytes;
        ArtifactRecord artifact;
        try
        {
            bytes = _sessionHost.ReadRemoteArtifactBytes(artifactId, out artifact);
        }
        catch (Exception ex)
        {
            ShowFeedback($"Could not read remote artifact: {ex.Message}", isError: true);
            return;
        }

        if (!string.IsNullOrWhiteSpace(CustomArtifactExportPathForSelfCheck))
        {
            try
            {
                string destPath = Path.GetFullPath(CustomArtifactExportPathForSelfCheck);
                string? parent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                await File.WriteAllBytesAsync(destPath, bytes);
                LastExportedArtifactPathForSelfCheck = destPath;
                ShowFeedback($"Exported artifact '{artifact.FileName}'.");
            }
            catch (Exception ex)
            {
                ShowFeedback($"Could not export artifact: {ex.Message}", isError: true);
            }
            return;
        }

        try
        {
            string ext = Path.GetExtension(artifact.FileName).TrimStart('.');
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export remote session artifact",
                SuggestedFileName = artifact.FileName,
                DefaultExtension = string.IsNullOrEmpty(ext) ? null : ext,
                FileTypeChoices =
                [
                    !string.IsNullOrEmpty(ext)
                        ? new FilePickerFileType($"{ext.ToUpperInvariant()} file") { Patterns = [$"*.{ext}"] }
                        : FilePickerFileTypes.All,
                    FilePickerFileTypes.All
                ]
            });

            if (file is null)
                return;

            await using var stream = await file.OpenWriteAsync();
            stream.SetLength(0);
            await stream.WriteAsync(bytes);
            LastExportedArtifactPathForSelfCheck = file.TryGetLocalPath() ?? file.Name;
            ShowFeedback($"Exported '{artifact.FileName}'.");
        }
        catch (Exception ex)
        {
            ShowFeedback($"Could not save artifact file: {ex.Message}", isError: true);
        }
    }

    private void HostApproveOnceClicked(object? sender, RoutedEventArgs e) =>
        _ = ResolveActivePendingApprovalFromHostAsync("allow_once");

    private void HostApproveTaskClicked(object? sender, RoutedEventArgs e) =>
        _ = ResolveActivePendingApprovalFromHostAsync("allow_task");

    private void HostDenyApprovalClicked(object? sender, RoutedEventArgs e) =>
        _ = ResolveActivePendingApprovalFromHostAsync("deny");

    internal async Task<RemoteApprovalResolutionResult?> ResolveActivePendingApprovalFromHostAsync(string decision)
    {
        if (_sessionHost is null)
            return null;

        var approval = _activePendingApproval ?? _sessionHost.ListPendingApprovals().FirstOrDefault();
        if (approval is null)
            return null;

        try
        {
            var result = await _sessionHost.ResolveApprovalFromHostAsync(approval.Id, decision, approval.ProjectId);
            RefreshThreadsAndTranscriptOnUi(selectNewestIfNone: false);
            RefreshStatusAndPairingOnUi();
            ShowFeedback($"Resolved remote approval as '{result.NormalizedDecision}'.");
            return result;
        }
        catch (Exception ex)
        {
            ShowFeedback($"Could not resolve remote approval: {ex.Message}", isError: true);
            return null;
        }
    }

    private async void CopyUbuntuPairCommandClicked(object? sender, RoutedEventArgs e)
    {
        if (_sessionHost is null)
            return;

        try
        {
            int? boundPort = _server?.BoundPort;
            var bundle = _sessionHost.ControlStore.BuildPairingBundle(portOverride: boundPort);
            await CopyTextToClipboardAsync(bundle.UbuntuPairCommand);
            ShowFeedback("Copied Ubuntu pairing command (with pinned SHA-256 fingerprint and bearer token) to clipboard.");
        }
        catch (Exception ex)
        {
            ShowFeedback($"Could not copy pairing command: {ex.Message}", isError: true);
        }
    }

    private void RotateRemoteTokenClicked(object? sender, RoutedEventArgs e)
    {
        if (_sessionHost is null)
            return;

        try
        {
            var (_, settings) = _sessionHost.ControlStore.RotateBearerToken("host");
            RefreshStatusAndPairingOnUi();
            ShowFeedback($"Rotated bearer token ({settings.TokenHint} · rev {settings.TokenRevision}). Re-run 'Copy Ubuntu pairing command' to update 44.64.0.24.");
        }
        catch (Exception ex)
        {
            ShowFeedback($"Could not rotate bearer token: {ex.Message}", isError: true);
        }
    }

    private async void RotateRemoteCertClicked(object? sender, RoutedEventArgs e)
    {
        if (_sessionHost is null)
            return;

        try
        {
            if (_server is not null)
            {
                await _server.RotateServerCertificateLiveAsync();
            }
            else
            {
                _ = _sessionHost.ControlStore.RotateCertificateAndDispose("host");
            }

            RefreshStatusAndPairingOnUi();
            ShowFeedback("Rotated ECDSA P-256 TLS server certificate. Re-pair Ubuntu VM 44.64.0.24 with the new SHA-256 fingerprint.");
        }
        catch (Exception ex)
        {
            ShowFeedback($"Could not rotate TLS certificate: {ex.Message}", isError: true);
        }
    }

    private void RemoteCapabilityCeilingChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingPolicyControls || _sessionHost is null)
            return;

        if (RemoteCapabilityCeilingPicker?.SelectedItem is ComboBoxItem { Tag: RemoteCapabilityCeiling nextCeiling })
        {
            try
            {
                _ = _sessionHost.ControlStore.UpdatePolicy(capabilityCeiling: nextCeiling, actor: "host");
                RefreshStatusAndPairingOnUi();
                ShowFeedback($"Updated Remote Control capability ceiling to '{RemoteControlFormatters.FormatCapabilityCeilingDisplay(nextCeiling)}'.");
            }
            catch (Exception ex)
            {
                ShowFeedback($"Could not update capability ceiling: {ex.Message}", isError: true);
            }
        }
    }

    private void RemoteApprovalPolicyChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingPolicyControls || _sessionHost is null)
            return;

        if (RemoteApprovalPolicyPicker?.SelectedItem is ComboBoxItem { Tag: RemoteApprovalPolicy nextPolicy })
        {
            try
            {
                _ = _sessionHost.ControlStore.UpdatePolicy(approvalPolicy: nextPolicy, actor: "host");
                RefreshStatusAndPairingOnUi();
                if (_selectedThreadId is not null)
                    RenderSelectedThreadDetailOnUi(_selectedThreadId);
                ShowFeedback($"Updated Remote Control approval policy to '{RemoteControlFormatters.FormatApprovalPolicyDisplay(nextPolicy)}'.");
            }
            catch (Exception ex)
            {
                ShowFeedback($"Could not update approval policy: {ex.Message}", isError: true);
            }
        }
    }

    private void RemoteAutoShareProjectsClicked(object? sender, RoutedEventArgs e)
    {
        if (_updatingPolicyControls || _sessionHost is null || RemoteAutoShareProjectsCheckBox is null)
            return;

        bool autoShare = RemoteAutoShareProjectsCheckBox.IsChecked == true;
        try
        {
            IReadOnlyList<string>? explicitIds = null;
            if (!autoShare)
            {
                // When switching from auto-share to manual selection, start with currently checked project IDs
                explicitIds = CollectCheckedSharedProjectIds();
            }

            _ = _sessionHost.ControlStore.UpdatePolicy(
                autoShareProjects: autoShare,
                sharedProjectIds: explicitIds,
                actor: "host");
            RefreshStatusAndPairingOnUi();
        }
        catch (Exception ex)
        {
            ShowFeedback($"Could not update project sharing policy: {ex.Message}", isError: true);
        }
    }

    private void OnProjectShareCheckBoxToggled()
    {
        if (_updatingPolicyControls || _sessionHost is null)
            return;

        try
        {
            var selectedIds = CollectCheckedSharedProjectIds();
            _ = _sessionHost.ControlStore.UpdatePolicy(
                autoShareProjects: false,
                sharedProjectIds: selectedIds,
                actor: "host");
            RefreshStatusAndPairingOnUi();
        }
        catch (Exception ex)
        {
            ShowFeedback($"Could not update shared projects: {ex.Message}", isError: true);
        }
    }

    private string[] CollectCheckedSharedProjectIds()
    {
        if (RemoteSharedProjectsPanel is null)
            return [];

        return RemoteSharedProjectsPanel.Children
            .OfType<CheckBox>()
            .Where(static cb => cb.IsChecked == true && cb.Tag is string)
            .Select(static cb => (string)cb.Tag!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    // ==================== Clipboard & Feedback Helpers ====================

    private async Task CopyTextToClipboardAsync(string text)
    {
        LastCopiedTextForSelfCheck = text;
        if (CustomClipboardSetterForSelfCheck is not null)
        {
            await CustomClipboardSetterForSelfCheck(text);
            return;
        }

        if (Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    private void ShowFeedback(string message, bool isError = false)
    {
        if (RemoteFeedbackBanner is null || RemoteFeedbackText is null)
            return;

        _feedbackTimer?.Stop();
        RemoteFeedbackText.Text = message;
        RemoteFeedbackBanner.Background = App.ResolveBrush(isError ? "StatusDangerBg" : "Sidebar");
        RemoteFeedbackBanner.BorderBrush = App.ResolveBrush(isError ? "StatusDangerBorder" : "Rule");
        RemoteFeedbackText.Foreground = App.ResolveBrush(isError ? "StatusDangerInk" : "Ink");
        AutomationProperties.SetLiveSetting(
            RemoteFeedbackBanner,
            isError ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Polite);
        RemoteFeedbackBanner.IsVisible = true;

        if (!isError)
        {
            _feedbackTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _feedbackTimer.Tick -= OnFeedbackTimerTick;
            _feedbackTimer.Tick += OnFeedbackTimerTick;
            _feedbackTimer.Start();
        }
    }

    private void OnFeedbackTimerTick(object? sender, EventArgs e)
    {
        _feedbackTimer?.Stop();
        if (RemoteFeedbackBanner is not null)
            RemoteFeedbackBanner.IsVisible = false;
    }

    private static FontFamily ResolveFont(string key)
    {
        if (Application.Current is { } app &&
            app.TryFindResource(key, app.ActualThemeVariant, out object? res) &&
            res is FontFamily ff)
        {
            return ff;
        }

        return FontFamily.Default;
    }

    private void EvictLiveThreadBuffers(string? threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId))
            return;

        string trimmedThreadId = threadId.Trim();
        _liveStreamingTextByThread.Remove(trimmedThreadId);
        _liveThinkingTextByThread.Remove(trimmedThreadId);

        if (_commandRunIdsByThread.Remove(trimmedThreadId, out var runIds))
        {
            foreach (string runId in runIds)
            {
                _liveCommandOutputByRunId.Remove(runId);
            }
        }
    }

    private void EvictCommandRunBuffer(string commandRunId)
    {
        if (string.IsNullOrWhiteSpace(commandRunId))
            return;

        string trimmedCmdId = commandRunId.Trim();
        _liveCommandOutputByRunId.Remove(trimmedCmdId);

        List<string>? emptyThreadKeys = null;
        foreach (var (tid, runSet) in _commandRunIdsByThread)
        {
            if (runSet.Remove(trimmedCmdId) && runSet.Count == 0)
            {
                emptyThreadKeys ??= [];
                emptyThreadKeys.Add(tid);
            }
        }

        if (emptyThreadKeys is not null)
        {
            foreach (string tid in emptyThreadKeys)
            {
                _commandRunIdsByThread.Remove(tid);
            }
        }
    }

    private static void AppendBoundedLiveCommandOutput(StringBuilder sb, string delta)
    {
        if (string.IsNullOrEmpty(delta))
            return;

        if (delta.Length >= MaxLiveCommandOutputChars)
        {
            sb.Clear();
            sb.Append(delta.AsSpan(delta.Length - MaxLiveCommandOutputChars));
            return;
        }

        int overflow = (sb.Length + delta.Length) - MaxLiveCommandOutputChars;
        if (overflow > 0)
        {
            sb.Remove(0, Math.Min(sb.Length, overflow));
        }

        sb.Append(delta);
    }

    private static bool IsTerminalActivityStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return false;

        return status.Trim().ToLowerInvariant() is
            "completed" or
            "complete" or
            "succeeded" or
            "failed" or
            "error" or
            "cancelled" or
            "canceled" or
            "denied" or
            "timed_out" or
            "interrupted";
    }

    private static string? TryExtractPayloadString(object? payload, string propertyName)
    {
        if (payload is null)
            return null;

        try
        {
            var elem = JsonSerializer.SerializeToElement(payload);
            if (elem.ValueKind == JsonValueKind.Object)
            {
                if (elem.TryGetProperty(propertyName, out var val) && val.ValueKind == JsonValueKind.String)
                    return val.GetString();

                foreach (var prop in elem.EnumerateObject())
                {
                    if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                        prop.Value.ValueKind == JsonValueKind.String)
                    {
                        return prop.Value.GetString();
                    }
                }
            }
        }
        catch
        {
        }

        return null;
    }
}
