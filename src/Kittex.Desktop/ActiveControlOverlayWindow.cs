using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Kittex.Core;

namespace Kittex.Desktop;

internal sealed class ActiveControlOverlayWindow : Window, IActiveControlIndicator
{
    private const int GwlExStyle = -20;
    private const nint WsExTransparent = 0x00000020;
    private const nint WsExToolWindow = 0x00000080;
    private const nint WsExLayered = 0x00080000;
    private const nint WsExNoActivate = 0x08000000;

    private static readonly nint HwndTopMost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;

    private readonly Lock _stateGate = new();
    private readonly TextBlock _badgeTextBlock;
    private readonly Border _outerFrameBorder;
    private readonly Action<bool, string>? _onIndicatorStateChanged;

    private int _isIndicatorActive;
    private int _disposed;
    private long _stateGeneration;
    private string _activeLabel = "";
    private PixelRect _lastPhysicalBounds;
    private bool _win32ExStylesApplied;

    public ActiveControlOverlayWindow(Action<bool, string>? onIndicatorStateChanged = null)
    {
        // Critical: ShowActivated MUST be false BEFORE Show() so Win32/Avalonia never steals foreground focus!
        ShowActivated = false;
        WindowDecorations = WindowDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        CanResize = false;
        IsHitTestVisible = false;
        Focusable = false;
        Title = "Kittex Active Control Indicator";
        Width = 320;
        Height = 200;

        _onIndicatorStateChanged = onIndicatorStateChanged;

        _badgeTextBlock = new TextBlock
        {
            Text = "● Kittex controlling · Esc / Ctrl+Shift+Backspace to stop",
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#FFFCF8")),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };

        var cornerPill = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#E683475A")),
            BorderBrush = new SolidColorBrush(Color.Parse("#F1C8CD")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(0, 0, 0, 6),
            Padding = new Thickness(10, 4),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Child = _badgeTextBlock
        };

        var innerFrame = new Border
        {
            BorderBrush = new SolidColorBrush(Color.Parse("#B8F1C8CD")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            IsHitTestVisible = false,
            Child = cornerPill
        };

        _outerFrameBorder = new Border
        {
            BorderBrush = new SolidColorBrush(Color.Parse("#83475A")),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(6),
            Background = Brushes.Transparent,
            IsHitTestVisible = false,
            Child = innerFrame
        };

        AutomationProperties.SetName(this, "Kittex non-activating active control indicator");
        Content = _outerFrameBorder;

        Opened += (_, _) => ApplyPlatformClickThroughStylesIfNeeded();
    }

    public new bool IsVisible =>
        Volatile.Read(ref _isIndicatorActive) != 0 && Volatile.Read(ref _disposed) == 0;

    public bool IsWindowShownOnUi => base.IsVisible;

    public string ActiveLabel
    {
        get
        {
            lock (_stateGate)
            {
                return _activeLabel;
            }
        }
    }

    public PixelRect LastPhysicalBounds
    {
        get
        {
            lock (_stateGate)
            {
                return _lastPhysicalBounds;
            }
        }
    }

    public bool HasAppliedWin32ClickThroughStyles => _win32ExStylesApplied;

    public void ShowForBounds(
        int physicalLeft,
        int physicalTop,
        int physicalWidth,
        int physicalHeight,
        string statusLabel)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        int clampedWidth = Math.Clamp(physicalWidth, 64, 16_384);
        int clampedHeight = Math.Clamp(physicalHeight, 48, 16_384);
        string safeLabel = string.IsNullOrWhiteSpace(statusLabel)
            ? "Kittex controlling"
            : statusLabel.Trim();

        long gen;
        var rect = new PixelRect(physicalLeft, physicalTop, clampedWidth, clampedHeight);
        lock (_stateGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            _activeLabel = safeLabel;
            _lastPhysicalBounds = rect;
            Volatile.Write(ref _isIndicatorActive, 1);
            gen = ++_stateGeneration;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyShowOnUiThread(gen, rect, safeLabel);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ApplyShowOnUiThread(gen, rect, safeLabel), DispatcherPriority.Send);
        }
    }

    public new void Hide()
    {
        long gen;
        bool wasActive;
        lock (_stateGate)
        {
            wasActive = Volatile.Read(ref _isIndicatorActive) != 0;
            Volatile.Write(ref _isIndicatorActive, 0);
            _activeLabel = "";
            gen = ++_stateGeneration;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyHideOnUiThread(gen, wasActive);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ApplyHideOnUiThread(gen, wasActive), DispatcherPriority.Send);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        lock (_stateGate)
        {
            Volatile.Write(ref _isIndicatorActive, 0);
            _activeLabel = "";
            _stateGeneration++;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            CloseQuietlyOnUiThread();
        }
        else
        {
            Dispatcher.UIThread.Post(CloseQuietlyOnUiThread, DispatcherPriority.Send);
        }
    }

    private void ApplyShowOnUiThread(long expectedGen, PixelRect physicalRect, string label)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_stateGate)
        {
            if (expectedGen != _stateGeneration || Volatile.Read(ref _isIndicatorActive) == 0)
                return;
        }

        try
        {
            ShowActivated = false;
            IsHitTestVisible = false;
            bool highContrast = App.Current is App { IsHighContrastActive: true };
            _outerFrameBorder.BorderBrush = new SolidColorBrush(Color.Parse(highContrast ? "#FFFF00" : "#83475A"));
            _badgeTextBlock.Foreground = new SolidColorBrush(Color.Parse(highContrast ? "#000000" : "#FFFCF8"));
            if (_badgeTextBlock.Parent is Border pillBorder)
            {
                pillBorder.Background = new SolidColorBrush(Color.Parse(highContrast ? "#FFFF00" : "#E683475A"));
                pillBorder.BorderBrush = new SolidColorBrush(Color.Parse(highContrast ? "#000000" : "#F1C8CD"));
            }
            _badgeTextBlock.Text = $"● {label} · Esc / Ctrl+Shift+Backspace to stop";

            double scale = RenderScaling > 0 && double.IsFinite(RenderScaling) ? RenderScaling : 1.0;
            Position = new PixelPoint(physicalRect.X, physicalRect.Y);
            Width = Math.Max(64, physicalRect.Width / scale);
            Height = Math.Max(48, physicalRect.Height / scale);

            ApplyPlatformClickThroughStylesIfNeeded();

            if (!base.IsVisible)
            {
                base.Show();
            }

            ApplyPlatformClickThroughStylesIfNeeded();
            if (OperatingSystem.IsWindows())
            {
                TryApplyWindowsBoundsNoActivate(physicalRect);
            }

            _onIndicatorStateChanged?.Invoke(true, label);
        }
        catch
        {
            // Never fault automation pipeline if headless display surface cannot materialize a native top-level HWND.
        }
    }

    private void ApplyHideOnUiThread(long expectedGen, bool notifyStateChange)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_stateGate)
        {
            if (expectedGen != _stateGeneration)
                return;
        }

        try
        {
            if (base.IsVisible)
            {
                base.Hide();
            }
        }
        catch
        {
        }

        if (notifyStateChange)
        {
            _onIndicatorStateChanged?.Invoke(false, "");
        }
    }

    private void CloseQuietlyOnUiThread()
    {
        try
        {
            if (base.IsVisible)
            {
                base.Hide();
            }
        }
        catch
        {
        }

        try
        {
            Close();
        }
        catch
        {
        }

        _onIndicatorStateChanged?.Invoke(false, "");
    }

    private void ApplyPlatformClickThroughStylesIfNeeded()
    {
        if (!OperatingSystem.IsWindows())
            return;

        ApplyWindowsExtendedStyles();
    }

    [SupportedOSPlatform("windows")]
    private void ApplyWindowsExtendedStyles()
    {
        nint hwnd = TryGetPlatformHandle()?.Handle ?? 0;
        if (hwnd == 0)
            return;

        nint currentExStyle = GetWindowLongPtrCompat(hwnd, GwlExStyle);
        nint desiredExStyle = currentExStyle | WsExNoActivate | WsExTransparent | WsExLayered | WsExToolWindow;
        if (desiredExStyle != currentExStyle)
        {
            _ = SetWindowLongPtrCompat(hwnd, GwlExStyle, desiredExStyle);
            _ = SetWindowPos(
                hwnd,
                0,
                0,
                0,
                0,
                0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }

        _win32ExStylesApplied = true;
    }

    [SupportedOSPlatform("windows")]
    private void TryApplyWindowsBoundsNoActivate(PixelRect physicalRect)
    {
        nint hwnd = TryGetPlatformHandle()?.Handle ?? 0;
        if (hwnd == 0)
            return;

        _ = SetWindowPos(
            hwnd,
            HwndTopMost,
            physicalRect.X,
            physicalRect.Y,
            physicalRect.Width,
            physicalRect.Height,
            SwpNoActivate | SwpShowWindow);
    }

    [SupportedOSPlatform("windows")]
    private static nint GetWindowLongPtrCompat(nint hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtrW(hWnd, nIndex) : new nint(GetWindowLongW(hWnd, nIndex));

    [SupportedOSPlatform("windows")]
    private static nint SetWindowLongPtrCompat(nint hWnd, int nIndex, nint dwNewLong) =>
        IntPtr.Size == 8 ? SetWindowLongPtrW(hWnd, nIndex, dwNewLong) : new nint(SetWindowLongW(hWnd, nIndex, (int)dwNewLong));

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLongW(nint hWnd, int nIndex);

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLongW(nint hWnd, int nIndex, int dwNewLong);

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        nint hWnd,
        nint hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);
}
