using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Kittex.Core;

namespace Kittex.Desktop;

public enum AutomationPreviewZoomMode
{
    FitWidth = 0,
    FitPage = 1,
    ManualZoom = 2
}

public partial class MainWindow
{
    private const int HotkeyIdEmergencyStop = 0x4B38;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkBack = 0x08;
    private const uint WmHotKey = 0x0312;

    private M8AutomationRuntime? _m8AutomationRuntime;
    private ActiveControlOverlayWindow? _activeControlOverlay;
    private DispatcherTimer? _automationMirrorTimer;
    private int _automationMirrorTickInFlight;
    private bool _automationViewportEventsWired;
    private AutomationPreviewZoomMode _automationZoomMode = AutomationPreviewZoomMode.FitWidth;
    private double _automationManualZoom = 1.0;
    private double _automationEffectiveScale = 1.0;
    private bool _isPanningAutomationPreview;
    private bool _automationPointerMovedDuringPress;
    private Point _automationPanStartPoint;
    private Vector _automationPanStartOffset;
    private bool _computerUseManualTakeoverActive;

    private BrowserSessionRecord? _activeBrowserSession;
    private BrowserPageInspection? _lastBrowserInspection;
    private IReadOnlyList<BrowserTabInfo> _activeBrowserTabs = [];
    private ScreenCaptureResult? _lastComputerUseCapture;
    private UiaWindowSummary? _lastComputerUseWindow;
    private UiaControlNode? _lastComputerUseTree;
    private Bitmap? _automationPreviewBitmap;

    private string _automationPreviewMode = "browser"; // "browser" | "computer_use"
    private string _automationInspectSubTab = "elements"; // "elements" | "history"
    private bool _updatingBrowserTabPicker;
    private bool _updatingVoicePickers;
    private bool _isVoiceDictatingUi;
    private bool _globalEmergencyHotkeyRegistered;
    private bool _wndProcHookAttached;
    private nint _registeredHotkeyHwnd;

    private double? _renderScalingOverrideForSelfCheck;
    internal double? RenderScalingOverrideForSelfCheck
    {
        get => _renderScalingOverrideForSelfCheck;
        set
        {
            _renderScalingOverrideForSelfCheck = value;
            ApplyAutomationSnapshotZoomToUi();
        }
    }

    private double GetEffectiveAutomationRenderScaling()
    {
        if (_renderScalingOverrideForSelfCheck is { } ov && ov > 0.0 && double.IsFinite(ov))
            return ov;
        return RenderScaling > 0.0 && double.IsFinite(RenderScaling) ? RenderScaling : 1.0;
    }

    internal bool IsAutomationRuntimeInitialized => _m8AutomationRuntime is not null;
    internal bool IsActiveControlOverlayInitialized => _activeControlOverlay is not null;
    internal bool IsAutomationMirrorTimerRunning => _automationMirrorTimer?.IsEnabled == true;
    internal M8AutomationRuntime? AutomationRuntimeForSelfCheck => EnsureAutomationRuntime();
    internal ActiveControlOverlayWindow? ActiveControlOverlayForSelfCheck => EnsureActiveControlOverlay();
    internal FlyoutBase? ComposerMicOptionsFlyout => ComposerMicOptionsButton?.Flyout;
    internal BrowserSessionRecord? ActiveBrowserSessionForSelfCheck => _activeBrowserSession;
    internal BrowserPageInspection? LastBrowserInspectionForSelfCheck => _lastBrowserInspection;
    internal bool IsGlobalEmergencyHotkeyRegisteredForSelfCheck => _globalEmergencyHotkeyRegistered;
    internal string ActiveAutomationPreviewModeForSelfCheck => _automationPreviewMode;
    internal AutomationPreviewZoomMode CurrentAutomationPreviewZoomMode => _automationZoomMode;
    internal double CurrentAutomationPreviewEffectiveScale => _automationEffectiveScale;
    internal void SetAutomationSnapshotBytesForSelfCheck(byte[] pngBytes) => SetAutomationSnapshotBytesOnUi(pngBytes);

    // ==================== Lazy Lifecycle & Shared Runtime Wiring (m9-launch, m9-idle) ====================

    internal ActiveControlOverlayWindow? EnsureActiveControlOverlay()
    {
        if (_closing)
            return null;

        _activeControlOverlay ??= new ActiveControlOverlayWindow((visible, label) =>
        {
            if (_closing)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                if (_closing)
                    return;
                SyncActiveControlBannerAndHotkeyOnUi(visible ? label : null);
            });
        });

        return _activeControlOverlay;
    }

    internal M8AutomationRuntime? EnsureAutomationRuntime()
    {
        if (_closing || _workspaceStore is null)
            return null;

        if (_m8AutomationRuntime is not null)
            return _m8AutomationRuntime;

        EnsureAutomationPreviewViewportWired();
        var overlay = EnsureActiveControlOverlay();

        _m8AutomationRuntime = new M8AutomationRuntime(
            store: _workspaceStore,
            coordinator: _workCoordinator,
            httpClient: _http,
            readApiKey: id => _credentialStore.ReadKey(id),
            indicator: overlay);

        _m8AutomationRuntime.BrowserSessions.SessionUpdated += OnBrowserSessionUpdatedFromRuntime;
        _m8AutomationRuntime.PowerShellRunner.LiveOutputReceived += OnPowerShellLiveOutputReceived;
        _m8AutomationRuntime.EmergencyStopTriggered += OnEmergencyStopTriggeredFromRuntime;

        EnsureGlobalHotkeyWndProcHookAttached();
        SyncElevatedAccessBannerOnUi();
        SyncActiveControlBannerAndHotkeyOnUi();
        return _m8AutomationRuntime;
    }

    private void EnsureAutomationPreviewViewportWired()
    {
        if (_automationViewportEventsWired)
            return;

        _automationViewportEventsWired = true;
        ScalingChanged += (_, _) => ApplyAutomationSnapshotZoomToUi();

        if (AutomationPreviewScrollViewer is not null)
        {
            AutomationPreviewScrollViewer.SizeChanged += (_, _) => ApplyAutomationSnapshotZoomToUi();
            AutomationPreviewScrollViewer.AddHandler(
                PointerWheelChangedEvent,
                OnAutomationPreviewPointerWheelChanged,
                RoutingStrategies.Tunnel);
            AutomationPreviewScrollViewer.AddHandler(
                PointerPressedEvent,
                OnAutomationPreviewPointerPressed,
                RoutingStrategies.Tunnel);
            AutomationPreviewScrollViewer.AddHandler(
                PointerMovedEvent,
                OnAutomationPreviewPointerMoved,
                RoutingStrategies.Tunnel);
            AutomationPreviewScrollViewer.AddHandler(
                PointerReleasedEvent,
                OnAutomationPreviewPointerReleased,
                RoutingStrategies.Tunnel);
            AutomationPreviewScrollViewer.PointerCaptureLost += OnAutomationPreviewPointerCaptureLost;
        }
    }

    private async Task DisposeM8AutomationSubsystemAsync()
    {
        StopAutomationMirrorTimer();
        UnregisterGlobalEmergencyHotkeyIfNeeded();
        DetachGlobalHotkeyWndProcHook();

        DisposeAutomationPreviewBitmap();

        if (_m8AutomationRuntime is { } runtime)
        {
            _m8AutomationRuntime = null;
            runtime.BrowserSessions.SessionUpdated -= OnBrowserSessionUpdatedFromRuntime;
            runtime.PowerShellRunner.LiveOutputReceived -= OnPowerShellLiveOutputReceived;
            runtime.EmergencyStopTriggered -= OnEmergencyStopTriggeredFromRuntime;

            try
            {
                await runtime.DisposeAsync();
            }
            catch (Exception)
            {
            }
        }

        if (_activeControlOverlay is { } overlay)
        {
            _activeControlOverlay = null;
            try
            {
                overlay.Dispose();
            }
            catch (Exception)
            {
            }
        }

        _activeBrowserSession = null;
        _lastBrowserInspection = null;
        _activeBrowserTabs = [];
        _lastComputerUseCapture = null;
        _lastComputerUseWindow = null;
        _lastComputerUseTree = null;
        _computerUseManualTakeoverActive = false;
    }

    private void OnPowerShellLiveOutputReceived(WorkCommandLiveOutputDelta delta)
    {
        OnWorkCommandLiveOutputReceived(_m8AutomationRuntime?.PowerShellRunner, delta.ToWorkCommandLiveDelta());
    }

    private void OnBrowserSessionUpdatedFromRuntime(BrowserSessionRecord updated)
    {
        if (_closing)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_closing)
                return;

            bool currentUnderManualControl =
                _activeBrowserSession is not null &&
                !string.Equals(_activeBrowserSession.Id, updated.Id, StringComparison.Ordinal) &&
                _activeBrowserSession.Status is BrowserSessionStatus.TakeoverActive or BrowserSessionStatus.AwaitingUserHandoff;

            if (!currentUnderManualControl &&
                (_activeBrowserSession is null ||
                 string.Equals(_activeBrowserSession.Id, updated.Id, StringComparison.Ordinal) ||
                 updated.Status is not BrowserSessionStatus.Disconnected))
            {
                _activeBrowserSession = updated;
            }

            if (AutomationPreviewHostGrid?.IsVisible == true &&
                _automationPreviewMode == "browser" &&
                _activeBrowserSession is not null &&
                string.Equals(_activeBrowserSession.Id, updated.Id, StringComparison.Ordinal))
            {
                ApplyBrowserSessionToPreviewUi(updated);
            }

            SyncActiveControlBannerAndHotkeyOnUi();
            SyncAutomationPreviewSwitcherButtonsOnUi();
            UpdateAutomationMirrorTimerState();
        });
    }

    private void OnEmergencyStopTriggeredFromRuntime(string reason)
    {
        if (_closing)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_closing)
                return;

            _isVoiceDictatingUi = false;
            _computerUseManualTakeoverActive = false;
            RefreshVoiceUiControls();
            SyncActiveControlBannerAndHotkeyOnUi();
            if (AutomationPreviewHostGrid?.IsVisible == true && _activeBrowserSession is not null && _workspaceStore is not null)
            {
                _activeBrowserSession = _workspaceStore.GetBrowserSession(_activeBrowserSession.Id) ?? _activeBrowserSession;
                ApplyBrowserSessionToPreviewUi(_activeBrowserSession);
            }
            UpdateAutomationMirrorTimerState();
            RefreshControls();
        });
    }

    internal bool HasActiveBrowserSessionForCurrentContext()
    {
        if (_m8AutomationRuntime is null || _currentThreadIsPrivate)
            return false;

        var resolved = _m8AutomationRuntime.BrowserSessions.ResolveSessionForContext(
            sessionId: _activeBrowserSession?.Id,
            projectId: _activeProject?.Id,
            threadId: _thread?.Id);
        return resolved is
        {
            Status: BrowserSessionStatus.Connected
                or BrowserSessionStatus.TakeoverActive
                or BrowserSessionStatus.AwaitingUserHandoff
                or BrowserSessionStatus.AwaitingSubmissionApproval
        };
    }

    internal bool HasAnyAutomationPreviewContext() =>
        (_activeBrowserSession is { Status: not BrowserSessionStatus.Disconnected }) ||
        _lastComputerUseCapture is not null;

    private void RefreshM8ControlsOnUi(bool available, bool threadAvailable, bool streaming)
    {
        if (PlusBrowserSessionButton is not null)
            PlusBrowserSessionButton.IsEnabled = available && !streaming && !_currentThreadIsPrivate;
        if (PlusHostAccessButton is not null)
            PlusHostAccessButton.IsEnabled = available && !streaming;

        if (ComposerMicButton is not null)
            ComposerMicButton.IsEnabled = (_ready && !_closing && _thread is not null && !streaming) || _isVoiceDictatingUi;
        if (ComposerMicOptionsButton is not null)
            ComposerMicOptionsButton.IsEnabled = _ready && !_closing && !streaming && !_isVoiceDictatingUi;

        SyncElevatedAccessBannerOnUi();
        SyncActiveControlBannerAndHotkeyOnUi();
        SyncAutomationPreviewSwitcherButtonsOnUi();
    }

    // ==================== Active-Only Live Mirror Timer & Zoom/Pan Viewport (m8-preview-viewport-scale) ====================

    internal void StopAutomationMirrorTimer()
    {
        _automationMirrorTimer?.Stop();
    }

    internal void UpdateAutomationMirrorTimerState()
    {
        bool shouldRun = !_closing &&
                         WorkspaceInspectorPane?.IsVisible == true &&
                         string.Equals(GetActiveInspectorTabTag(), "preview", StringComparison.OrdinalIgnoreCase) &&
                         AutomationPreviewHostGrid?.IsVisible == true &&
                         HasLiveAutomationMirrorTarget();

        if (!shouldRun)
        {
            _automationMirrorTimer?.Stop();
            return;
        }

        if (_automationMirrorTimer is null)
        {
            _automationMirrorTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(1500)
            };
            _automationMirrorTimer.Tick += OnAutomationMirrorTimerTick;
        }

        if (!_automationMirrorTimer.IsEnabled)
            _automationMirrorTimer.Start();
    }

    private bool HasLiveAutomationMirrorTarget()
    {
        if (_m8AutomationRuntime is null)
            return false;

        if (_automationPreviewMode == "browser")
        {
            return _activeBrowserSession is
            {
                Status: BrowserSessionStatus.Connected
                    or BrowserSessionStatus.TakeoverActive
                    or BrowserSessionStatus.AwaitingUserHandoff
                    or BrowserSessionStatus.AwaitingSubmissionApproval
            };
        }

        if (_automationPreviewMode == "computer_use")
        {
            return _lastComputerUseWindow is { HwndValue: > 0 } &&
                   (_m8AutomationRuntime.DesktopLock.IsHeldInProcess || _computerUseManualTakeoverActive);
        }

        return false;
    }

    private async void OnAutomationMirrorTimerTick(object? sender, EventArgs e)
    {
        if (!HasLiveAutomationMirrorTarget() ||
            WorkspaceInspectorPane?.IsVisible != true ||
            !string.Equals(GetActiveInspectorTabTag(), "preview", StringComparison.OrdinalIgnoreCase) ||
            AutomationPreviewHostGrid?.IsVisible != true ||
            _closing)
        {
            StopAutomationMirrorTimer();
            return;
        }

        if (Interlocked.Exchange(ref _automationMirrorTickInFlight, 1) != 0)
            return;

        try
        {
            var runtime = _m8AutomationRuntime;
            if (runtime is null)
                return;

            if (_automationPreviewMode == "browser" && _activeBrowserSession is { } sess)
            {
                string sid = sess.Id;
                byte[]? png = await Task.Run(async () =>
                {
                    try
                    {
                        await runtime.BrowserSessions.CaptureScreenshotAsync(sid).ConfigureAwait(false);
                        var refreshed = _workspaceStore?.GetBrowserSession(sid);
                        if (!string.IsNullOrWhiteSpace(refreshed?.LastSnapshotPngRelPath) && _workspaceStore is not null)
                            return _workspaceStore.ReadAutomationSnapshotBytes(refreshed.LastSnapshotPngRelPath!);
                    }
                    catch
                    {
                    }
                    return null;
                });

                if (!_closing && png is { Length: > 0 } &&
                    AutomationPreviewHostGrid?.IsVisible == true &&
                    _automationPreviewMode == "browser")
                {
                    SetAutomationSnapshotBytesOnUi(png, resetScrollToTop: false);
                }
            }
            else if (_automationPreviewMode == "computer_use" && _lastComputerUseWindow is { HwndValue: > 0 } win)
            {
                long hwnd = win.HwndValue;
                var cap = await Task.Run(async () =>
                {
                    try
                    {
                        return await runtime.ComputerUse.CaptureScreenAsync(
                            scope: "window",
                            hwnd: hwnd,
                            projectId: _activeProject?.Id,
                            threadId: _thread?.Id).ConfigureAwait(false);
                    }
                    catch
                    {
                        return null;
                    }
                });

                if (!_closing && cap?.Capture is { PngBytes.Length: > 0 } freshCap &&
                    AutomationPreviewHostGrid?.IsVisible == true &&
                    _automationPreviewMode == "computer_use")
                {
                    _lastComputerUseCapture = freshCap;
                    SetAutomationSnapshotBytesOnUi(freshCap.PngBytes, resetScrollToTop: false);
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _automationMirrorTickInFlight, 0);
        }
    }

    internal void ScheduleAutomationViewportRefit()
    {
        EnsureAutomationPreviewViewportWired();
        if (AutomationPreviewHostGrid?.IsVisible == true && _automationPreviewBitmap is not null)
        {
            Dispatcher.UIThread.Post(ApplyAutomationSnapshotZoomToUi, DispatcherPriority.Loaded);
            ApplyAutomationSnapshotZoomToUi();
        }
    }

    internal void SetAutomationPreviewZoomModeInUi(AutomationPreviewZoomMode mode, double? manualScale = null)
    {
        _automationZoomMode = mode;
        if (manualScale is { } s && double.IsFinite(s) && s > 0.0)
            _automationManualZoom = Math.Clamp(s, 0.25, 4.0);
        ApplyAutomationSnapshotZoomToUi();
    }

    private void AutomationPreviewFitWidthClicked(object? sender, RoutedEventArgs e) =>
        SetAutomationPreviewZoomModeInUi(AutomationPreviewZoomMode.FitWidth);

    private void AutomationPreviewFitPageClicked(object? sender, RoutedEventArgs e) =>
        SetAutomationPreviewZoomModeInUi(AutomationPreviewZoomMode.FitPage);

    private void AutomationPreviewZoom100Clicked(object? sender, RoutedEventArgs e) =>
        SetAutomationPreviewZoomModeInUi(AutomationPreviewZoomMode.ManualZoom, 1.0);

    internal void ZoomOutAutomationPreviewInUi()
    {
        double baseZoom = _automationZoomMode == AutomationPreviewZoomMode.ManualZoom
            ? _automationManualZoom
            : _automationEffectiveScale;
        SetAutomationPreviewZoomModeInUi(AutomationPreviewZoomMode.ManualZoom, Math.Clamp(baseZoom / 1.25, 0.25, 4.0));
    }

    internal void ZoomInAutomationPreviewInUi()
    {
        double baseZoom = _automationZoomMode == AutomationPreviewZoomMode.ManualZoom
            ? _automationManualZoom
            : _automationEffectiveScale;
        SetAutomationPreviewZoomModeInUi(AutomationPreviewZoomMode.ManualZoom, Math.Clamp(baseZoom * 1.25, 0.25, 4.0));
    }

    private void AutomationPreviewZoomOutClicked(object? sender, RoutedEventArgs e) =>
        ZoomOutAutomationPreviewInUi();

    private void AutomationPreviewZoomInClicked(object? sender, RoutedEventArgs e) =>
        ZoomInAutomationPreviewInUi();

    private void OnAutomationPreviewPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || _automationPreviewBitmap is null)
            return;

        double factor = e.Delta.Y > 0 ? 1.15 : (1.0 / 1.15);
        double baseZoom = _automationZoomMode == AutomationPreviewZoomMode.ManualZoom
            ? _automationManualZoom
            : _automationEffectiveScale;
        SetAutomationPreviewZoomModeInUi(AutomationPreviewZoomMode.ManualZoom, Math.Clamp(baseZoom * factor, 0.25, 4.0));
        e.Handled = true;
    }

    private void OnAutomationPreviewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (AutomationPreviewScrollViewer is null || _automationPreviewBitmap is null)
            return;

        var props = e.GetCurrentPoint(AutomationPreviewScrollViewer).Properties;
        if (!props.IsLeftButtonPressed)
            return;

        _isPanningAutomationPreview = true;
        _automationPointerMovedDuringPress = false;
        _automationPanStartPoint = e.GetPosition(AutomationPreviewScrollViewer);
        _automationPanStartOffset = AutomationPreviewScrollViewer.Offset;
        e.Pointer.Capture(AutomationPreviewScrollViewer);
        e.Handled = true;
    }

    private void OnAutomationPreviewPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isPanningAutomationPreview || AutomationPreviewScrollViewer is null)
            return;

        var current = e.GetPosition(AutomationPreviewScrollViewer);
        var delta = current - _automationPanStartPoint;
        if (Math.Abs(delta.X) > 3.0 || Math.Abs(delta.Y) > 3.0)
            _automationPointerMovedDuringPress = true;

        if (_automationPointerMovedDuringPress)
        {
            double nextX = Math.Max(0.0, _automationPanStartOffset.X - delta.X);
            double nextY = Math.Max(0.0, _automationPanStartOffset.Y - delta.Y);
            AutomationPreviewScrollViewer.Offset = new Vector(nextX, nextY);
        }
        e.Handled = true;
    }

    private void OnAutomationPreviewPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isPanningAutomationPreview)
            return;

        bool wasClickOnly = !_automationPointerMovedDuringPress;
        _isPanningAutomationPreview = false;
        _automationPointerMovedDuringPress = false;
        e.Pointer.Capture(null);

        // R1.3 (m8-takeover-clarity): Clicking the snapshot during manual takeover brings the live target window forward!
        if (wasClickOnly && IsManualTakeoverCurrentlyActive())
        {
            _ = FocusActiveAutomationWindowInUiAsync();
        }
        e.Handled = true;
    }

    private void OnAutomationPreviewPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _isPanningAutomationPreview = false;
        _automationPointerMovedDuringPress = false;
    }

    private void ApplyAutomationSnapshotZoomToUi()
    {
        EnsureAutomationPreviewViewportWired();
        if (AutomationPreviewSnapshotImage is null || AutomationPreviewScrollViewer is null)
            return;

        if (_automationPreviewBitmap is null)
        {
            AutomationPreviewSnapshotImage.IsVisible = false;
            AutomationPreviewScrollViewer.IsVisible = false;
            if (AutomationPreviewEmptyPanel is not null)
                AutomationPreviewEmptyPanel.IsVisible = true;
            if (AutomationPreviewEmptyLabel is not null)
                AutomationPreviewEmptyLabel.IsVisible = true;
            return;
        }

        double bmpW = Math.Max(1.0, _automationPreviewBitmap.PixelSize.Width);
        double bmpH = Math.Max(1.0, _automationPreviewBitmap.PixelSize.Height);

        double effectiveDockW = GetEffectiveInspectorDockWidth();
        double paneConfiguredW = effectiveDockW > 60.0 ? effectiveDockW : DefaultInspectorDockWidth;
        double paneBoundsW = WorkspaceInspectorPane?.Bounds.Width ?? 0.0;
        bool paneWidthPendingLayout = Math.Abs(paneBoundsW - paneConfiguredW) > 4.0;

        double vpW = AutomationPreviewScrollViewer.Bounds.Width > 24.0 && !paneWidthPendingLayout
            ? AutomationPreviewScrollViewer.Bounds.Width
            : Math.Max(280.0, paneConfiguredW - 40.0);
        double vpH = AutomationPreviewScrollViewer.Bounds.Height > 24.0
            ? AutomationPreviewScrollViewer.Bounds.Height
            : Math.Max(240.0, (Bounds.Height > 100.0 ? Bounds.Height : 780.0) - 240.0);

        double availW = Math.Max(120.0, vpW - 8.0);
        double availH = Math.Max(120.0, vpH - 8.0);

        double renderScale = GetEffectiveAutomationRenderScaling();
        double logicalBmpW = Math.Max(1.0, bmpW / renderScale);
        double logicalBmpH = Math.Max(1.0, bmpH / renderScale);

        double targetW;
        double targetH;
        string zoomText;

        switch (_automationZoomMode)
        {
            case AutomationPreviewZoomMode.FitPage:
            {
                double scale = Math.Min(availW / logicalBmpW, availH / logicalBmpH);
                _automationEffectiveScale = scale;
                targetW = Math.Max(1.0, logicalBmpW * scale);
                targetH = Math.Max(1.0, logicalBmpH * scale);
                zoomText = $"Fit window · {Math.Round(scale * 100.0):0}%";
                AutomationPreviewSnapshotImage.VerticalAlignment = VerticalAlignment.Center;
                break;
            }
            case AutomationPreviewZoomMode.ManualZoom:
            {
                double clampedZoom = Math.Clamp(_automationManualZoom, 0.25, 4.0);
                _automationEffectiveScale = clampedZoom;
                targetW = Math.Max(1.0, logicalBmpW * clampedZoom);
                targetH = Math.Max(1.0, logicalBmpH * clampedZoom);
                zoomText = $"{Math.Round(clampedZoom * 100.0):0}%";
                AutomationPreviewSnapshotImage.VerticalAlignment = VerticalAlignment.Top;
                break;
            }
            default:
            {
                double scale = availW / logicalBmpW;
                _automationEffectiveScale = scale;
                targetW = availW;
                targetH = Math.Max(1.0, logicalBmpH * scale);
                zoomText = $"Fit width · {Math.Round(scale * 100.0):0}%";
                AutomationPreviewSnapshotImage.VerticalAlignment = VerticalAlignment.Top;
                break;
            }
        }

        AutomationPreviewSnapshotImage.Stretch = Stretch.Fill;
        AutomationPreviewSnapshotImage.Width = targetW;
        AutomationPreviewSnapshotImage.Height = targetH;
        AutomationPreviewSnapshotImage.IsVisible = true;
        AutomationPreviewScrollViewer.IsVisible = true;

        if (AutomationPreviewEmptyPanel is not null)
            AutomationPreviewEmptyPanel.IsVisible = false;
        if (AutomationPreviewEmptyLabel is not null)
            AutomationPreviewEmptyLabel.IsVisible = false;

        if (AutomationPreviewZoomLabel is not null)
            AutomationPreviewZoomLabel.Text = zoomText;

        StyleAutomationZoomModeButton(AutomationPreviewFitWidthButton, _automationZoomMode == AutomationPreviewZoomMode.FitWidth);
        StyleAutomationZoomModeButton(AutomationPreviewFitPageButton, _automationZoomMode == AutomationPreviewZoomMode.FitPage);
        StyleAutomationZoomModeButton(
            AutomationPreviewZoom100Button,
            _automationZoomMode == AutomationPreviewZoomMode.ManualZoom && Math.Abs(_automationManualZoom - 1.0) < 0.02);
    }

    private static void StyleAutomationZoomModeButton(Button? button, bool active)
    {
        if (button is null)
            return;

        button.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
        button.Foreground = Palette(active ? "AccentRose" : "Ink");
    }

    // ==================== Explicit Takeover Clarity & Window Foregrounding (m8-takeover-clarity) ====================

    internal static string FormatBrowserTakeoverActionLabel(BrowserSessionRecord? session)
    {
        if (session is { Status: BrowserSessionStatus.TakeoverActive or BrowserSessionStatus.AwaitingUserHandoff })
            return "Resume agent";

        string exe = session?.BrowserExecutable ?? "";
        if (exe.Contains("msedge", StringComparison.OrdinalIgnoreCase))
            return "Take over in Edge ↗";

        return "Take over in Browser ↗";
    }

    internal static string FormatComputerUseAppShortName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return "App";

        string stem = Path.GetFileNameWithoutExtension(processName.Trim());
        if (string.IsNullOrWhiteSpace(stem))
            return "App";

        return char.ToUpperInvariant(stem[0]) + stem[1..];
    }

    private bool IsManualTakeoverCurrentlyActive()
    {
        if (_automationPreviewMode == "browser")
        {
            return _activeBrowserSession is
            {
                Status: BrowserSessionStatus.TakeoverActive or BrowserSessionStatus.AwaitingUserHandoff
            };
        }

        if (_automationPreviewMode == "computer_use")
            return _computerUseManualTakeoverActive;

        return false;
    }

    private void SyncAutomationMirrorStatusBannerOnUi()
    {
        if (AutomationMirrorStatusBanner is null || AutomationMirrorStatusLabel is null)
            return;

        if (_automationPreviewMode == "browser" &&
            _activeBrowserSession is { Status: not BrowserSessionStatus.Disconnected } session)
        {
            bool takeover = session.Status is BrowserSessionStatus.TakeoverActive or BrowserSessionStatus.AwaitingUserHandoff;
            string takeOverLabel = FormatBrowserTakeoverActionLabel(
                session with { Status = BrowserSessionStatus.Connected });

            AutomationMirrorStatusBanner.IsVisible = true;
            AutomationMirrorStatusBanner.BorderBrush = Palette(takeover ? "AccentRose" : "Rule");
            AutomationMirrorStatusBanner.Background = Palette(takeover ? "Blossom" : "Blush");
            AutomationMirrorStatusLabel.Text = takeover
                ? "Manual takeover active in live browser window — complete login or verification there, then click ‘Resume agent’."
                : $"Live snapshot mirror · Click ‘{takeOverLabel}’ to interact directly in the real browser window.";
            return;
        }

        if (_automationPreviewMode == "computer_use" && _lastComputerUseWindow is { HwndValue: > 0 } win)
        {
            string appName = FormatComputerUseAppShortName(win.ProcessName);
            AutomationMirrorStatusBanner.IsVisible = true;
            AutomationMirrorStatusBanner.BorderBrush = Palette(_computerUseManualTakeoverActive ? "AccentRose" : "Rule");
            AutomationMirrorStatusBanner.Background = Palette(_computerUseManualTakeoverActive ? "Blossom" : "Blush");
            AutomationMirrorStatusLabel.Text = _computerUseManualTakeoverActive
                ? $"Manual takeover active in {appName} — interact directly in that window, then click ‘Resume agent’."
                : $"Live window snapshot · Click ‘Take over in {appName} ↗’ or ‘Focus window ↗’ to work directly in {appName}.";
            return;
        }

        AutomationMirrorStatusBanner.IsVisible = false;
    }

    internal async Task<bool> FocusActiveAutomationWindowInUiAsync()
    {
        var runtime = EnsureAutomationRuntime();
        if (runtime is null)
            return false;

        if (_automationPreviewMode == "computer_use" && _lastComputerUseWindow is { HwndValue: > 0 } cuWin)
        {
            long hwnd = cuWin.HwndValue;
            return await Task.Run(() => runtime.ComputerUse.FocusWindow(hwnd));
        }

        var session = _activeBrowserSession
                      ?? runtime.BrowserSessions.ResolveSessionForContext(null, _activeProject?.Id, _thread?.Id);
        if (session is not null && session.Status != BrowserSessionStatus.Disconnected)
        {
            return await Task.Run(() => runtime.BrowserSessions.FocusBrowserWindowAsync(session.Id));
        }

        if (_lastComputerUseWindow is { HwndValue: > 0 } fallbackWin)
        {
            long hwnd = fallbackWin.HwndValue;
            return await Task.Run(() => runtime.ComputerUse.FocusWindow(hwnd));
        }

        return false;
    }

    private void AutomationFocusWindowClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () =>
        {
            bool focused = await FocusActiveAutomationWindowInUiAsync();
            if (!focused && !_closing)
            {
                ShowNotice("Live target window is headless or no longer open on this desktop.", NoticeSeverity.Info);
            }
        });

    internal async Task ShowAutomationPreviewInDockAsync()
    {
        if (_activeBrowserSession is { Status: not BrowserSessionStatus.Disconnected } sess)
        {
            await OpenBrowserSessionInPreviewAsync(sess.Id);
            return;
        }

        await OpenWorkDockTabAsync("preview");
        ShowAutomationPreviewSurfaceOnUi();
    }

    // ==================== Global Emergency Stop (`Escape` & `Ctrl+Shift+Backspace`) ====================

    private void EnsureGlobalHotkeyWndProcHookAttached()
    {
        if (_wndProcHookAttached || !OperatingSystem.IsWindows())
            return;

        Win32Properties.AddWndProcHookCallback(this, OnM8WndProcHook);
        _wndProcHookAttached = true;
    }

    private void DetachGlobalHotkeyWndProcHook()
    {
        if (!_wndProcHookAttached || !OperatingSystem.IsWindows())
            return;

        try
        {
            Win32Properties.RemoveWndProcHookCallback(this, OnM8WndProcHook);
        }
        catch
        {
        }

        _wndProcHookAttached = false;
    }

    private IntPtr OnM8WndProcHook(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey && (int)wParam == HotkeyIdEmergencyStop && !_closing)
        {
            handled = true;
            _ = TriggerEmergencyStopInUiAsync("global_hotkey_stop");
        }

        return IntPtr.Zero;
    }

    private void UpdateGlobalEmergencyHotkeyRegistration(bool shouldRegister)
    {
        if (!OperatingSystem.IsWindows() || _closing)
        {
            UnregisterGlobalEmergencyHotkeyIfNeeded();
            return;
        }

        if (!shouldRegister)
        {
            UnregisterGlobalEmergencyHotkeyIfNeeded();
            return;
        }

        if (_globalEmergencyHotkeyRegistered)
            return;

        RegisterWindowsEmergencyHotkey();
    }

    [SupportedOSPlatform("windows")]
    private void RegisterWindowsEmergencyHotkey()
    {
        nint hwnd = TryGetPlatformHandle()?.Handle ?? 0;
        if (hwnd == 0)
            return;

        if (RegisterHotKey(hwnd, HotkeyIdEmergencyStop, ModControl | ModShift | ModNoRepeat, VkBack))
        {
            _registeredHotkeyHwnd = hwnd;
            _globalEmergencyHotkeyRegistered = true;
        }
    }

    private void UnregisterGlobalEmergencyHotkeyIfNeeded()
    {
        if (!_globalEmergencyHotkeyRegistered)
            return;

        if (OperatingSystem.IsWindows())
        {
            UnregisterWindowsEmergencyHotkey();
        }

        _globalEmergencyHotkeyRegistered = false;
        _registeredHotkeyHwnd = 0;
    }

    [SupportedOSPlatform("windows")]
    private void UnregisterWindowsEmergencyHotkey()
    {
        nint hwnd = _registeredHotkeyHwnd != 0 ? _registeredHotkeyHwnd : (TryGetPlatformHandle()?.Handle ?? 0);
        if (hwnd != 0)
        {
            _ = UnregisterHotKey(hwnd, HotkeyIdEmergencyStop);
        }
    }

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);

    internal bool HandleM8ShortcutKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Back && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            _ = TriggerEmergencyStopInUiAsync("keyboard_stop");
            e.Handled = true;
            return true;
        }

        if (e.Key == Key.M && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && _ready && !_closing)
        {
            _ = ToggleVoiceDictationFromUiAsync();
            e.Handled = true;
            return true;
        }

        if (e.Key == Key.Escape)
        {
            if (VoiceInlineDisclosureCard is { IsVisible: true } && !_isVoiceDictatingUi)
            {
                VoiceInlineDisclosureCard.IsVisible = false;
                e.Handled = true;
                return true;
            }

            if (_isVoiceDictatingUi || (_m8AutomationRuntime?.HasActiveAutomation == true))
            {
                _ = TriggerEmergencyStopInUiAsync("keyboard_stop");
                e.Handled = true;
                return true;
            }
        }

        return false;
    }

    private void EmergencyStopAutomationClicked(object? sender, RoutedEventArgs e) =>
        _ = TriggerEmergencyStopInUiAsync("emergency_stop");

    internal async Task<(int StoppedBrowserSessions, int StoppedHostProcesses, bool ReleasedDesktopLock, bool AbortedVoiceRecording)> TriggerEmergencyStopInUiAsync(
        string reason = "keyboard_stop")
    {
        _stream?.Cancel.Cancel();
        _activeWorkOp?.TryCancel();

        if (_liveStreamingTaskId is { Length: > 0 } liveTaskId && _connectorRuntime is not null)
        {
            _ = _connectorRuntime.CancelTaskOperationsAsync(liveTaskId);
        }

        (int StoppedBrowserSessions, int StoppedHostProcesses, bool ReleasedDesktopLock, bool AbortedVoiceRecording) summary = (0, 0, false, false);
        if (_m8AutomationRuntime is { } runtime)
        {
            summary = await Task.Run(() => runtime.EmergencyStopAllAsync(reason));
        }

        _activeControlOverlay?.Hide();
        _isVoiceDictatingUi = false;
        _computerUseManualTakeoverActive = false;
        StopAutomationMirrorTimer();
        UnregisterGlobalEmergencyHotkeyIfNeeded();

        if (!_closing)
        {
            if (_activeBrowserSession is not null && _workspaceStore is not null)
            {
                _activeBrowserSession = await InStorageAsync(() => _workspaceStore.GetBrowserSession(_activeBrowserSession.Id));
                if (_activeBrowserSession is not null && AutomationPreviewHostGrid?.IsVisible == true && _automationPreviewMode == "browser")
                {
                    ApplyBrowserSessionToPreviewUi(_activeBrowserSession);
                }
            }

            RefreshVoiceUiControls();
            SyncActiveControlBannerAndHotkeyOnUi();
            if (_activeSurfaceMode == WorkSurfaceMode.Work)
            {
                await RefreshWorkSurfaceAsync(preferTaskId: _selectedWorkTask?.Id);
            }
            ShowNotice("Stopped active automation and returned control to you.", NoticeSeverity.Info);
            RefreshControls();
        }

        return summary;
    }

    // ==================== Active Control & Elevated Host Access Banners ====================

    internal void SyncElevatedAccessBannerOnUi()
    {
        if (ElevatedAccessBanner is null)
            return;

        if (_workspaceStore is null || _closing)
        {
            ElevatedAccessBanner.IsVisible = false;
            return;
        }

        HostAccessPolicyRecord policy;
        try
        {
            policy = _workspaceStore.GetHostAccessPolicy(_activeProject?.Id, _thread?.Id);
            if (policy.Mode != HostAccessMode.ElevatedFullAccess && _activeProject is not null && _thread is not null)
            {
                policy = _workspaceStore.GetHostAccessPolicy(_activeProject.Id, threadId: null);
            }
        }
        catch
        {
            ElevatedAccessBanner.IsVisible = false;
            return;
        }

        bool isElevated = policy.Mode == HostAccessMode.ElevatedFullAccess;
        ElevatedAccessBanner.IsVisible = isElevated;
        if (isElevated && ElevatedAccessBannerLabel is not null)
        {
            string scopeDesc = _activeProject is not null ? $"for “{_activeProject.Name}”" : "for this session";
            ElevatedAccessBannerLabel.Text =
                $"Full host folder access is active {scopeDesc}. Destructive actions still require confirmation, and OS/vault stores remain blocked.";
        }
    }

    private void ReturnToScopedGrantsClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () =>
        {
            _ = await SetHostAccessModeInUiAsync(HostAccessMode.ScopedGrants, acknowledgeWarning: false);
            ShowNotice("Returned to scoped folder and per-operation permission grants.", NoticeSeverity.Info);
        });

    internal async Task<HostAccessPolicyRecord> SetHostAccessModeInUiAsync(HostAccessMode mode, bool acknowledgeWarning)
    {
        if (_workspaceStore is null)
            throw new WorkspaceValidationException("invalid_state", "Workspace store is not initialized.");

        if (mode == HostAccessMode.ElevatedFullAccess && !acknowledgeWarning)
        {
            throw new WorkspaceValidationException(
                "elevated_warning_required",
                "Explicitly confirm the elevated host access warning before enabling full host folder access.");
        }

        string? projId = _activeProject?.Id;
        string? threadId = _thread?.Id;

        var saved = await InStorageAsync(() =>
        {
            var rec = _workspaceStore.SetHostAccessPolicy(projId, threadId: null, mode, acknowledgeWarning);
            if (!string.IsNullOrWhiteSpace(threadId))
            {
                rec = _workspaceStore.SetHostAccessPolicy(projId, threadId, mode, acknowledgeWarning);
            }
            return rec;
        });

        SyncElevatedAccessBannerOnUi();
        RefreshControls();
        return saved;
    }

    internal void SyncActiveControlBannerAndHotkeyOnUi(string? overlayOverrideLabel = null)
    {
        if (ActiveControlBanner is null || ActiveControlStatusLabel is null || TakeOverAutomationButton is null)
            return;

        if (_m8AutomationRuntime is null || _closing)
        {
            ActiveControlBanner.IsVisible = false;
            if (ActiveControlFocusWindowButton is not null)
                ActiveControlFocusWindowButton.IsVisible = false;
            UpdateGlobalEmergencyHotkeyRegistration(false);
            return;
        }

        var runtime = _m8AutomationRuntime;
        BrowserSessionRecord? session = _activeBrowserSession;
        if (session is not null && _workspaceStore is not null)
        {
            session = _workspaceStore.GetBrowserSession(session.Id) ?? session;
            _activeBrowserSession = session;
        }
        else
        {
            session = runtime.BrowserSessions.ResolveSessionForContext(null, _activeProject?.Id, _thread?.Id);
            if (session is { Status: not BrowserSessionStatus.Disconnected })
                _activeBrowserSession = session;
        }

        bool overlayVisible = _activeControlOverlay?.IsVisible == true || !string.IsNullOrWhiteSpace(overlayOverrideLabel);
        bool desktopLocked = runtime.DesktopLock.IsHeldInProcess;
        int hostProcs = runtime.PowerShellRunner.ActiveProcessCount + runtime.HostFiles.ActiveProcessCount;
        bool browserActive = session is
        {
            Status: BrowserSessionStatus.Connected
                or BrowserSessionStatus.TakeoverActive
                or BrowserSessionStatus.AwaitingUserHandoff
                or BrowserSessionStatus.AwaitingSubmissionApproval
        };

        bool showBanner = overlayVisible || desktopLocked || _computerUseManualTakeoverActive || hostProcs > 0 || browserActive;
        ActiveControlBanner.IsVisible = showBanner;
        UpdateGlobalEmergencyHotkeyRegistration(showBanner || _isVoiceDictatingUi);

        if (!showBanner)
        {
            if (ActiveControlFocusWindowButton is not null)
                ActiveControlFocusWindowButton.IsVisible = false;
            return;
        }

        if (overlayVisible || desktopLocked || _computerUseManualTakeoverActive)
        {
            string appShort = FormatComputerUseAppShortName(_lastComputerUseWindow?.ProcessName);
            string targetDesc = !string.IsNullOrWhiteSpace(overlayOverrideLabel)
                ? overlayOverrideLabel!
                : (!string.IsNullOrWhiteSpace(_activeControlOverlay?.ActiveLabel)
                    ? _activeControlOverlay!.ActiveLabel
                    : (_lastComputerUseWindow is { } w ? $"{w.ProcessName} — {w.WindowTitle}" : "Desktop session"));

            ActiveControlStatusLabel.Text = _computerUseManualTakeoverActive
                ? $"● Manual takeover active: {targetDesc} — agent input paused"
                : $"● Controlling: {targetDesc}";

            bool hasHwnd = _lastComputerUseWindow is { HwndValue: > 0 };
            TakeOverAutomationButton.IsVisible = hasHwnd;
            TakeOverAutomationButton.Content = _computerUseManualTakeoverActive
                ? "Resume agent"
                : $"Take over in {appShort} ↗";
            if (ActiveControlFocusWindowButton is not null)
                ActiveControlFocusWindowButton.IsVisible = hasHwnd;
        }
        else if (browserActive && session is not null)
        {
            string pageTitle = !string.IsNullOrWhiteSpace(session.ActiveTitle)
                ? session.ActiveTitle
                : (string.IsNullOrWhiteSpace(session.ActiveUrl) ? "Browser tab" : session.ActiveUrl);
            string actionLabel = FormatBrowserTakeoverActionLabel(session);
            bool isTakeoverOrHandoff = session.Status is BrowserSessionStatus.TakeoverActive or BrowserSessionStatus.AwaitingUserHandoff;

            switch (session.Status)
            {
                case BrowserSessionStatus.TakeoverActive:
                    ActiveControlStatusLabel.Text = $"● Manual takeover active: {pageTitle} — agent input paused";
                    break;
                case BrowserSessionStatus.AwaitingUserHandoff:
                    ActiveControlStatusLabel.Text = $"● Waiting for you in browser: {pageTitle} (sign-in / verification)";
                    break;
                case BrowserSessionStatus.AwaitingSubmissionApproval:
                    ActiveControlStatusLabel.Text = $"● Submission review required: {pageTitle}";
                    break;
                default:
                    ActiveControlStatusLabel.Text = $"● Controlling: Browser — {pageTitle}";
                    break;
            }

            TakeOverAutomationButton.Content = actionLabel;
            TakeOverAutomationButton.IsVisible = true;
            if (ActiveControlFocusWindowButton is not null)
                ActiveControlFocusWindowButton.IsVisible = isTakeoverOrHandoff || session.BrowserPid is > 0;
        }
        else if (hostProcs > 0)
        {
            ActiveControlStatusLabel.Text = $"● Running {hostProcs} host / PowerShell process{(hostProcs == 1 ? "" : "es")}";
            TakeOverAutomationButton.IsVisible = false;
            if (ActiveControlFocusWindowButton is not null)
                ActiveControlFocusWindowButton.IsVisible = false;
        }
    }

    private void ActiveControlOpenPreviewClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () =>
        {
            if (_activeBrowserSession is { Status: not BrowserSessionStatus.Disconnected } sess)
            {
                await OpenBrowserSessionInPreviewAsync(sess.Id);
            }
            else if (_lastComputerUseCapture is not null)
            {
                await OpenWorkDockTabAsync("preview");
                ShowAutomationPreviewSurfaceOnUi();
            }
            else
            {
                await OpenWorkDockTabAsync("activity");
            }
        });

    private void TakeOverAutomationClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () =>
        {
            if (_automationPreviewMode == "computer_use" &&
                _activeBrowserSession is not { Status: not BrowserSessionStatus.Disconnected } &&
                _lastComputerUseWindow is { HwndValue: > 0 })
            {
                await ToggleComputerUseTakeoverInUiAsync();
                return;
            }

            _ = await ToggleBrowserTakeoverInUiAsync();
        });

    // ==================== Preview View: Browser & Computer Use Surface ====================

    internal void ShowAutomationPreviewSurfaceOnUi()
    {
        EnsureAutomationPreviewViewportWired();
        if (DocPreviewHostGrid is not null)
            DocPreviewHostGrid.IsVisible = false;
        if (RawFilePreviewHostGrid is not null)
            RawFilePreviewHostGrid.IsVisible = false;
        if (AutomationPreviewHostGrid is not null)
            AutomationPreviewHostGrid.IsVisible = true;

        SyncAutomationPreviewSwitcherButtonsOnUi();
        SyncAutomationMirrorStatusBannerOnUi();
        ApplyAutomationSnapshotZoomToUi();
        UpdateAutomationMirrorTimerState();
    }

    internal void SyncAutomationPreviewSwitcherButtonsOnUi()
    {
        bool hasDoc = _docPreviewModel is not null && _docPreviewCurrentBytes.Length > 0;
        if (PreviewSwitchToDocButton is not null)
            PreviewSwitchToDocButton.IsVisible = hasDoc;

        if (DocPreviewSwitchToAutomationButton is not null)
            DocPreviewSwitchToAutomationButton.IsVisible = HasAnyAutomationPreviewContext();
    }

    private void PreviewSwitchToDocClicked(object? sender, RoutedEventArgs e)
    {
        ShowDocumentPreviewSurfaceOnUi();
        UpdateAutomationMirrorTimerState();
    }

    private void DocPreviewSwitchToAutomationClicked(object? sender, RoutedEventArgs e)
    {
        ShowAutomationPreviewSurfaceOnUi();
    }

    private void DisposeAutomationPreviewBitmap()
    {
        if (AutomationPreviewSnapshotImage is not null)
            AutomationPreviewSnapshotImage.Source = null;

        if (_automationPreviewBitmap is { } old)
        {
            _automationPreviewBitmap = null;
            try { old.Dispose(); } catch { }
        }
    }

    private void SetAutomationSnapshotBytesOnUi(byte[]? pngBytes, bool resetScrollToTop = true)
    {
        DisposeAutomationPreviewBitmap();
        if (pngBytes is null || pngBytes.Length == 0 || AutomationPreviewSnapshotImage is null)
        {
            ApplyAutomationSnapshotZoomToUi();
            return;
        }

        try
        {
            using var ms = new MemoryStream(pngBytes, writable: false);
            _automationPreviewBitmap = new Bitmap(ms);
            AutomationPreviewSnapshotImage.Source = _automationPreviewBitmap;
            ApplyAutomationSnapshotZoomToUi();
            if (resetScrollToTop && AutomationPreviewScrollViewer is not null)
            {
                AutomationPreviewScrollViewer.Offset = new Vector(0.0, 0.0);
            }
        }
        catch
        {
            DisposeAutomationPreviewBitmap();
            ApplyAutomationSnapshotZoomToUi();
        }
    }

    internal async Task<BrowserSessionRecord> LaunchOrAttachBrowserSessionInUiAsync(
        string? profileName = "default",
        string? initialUrl = null,
        string? cdpEndpointUrl = null,
        int? cdpPort = null,
        bool useLoopbackFixture = false,
        bool headless = false,
        bool openInPreview = true)
    {
        var runtime = EnsureAutomationRuntime();
        if (runtime is null)
            throw new WorkspaceValidationException("invalid_state", "Automation runtime is not initialized.");
        if (_currentThreadIsPrivate)
            throw new WorkspaceValidationException("private_thread_isolated", OutboundContextAssembler.PrivateIsolationReason);

        string? projId = _activeProject?.Id;
        string? threadId = _thread?.Id;

        var session = await Task.Run(() => runtime.BrowserSessions.LaunchOrAttachAsync(
            projectId: projId,
            threadId: threadId,
            profileName: profileName,
            cdpEndpointUrl: cdpEndpointUrl,
            cdpPort: cdpPort,
            initialUrl: initialUrl,
            headless: headless,
            useLoopbackFixture: useLoopbackFixture));

        _activeBrowserSession = session;
        if (openInPreview)
        {
            await OpenBrowserSessionInPreviewAsync(session.Id);
        }
        else
        {
            SyncActiveControlBannerAndHotkeyOnUi();
        }

        RefreshControls();
        return _activeBrowserSession!;
    }

    internal async Task OpenBrowserSessionInPreviewAsync(string sessionId)
    {
        var runtime = EnsureAutomationRuntime();
        if (runtime is null || _workspaceStore is null)
            return;

        _automationPreviewMode = "browser";
        var (session, tabs, inspection) = await Task.Run(async () =>
        {
            var s = await runtime.BrowserSessions.GetSessionStatusAsync(sessionId).ConfigureAwait(false);
            IReadOnlyList<BrowserTabInfo> t = [];
            BrowserPageInspection? insp = null;
            if (s.Status != BrowserSessionStatus.Disconnected)
            {
                try { t = await runtime.BrowserSessions.ListTabsAsync(sessionId).ConfigureAwait(false); } catch { }
                if (s.Status == BrowserSessionStatus.Connected)
                {
                    try { insp = await runtime.BrowserSessions.InspectPageAsync(sessionId, captureScreenshot: string.IsNullOrWhiteSpace(s.LastSnapshotPngRelPath)).ConfigureAwait(false); } catch { }
                }
            }
            s = _workspaceStore.RequireBrowserSession(sessionId);
            return (s, t, insp);
        });

        _activeBrowserSession = session;
        _activeBrowserTabs = tabs;
        if (inspection is not null)
            _lastBrowserInspection = inspection;

        SelectInspectorTabByTag("preview");
        if (WorkspaceInspectorPane is not null && !WorkspaceInspectorPane.IsVisible)
        {
            WorkspaceInspectorPane.IsVisible = true;
        }
        SyncInspectorSplitterVisibility();
        ShowAutomationPreviewSurfaceOnUi();
        ApplyBrowserSessionToPreviewUi(session);
        SyncActiveControlBannerAndHotkeyOnUi();
        UpdateAutomationMirrorTimerState();
        _ = SaveWorkDockStateAsync();
    }

    private void ApplyBrowserSessionToPreviewUi(BrowserSessionRecord session)
    {
        if (AutomationPreviewHostGrid is null || _workspaceStore is null)
            return;

        if (AutomationPreviewModeBadgeLabel is not null)
            AutomationPreviewModeBadgeLabel.Text = "Browser · CDP";

        bool isBrowser = _automationPreviewMode == "browser";
        if (BrowserTabPicker is not null)
        {
            BrowserTabPicker.IsVisible = isBrowser;
            _updatingBrowserTabPicker = true;
            try
            {
                BrowserTabPicker.Items.Clear();
                ComboBoxItem? activeItem = null;
                foreach (var tab in _activeBrowserTabs)
                {
                    string tabTitle = string.IsNullOrWhiteSpace(tab.Title) ? tab.Url : tab.Title;
                    var item = PickerItem(tabTitle, tab.TabId);
                    BrowserTabPicker.Items.Add(item);
                    if (tab.IsActive || string.Equals(tab.TabId, session.ActiveTabId, StringComparison.OrdinalIgnoreCase))
                        activeItem = item;
                }
                if (BrowserTabPicker.Items.Count == 0 && !string.IsNullOrWhiteSpace(session.ActiveTabId))
                {
                    string fallbackLabel = string.IsNullOrWhiteSpace(session.ActiveTitle) ? session.ActiveUrl : session.ActiveTitle;
                    activeItem = PickerItem(string.IsNullOrWhiteSpace(fallbackLabel) ? "Tab 1" : fallbackLabel, session.ActiveTabId!);
                    BrowserTabPicker.Items.Add(activeItem);
                }
                BrowserTabPicker.SelectedItem = activeItem;
            }
            finally
            {
                _updatingBrowserTabPicker = false;
            }
        }

        if (BrowserNewTabButton is not null)
        {
            BrowserNewTabButton.IsVisible = isBrowser;
            BrowserNewTabButton.IsEnabled = session.Status == BrowserSessionStatus.Connected;
        }
        if (BrowserBackButton is not null)
        {
            BrowserBackButton.IsVisible = isBrowser;
            BrowserBackButton.IsEnabled = session.Status == BrowserSessionStatus.Connected;
        }
        if (BrowserForwardButton is not null)
        {
            BrowserForwardButton.IsVisible = isBrowser;
            BrowserForwardButton.IsEnabled = session.Status == BrowserSessionStatus.Connected;
        }

        if (AutomationPreviewTargetLabel is not null)
        {
            AutomationPreviewTargetLabel.Text = string.IsNullOrWhiteSpace(session.ActiveUrl)
                ? "about:blank"
                : session.ActiveUrl;
        }

        if (AutomationPreviewStatusBadgeLabel is not null)
        {
            AutomationPreviewStatusBadgeLabel.Text = session.Status switch
            {
                BrowserSessionStatus.Connected => "Connected",
                BrowserSessionStatus.TakeoverActive => "Manual takeover",
                BrowserSessionStatus.AwaitingUserHandoff => "Sign-in / CAPTCHA handoff",
                BrowserSessionStatus.AwaitingSubmissionApproval => "Awaiting submission review",
                BrowserSessionStatus.Stopped => "Stopped",
                BrowserSessionStatus.Faulted => "Faulted",
                _ => "Disconnected"
            };
            AutomationPreviewStatusBadgeLabel.Foreground = Palette(
                session.Status is BrowserSessionStatus.TakeoverActive or BrowserSessionStatus.AwaitingUserHandoff or BrowserSessionStatus.AwaitingSubmissionApproval
                    ? "AccentRose"
                    : "SecondaryInk");
        }

        bool isTakeoverOrHandoff = session.Status is BrowserSessionStatus.TakeoverActive or BrowserSessionStatus.AwaitingUserHandoff;
        if (PreviewTakeOverButton is not null)
        {
            PreviewTakeOverButton.IsVisible = session.Status != BrowserSessionStatus.Disconnected;
            PreviewTakeOverButton.Content = FormatBrowserTakeoverActionLabel(session);
        }

        if (AutomationFocusWindowButton is not null)
        {
            AutomationFocusWindowButton.IsVisible = session.Status != BrowserSessionStatus.Disconnected &&
                                                    (isTakeoverOrHandoff || session.BrowserPid is > 0);
        }

        SyncAutomationMirrorStatusBannerOnUi();

        if (AutomationPreviewCalloutBanner is not null &&
            AutomationPreviewCalloutLabel is not null &&
            AutomationPreviewCalloutActions is not null)
        {
            AutomationPreviewCalloutActions.Children.Clear();
            if (session.Status == BrowserSessionStatus.AwaitingUserHandoff)
            {
                AutomationPreviewCalloutBanner.IsVisible = true;
                AutomationPreviewCalloutLabel.Text =
                    $"Sensitive page handoff: {session.TakeoverReason ?? "Complete sign-in, 2FA, or CAPTCHA directly in the live browser window, then select ‘Resume agent’."}";
                string sid = session.Id;
                AutomationPreviewCalloutActions.Children.Add(CreateCompactStreamButton(
                    "Focus window ↗",
                    () => StartAction(async () => { _ = await FocusActiveAutomationWindowInUiAsync(); })));
                AutomationPreviewCalloutActions.Children.Add(CreateCompactStreamButton(
                    "Resume agent",
                    () => StartAction(async () => { _ = await ToggleBrowserTakeoverInUiAsync(sid); }),
                    primary: true));
            }
            else if (session.Status == BrowserSessionStatus.AwaitingSubmissionApproval &&
                     BrowserSessionManager.TryParsePendingSubmissionPreview(session.PendingSubmissionJson) is { } sub)
            {
                AutomationPreviewCalloutBanner.IsVisible = true;
                string fieldsDesc = sub.SanitizedFields.Count == 0
                    ? "(none)"
                    : string.Join(", ", sub.SanitizedFields.Select(kv => $"{kv.Key}={kv.Value}"));
                AutomationPreviewCalloutLabel.Text =
                    $"Review consequential submission: {sub.HttpMethod} → {sub.DestinationUrl}\n" +
                    $"Action: {sub.ActionLabel} · Payload: {fieldsDesc}";
                string sid = session.Id;
                AutomationPreviewCalloutActions.Children.Add(CreateCompactStreamButton(
                    "Approve & submit",
                    () => StartAction(async () =>
                    {
                        if (!string.IsNullOrWhiteSpace(session.PendingApprovalId))
                        {
                            await ResolveWorkPolicyApprovalInUiAsync(session.PendingApprovalId!, "allow_once", autoResume: true);
                        }
                        else if (EnsureAutomationRuntime() is { } rt)
                        {
                            _ = await Task.Run(() => rt.BrowserSessions.ApproveSubmissionAsync(sid));
                            await OpenBrowserSessionInPreviewAsync(sid);
                        }
                    }),
                    primary: true));
                AutomationPreviewCalloutActions.Children.Add(CreateCompactStreamButton(
                    "Deny",
                    () => StartAction(async () =>
                    {
                        if (!string.IsNullOrWhiteSpace(session.PendingApprovalId))
                        {
                            await ResolveWorkPolicyApprovalInUiAsync(session.PendingApprovalId!, "deny", autoResume: false);
                        }
                        else if (EnsureAutomationRuntime() is { } rt)
                        {
                            _ = await Task.Run(() => rt.BrowserSessions.DenySubmissionAsync(sid, "Denied in Preview."));
                            await OpenBrowserSessionInPreviewAsync(sid);
                        }
                    })));
            }
            else
            {
                AutomationPreviewCalloutBanner.IsVisible = false;
            }
        }

        byte[]? snapBytes = null;
        if (!string.IsNullOrWhiteSpace(session.LastSnapshotPngRelPath))
        {
            try
            {
                snapBytes = _workspaceStore.ReadAutomationSnapshotBytes(session.LastSnapshotPngRelPath!);
            }
            catch
            {
            }
        }
        SetAutomationSnapshotBytesOnUi(snapBytes);
        RenderAutomationInspectionDrawerOnUi();
        UpdateAutomationMirrorTimerState();
    }

    internal async Task OpenComputerUseSnapshotInPreviewAsync(
        ScreenCaptureResult capture,
        UiaWindowSummary? window = null,
        UiaControlNode? controlTree = null)
    {
        ArgumentNullException.ThrowIfNull(capture);
        EnsureAutomationPreviewViewportWired();
        _automationPreviewMode = "computer_use";
        _lastComputerUseCapture = capture;
        if (window is not null)
            _lastComputerUseWindow = window;
        if (controlTree is not null)
            _lastComputerUseTree = controlTree;

        SelectInspectorTabByTag("preview");
        if (WorkspaceInspectorPane is not null && !WorkspaceInspectorPane.IsVisible)
        {
            WorkspaceInspectorPane.IsVisible = true;
        }
        SyncInspectorSplitterVisibility();
        ShowAutomationPreviewSurfaceOnUi();

        if (AutomationPreviewModeBadgeLabel is not null)
            AutomationPreviewModeBadgeLabel.Text = "Computer Use · UIA";
        if (BrowserTabPicker is not null)
            BrowserTabPicker.IsVisible = false;
        if (BrowserNewTabButton is not null)
            BrowserNewTabButton.IsVisible = false;
        if (BrowserBackButton is not null)
            BrowserBackButton.IsVisible = false;
        if (BrowserForwardButton is not null)
            BrowserForwardButton.IsVisible = false;
        if (AutomationPreviewCalloutBanner is not null)
            AutomationPreviewCalloutBanner.IsVisible = false;

        bool hasTargetWindow = _lastComputerUseWindow is { HwndValue: > 0 };
        if (PreviewTakeOverButton is not null)
        {
            PreviewTakeOverButton.IsVisible = hasTargetWindow;
            string appShort = FormatComputerUseAppShortName(_lastComputerUseWindow?.ProcessName);
            PreviewTakeOverButton.Content = _computerUseManualTakeoverActive
                ? "Resume agent"
                : $"Take over in {appShort} ↗";
        }
        if (AutomationFocusWindowButton is not null)
        {
            AutomationFocusWindowButton.IsVisible = hasTargetWindow;
        }

        if (AutomationPreviewTargetLabel is not null)
        {
            string winTitle = _lastComputerUseWindow is { } w
                ? $"{w.ProcessName} — {w.WindowTitle} ({w.HwndHex})"
                : (!string.IsNullOrWhiteSpace(capture.TargetWindowTitle)
                    ? $"{capture.TargetWindowTitle} ({capture.TargetHwndHex})"
                    : $"Display capture ({capture.WidthPx}×{capture.HeightPx} px)");
            AutomationPreviewTargetLabel.Text = winTitle;
        }

        if (AutomationPreviewStatusBadgeLabel is not null)
        {
            AutomationPreviewStatusBadgeLabel.Text = $"DPI {capture.DpiScale:0.##}× · {capture.WidthPx}×{capture.HeightPx}";
            AutomationPreviewStatusBadgeLabel.Foreground = Palette("SecondaryInk");
        }

        SyncAutomationMirrorStatusBannerOnUi();
        SetAutomationSnapshotBytesOnUi(capture.PngBytes);
        RenderAutomationInspectionDrawerOnUi();
        UpdateAutomationMirrorTimerState();
        _ = SaveWorkDockStateAsync();
    }

    private async Task ToggleComputerUseTakeoverInUiAsync()
    {
        if (_lastComputerUseWindow is not { HwndValue: > 0 } win)
            return;

        var runtime = EnsureAutomationRuntime();
        string appShort = FormatComputerUseAppShortName(win.ProcessName);
        if (_computerUseManualTakeoverActive)
        {
            _computerUseManualTakeoverActive = false;
            ShowNotice($"Resumed agent desktop access for {appShort}.", NoticeSeverity.Info);
        }
        else
        {
            _computerUseManualTakeoverActive = true;
            _activeControlOverlay?.Hide();
            if (runtime is not null)
                _ = await Task.Run(() => runtime.ComputerUse.FocusWindow(win.HwndValue));
            ShowNotice($"Manual takeover active — brought {appShort} to the front.", NoticeSeverity.Info);
        }

        if (PreviewTakeOverButton is not null)
        {
            PreviewTakeOverButton.Content = _computerUseManualTakeoverActive
                ? "Resume agent"
                : $"Take over in {appShort} ↗";
        }

        SyncAutomationMirrorStatusBannerOnUi();
        SyncActiveControlBannerAndHotkeyOnUi();
        UpdateAutomationMirrorTimerState();
    }

    internal async Task<BrowserSessionRecord?> ToggleBrowserTakeoverInUiAsync(string? sessionId = null, string? reason = null)
    {
        var runtime = EnsureAutomationRuntime();
        if (runtime is null)
            return null;

        var target = !string.IsNullOrWhiteSpace(sessionId)
            ? _workspaceStore?.GetBrowserSession(sessionId)
            : (_activeBrowserSession ?? runtime.BrowserSessions.ResolveSessionForContext(null, _activeProject?.Id, _thread?.Id));

        if (target is null || target.Status == BrowserSessionStatus.Disconnected)
            return null;

        BrowserSessionRecord updated;
        if (target.Status is BrowserSessionStatus.TakeoverActive or BrowserSessionStatus.AwaitingUserHandoff)
        {
            updated = await Task.Run(() => runtime.BrowserSessions.ResumeAsync(target.Id));
            var tabs = await Task.Run(() => runtime.BrowserSessions.ListTabsAsync(target.Id));
            var insp = await Task.Run(() => runtime.BrowserSessions.InspectPageAsync(target.Id, captureScreenshot: true));
            _activeBrowserTabs = tabs;
            _lastBrowserInspection = insp;
            updated = _workspaceStore?.GetBrowserSession(target.Id) ?? updated;
            ShowNotice("Resumed agent browser control with refreshed page state.", NoticeSeverity.Info);
        }
        else
        {
            // R1.3 (m8-takeover-clarity): Pass focusWindow: true so the real visible browser window comes forward immediately!
            updated = await Task.Run(() => runtime.BrowserSessions.TakeOverAsync(
                target.Id,
                reason ?? "Manual takeover activated from workbench.",
                focusWindow: true));
            ShowNotice("Manual takeover active — brought browser window forward and paused agent input until you click ‘Resume agent’.", NoticeSeverity.Info);
        }

        _activeBrowserSession = updated;
        if (AutomationPreviewHostGrid?.IsVisible == true && _automationPreviewMode == "browser")
        {
            ApplyBrowserSessionToPreviewUi(updated);
        }
        SyncActiveControlBannerAndHotkeyOnUi();
        UpdateAutomationMirrorTimerState();
        RefreshControls();
        return updated;
    }

    private void PreviewTakeOverClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () =>
        {
            if (_automationPreviewMode == "computer_use" && _lastComputerUseWindow is { HwndValue: > 0 })
            {
                await ToggleComputerUseTakeoverInUiAsync();
                return;
            }
            _ = await ToggleBrowserTakeoverInUiAsync();
        });

    private void BrowserTabPickerSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingBrowserTabPicker || _closing || _m8AutomationRuntime is null || _activeBrowserSession is null)
            return;

        if (BrowserTabPicker?.SelectedItem is ComboBoxItem { Tag: string tabId } &&
            !string.Equals(tabId, _activeBrowserSession.ActiveTabId, StringComparison.OrdinalIgnoreCase))
        {
            string sid = _activeBrowserSession.Id;
            StartAction(async () =>
            {
                var updated = await Task.Run(() => _m8AutomationRuntime.BrowserSessions.SelectTabAsync(sid, tabId));
                _activeBrowserSession = updated;
                await OpenBrowserSessionInPreviewAsync(sid);
            });
        }
    }

    private void BrowserNewTabClicked(object? sender, RoutedEventArgs e)
    {
        if (_m8AutomationRuntime is null || _activeBrowserSession is not { } sess)
            return;

        StartAction(async () =>
        {
            _ = await Task.Run(() => _m8AutomationRuntime.BrowserSessions.OpenTabAsync(sess.Id, "about:blank"));
            await OpenBrowserSessionInPreviewAsync(sess.Id);
        });
    }

    private void BrowserBackClicked(object? sender, RoutedEventArgs e)
    {
        if (_m8AutomationRuntime is null || _activeBrowserSession is not { } sess)
            return;

        StartAction(async () =>
        {
            try
            {
                _lastBrowserInspection = await Task.Run(() => _m8AutomationRuntime.BrowserSessions.NavigateHistoryAsync(sess.Id, "back"));
                await OpenBrowserSessionInPreviewAsync(sess.Id);
            }
            catch (WorkspaceException ex)
            {
                ShowNotice(ex.Message, NoticeSeverity.Warning);
            }
        });
    }

    private void BrowserForwardClicked(object? sender, RoutedEventArgs e)
    {
        if (_m8AutomationRuntime is null || _activeBrowserSession is not { } sess)
            return;

        StartAction(async () =>
        {
            try
            {
                _lastBrowserInspection = await Task.Run(() => _m8AutomationRuntime.BrowserSessions.NavigateHistoryAsync(sess.Id, "forward"));
                await OpenBrowserSessionInPreviewAsync(sess.Id);
            }
            catch (WorkspaceException ex)
            {
                ShowNotice(ex.Message, NoticeSeverity.Warning);
            }
        });
    }

    private void AutomationPreviewRefreshClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () =>
        {
            var runtime = EnsureAutomationRuntime();
            if (runtime is null)
                return;

            if (_automationPreviewMode == "browser" && _activeBrowserSession is { } sess)
            {
                _ = await Task.Run(() => runtime.BrowserSessions.CaptureScreenshotAsync(sess.Id));
                await OpenBrowserSessionInPreviewAsync(sess.Id);
            }
            else if (_automationPreviewMode == "computer_use")
            {
                long? hwnd = _lastComputerUseWindow?.HwndValue;
                var cap = await Task.Run(() => runtime.ComputerUse.CaptureScreenAsync(
                    scope: hwnd is > 0 ? "window" : "display",
                    hwnd: hwnd,
                    projectId: _activeProject?.Id,
                    threadId: _thread?.Id));
                if (cap.Capture is not null)
                    await OpenComputerUseSnapshotInPreviewAsync(cap.Capture, _lastComputerUseWindow, _lastComputerUseTree);
            }
        });

    private void AutomationPreviewInspectToggleClicked(object? sender, RoutedEventArgs e)
    {
        if (AutomationPreviewInspectBox is null)
            return;

        bool nextVisible = !AutomationPreviewInspectBox.IsVisible;
        SetAutomationInspectionDrawerVisibleInUi(nextVisible, _automationInspectSubTab, forceRestoreToggleFocus: !nextVisible);
    }

    private void AutomationPreviewInspectCloseClicked(object? sender, RoutedEventArgs e) =>
        SetAutomationInspectionDrawerVisibleInUi(false, _automationInspectSubTab, forceRestoreToggleFocus: true);

    private void AutomationInspectElementsTabClicked(object? sender, RoutedEventArgs e)
    {
        _automationInspectSubTab = "elements";
        RenderAutomationInspectionDrawerOnUi();
    }

    private void AutomationInspectHistoryTabClicked(object? sender, RoutedEventArgs e)
    {
        _automationInspectSubTab = "history";
        RenderAutomationInspectionDrawerOnUi();
    }

    internal void SetAutomationInspectionDrawerVisibleInUi(
        bool visible,
        string subTab = "elements",
        bool forceRestoreToggleFocus = false)
    {
        _automationInspectSubTab = subTab;
        bool wasVisible = AutomationPreviewInspectBox?.IsVisible == true;
        bool focusWasInside = !visible && wasVisible && AutomationPreviewInspectBox is not null && IsFocusInsideControl(AutomationPreviewInspectBox);

        if (AutomationPreviewInspectBox is not null)
            AutomationPreviewInspectBox.IsVisible = visible;
        if (visible)
            RenderAutomationInspectionDrawerOnUi();

        if (!visible && wasVisible)
        {
            var currentFocused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            if (forceRestoreToggleFocus || focusWasInside || currentFocused is null or Window)
            {
                if (AutomationPreviewInspectToggleButton is { IsVisible: true, IsEnabled: true, Focusable: true })
                {
                    AutomationPreviewInspectToggleButton.Focus();
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_closing && AutomationPreviewInspectToggleButton is { IsVisible: true, IsEnabled: true, Focusable: true })
                            AutomationPreviewInspectToggleButton.Focus();
                    }, DispatcherPriority.Input);
                }
                else if (Composer is { IsVisible: true, IsEnabled: true })
                {
                    Composer.Focus();
                }
            }
        }
    }

    private void RenderAutomationInspectionDrawerOnUi()
    {
        if (AutomationPreviewInspectTextViewer is null)
            return;

        bool isElements = _automationInspectSubTab != "history";
        StyleFilesModeButton(AutomationInspectElementsTabButton, "Elements", isElements);
        StyleFilesModeButton(AutomationInspectHistoryTabButton, "History", !isElements);
        if (AutomationPreviewInspectTitleLabel is not null)
        {
            AutomationPreviewInspectTitleLabel.Text = _automationPreviewMode == "browser"
                ? "DOM elements & accessibility tree"
                : "UIA controls & execution traces";
        }

        var sb = new StringBuilder();
        if (_automationPreviewMode == "browser")
        {
            if (isElements)
            {
                if (_lastBrowserInspection is { } insp)
                {
                    sb.AppendLine($"Page: {insp.Title} ({insp.Url})");
                    if (insp.SensitiveKind != BrowserSensitiveKind.None)
                        sb.AppendLine($"Sensitive state: {M8AutomationFormatters.FormatBrowserSensitiveKind(insp.SensitiveKind)} — {insp.SensitiveReason}");
                    foreach (var el in insp.Elements.Take(40))
                    {
                        string flags = (el.IsSensitiveInput ? " [SENSITIVE]" : "") + (el.IsConsequentialSubmit ? " [SUBMIT]" : "");
                        string valPart = string.IsNullOrWhiteSpace(el.RedactedValuePreview) ? "" : $" = \"{el.RedactedValuePreview}\"";
                        sb.AppendLine($"[{el.RefId}] <{el.TagName}> {el.Name} ({el.Selector}){valPart}{flags}");
                    }
                }
                else
                {
                    sb.Append("(No DOM inspection captured yet — refresh or navigate to inspect elements)");
                }
            }
            else if (_activeBrowserSession is { } sess && _workspaceStore is not null)
            {
                var hist = _workspaceStore.ListBrowserNavigationHistory(sess.Id, limit: 40);
                foreach (var h in hist)
                {
                    sb.AppendLine($"#{h.Ordinal} [{h.TransitionKind}] {h.Title} — {h.Url}");
                }
                if (sb.Length == 0)
                    sb.Append("(No navigation history entries recorded yet)");
            }
        }
        else
        {
            if (isElements)
            {
                if (_lastComputerUseTree is { } root)
                {
                    AppendUiaNodeLines(sb, root, depth: 0);
                }
                else
                {
                    sb.Append("(No UIA control hierarchy loaded for this capture)");
                }
            }
            else if (_workspaceStore is not null)
            {
                var traces = _workspaceStore.ListComputerUseTraces(_activeProject?.Id, _selectedWorkTask?.Id, limit: 30);
                foreach (var tr in traces)
                {
                    sb.AppendLine($"[Tier {tr.HierarchyTier} · {tr.ActionKind}] {tr.Status} — {tr.Summary}");
                }
                if (sb.Length == 0)
                    sb.Append("(No Computer Use traces recorded yet)");
            }
        }

        AutomationPreviewInspectTextViewer.Text = sb.ToString().TrimEnd();
    }

    private static void AppendUiaNodeLines(StringBuilder sb, UiaControlNode node, int depth)
    {
        string indent = new(' ', depth * 2);
        string idPart = string.IsNullOrWhiteSpace(node.AutomationId) ? "" : $" #{node.AutomationId}";
        string patPart = node.SupportedPatterns.Count > 0 ? $" [{string.Join(",", node.SupportedPatterns)}]" : "";
        string pwdPart = node.IsPassword ? " [REDACTED PASSWORD]" : "";
        sb.AppendLine($"{indent}• {node.ControlType} \"{node.Name}\"{idPart} ({node.Width}×{node.Height}){patPart}{pwdPart}");
        foreach (var child in node.Children.Take(25))
        {
            AppendUiaNodeLines(sb, child, depth + 1);
        }
    }

    // ==================== Composer `+` Menu Dialogs: Browser Session & Host Permissions ====================

    private void PlusBrowserSessionClicked(object? sender, RoutedEventArgs e)
    {
        RememberModalFocusTrigger(ComposerPlusButton);
        ComposerPlusFlyout?.Hide();
        StartAction(OpenBrowserSessionDialogInteractiveAsync);
    }

    private void PlusHostAccessClicked(object? sender, RoutedEventArgs e)
    {
        RememberModalFocusTrigger(ComposerPlusButton);
        ComposerPlusFlyout?.Hide();
        StartAction(OpenHostPermissionsDialogInteractiveAsync);
    }

    internal ChatDialog CreateBrowserSessionDialog(
        out TextBox profileInput,
        out TextBox urlInput,
        out TextBox attachEndpointInput,
        out CheckBox loopbackToggle)
    {
        var dialog = new ChatDialog("Agentic browser session", width: 510);
        dialog.AddText("Launch a dedicated visible Microsoft Edge / Chromium profile over local CDP, or attach to an existing loopback debugging port. You can take over in the live browser window or stop input at any time.");

        profileInput = new TextBox { Text = "default", MaxLength = 80, PlaceholderText = "Profile name (e.g. default, research)" };
        AutomationProperties.SetName(profileInput, "Browser profile name");
        dialog.AddField("Dedicated browser profile", profileInput);

        urlInput = new TextBox { Text = "https://example.com", MaxLength = 500, PlaceholderText = "Starting URL (optional)" };
        AutomationProperties.SetName(urlInput, "Browser starting URL");
        dialog.AddField("Initial URL", urlInput);

        attachEndpointInput = new TextBox { PlaceholderText = "Optional loopback attach URL (e.g. http://127.0.0.1:9222)", MaxLength = 200 };
        AutomationProperties.SetName(attachEndpointInput, "Attach CDP loopback endpoint");
        dialog.AddField("Attach to existing loopback CDP endpoint (optional)", attachEndpointInput);

        loopbackToggle = new CheckBox
        {
            Content = "Use offline loopback browser fixture (deterministic local verification)",
            FontSize = 12,
            IsChecked = false
        };
        dialog.AddControl(loopbackToggle);
        return dialog;
    }

    private async Task OpenBrowserSessionDialogInteractiveAsync()
    {
        if (_currentThreadIsPrivate)
        {
            ShowNotice(OutboundContextAssembler.PrivateIsolationReason, NoticeSeverity.Warning);
            RestoreRememberedFocus(ComposerPlusButton);
            return;
        }

        var dialog = CreateBrowserSessionDialog(out var profileInput, out var urlInput, out var attachInput, out var loopbackToggle);
        dialog.AddCancel();
        var launchBtn = dialog.AddButton("Open browser session", primary: true);
        launchBtn.Click += (_, _) => dialog.Close(true);

        try
        {
            if (await dialog.ShowDialog<bool>(this))
            {
                try
                {
                    string? attachUrl = string.IsNullOrWhiteSpace(attachInput.Text) ? null : attachInput.Text.Trim();
                    _ = await LaunchOrAttachBrowserSessionInUiAsync(
                        profileName: profileInput.Text,
                        initialUrl: urlInput.Text,
                        cdpEndpointUrl: attachUrl,
                        useLoopbackFixture: loopbackToggle.IsChecked == true,
                        openInPreview: true);
                }
                catch (WorkspaceException ex)
                {
                    ShowNotice(ex.Message, "browser_session", ex.ErrorCode);
                }
            }
        }
        finally
        {
            RestoreRememberedFocus(ComposerPlusButton);
        }
    }

    internal ChatDialog CreateHostPermissionsDialog(
        out CheckBox elevatedToggle,
        out CheckBox elevatedAckCheckBox,
        out StackPanel hostGrantsListPanel,
        out StackPanel appGrantsListPanel,
        out Action refreshGrantsList)
    {
        var dialog = new ChatDialog(
            "Host folders & desktop permissions",
            width: 560,
            maxHeight: 680,
            artVariant: KittexArtVariant.RosehipCluster);
        dialog.AddText("Control which host folders outside the workspace and which Windows desktop applications agents may access. Protected OS files and Kittex credential vaults are unconditionally blocked.");

        var currentPolicy = _workspaceStore?.GetHostAccessPolicy(_activeProject?.Id, _thread?.Id)
            ?? new HostAccessPolicyRecord("default", _activeProject?.Id, _thread?.Id, HostAccessMode.ScopedGrants, false, 0);

        var warningBox = new Border
        {
            Background = Palette("Blossom"),
            BorderBrush = Palette("AccentRose"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 9)
        };
        var warningStack = new StackPanel { Spacing = 6 };
        var localElevatedToggle = new CheckBox
        {
            Content = "Enable elevated full host folder access",
            FontWeight = FontWeight.SemiBold,
            FontSize = 12,
            IsChecked = currentPolicy.Mode == HostAccessMode.ElevatedFullAccess
        };
        AutomationProperties.SetName(localElevatedToggle, "Enable elevated full host access");

        var localAckCheckBox = new CheckBox
        {
            Content = "I understand agents may read/write outside workspace folders (destructive deletes & launches still require confirmation)",
            FontSize = 11,
            IsChecked = currentPolicy.WarningAcknowledged,
            IsVisible = localElevatedToggle.IsChecked == true
        };
        AutomationProperties.SetName(localAckCheckBox, "Acknowledge elevated host access warning");
        localElevatedToggle.Click += (_, _) => localAckCheckBox.IsVisible = localElevatedToggle.IsChecked == true;

        warningStack.Children.Add(localElevatedToggle);
        warningStack.Children.Add(localAckCheckBox);
        warningBox.Child = warningStack;
        dialog.AddControl(warningBox);

        var localHostGrantsPanel = new StackPanel { Spacing = 4 };
        var localAppGrantsPanel = new StackPanel { Spacing = 4 };

        void Populate()
        {
            localHostGrantsPanel.Children.Clear();
            localAppGrantsPanel.Children.Clear();
            if (_workspaceStore is null)
                return;

            var hGrants = _workspaceStore.ListHostAccessGrants(_activeProject?.Id, includeRevoked: false);
            if (hGrants.Count == 0)
            {
                localHostGrantsPanel.Children.Add(new TextBlock
                {
                    Text = "No persistent host folder grants recorded.",
                    FontSize = 11,
                    Foreground = Palette("SecondaryInk")
                });
            }
            else
            {
                foreach (var g in hGrants.Take(12))
                {
                    string gid = g.Id;
                    var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
                    row.Children.Add(new SelectableTextBlock
                    {
                        Text = $"[{M8AutomationFormatters.FormatHostCapability(g.Capability)} · {WorkFormatters.FormatGrantDecision(g.Decision)}] {g.ResolvedHostPath}",
                        FontSize = 11,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextWrapping = TextWrapping.Wrap
                    });
                    var revBtn = CreateCompactStreamButton("Revoke", () =>
                    {
                        _workspaceStore.RevokeHostAccessGrant(gid);
                        Populate();
                    });
                    Grid.SetColumn(revBtn, 1);
                    row.Children.Add(revBtn);
                    localHostGrantsPanel.Children.Add(row);
                }
            }

            var cuGrants = _workspaceStore.ListComputerUseGrants(_activeProject?.Id, includeRevoked: false);
            if (cuGrants.Count == 0)
            {
                localAppGrantsPanel.Children.Add(new TextBlock
                {
                    Text = "No persistent desktop / UI Automation grants recorded.",
                    FontSize = 11,
                    Foreground = Palette("SecondaryInk")
                });
            }
            else
            {
                foreach (var cg in cuGrants.Take(12))
                {
                    string cgid = cg.Id;
                    string targetDesc = cg.ScopeKind == ComputerUseGrantScopeKind.FullDesktop
                        ? "Full desktop"
                        : $"{cg.ProcessName} ({cg.WindowTitlePattern})";
                    var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
                    row.Children.Add(new SelectableTextBlock
                    {
                        Text = $"[{M8AutomationFormatters.FormatComputerUseGrantScopeKind(cg.ScopeKind)} · {M8AutomationFormatters.FormatComputerUseGrantDecision(cg.Decision)}] {targetDesc}",
                        FontSize = 11,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextWrapping = TextWrapping.Wrap
                    });
                    var revBtn = CreateCompactStreamButton("Revoke", () =>
                    {
                        _workspaceStore.RevokeComputerUseGrant(cgid);
                        Populate();
                    });
                    Grid.SetColumn(revBtn, 1);
                    row.Children.Add(revBtn);
                    localAppGrantsPanel.Children.Add(row);
                }
            }
        }

        Populate();
        dialog.AddField("Host folder grants", new Border
        {
            Background = Palette("Card"),
            BorderBrush = Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8),
            Child = localHostGrantsPanel
        });
        dialog.AddField("Desktop application & UIA grants", new Border
        {
            Background = Palette("Card"),
            BorderBrush = Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8),
            Child = localAppGrantsPanel
        });

        elevatedToggle = localElevatedToggle;
        elevatedAckCheckBox = localAckCheckBox;
        hostGrantsListPanel = localHostGrantsPanel;
        appGrantsListPanel = localAppGrantsPanel;
        refreshGrantsList = Populate;
        return dialog;
    }

    private async Task OpenHostPermissionsDialogInteractiveAsync()
    {
        if (_workspaceStore is null)
            return;

        var dialog = CreateHostPermissionsDialog(
            out var elevatedToggle,
            out var elevatedAckCheckBox,
            out _,
            out _,
            out var refreshList);

        var addFolderBtn = dialog.AddButton("Grant folder…");
        addFolderBtn.Click += async (_, _) =>
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Grant host folder read/write access",
                AllowMultiple = false
            });
            if (picked.Count > 0 && picked[0].TryGetLocalPath() is { Length: > 0 } folderPath)
            {
                try
                {
                    string validPath = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(folderPath, _workspaceStore.ProfileDirectory);
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    foreach (var cap in new[] { HostCapability.Read, HostCapability.Write, HostCapability.Organize })
                    {
                        _workspaceStore.RecordHostAccessGrant(new HostAccessGrantRecord(
                            Id: $"hag_{Guid.NewGuid():N}",
                            ProjectId: _activeProject?.Id,
                            ThreadId: null,
                            TaskId: null,
                            ScopeKind: HostGrantScopeKind.Directory,
                            Capability: cap,
                            Decision: WorkGrantDecision.Allow,
                            ResolvedHostPath: validPath,
                            OperationId: null,
                            DestructiveConfirmed: false,
                            Consumed: false,
                            Revoked: false,
                            Reason: "Granted via Host folders & permissions dialog.",
                            CreatedUtc: now,
                            UpdatedUtc: now));
                    }
                    refreshList();
                }
                catch (WorkspaceException ex)
                {
                    ShowNotice(ex.Message, "host_access", ex.ErrorCode);
                }
            }
        };

        dialog.AddCancel();
        var saveBtn = dialog.AddButton("Save permissions", primary: true);
        saveBtn.Click += (_, _) => dialog.Close(true);

        try
        {
            if (await dialog.ShowDialog<bool>(this))
            {
                var desiredMode = elevatedToggle.IsChecked == true
                    ? HostAccessMode.ElevatedFullAccess
                    : HostAccessMode.ScopedGrants;
                try
                {
                    _ = await SetHostAccessModeInUiAsync(desiredMode, elevatedAckCheckBox.IsChecked == true);
                }
                catch (WorkspaceException ex)
                {
                    ShowNotice(ex.Message, "host_access", ex.ErrorCode);
                }
            }
        }
        finally
        {
            RestoreRememberedFocus(ComposerPlusButton);
        }
    }

    // ==================== Bottom Composer Voice Dictation (`m8-voice-input`, Lazy Mic Probe) ====================

    private void VoiceOptionsFlyoutOpened(object? sender, EventArgs e)
    {
        _ = EnsureAutomationRuntime();
        RefreshVoiceUiControls();
    }

    internal void OpenInlineVoiceDisclosureCardInUi(VoiceTranscriptionMode? modeOverride = null)
    {
        var runtime = EnsureAutomationRuntime();
        if (modeOverride.HasValue && runtime is not null && !_closing)
        {
            string? connId = modeOverride.Value == VoiceTranscriptionMode.Provider && SelectedConnection.Provider != "local"
                ? SelectedConnection.Id
                : null;
            _ = runtime.VoiceInput.Configure(mode: modeOverride.Value, providerConnectionId: connId);
        }

        RefreshVoiceUiControls();
        if (VoiceInlineDisclosureCard is not null)
            VoiceInlineDisclosureCard.IsVisible = true;
    }

    private void VoiceInlineDismissClicked(object? sender, RoutedEventArgs e)
    {
        if (VoiceInlineDisclosureCard is not null)
            VoiceInlineDisclosureCard.IsVisible = false;
    }

    internal void RefreshVoiceUiControls()
    {
        if (_m8AutomationRuntime is null || _closing)
            return;

        VoiceInputStatusSnapshot status;
        try
        {
            status = _m8AutomationRuntime.VoiceInput.GetStatus(SelectedConnection);
        }
        catch
        {
            return;
        }

        _updatingVoicePickers = true;
        try
        {
            PopulateMicComboBox(VoiceMicDevicePicker, status);
            PopulateMicComboBox(VoiceInlineMicPicker, status);
            PopulateVoiceModeComboBox(VoiceModePicker, status.Settings.TranscriptionMode);
            PopulateVoiceModeComboBox(VoiceInlineModePicker, status.Settings.TranscriptionMode);

            bool isLocal = status.Settings.TranscriptionMode == VoiceTranscriptionMode.Local;
            string disclosure = isLocal ? status.LocalDisclosureSummary : status.ProviderDisclosureSummary;
            bool acked = isLocal ? status.Settings.DisclosureAcknowledgedLocal : status.Settings.DisclosureAcknowledgedProvider;

            if (VoiceDisclosureLabel is not null)
                VoiceDisclosureLabel.Text = disclosure;
            if (VoiceInlineDisclosureLabel is not null)
                VoiceInlineDisclosureLabel.Text = disclosure;
            if (VoiceDisclosureAckCheckBox is not null)
                VoiceDisclosureAckCheckBox.IsChecked = acked;
            if (VoiceInlineAckCheckBox is not null)
                VoiceInlineAckCheckBox.IsChecked = acked;
            if (VoiceInlineStartButton is not null)
                VoiceInlineStartButton.Content = acked ? "Start dictation" : "Acknowledge & dictate";
        }
        finally
        {
            _updatingVoicePickers = false;
        }

        bool recording = _isVoiceDictatingUi || status.IsRecording;
        if (ComposerMicStateLabel is not null)
            ComposerMicStateLabel.IsVisible = recording;
        if (VoiceListeningStatusBanner is not null)
            VoiceListeningStatusBanner.IsVisible = recording;
        if (VoiceStartDictationFlyoutButton is not null)
            VoiceStartDictationFlyoutButton.Content = recording ? "Stop" : "Dictate";
        if (ComposerVoicePillBorder is not null)
        {
            ComposerVoicePillBorder.BorderBrush = Palette(recording ? "AccentRose" : "Rule");
            ComposerVoicePillBorder.Background = Palette(recording ? "Blossom" : "Sidebar");
        }
    }

    private static void PopulateMicComboBox(ComboBox? combo, VoiceInputStatusSnapshot status)
    {
        if (combo is null)
            return;

        combo.Items.Clear();
        ComboBoxItem? selected = null;
        var devices = status.Devices.Count > 0
            ? status.Devices
            : [new MicrophoneDeviceInfo(status.Settings.SelectedDeviceId, status.Settings.SelectedDeviceName, 1, true)];

        foreach (var dev in devices)
        {
            var item = PickerItem(dev.IsDefault ? $"{dev.Name} (Default)" : dev.Name, dev);
            combo.Items.Add(item);
            if (string.Equals(dev.DeviceId, status.Settings.SelectedDeviceId, StringComparison.OrdinalIgnoreCase))
                selected = item;
        }

        combo.SelectedItem = selected ?? (combo.Items.Count > 0 ? combo.Items[0] : null);
    }

    private void PopulateVoiceModeComboBox(ComboBox? combo, VoiceTranscriptionMode currentMode)
    {
        if (combo is null)
            return;

        combo.Items.Clear();
        var conn = SelectedConnection;
        string providerLabel = conn.Provider == "local"
            ? "Provider (select cloud connection)"
            : $"Provider · {conn.DisplayName}";

        var localItem = PickerItem("Local (on-device Windows speech)", VoiceTranscriptionMode.Local);
        var provItem = PickerItem(providerLabel, VoiceTranscriptionMode.Provider);
        combo.Items.Add(localItem);
        combo.Items.Add(provItem);
        combo.SelectedItem = currentMode == VoiceTranscriptionMode.Provider ? provItem : localItem;
    }

    private void VoiceMicDeviceSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        HandleMicSelectionFromCombo(VoiceMicDevicePicker);

    private void VoiceInlineMicSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        HandleMicSelectionFromCombo(VoiceInlineMicPicker);

    private void HandleMicSelectionFromCombo(ComboBox? combo)
    {
        if (_updatingVoicePickers || _closing)
            return;

        var runtime = EnsureAutomationRuntime();
        if (runtime is null)
            return;

        if (combo?.SelectedItem is ComboBoxItem { Tag: MicrophoneDeviceInfo dev })
        {
            _ = runtime.VoiceInput.Configure(selectedDeviceId: dev.DeviceId, selectedDeviceName: dev.Name);
            RefreshVoiceUiControls();
        }
    }

    private void VoiceModeSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        HandleVoiceModeSelectionFromCombo(VoiceModePicker);

    private void VoiceInlineModeSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        HandleVoiceModeSelectionFromCombo(VoiceInlineModePicker);

    private void HandleVoiceModeSelectionFromCombo(ComboBox? combo)
    {
        if (_updatingVoicePickers || _closing)
            return;

        var runtime = EnsureAutomationRuntime();
        if (runtime is null)
            return;

        if (combo?.SelectedItem is ComboBoxItem { Tag: VoiceTranscriptionMode mode })
        {
            string? connId = mode == VoiceTranscriptionMode.Provider && SelectedConnection.Provider != "local"
                ? SelectedConnection.Id
                : null;
            _ = runtime.VoiceInput.Configure(mode: mode, providerConnectionId: connId);
            RefreshVoiceUiControls();
        }
    }

    private void VoiceDisclosureAckClicked(object? sender, RoutedEventArgs e) =>
        ApplyVoiceAckFromCheckBox(VoiceDisclosureAckCheckBox?.IsChecked == true);

    private void VoiceInlineAckClicked(object? sender, RoutedEventArgs e) =>
        ApplyVoiceAckFromCheckBox(VoiceInlineAckCheckBox?.IsChecked == true);

    private void ApplyVoiceAckFromCheckBox(bool isChecked)
    {
        if (_updatingVoicePickers || _closing)
            return;

        var runtime = EnsureAutomationRuntime();
        if (runtime is null)
            return;

        var current = runtime.VoiceInput.GetStatus(SelectedConnection).Settings;
        if (current.TranscriptionMode == VoiceTranscriptionMode.Local)
            _ = runtime.VoiceInput.Configure(acknowledgeLocalDisclosure: isChecked);
        else
            _ = runtime.VoiceInput.Configure(acknowledgeProviderDisclosure: isChecked);

        RefreshVoiceUiControls();
    }

    private void ComposerMicClicked(object? sender, RoutedEventArgs e) =>
        _ = ToggleVoiceDictationFromUiAsync();

    private void VoiceFlyoutDictateClicked(object? sender, RoutedEventArgs e)
    {
        ComposerMicOptionsFlyout?.Hide();
        _ = ToggleVoiceDictationFromUiAsync();
    }

    private void VoiceInlineStartClicked(object? sender, RoutedEventArgs e)
    {
        _ = RunVoiceDictationInUiAsync(acknowledgeDisclosure: true);
    }

    private async Task ToggleVoiceDictationFromUiAsync()
    {
        if (_closing)
            return;

        var runtime = EnsureAutomationRuntime();
        if (runtime is null)
            return;

        if (_isVoiceDictatingUi || runtime.VoiceInput.IsRecording)
        {
            await runtime.VoiceInput.AbortAsync();
            _isVoiceDictatingUi = false;
            RefreshVoiceUiControls();
            RefreshControls();
            return;
        }

        var status = runtime.VoiceInput.GetStatus(SelectedConnection);
        bool acked = status.Settings.TranscriptionMode == VoiceTranscriptionMode.Local
            ? status.Settings.DisclosureAcknowledgedLocal
            : status.Settings.DisclosureAcknowledgedProvider;

        if (!acked)
        {
            OpenInlineVoiceDisclosureCardInUi();
            ShowNotice(
                "Review and acknowledge the speech transcription privacy disclosure before recording.",
                NoticeSeverity.Warning);
            return;
        }

        _ = await RunVoiceDictationInUiAsync();
    }

    internal async Task<VoiceDictationResult?> RunVoiceDictationInUiAsync(
        VoiceTranscriptionMode? modeOverride = null,
        string? deviceIdOverride = null,
        bool acknowledgeDisclosure = false,
        byte[]? preRecordedWavBytes = null,
        string? wavFilePath = null,
        string? simulatedTranscript = null,
        string? simulatedFault = null,
        int? timeoutMsOverride = null)
    {
        if (Composer is null || _closing)
            return null;

        var runtime = EnsureAutomationRuntime();
        if (runtime is null)
            return null;

        var conn = SelectedConnection;
        ChatConnection? provConn = conn.Provider == "local" ? null : conn;

        _isVoiceDictatingUi = true;
        RefreshVoiceUiControls();
        SyncActiveControlBannerAndHotkeyOnUi();
        RefreshControls();

        try
        {
            var result = await Task.Run(() => runtime.VoiceInput.DictateAsync(
                modeOverride: modeOverride,
                deviceIdOverride: deviceIdOverride,
                providerConnection: provConn,
                acknowledgeDisclosure: acknowledgeDisclosure,
                isPrivateThread: _currentThreadIsPrivate,
                threadId: _thread?.Id,
                preRecordedWavBytes: preRecordedWavBytes,
                wavFilePath: wavFilePath,
                simulatedTranscript: simulatedTranscript,
                simulatedFault: simulatedFault,
                timeoutMsOverride: timeoutMsOverride));

            if (_closing)
                return result;

            if (VoiceInlineDisclosureCard is not null)
                VoiceInlineDisclosureCard.IsVisible = false;

            if (!string.IsNullOrWhiteSpace(result.TranscriptText))
            {
                InsertDictatedTranscriptIntoComposerOnUi(result.TranscriptText);
                ShowNotice("Dictation added to your draft — edit freely before sending.", NoticeSeverity.Info);
            }

            return result;
        }
        catch (WorkspaceValidationException ex)
        {
            if (!_closing)
            {
                if (ex.ErrorCode == "voice_disclosure_required")
                    OpenInlineVoiceDisclosureCardInUi(modeOverride);

                string recoveryMsg = ex.ErrorCode switch
                {
                    "microphone_permission_denied" => "Microphone access is turned off in Windows Privacy Settings. Enable microphone access or type your message directly — your draft was preserved.",
                    "microphone_device_lost" => "Selected microphone disconnected or became unavailable. Choose another input device in Voice options (▾) — your draft was preserved.",
                    "voice_transcription_timeout" => "Voice transcription timed out before completing. Try a shorter clip or switch transcription mode — your draft was preserved.",
                    _ => ex.Message
                };
                ShowNotice(recoveryMsg, NoticeSeverity.Warning);
                RecordDiagnostic("voice_input", ex.ErrorCode);
            }
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _isVoiceDictatingUi = false;
            if (!_closing)
            {
                RefreshVoiceUiControls();
                SyncActiveControlBannerAndHotkeyOnUi();
                RefreshControls();
                FocusComposer();
            }
        }
    }

    private void InsertDictatedTranscriptIntoComposerOnUi(string transcript)
    {
        if (Composer is null || string.IsNullOrWhiteSpace(transcript))
            return;

        string clean = transcript.Trim();
        string existing = Composer.Text ?? "";
        int caret = ClampSafeUtf16Index(existing, Composer.CaretIndex > 0 ? Composer.CaretIndex : existing.Length);

        string prefix = existing[..caret];
        string suffix = existing[caret..];
        bool needLeadingSpace = prefix.Length > 0 && !char.IsWhiteSpace(prefix[^1]);
        bool needTrailingSpace = suffix.Length > 0 && !char.IsWhiteSpace(suffix[0]);

        string inserted = (needLeadingSpace ? " " : "") + clean + (needTrailingSpace ? " " : "");
        string updated = prefix + inserted + suffix;
        int nextCaret = prefix.Length + (needLeadingSpace ? 1 : 0) + clean.Length;

        Composer.Text = updated;
        Composer.CaretIndex = nextCaret;
        Composer.SelectionStart = nextCaret;
        Composer.SelectionEnd = nextCaret;
    }

    // ==================== Rich M8 Approval Cards & Smart Scopes (m8-session-grant-dedup) ====================

    internal static bool IsM8ApprovalKindTag(string kindTag) =>
        kindTag is "browser_handoff" or "browser_submit" or "computer_use" or "host_file" or "host_destructive" or "powershell";

    internal Control BuildM8ApprovalDetailsAndActionsControl(WorkApprovalRecord approval, bool includeActionButtons = true)
    {
        string kindTag = WorkAgentRunner.FormatCliApprovalKind(approval);
        string reqKey = approval.RequestIdKey ?? "";
        string aid = approval.Id;

        var stack = new StackPanel { Spacing = 6 };
        var detailLines = new List<(string Label, string Value, bool Monospace)>();
        var actionSpecs = new List<(string Label, string Decision, bool AutoResume, bool Primary, Action? CustomAction)>();

        switch (kindTag)
        {
            case "browser_handoff":
            {
                string sid = reqKey.Contains(':') ? reqKey[(reqKey.IndexOf(':') + 1)..].Trim() : "";
                var sess = !string.IsNullOrWhiteSpace(sid) ? _workspaceStore?.GetBrowserSession(sid) : null;
                detailLines.Add(("Page", sess?.ActiveUrl ?? approval.GrantRoot ?? "Active browser tab", true));
                detailLines.Add(("Action needed", approval.Reason ?? "Complete sign-in, 2FA, or CAPTCHA directly in the live browser window, then select Resume agent.", false));

                actionSpecs.Add(("Resume agent", "allow_once", true, true, null));
                actionSpecs.Add(("Focus window ↗", "", false, false, () => StartAction(async () => { _ = await FocusActiveAutomationWindowInUiAsync(); })));
                if (!string.IsNullOrWhiteSpace(sid))
                {
                    string capturedSid = sid;
                    actionSpecs.Add(("Open in Preview", "", false, false, () => StartAction(() => OpenBrowserSessionInPreviewAsync(capturedSid))));
                }
                actionSpecs.Add(("Cancel", "deny", false, false, null));
                break;
            }

            case "browser_submit":
            {
                string[] parts = reqKey.Split(':');
                string sid = parts.Length >= 2 ? parts[1].Trim() : "";
                var sess = !string.IsNullOrWhiteSpace(sid) ? _workspaceStore?.GetBrowserSession(sid) : null;
                var preview = BrowserSessionManager.TryParsePendingSubmissionPreview(sess?.PendingSubmissionJson);

                if (preview is not null)
                {
                    detailLines.Add(("Destination", $"{preview.HttpMethod} · {preview.DestinationOrigin}", true));
                    detailLines.Add(("Action URL", preview.DestinationUrl, true));
                    detailLines.Add(("Control", preview.ActionLabel, false));
                    string payloadStr = preview.SanitizedFields.Count == 0
                        ? "(no form fields)"
                        : string.Join("\n", preview.SanitizedFields.Select(static kv => $"{kv.Key}: {kv.Value}"));
                    detailLines.Add(("Submitted fields", payloadStr, true));
                }
                else
                {
                    detailLines.Add(("Destination", approval.GrantRoot ?? approval.WorkingDirectory ?? "External URL", true));
                    if (!string.IsNullOrWhiteSpace(approval.Command))
                        detailLines.Add(("Submission", approval.Command!, true));
                    if (!string.IsNullOrWhiteSpace(approval.Reason))
                        detailLines.Add(("Details", approval.Reason!, false));
                }

                actionSpecs.Add(("Approve & submit", "allow_once", true, true, null));
                if (!string.IsNullOrWhiteSpace(sid))
                {
                    string capturedSid = sid;
                    actionSpecs.Add(("Preview page", "", false, false, () => StartAction(() => OpenBrowserSessionInPreviewAsync(capturedSid))));
                }
                actionSpecs.Add(("Deny", "deny", false, false, null));
                break;
            }

            case "computer_use":
            {
                string traceId = reqKey.Contains(':') ? reqKey[(reqKey.IndexOf(':') + 1)..].Trim() : "";
                var trace = !string.IsNullOrWhiteSpace(traceId) ? EnsureAutomationRuntime()?.ComputerUse.GetTrace(traceId) : null;
                if (trace is not null)
                {
                    string appLabel = string.IsNullOrWhiteSpace(trace.TargetProcessName)
                        ? "Full desktop"
                        : $"{trace.TargetProcessName} — {trace.TargetWindowTitle} ({trace.TargetHwndHex})";
                    detailLines.Add(("Target application", appLabel, false));
                    detailLines.Add(("Action", $"{trace.ActionKind} (Tier {trace.HierarchyTier})", true));
                    if (!string.IsNullOrWhiteSpace(trace.ControlName) || !string.IsNullOrWhiteSpace(trace.AutomationId))
                        detailLines.Add(("Control", $"{trace.ControlType} \"{trace.ControlName}\" #{trace.AutomationId}".Trim(), true));
                    detailLines.Add(("Effect", approval.Reason ?? trace.Summary, false));
                }
                else
                {
                    detailLines.Add(("Target", approval.GrantRoot ?? "Desktop window", false));
                    if (!string.IsNullOrWhiteSpace(approval.Reason))
                        detailLines.Add(("Effect", approval.Reason!, false));
                }

                actionSpecs.Add(("Allow for this task", "allow_task", true, true, null));
                actionSpecs.Add(("Allow once", "allow_once", true, false, null));
                actionSpecs.Add(("Allow window", "allow_window", true, false, null));
                actionSpecs.Add(("Allow app", "allow_app", true, false, null));
                actionSpecs.Add(("Allow full desktop", "allow_full_desktop", true, false, null));
                actionSpecs.Add(("Deny", "deny", false, false, null));
                break;
            }

            case "host_destructive":
            {
                string jid = reqKey.Contains(':') ? reqKey[(reqKey.IndexOf(':') + 1)..].Trim() : "";
                var journal = !string.IsNullOrWhiteSpace(jid) ? _workspaceStore?.GetHostActionJournal(jid) : null;
                string actKind = journal?.ActionKind ?? "destructive";
                string confirmLabel = actKind switch
                {
                    "delete" => "Confirm delete",
                    "execute" => "Confirm launch",
                    "powershell" or "command" => "Confirm & run",
                    _ => "Confirm overwrite"
                };

                detailLines.Add(("Operation", $"Destructive host {actKind}", false));
                detailLines.Add(("Target path", journal?.TargetPath ?? approval.GrantRoot ?? "", true));
                if (!string.IsNullOrWhiteSpace(journal?.CommandText))
                    detailLines.Add(("Command", journal!.CommandText, true));
                if (!string.IsNullOrWhiteSpace(journal?.WorkingDirectory))
                    detailLines.Add(("Working directory", journal!.WorkingDirectory, true));
                detailLines.Add(("Expected effects", journal?.ExpectedEffects ?? approval.Reason ?? "", false));

                actionSpecs.Add((confirmLabel, "confirm_destructive", true, true, null));
                actionSpecs.Add(("Deny", "deny", false, false, null));
                break;
            }

            case "host_file":
            {
                string jid = reqKey.Contains(':') ? reqKey[(reqKey.IndexOf(':') + 1)..].Trim() : "";
                var journal = !string.IsNullOrWhiteSpace(jid) ? _workspaceStore?.GetHostActionJournal(jid) : null;
                detailLines.Add(("Action", $"Host file {journal?.ActionKind ?? "access"}", false));
                detailLines.Add(("Host path", journal?.TargetPath ?? approval.GrantRoot ?? "", true));
                detailLines.Add(("Expected effects", journal?.ExpectedEffects ?? approval.Reason ?? "", false));

                actionSpecs.Add(("Allow for this task", "allow_task", true, true, null));
                actionSpecs.Add(("Allow once", "allow_once", true, false, null));
                actionSpecs.Add(("Allow folder", "allow_directory", true, false, null));
                actionSpecs.Add(("Deny", "deny", false, false, null));
                break;
            }

            case "powershell":
            {
                string jid = reqKey.Contains(':') ? reqKey[(reqKey.IndexOf(':') + 1)..].Trim() : "";
                var journal = !string.IsNullOrWhiteSpace(jid) ? _workspaceStore?.GetHostActionJournal(jid) : null;
                bool isDestructive = journal?.IsDestructive ?? false;

                detailLines.Add(("Shell", isDestructive ? "Windows PowerShell · Stage 1 folder access" : "Windows PowerShell", false));
                detailLines.Add(("Working directory", journal?.WorkingDirectory ?? approval.WorkingDirectory ?? "", true));
                detailLines.Add(("Command", journal?.CommandText ?? approval.Command ?? "", true));
                detailLines.Add(("Expected effects", journal?.ExpectedEffects ?? approval.Reason ?? "", false));

                actionSpecs.Add(("Allow for this task", "allow_task", true, true, null));
                actionSpecs.Add(("Allow once", "allow_once", true, false, null));
                actionSpecs.Add(("Allow folder", "allow_directory", true, false, null));
                actionSpecs.Add(("Deny", "deny", false, false, null));
                break;
            }
        }

        var detailsBox = new Border
        {
            Background = Palette("Paper"),
            BorderBrush = Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 7)
        };
        var detailsGrid = new StackPanel { Spacing = 4 };
        foreach (var (lbl, val, mono) in detailLines)
        {
            if (string.IsNullOrWhiteSpace(val))
                continue;

            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("118,*"),
                ColumnSpacing = 8
            };
            row.Children.Add(new TextBlock
            {
                Text = lbl,
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = Palette("SecondaryInk"),
                VerticalAlignment = VerticalAlignment.Top
            });
            var valBlock = new SelectableTextBlock
            {
                Text = val,
                FontSize = 11,
                FontFamily = mono ? new FontFamily("Cascadia Mono, Consolas, monospace") : FontFamily.Default,
                Foreground = Palette("Ink"),
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetColumn(valBlock, 1);
            row.Children.Add(valBlock);
            detailsGrid.Children.Add(row);
        }
        detailsBox.Child = detailsGrid;
        stack.Children.Add(detailsBox);

        if (includeActionButtons && approval.Status == WorkApprovalStatus.Pending && actionSpecs.Count > 0)
        {
            var btns = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var spec in actionSpecs)
            {
                if (spec.CustomAction is { } customAct)
                {
                    btns.Children.Add(CreateCompactStreamButton(spec.Label, customAct, primary: spec.Primary));
                }
                else
                {
                    string dec = spec.Decision;
                    bool autoRes = spec.AutoResume;
                    var btn = CreateCompactStreamButton(
                        spec.Label,
                        () => RunApprovalButtonActionOnUi(btns, aid, () => SafeResolveWorkPolicyApprovalInUiAsync(aid, dec, autoResume: autoRes)),
                        primary: spec.Primary);
                    AutomationProperties.SetName(btn, $"{spec.Label} approval {aid}");
                    btns.Children.Add(btn);
                }
            }
            stack.Children.Add(btns);
        }

        return stack;
    }

    internal async Task<bool> TryExecuteStandaloneM8ApprovalInUiAsync(
        WorkspaceProject project,
        WorkApprovalRecord resolvedApproval,
        string normalizedDecision,
        string? grantId)
    {
        var store = _workspaceStore;
        if (store is null)
            return false;

        string kindTag = WorkAgentRunner.FormatCliApprovalKind(resolvedApproval);
        if (!IsM8ApprovalKindTag(kindTag))
            return false;

        var runtime = EnsureAutomationRuntime();
        if (runtime is null)
            return false;

        bool hasAgentRuns = await InStorageAsync(() =>
            store.ListWorkAgentRuns(project.Id, resolvedApproval.TaskId).Count > 0);
        if (hasAgentRuns)
            return false;

        string reqKey = resolvedApproval.RequestIdKey ?? "";
        if (normalizedDecision == "deny")
        {
            await RefreshWorkSurfaceAsync(preferTaskId: resolvedApproval.TaskId);
            if (_activeBrowserSession is not null && AutomationPreviewHostGrid?.IsVisible == true && _automationPreviewMode == "browser")
            {
                _activeBrowserSession = store.GetBrowserSession(_activeBrowserSession.Id) ?? _activeBrowserSession;
                ApplyBrowserSessionToPreviewUi(_activeBrowserSession);
            }
            return true;
        }

        if (kindTag == "browser_submit")
        {
            string[] parts = reqKey.Split(':');
            string sid = parts.Length >= 2 ? parts[1].Trim() : "";
            if (!string.IsNullOrWhiteSpace(sid))
            {
                var outcome = await Task.Run(() => runtime.BrowserSessions.ApproveSubmissionAsync(sid, grantId));
                _activeBrowserSession = outcome.Session;
                if (outcome.Inspection is not null)
                    _lastBrowserInspection = outcome.Inspection;
                if (AutomationPreviewHostGrid?.IsVisible == true && _automationPreviewMode == "browser")
                    ApplyBrowserSessionToPreviewUi(outcome.Session);
            }
        }
        else if (kindTag == "browser_handoff")
        {
            string sid = reqKey.Contains(':') ? reqKey[(reqKey.IndexOf(':') + 1)..].Trim() : "";
            if (!string.IsNullOrWhiteSpace(sid))
            {
                var resumed = await Task.Run(() => runtime.BrowserSessions.ResumeAsync(sid));
                _activeBrowserSession = resumed;
                if (AutomationPreviewHostGrid?.IsVisible == true && _automationPreviewMode == "browser")
                    ApplyBrowserSessionToPreviewUi(resumed);
            }
        }
        else if (kindTag == "computer_use")
        {
            string traceId = reqKey.Contains(':') ? reqKey[(reqKey.IndexOf(':') + 1)..].Trim() : "";
            if (!string.IsNullOrWhiteSpace(traceId))
            {
                _ = await Task.Run(() => runtime.ComputerUse.ResumeApprovedTraceAsync(traceId, grantId));
            }
        }
        else if (kindTag is "host_file" or "host_destructive")
        {
            string jid = reqKey.Contains(':') ? reqKey[(reqKey.IndexOf(':') + 1)..].Trim() : "";
            if (!string.IsNullOrWhiteSpace(jid))
            {
                bool confirmed = kindTag == "host_destructive" || normalizedDecision == "confirm_destructive";
                _ = await Task.Run(() => runtime.HostFiles.ResumeApprovedJournalAsync(jid, grantId, destructiveConfirmed: confirmed));
            }
        }
        else if (kindTag == "powershell")
        {
            string jid = reqKey.Contains(':') ? reqKey[(reqKey.IndexOf(':') + 1)..].Trim() : "";
            if (!string.IsNullOrWhiteSpace(jid))
            {
                bool confirmed = normalizedDecision == "confirm_destructive";
                _ = await Task.Run(() => runtime.PowerShellRunner.RunOrPauseAsync(
                    journalId: jid,
                    policy: _selectedWorkExecutionPolicy,
                    destructiveConfirmed: confirmed,
                    pauseOnMissingGrant: false,
                    explicitGrantId: grantId,
                    planApproved: true));
            }
        }

        await RefreshWorkSurfaceAsync(preferTaskId: resolvedApproval.TaskId);
        SyncActiveControlBannerAndHotkeyOnUi();
        return true;
    }
}
