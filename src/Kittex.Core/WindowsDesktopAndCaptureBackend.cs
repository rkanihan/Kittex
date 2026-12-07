using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Kittex.Core;

public sealed class WindowsDesktopAndCaptureBackend : IScreenCaptureBackend, IDesktopInputDriver
{
    public const string HostPhysicalDesktopGateName = @"Local\Kittex_HostPhysicalDesktopGate";
    public const int PhysicalDesktopGateTimeoutMs = 15_000;
    public const int PostSendInputGraceWindowMs = 60;
    public const int CursorInterventionThresholdPx = 12;

    private static readonly AsyncLocal<int> PhysicalGateReentrancyDepth = new();

    private static readonly HashSet<string> IgnoredZOrderWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "IME",
        "MSCTFIME UI",
        "CiceroUIWndFrame",
        "tooltips_class32",
        "Ghost",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Progman",
        "WorkerW",
        "PseudoConsoleWindow"
    };

    private readonly Lock _baselineGate = new();
    private uint _virtualDesktopInputTickMs = unchecked((uint)Environment.TickCount64);
    private uint _lastSynthesizedInputTickMs;
    private bool _hasSynthesizedTick;
    private (int X, int Y)? _lastSynthesizedPhysicalPoint;
    private long _lastSendInputStopwatchStamp;
    private bool _nonInputDesktopFallbackActive;
    private uint _fallbackMouseButtonsMask;
    private long _lastTargetWindowHint;
    private long _lastFallbackChildFocusHwnd;
    private int _pendingExternalInterventionOffsetPx;
    private uint _pendingExternalInterventionTickDeltaMs;

    public bool IsNonInputDesktopFallbackActive =>
        Volatile.Read(ref _nonInputDesktopFallbackActive);

    public void RecordExternalUserInterventionSignal(int cursorDeltaPx = 48)
    {
        int safeDelta = Math.Max(CursorInterventionThresholdPx + 4, Math.Abs(cursorDeltaPx));
        lock (_baselineGate)
        {
            _pendingExternalInterventionOffsetPx = safeDelta;
            _pendingExternalInterventionTickDeltaMs = (uint)(PostSendInputGraceWindowMs + 250);
        }
    }

    public void ClearExternalUserInterventionSignal()
    {
        lock (_baselineGate)
        {
            _pendingExternalInterventionOffsetPx = 0;
            _pendingExternalInterventionTickDeltaMs = 0;
        }
    }

    internal static bool TryGetLiveWindowOrigin(long hwnd, out (int Left, int Top) origin)
    {
        if (hwnd != 0 && OperatingSystem.IsWindows())
        {
            return TryGetLiveWindowOriginWindows((IntPtr)hwnd, out origin);
        }

        origin = default;
        return false;
    }

    internal bool CanQueryLivePhysicalCursor()
    {
        if (!OperatingSystem.IsWindows() || Volatile.Read(ref _nonInputDesktopFallbackActive))
            return false;

        return ProbeLivePhysicalCursorWindows();
    }

    public uint? LastSynthesizedInputTickMs
    {
        get
        {
            lock (_baselineGate)
            {
                return _hasSynthesizedTick ? _lastSynthesizedInputTickMs : null;
            }
        }
    }

    public (int X, int Y)? LastSynthesizedPhysicalPoint
    {
        get
        {
            lock (_baselineGate)
            {
                return _lastSynthesizedPhysicalPoint;
            }
        }
    }

    public bool IsWithinPostSendInputGraceWindow()
    {
        long stamp;
        lock (_baselineGate)
        {
            if (_pendingExternalInterventionTickDeltaMs > 0)
                return false;
            stamp = _lastSendInputStopwatchStamp;
        }

        return stamp != 0 && Stopwatch.GetElapsedTime(stamp).TotalMilliseconds <= PostSendInputGraceWindowMs;
    }

    public void ResetSynthesizedBaseline()
    {
        lock (_baselineGate)
        {
            _virtualDesktopInputTickMs = unchecked((uint)Environment.TickCount64);
            _hasSynthesizedTick = false;
            _lastSynthesizedInputTickMs = 0;
            _lastSynthesizedPhysicalPoint = null;
            _lastSendInputStopwatchStamp = 0;
            _fallbackMouseButtonsMask = 0;
            _pendingExternalInterventionOffsetPx = 0;
            _pendingExternalInterventionTickDeltaMs = 0;
        }
    }

    // ==================== Coordinate Mapping & Queries ====================

    public DesktopCoordMapping MapCoordinates(
        int logicalX,
        int logicalY,
        int originPhysicalX,
        int originPhysicalY,
        double dpiScale)
    {
        var (vLeft, vTop, vWidth, vHeight) = GetVirtualScreenBounds();
        return MapCoordinatesWithVirtualScreen(
            logicalX,
            logicalY,
            originPhysicalX,
            originPhysicalY,
            dpiScale,
            vLeft,
            vTop,
            vWidth,
            vHeight);
    }

    public static DesktopCoordMapping MapCoordinatesWithVirtualScreen(
        int logicalX,
        int logicalY,
        int originPhysicalX,
        int originPhysicalY,
        double dpiScale,
        int virtualLeft,
        int virtualTop,
        int virtualWidth,
        int virtualHeight)
    {
        double effectiveScale = double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1.0;
        int safeVWidth = Math.Max(1, virtualWidth);
        int safeVHeight = Math.Max(1, virtualHeight);

        int physicalX = checked(originPhysicalX + (int)Math.Round(logicalX * effectiveScale, MidpointRounding.AwayFromZero));
        int physicalY = checked(originPhysicalY + (int)Math.Round(logicalY * effectiveScale, MidpointRounding.AwayFromZero));

        int clampedX = Math.Clamp(physicalX, virtualLeft, virtualLeft + safeVWidth - 1);
        int clampedY = Math.Clamp(physicalY, virtualTop, virtualTop + safeVHeight - 1);

        long offsetX = (long)clampedX - virtualLeft;
        long offsetY = (long)clampedY - virtualTop;

        int normAbsX = (int)Math.Clamp((offsetX * 65536L + safeVWidth / 2) / safeVWidth, 0L, 65535L);
        int normAbsY = (int)Math.Clamp((offsetY * 65536L + safeVHeight / 2) / safeVHeight, 0L, 65535L);

        return new DesktopCoordMapping(
            LogicalX: logicalX,
            LogicalY: logicalY,
            PhysicalX: physicalX,
            PhysicalY: physicalY,
            NormalizedAbsX: normAbsX,
            NormalizedAbsY: normAbsY,
            DpiScale: effectiveScale);
    }

    public (int Left, int Top, int Width, int Height) GetVirtualScreenBounds()
    {
        if (!OperatingSystem.IsWindows())
            return (0, 0, 1920, 1080);

        return GetVirtualScreenBoundsWindows();
    }

    public double GetWindowDpiScale(long hwnd)
    {
        if (hwnd == 0 || !OperatingSystem.IsWindows())
            return 1.0;

        return WindowsUiaBackend.QueryWindowDpiScale((IntPtr)hwnd);
    }

    public (int X, int Y) GetCursorPhysicalPosition()
    {
        if (!OperatingSystem.IsWindows())
            return (0, 0);

        return GetCursorPosWindows();
    }

    public uint GetLastInputTickMs()
    {
        if (!OperatingSystem.IsWindows())
            return unchecked((uint)Environment.TickCount64);

        return GetLastInputTickWindows();
    }

    public long GetForegroundWindowHandle()
    {
        if (!OperatingSystem.IsWindows())
            return 0;

        return GetForegroundWindowWindows();
    }

    public bool IsEmergencyStopChordPressed()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        return IsEmergencyStopChordPressedWindows();
    }

    internal IDisposable EnterPhysicalDesktopGate(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
            return NoOpDisposable.Instance;

        return EnterPhysicalDesktopGateWindows(ct);
    }

    internal void SetTargetWindowHint(long hwnd)
    {
        if (hwnd != 0)
        {
            Volatile.Write(ref _lastTargetWindowHint, hwnd);
        }
    }

    public static bool TryActivateWindowHandle(nint hwnd)
    {
        if (hwnd == 0 || !OperatingSystem.IsWindows())
            return false;

        return ActivateWindowHandleStaticWindows(hwnd);
    }

    internal bool TryActivateWindow(long hwnd)
    {
        if (hwnd == 0 || !OperatingSystem.IsWindows())
            return false;

        return TryActivateWindowWindows((IntPtr)hwnd);
    }

    // ==================== IDesktopInputDriver Actions ====================

    public Task MoveCursorAsync(DesktopCoordMapping target, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw CreatePlatformNotSupportedException();

        using var _ = EnterPhysicalDesktopGateWindows(ct);
        SendMouseMoveWindows(target);
        return Task.CompletedTask;
    }

    public async Task ClickAsync(DesktopCoordMapping target, string button, int clickCount, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw CreatePlatformNotSupportedException();

        var (downFlag, upFlag) = ResolveMouseButtonFlags(button);
        int clampedClicks = Math.Clamp(clickCount, 1, 3);

        using var _ = EnterPhysicalDesktopGateWindows(ct);
        SendMouseMoveWindows(target);

        for (int i = 0; i < clampedClicks; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (i > 0)
            {
                await Task.Delay(20, ct).ConfigureAwait(false);
            }

            SendMouseClickPairWindows(target, downFlag, upFlag, isDoubleClickSecondPress: i == 1);
        }
    }

    public Task DragAsync(DesktopCoordMapping start, DesktopCoordMapping end, int steps, CancellationToken ct = default) =>
        DragInternalAsync(start, end, steps, checkAbortBeforeStep: null, ct);

    internal async Task DragInternalAsync(
        DesktopCoordMapping start,
        DesktopCoordMapping end,
        int steps,
        Func<bool>? checkAbortBeforeStep,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(end);
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw CreatePlatformNotSupportedException();

        await DragWindowsCoreAsync(start, end, steps, checkAbortBeforeStep, ct).ConfigureAwait(false);
    }

    [SupportedOSPlatform("windows")]
    private async Task DragWindowsCoreAsync(
        DesktopCoordMapping start,
        DesktopCoordMapping end,
        int steps,
        Func<bool>? checkAbortBeforeStep,
        CancellationToken ct)
    {
        int clampedSteps = Math.Clamp(steps, 1, 120);
        var (vLeft, vTop, vWidth, vHeight) = GetVirtualScreenBoundsWindows();

        using var _ = EnterPhysicalDesktopGateWindows(ct);

        SendMouseMoveWindows(start);
        bool leftButtonDown = false;
        DesktopCoordMapping lastSent = start;

        try
        {
            SendSingleMouseFlagWindows(start, MOUSEEVENTF_LEFTDOWN | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
            leftButtonDown = true;

            for (int i = 1; i <= clampedSteps; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (checkAbortBeforeStep?.Invoke() == true)
                {
                    return;
                }

                double t = (double)i / clampedSteps;
                int interpPhysX = (int)Math.Round(start.PhysicalX + (end.PhysicalX - start.PhysicalX) * t);
                int interpPhysY = (int)Math.Round(start.PhysicalY + (end.PhysicalY - start.PhysicalY) * t);

                var stepMapping = MapCoordinatesWithVirtualScreen(
                    logicalX: interpPhysX,
                    logicalY: interpPhysY,
                    originPhysicalX: 0,
                    originPhysicalY: 0,
                    dpiScale: 1.0,
                    virtualLeft: vLeft,
                    virtualTop: vTop,
                    virtualWidth: vWidth,
                    virtualHeight: vHeight);

                SendMouseMoveWindows(stepMapping);
                lastSent = stepMapping;

                if (i < clampedSteps)
                {
                    await Task.Delay(8, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (leftButtonDown)
            {
                SendSingleMouseFlagWindows(lastSent, MOUSEEVENTF_LEFTUP | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
            }
        }
    }

    public Task ScrollAsync(DesktopCoordMapping target, int deltaX, int deltaY, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw CreatePlatformNotSupportedException();

        using var _ = EnterPhysicalDesktopGateWindows(ct);
        SendMouseMoveWindows(target);

        if (deltaY != 0)
        {
            SendSingleMouseFlagWindows(target, MOUSEEVENTF_WHEEL, unchecked((uint)deltaY));
        }

        if (deltaX != 0)
        {
            SendSingleMouseFlagWindows(target, MOUSEEVENTF_HWHEEL, unchecked((uint)deltaX));
        }

        return Task.CompletedTask;
    }

    public async Task TypeTextAsync(string text, Func<bool>? checkAbortBeforeChar, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text))
            return;

        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw CreatePlatformNotSupportedException();

        await TypeTextWindowsCoreAsync(text, checkAbortBeforeChar, ct).ConfigureAwait(false);
    }

    [SupportedOSPlatform("windows")]
    private async Task TypeTextWindowsCoreAsync(string text, Func<bool>? checkAbortBeforeChar, CancellationToken ct)
    {
        using var _ = EnterPhysicalDesktopGateWindows(ct);

        for (int i = 0; i < text.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (checkAbortBeforeChar?.Invoke() == true)
            {
                return;
            }

            char ch = text[i];
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                SendVirtualKeyPressWindows(VK_RETURN);
            }
            else if (ch == '\n')
            {
                SendVirtualKeyPressWindows(VK_RETURN);
            }
            else if (ch == '\t')
            {
                SendVirtualKeyPressWindows(VK_TAB);
            }
            else
            {
                SendUnicodeCharWindows(ch);
            }

            if (i + 1 < text.Length)
            {
                await Task.Delay(4, ct).ConfigureAwait(false);
            }
        }
    }

    public Task SendKeyChordAsync(string chord, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(chord))
            throw new WorkspaceValidationException("invalid_argument", "Keyboard chord is required.");

        ct.ThrowIfCancellationRequested();
        var (modifiers, primaryVk) = ParseAndValidateKeyChord(chord);
        if (!OperatingSystem.IsWindows())
            throw CreatePlatformNotSupportedException();

        using var _ = EnterPhysicalDesktopGateWindows(ct);
        SendChordSequenceWindows(modifiers, primaryVk);
        return Task.CompletedTask;
    }

    // ==================== IScreenCaptureBackend ====================

    public ScreenCaptureResult CaptureWindow(
        WorkspaceStore store,
        long hwnd,
        ArtifactRect? highlightRect = null,
        (int X, int Y)? highlightPoint = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (hwnd == 0)
            throw new WorkspaceValidationException("invalid_argument", "Window handle (hwnd) is required for window screen capture.");

        if (!OperatingSystem.IsWindows())
            throw CreatePlatformNotSupportedException();

        return CaptureWindowWindows(store, (IntPtr)hwnd, highlightRect, highlightPoint);
    }

    public ScreenCaptureResult CaptureDisplay(
        WorkspaceStore store,
        int displayIndex = 0,
        ArtifactRect? highlightRect = null,
        (int X, int Y)? highlightPoint = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (displayIndex < 0)
            throw new WorkspaceValidationException("invalid_argument", $"Display index '{displayIndex}' must be non-negative.");

        if (!OperatingSystem.IsWindows())
            throw CreatePlatformNotSupportedException();

        return CaptureDisplayWindows(store, displayIndex, highlightRect, highlightPoint);
    }

    // ==================== Chord Parsing & Safety Validation ====================

    public static (IReadOnlyList<ushort> Modifiers, ushort PrimaryVk) ParseAndValidateKeyChord(string rawChord)
    {
        if (string.IsNullOrWhiteSpace(rawChord))
            throw new WorkspaceValidationException("invalid_argument", "Keyboard chord is required.");

        string[] parts = rawChord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            throw new WorkspaceValidationException("invalid_argument", $"Invalid keyboard chord '{rawChord}'.");

        var modifiers = new List<ushort>(4);
        bool hasCtrl = false;
        bool hasAlt = false;
        bool hasShift = false;
        bool hasWin = false;
        ushort? primaryVk = null;

        for (int i = 0; i < parts.Length; i++)
        {
            string token = parts[i];
            string norm = WorkspaceFormatters.NormalizeToken(token);

            if (i < parts.Length - 1)
            {
                switch (norm)
                {
                    case "ctrl" or "control" or "lctrl" or "rctrl":
                        if (!hasCtrl) { hasCtrl = true; modifiers.Add(VK_CONTROL); }
                        continue;
                    case "alt" or "menu" or "lalt" or "ralt" or "option":
                        if (!hasAlt) { hasAlt = true; modifiers.Add(VK_MENU); }
                        continue;
                    case "shift" or "lshift" or "rshift":
                        if (!hasShift) { hasShift = true; modifiers.Add(VK_SHIFT); }
                        continue;
                    case "win" or "lwin" or "rwin" or "windows" or "meta" or "super" or "cmd":
                        if (!hasWin) { hasWin = true; modifiers.Add(VK_LWIN); }
                        continue;
                }
            }

            if (primaryVk.HasValue)
            {
                throw new WorkspaceValidationException("invalid_argument", $"Keyboard chord '{rawChord}' specifies multiple non-modifier keys.");
            }

            primaryVk = MapTokenToVirtualKey(token, norm);
        }

        if (!primaryVk.HasValue)
            throw new WorkspaceValidationException("invalid_argument", $"Keyboard chord '{rawChord}' is missing a primary key.");

        // Unconditionally block OS security attention & lock chords and emergency stop chord
        if (hasCtrl && hasAlt && primaryVk.Value == VK_DELETE)
        {
            throw new WorkspaceValidationException(
                "blocked_security_surface",
                "Synthesizing Ctrl+Alt+Del is blocked by Kittex desktop safety boundaries.");
        }

        if (hasWin && primaryVk.Value == (ushort)'L')
        {
            throw new WorkspaceValidationException(
                "blocked_security_surface",
                "Synthesizing Win+L workstation lock is blocked by Kittex desktop safety boundaries.");
        }

        if (hasCtrl && hasShift && primaryVk.Value == VK_BACK)
        {
            throw new WorkspaceValidationException(
                "blocked_security_surface",
                "Synthesizing the Kittex emergency stop chord (Ctrl+Shift+Backspace) is blocked.");
        }

        return (modifiers, primaryVk.Value);
    }

    private static ushort MapTokenToVirtualKey(string rawToken, string norm)
    {
        if (rawToken.Length == 1)
        {
            char c = rawToken[0];
            if (char.IsAsciiLetter(c))
                return (ushort)char.ToUpperInvariant(c);
            if (char.IsAsciiDigit(c))
                return (ushort)c;
        }

        if (norm.Length == 2 && norm[0] == 'f' && char.IsAsciiDigit(norm[1]) && norm[1] != '0')
        {
            return (ushort)(VK_F1 + (norm[1] - '1'));
        }

        if (norm is "f10" or "f11" or "f12")
        {
            int fn = int.Parse(norm.AsSpan(1), CultureInfo.InvariantCulture);
            return (ushort)(VK_F1 + (fn - 1));
        }

        return norm switch
        {
            "enter" or "return" => VK_RETURN,
            "tab" => VK_TAB,
            "esc" or "escape" => VK_ESCAPE,
            "space" or "spacebar" => VK_SPACE,
            "back" or "backspace" or "bksp" => VK_BACK,
            "del" or "delete" => VK_DELETE,
            "ins" or "insert" => VK_INSERT,
            "home" => VK_HOME,
            "end" => VK_END,
            "pgup" or "pageup" or "prior" => VK_PRIOR,
            "pgdn" or "pagedown" or "next" => VK_NEXT,
            "left" or "arrowleft" => VK_LEFT,
            "up" or "arrowup" => VK_UP,
            "right" or "arrowright" => VK_RIGHT,
            "down" or "arrowdown" => VK_DOWN,
            "plus" or "equal" or "equals" => 0xBB, // VK_OEM_PLUS
            "minus" or "hyphen" => 0xBD,           // VK_OEM_MINUS
            "comma" => 0xBC,                       // VK_OEM_COMMA
            "period" or "dot" => 0xBE,             // VK_OEM_PERIOD
            "slash" => 0xBF,                       // VK_OEM_2
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported key token '{rawToken}'.")
        };
    }

    private static (uint DownFlag, uint UpFlag) ResolveMouseButtonFlags(string? button)
    {
        if (string.IsNullOrWhiteSpace(button))
            return (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP);

        return WorkspaceFormatters.NormalizeToken(button) switch
        {
            "left" or "primary" => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
            "right" or "secondary" or "context" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            "middle" or "wheel" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported mouse button '{button}'.")
        };
    }

    private static WorkspaceValidationException CreatePlatformNotSupportedException() =>
        new(
            "platform_not_supported",
            "Desktop capture and input synthesis are only supported on Windows.");

    // ==================== Windows Native Implementations ====================

    [SupportedOSPlatform("windows")]
    private IDisposable EnterPhysicalDesktopGateWindows(CancellationToken ct)
    {
        if (PhysicalGateReentrancyDepth.Value > 0)
        {
            PhysicalGateReentrancyDepth.Value++;
            return new ActionDisposable(static () => PhysicalGateReentrancyDepth.Value--);
        }

        Semaphore? sem = null;
        bool acquired = false;
        try
        {
            sem = new Semaphore(initialCount: 1, maximumCount: 1, name: HostPhysicalDesktopGateName);
            int waitResult = WaitHandle.WaitAny([sem, ct.WaitHandle], PhysicalDesktopGateTimeoutMs);
            if (waitResult == 1)
            {
                sem.Dispose();
                sem = null;
                throw new OperationCanceledException(ct);
            }

            if (waitResult == WaitHandle.WaitTimeout)
            {
                sem.Dispose();
                sem = null;
                throw new WorkspaceValidationException(
                    "desktop_gate_timeout",
                    $"Timed out waiting {PhysicalDesktopGateTimeoutMs} ms for physical desktop serialization gate.");
            }

            acquired = true;
            PhysicalGateReentrancyDepth.Value = 1;
            Semaphore heldSem = sem;
            sem = null;

            return new ActionDisposable(() =>
            {
                PhysicalGateReentrancyDepth.Value = Math.Max(0, PhysicalGateReentrancyDepth.Value - 1);
                try { _ = heldSem.Release(); } catch (SemaphoreFullException) { }
                try { heldSem.Dispose(); } catch { }
            });
        }
        catch
        {
            if (acquired && sem is not null)
            {
                try { _ = sem.Release(); } catch (SemaphoreFullException) { }
            }
            sem?.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool ActivateWindowHandleStaticWindows(IntPtr hwnd)
    {
        if (!IsWindow(hwnd))
            return false;

        if (IsIconic(hwnd))
        {
            _ = ShowWindow(hwnd, SW_RESTORE);
        }

        _ = AllowSetForegroundWindow(ASFW_ANY);
        _ = SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        _ = SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
        _ = BringWindowToTop(hwnd);

        IntPtr currentFg = GetForegroundWindow();
        if (currentFg == hwnd)
            return true;

        _ = SetForegroundWindow(hwnd);
        if (GetForegroundWindow() != hwnd && currentFg != IntPtr.Zero)
        {
            uint curThreadId = GetCurrentThreadId();
            uint fgThreadId = GetWindowThreadProcessId(currentFg, out _);
            bool attached = false;
            try
            {
                if (fgThreadId != 0 && fgThreadId != curThreadId)
                {
                    attached = AttachThreadInput(curThreadId, fgThreadId, fAttach: true);
                }

                _ = SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                _ = BringWindowToTop(hwnd);
                _ = SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached)
                {
                    _ = AttachThreadInput(curThreadId, fgThreadId, fAttach: false);
                }
            }
        }

        return GetEffectiveForegroundWindowHandleWindows() == hwnd.ToInt64();
    }

    [SupportedOSPlatform("windows")]
    private bool TryActivateWindowWindows(IntPtr hwnd)
    {
        if (!IsWindow(hwnd))
            return false;

        Volatile.Write(ref _lastTargetWindowHint, hwnd.ToInt64());
        bool activated = ActivateWindowHandleStaticWindows(hwnd);
        RefreshPostSendInputBaselineWindows(updateCursorPoint: false, fallbackCursor: null, usedFallback: false);
        return activated;
    }

    [SupportedOSPlatform("windows")]
    private static bool TryGetLiveWindowOriginWindows(IntPtr hwnd, out (int Left, int Top) origin)
    {
        if (IsWindow(hwnd) && GetWindowRect(hwnd, out NativeRect rect))
        {
            origin = (rect.Left, rect.Top);
            return true;
        }

        origin = default;
        return false;
    }

    [SupportedOSPlatform("windows")]
    private static bool ProbeLivePhysicalCursorWindows() =>
        GetCursorPos(out _);

    [SupportedOSPlatform("windows")]
    private static (int Left, int Top, int Width, int Height) GetVirtualScreenBoundsWindows()
    {
        int left = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int top = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int width = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int height = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        return (left, top, width, height);
    }

    [SupportedOSPlatform("windows")]
    private (int X, int Y) GetCursorPosWindows()
    {
        int extOffset;
        lock (_baselineGate)
        {
            extOffset = _pendingExternalInterventionOffsetPx;
        }

        if (!Volatile.Read(ref _nonInputDesktopFallbackActive) && GetCursorPos(out NativePoint pt))
        {
            return (pt.X + extOffset, pt.Y + extOffset);
        }

        lock (_baselineGate)
        {
            _nonInputDesktopFallbackActive = true;
            var basePt = _lastSynthesizedPhysicalPoint ?? (0, 0);
            return (basePt.X + _pendingExternalInterventionOffsetPx, basePt.Y + _pendingExternalInterventionOffsetPx);
        }
    }

    [SupportedOSPlatform("windows")]
    private uint GetLastInputTickWindows()
    {
        uint extTickDelta;
        lock (_baselineGate)
        {
            extTickDelta = _pendingExternalInterventionTickDeltaMs;
        }

        if (!Volatile.Read(ref _nonInputDesktopFallbackActive) && GetCursorPos(out _))
        {
            var info = new LastInputInfo { CbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (GetLastInputInfo(ref info))
            {
                return unchecked(info.DwTime + extTickDelta);
            }
        }

        lock (_baselineGate)
        {
            _nonInputDesktopFallbackActive = true;
            return unchecked(_virtualDesktopInputTickMs + _pendingExternalInterventionTickDeltaMs);
        }
    }

    [SupportedOSPlatform("windows")]
    private static long GetForegroundWindowWindows() =>
        GetEffectiveForegroundWindowHandleWindows();

    [SupportedOSPlatform("windows")]
    internal static long GetEffectiveForegroundWindowHandleWindows()
    {
        IntPtr fg = GetForegroundWindow();
        if (fg != IntPtr.Zero)
            return fg.ToInt64();

        // Non-input Win32 desktop (e.g., exebox-*) returns NULL for GetForegroundWindow():
        // inspect desktop Z-order and return the top-most normal visible application window.
        IntPtr topZOrder = IntPtr.Zero;
        _ = EnumWindows((h, _) =>
        {
            if (h == IntPtr.Zero || !IsWindow(h) || !IsWindowVisible(h) || IsIconic(h))
                return true;

            if (!GetWindowRect(h, out NativeRect rect))
                return true;

            if ((rect.Right - rect.Left) <= 16 || (rect.Bottom - rect.Top) <= 16)
                return true;

            uint exStyle = GetWindowExtendedStyleWindows(h);
            if ((exStyle & (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT)) != 0)
                return true;

            string className = ReadClassNameWindows(h);
            if (className.Length > 0 && IgnoredZOrderWindowClasses.Contains(className))
                return true;

            topZOrder = h;
            return false;
        }, IntPtr.Zero);

        return topZOrder.ToInt64();
    }

    [SupportedOSPlatform("windows")]
    private static uint GetWindowExtendedStyleWindows(IntPtr hwnd) =>
        IntPtr.Size == 8
            ? unchecked((uint)GetWindowLongPtrW(hwnd, GWL_EXSTYLE).ToInt64())
            : unchecked((uint)GetWindowLongW(hwnd, GWL_EXSTYLE));

    [SupportedOSPlatform("windows")]
    private static string ReadClassNameWindows(IntPtr hwnd)
    {
        char[] buf = new char[128];
        int len = GetClassNameW(hwnd, buf, buf.Length);
        return len > 0 ? new string(buf, 0, len) : "";
    }

    [SupportedOSPlatform("windows")]
    private static bool IsEmergencyStopChordPressedWindows() =>
        (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0 &&
        (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0 &&
        (GetAsyncKeyState(VK_BACK) & 0x8000) != 0;

    [SupportedOSPlatform("windows")]
    private void SendMouseMoveWindows(DesktopCoordMapping target)
    {
        var inputs = new NativeInput[1];
        inputs[0] = CreateMouseInput(
            target.NormalizedAbsX,
            target.NormalizedAbsY,
            0,
            MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);

        if (!TryDispatchSendInputWindows(inputs, updateCursorPoint: true, (target.PhysicalX, target.PhysicalY)))
        {
            FallbackDispatchMouseFlagWindows(target, MOUSEEVENTF_MOVE, mouseData: 0, isDoubleClickSecondPress: false);
            RefreshPostSendInputBaselineWindows(updateCursorPoint: true, (target.PhysicalX, target.PhysicalY), usedFallback: true);
        }
    }

    [SupportedOSPlatform("windows")]
    private void SendMouseClickPairWindows(
        DesktopCoordMapping target,
        uint downFlag,
        uint upFlag,
        bool isDoubleClickSecondPress)
    {
        var inputs = new NativeInput[2];
        inputs[0] = CreateMouseInput(
            target.NormalizedAbsX,
            target.NormalizedAbsY,
            0,
            downFlag | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
        inputs[1] = CreateMouseInput(
            target.NormalizedAbsX,
            target.NormalizedAbsY,
            0,
            upFlag | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);

        if (!TryDispatchSendInputWindows(inputs, updateCursorPoint: true, (target.PhysicalX, target.PhysicalY)))
        {
            FallbackDispatchMouseFlagWindows(target, downFlag, mouseData: 0, isDoubleClickSecondPress);
            FallbackDispatchMouseFlagWindows(target, upFlag, mouseData: 0, isDoubleClickSecondPress: false);
            RefreshPostSendInputBaselineWindows(updateCursorPoint: true, (target.PhysicalX, target.PhysicalY), usedFallback: true);
        }
    }

    [SupportedOSPlatform("windows")]
    private void SendSingleMouseFlagWindows(DesktopCoordMapping target, uint flags, uint mouseData)
    {
        var inputs = new NativeInput[1];
        inputs[0] = CreateMouseInput(target.NormalizedAbsX, target.NormalizedAbsY, mouseData, flags);

        if (!TryDispatchSendInputWindows(inputs, updateCursorPoint: true, (target.PhysicalX, target.PhysicalY)))
        {
            FallbackDispatchMouseFlagWindows(target, flags, mouseData, isDoubleClickSecondPress: false);
            RefreshPostSendInputBaselineWindows(updateCursorPoint: true, (target.PhysicalX, target.PhysicalY), usedFallback: true);
        }
    }

    [SupportedOSPlatform("windows")]
    private void SendUnicodeCharWindows(char ch)
    {
        var inputs = new NativeInput[2];
        inputs[0] = CreateKeyInput(wVk: 0, wScan: ch, dwFlags: KEYEVENTF_UNICODE);
        inputs[1] = CreateKeyInput(wVk: 0, wScan: ch, dwFlags: KEYEVENTF_UNICODE | KEYEVENTF_KEYUP);

        if (!TryDispatchSendInputWindows(inputs, updateCursorPoint: false, fallbackCursor: null))
        {
            FallbackDispatchUnicodeCharWindows(ch);
            RefreshPostSendInputBaselineWindows(updateCursorPoint: false, fallbackCursor: null, usedFallback: true);
        }
    }

    [SupportedOSPlatform("windows")]
    private void SendVirtualKeyPressWindows(ushort vk)
    {
        var inputs = new NativeInput[2];
        inputs[0] = CreateKeyInput(wVk: vk, wScan: 0, dwFlags: IsExtendedVirtualKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0u);
        inputs[1] = CreateKeyInput(wVk: vk, wScan: 0, dwFlags: KEYEVENTF_KEYUP | (IsExtendedVirtualKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0u));

        if (!TryDispatchSendInputWindows(inputs, updateCursorPoint: false, fallbackCursor: null))
        {
            FallbackDispatchVirtualKeyPressWindows(vk);
            RefreshPostSendInputBaselineWindows(updateCursorPoint: false, fallbackCursor: null, usedFallback: true);
        }
    }

    [SupportedOSPlatform("windows")]
    private void SendChordSequenceWindows(IReadOnlyList<ushort> modifiers, ushort primaryVk)
    {
        int totalEvents = (modifiers.Count + 1) * 2;
        var inputs = new NativeInput[totalEvents];
        int idx = 0;

        for (int i = 0; i < modifiers.Count; i++)
        {
            ushort mod = modifiers[i];
            inputs[idx++] = CreateKeyInput(mod, 0, IsExtendedVirtualKey(mod) ? KEYEVENTF_EXTENDEDKEY : 0u);
        }

        uint primaryExt = IsExtendedVirtualKey(primaryVk) ? KEYEVENTF_EXTENDEDKEY : 0u;
        inputs[idx++] = CreateKeyInput(primaryVk, 0, primaryExt);
        inputs[idx++] = CreateKeyInput(primaryVk, 0, KEYEVENTF_KEYUP | primaryExt);

        for (int i = modifiers.Count - 1; i >= 0; i--)
        {
            ushort mod = modifiers[i];
            inputs[idx++] = CreateKeyInput(mod, 0, KEYEVENTF_KEYUP | (IsExtendedVirtualKey(mod) ? KEYEVENTF_EXTENDEDKEY : 0u));
        }

        if (!TryDispatchSendInputWindows(inputs, updateCursorPoint: false, fallbackCursor: null))
        {
            FallbackDispatchChordSequenceWindows(modifiers, primaryVk);
            RefreshPostSendInputBaselineWindows(updateCursorPoint: false, fallbackCursor: null, usedFallback: true);
        }
    }

    [SupportedOSPlatform("windows")]
    private bool TryDispatchSendInputWindows(
        NativeInput[] inputs,
        bool updateCursorPoint,
        (int X, int Y)? fallbackCursor)
    {
        int cbSize = Marshal.SizeOf<NativeInput>();
        Marshal.SetLastSystemError(0);
        uint sent = SendInput((uint)inputs.Length, inputs, cbSize);
        if (sent > 0)
        {
            RefreshPostSendInputBaselineWindows(updateCursorPoint, fallbackCursor, usedFallback: false);
            return true;
        }

        int err = Marshal.GetLastWin32Error();
        if (err == ERROR_ACCESS_DENIED || Volatile.Read(ref _nonInputDesktopFallbackActive) || !GetCursorPos(out _))
        {
            lock (_baselineGate)
            {
                _nonInputDesktopFallbackActive = true;
            }
            return false;
        }

        RefreshPostSendInputBaselineWindows(updateCursorPoint, fallbackCursor, usedFallback: false);
        throw new WorkspaceValidationException(
            "send_input_failed",
            $"Win32 SendInput failed to inject input events (Win32Error={err}).");
    }

    [SupportedOSPlatform("windows")]
    private void RefreshPostSendInputBaselineWindows(
        bool updateCursorPoint,
        (int X, int Y)? fallbackCursor,
        bool usedFallback)
    {
        bool useVirtualBaseline = usedFallback || Volatile.Read(ref _nonInputDesktopFallbackActive);
        uint tickNow = 0;
        (int X, int Y)? cursorNow = null;

        if (!useVirtualBaseline)
        {
            if (GetCursorPos(out NativePoint pt))
            {
                if (updateCursorPoint)
                {
                    cursorNow = (pt.X, pt.Y);
                }

                var info = new LastInputInfo { CbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
                if (GetLastInputInfo(ref info))
                {
                    tickNow = info.DwTime;
                }
                else
                {
                    useVirtualBaseline = true;
                }
            }
            else
            {
                useVirtualBaseline = true;
            }
        }

        long stamp = Stopwatch.GetTimestamp();
        lock (_baselineGate)
        {
            if (useVirtualBaseline)
            {
                _nonInputDesktopFallbackActive = true;
                _virtualDesktopInputTickMs = unchecked((uint)Environment.TickCount64);
                tickNow = _virtualDesktopInputTickMs;
                if (updateCursorPoint)
                {
                    cursorNow = fallbackCursor ?? _lastSynthesizedPhysicalPoint;
                }
            }

            _lastSynthesizedInputTickMs = tickNow;
            _hasSynthesizedTick = true;
            _lastSendInputStopwatchStamp = stamp;
            if (cursorNow.HasValue)
            {
                _lastSynthesizedPhysicalPoint = cursorNow.Value;
            }
        }
    }

    // ==================== Non-Input Desktop (`exebox-*`) / UIPI Window Message Fallback ====================

    [SupportedOSPlatform("windows")]
    private void FallbackDispatchMouseFlagWindows(
        DesktopCoordMapping target,
        uint flags,
        uint mouseData,
        bool isDoubleClickSecondPress)
    {
        var (targetHwnd, clientLParam) = ResolvePointTargetWindowWindows(target.PhysicalX, target.PhysicalY);
        if (targetHwnd == IntPtr.Zero)
            return;

        uint buttonEventMask = flags & (
            MOUSEEVENTF_LEFTDOWN | MOUSEEVENTF_LEFTUP |
            MOUSEEVENTF_RIGHTDOWN | MOUSEEVENTF_RIGHTUP |
            MOUSEEVENTF_MIDDLEDOWN | MOUSEEVENTF_MIDDLEUP |
            MOUSEEVENTF_WHEEL | MOUSEEVENTF_HWHEEL);

        if ((flags & MOUSEEVENTF_MOVE) != 0 && buttonEventMask == 0)
        {
            uint heldMask;
            lock (_baselineGate) { heldMask = _fallbackMouseButtonsMask; }
            SendOrPostMessageWindows(targetHwnd, WM_MOUSEMOVE, (IntPtr)heldMask, clientLParam);
            return;
        }

        if ((flags & MOUSEEVENTF_LEFTDOWN) != 0)
        {
            uint heldMask;
            lock (_baselineGate)
            {
                _fallbackMouseButtonsMask |= MK_LBUTTON;
                heldMask = _fallbackMouseButtonsMask;
            }
            Volatile.Write(ref _lastFallbackChildFocusHwnd, targetHwnd.ToInt64());
            uint msg = isDoubleClickSecondPress && WindowHasDoubleClickStyle(targetHwnd) ? WM_LBUTTONDBLCLK : WM_LBUTTONDOWN;
            SendOrPostMessageWindows(targetHwnd, msg, (IntPtr)heldMask, clientLParam);
        }

        if ((flags & MOUSEEVENTF_LEFTUP) != 0)
        {
            uint heldMask;
            lock (_baselineGate)
            {
                _fallbackMouseButtonsMask &= ~MK_LBUTTON;
                heldMask = _fallbackMouseButtonsMask;
            }
            SendOrPostMessageWindows(targetHwnd, WM_LBUTTONUP, (IntPtr)heldMask, clientLParam);
        }

        if ((flags & MOUSEEVENTF_RIGHTDOWN) != 0)
        {
            uint heldMask;
            lock (_baselineGate)
            {
                _fallbackMouseButtonsMask |= MK_RBUTTON;
                heldMask = _fallbackMouseButtonsMask;
            }
            Volatile.Write(ref _lastFallbackChildFocusHwnd, targetHwnd.ToInt64());
            uint msg = isDoubleClickSecondPress && WindowHasDoubleClickStyle(targetHwnd) ? WM_RBUTTONDBLCLK : WM_RBUTTONDOWN;
            SendOrPostMessageWindows(targetHwnd, msg, (IntPtr)heldMask, clientLParam);
        }

        if ((flags & MOUSEEVENTF_RIGHTUP) != 0)
        {
            uint heldMask;
            lock (_baselineGate)
            {
                _fallbackMouseButtonsMask &= ~MK_RBUTTON;
                heldMask = _fallbackMouseButtonsMask;
            }
            SendOrPostMessageWindows(targetHwnd, WM_RBUTTONUP, (IntPtr)heldMask, clientLParam);
        }

        if ((flags & MOUSEEVENTF_MIDDLEDOWN) != 0)
        {
            uint heldMask;
            lock (_baselineGate)
            {
                _fallbackMouseButtonsMask |= MK_MBUTTON;
                heldMask = _fallbackMouseButtonsMask;
            }
            Volatile.Write(ref _lastFallbackChildFocusHwnd, targetHwnd.ToInt64());
            uint msg = isDoubleClickSecondPress && WindowHasDoubleClickStyle(targetHwnd) ? WM_MBUTTONDBLCLK : WM_MBUTTONDOWN;
            SendOrPostMessageWindows(targetHwnd, msg, (IntPtr)heldMask, clientLParam);
        }

        if ((flags & MOUSEEVENTF_MIDDLEUP) != 0)
        {
            uint heldMask;
            lock (_baselineGate)
            {
                _fallbackMouseButtonsMask &= ~MK_MBUTTON;
                heldMask = _fallbackMouseButtonsMask;
            }
            SendOrPostMessageWindows(targetHwnd, WM_MBUTTONUP, (IntPtr)heldMask, clientLParam);
        }

        if ((flags & MOUSEEVENTF_WHEEL) != 0)
        {
            uint heldMask;
            lock (_baselineGate) { heldMask = _fallbackMouseButtonsMask; }
            IntPtr screenLParam = PackPointLParam(target.PhysicalX, target.PhysicalY);
            IntPtr wParam = PackWheelWParam(heldMask, unchecked((short)(ushort)mouseData));
            SendOrPostMessageWindows(targetHwnd, WM_MOUSEWHEEL, wParam, screenLParam);
        }

        if ((flags & MOUSEEVENTF_HWHEEL) != 0)
        {
            uint heldMask;
            lock (_baselineGate) { heldMask = _fallbackMouseButtonsMask; }
            IntPtr screenLParam = PackPointLParam(target.PhysicalX, target.PhysicalY);
            IntPtr wParam = PackWheelWParam(heldMask, unchecked((short)(ushort)mouseData));
            SendOrPostMessageWindows(targetHwnd, WM_MOUSEHWHEEL, wParam, screenLParam);
        }
    }

    [SupportedOSPlatform("windows")]
    private void FallbackDispatchUnicodeCharWindows(char ch)
    {
        IntPtr targetHwnd = ResolveKeyboardTargetWindowWindows();
        if (targetHwnd == IntPtr.Zero)
            return;

        SendOrPostMessageWindows(targetHwnd, WM_CHAR, (IntPtr)ch, (IntPtr)1);
    }

    [SupportedOSPlatform("windows")]
    private void FallbackDispatchVirtualKeyPressWindows(ushort vk)
    {
        IntPtr targetHwnd = ResolveKeyboardTargetWindowWindows();
        if (targetHwnd == IntPtr.Zero)
            return;

        IntPtr downLParam = BuildKeyMessageLParam(vk, isKeyUp: false, altHeld: false);
        IntPtr upLParam = BuildKeyMessageLParam(vk, isKeyUp: true, altHeld: false);

        SendOrPostMessageWindows(targetHwnd, WM_KEYDOWN, (IntPtr)vk, downLParam);
        if (vk == VK_RETURN)
        {
            SendOrPostMessageWindows(targetHwnd, WM_CHAR, (IntPtr)'\r', downLParam);
        }
        else if (vk == VK_TAB)
        {
            SendOrPostMessageWindows(targetHwnd, WM_CHAR, (IntPtr)'\t', downLParam);
        }
        SendOrPostMessageWindows(targetHwnd, WM_KEYUP, (IntPtr)vk, upLParam);
    }

    [SupportedOSPlatform("windows")]
    private void FallbackDispatchChordSequenceWindows(IReadOnlyList<ushort> modifiers, ushort primaryVk)
    {
        IntPtr targetHwnd = ResolveKeyboardTargetWindowWindows();
        if (targetHwnd == IntPtr.Zero)
            return;

        bool hasCtrl = false;
        bool hasAlt = false;
        for (int i = 0; i < modifiers.Count; i++)
        {
            if (modifiers[i] == VK_CONTROL) hasCtrl = true;
            if (modifiers[i] == VK_MENU) hasAlt = true;
        }

        bool useSysKey = hasAlt && !hasCtrl;
        uint downMsg = useSysKey ? WM_SYSKEYDOWN : WM_KEYDOWN;
        uint upMsg = useSysKey ? WM_SYSKEYUP : WM_KEYUP;

        for (int i = 0; i < modifiers.Count; i++)
        {
            ushort mod = modifiers[i];
            SendOrPostMessageWindows(targetHwnd, downMsg, (IntPtr)mod, BuildKeyMessageLParam(mod, isKeyUp: false, altHeld: useSysKey));
        }

        SendOrPostMessageWindows(targetHwnd, downMsg, (IntPtr)primaryVk, BuildKeyMessageLParam(primaryVk, isKeyUp: false, altHeld: useSysKey));

        // Support standard Win32 Edit control Ctrl+<key> commands when keyboard state is not shared across threads
        if (modifiers.Count == 1 && hasCtrl && IsStandardEditControl(targetHwnd))
        {
            switch (primaryVk)
            {
                case (ushort)'A':
                    SendOrPostMessageWindows(targetHwnd, EM_SETSEL, IntPtr.Zero, (IntPtr)(-1));
                    break;
                case (ushort)'C':
                    SendOrPostMessageWindows(targetHwnd, WM_COPY, IntPtr.Zero, IntPtr.Zero);
                    break;
                case (ushort)'V':
                    SendOrPostMessageWindows(targetHwnd, WM_PASTE, IntPtr.Zero, IntPtr.Zero);
                    break;
                case (ushort)'X':
                    SendOrPostMessageWindows(targetHwnd, WM_CUT, IntPtr.Zero, IntPtr.Zero);
                    break;
                case (ushort)'Z':
                    SendOrPostMessageWindows(targetHwnd, WM_UNDO, IntPtr.Zero, IntPtr.Zero);
                    break;
            }
        }

        SendOrPostMessageWindows(targetHwnd, upMsg, (IntPtr)primaryVk, BuildKeyMessageLParam(primaryVk, isKeyUp: true, altHeld: useSysKey));

        for (int i = modifiers.Count - 1; i >= 0; i--)
        {
            ushort mod = modifiers[i];
            SendOrPostMessageWindows(targetHwnd, upMsg, (IntPtr)mod, BuildKeyMessageLParam(mod, isKeyUp: true, altHeld: useSysKey));
        }
    }

    [SupportedOSPlatform("windows")]
    private (IntPtr TargetHwnd, IntPtr ClientLParam) ResolvePointTargetWindowWindows(int screenX, int screenY)
    {
        var screenPt = new NativePoint { X = screenX, Y = screenY };
        IntPtr hwnd = WindowFromPoint(screenPt);

        if (hwnd == IntPtr.Zero)
        {
            IntPtr hint = (IntPtr)Volatile.Read(ref _lastTargetWindowHint);
            if (hint != IntPtr.Zero && IsWindow(hint))
            {
                hwnd = hint;
            }
            else
            {
                hwnd = GetForegroundWindow();
            }
        }

        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            return (IntPtr.Zero, IntPtr.Zero);

        for (int depth = 0; depth < 16; depth++)
        {
            NativePoint probeClient = screenPt;
            if (!ScreenToClient(hwnd, ref probeClient))
                break;

            IntPtr child = ChildWindowFromPointEx(hwnd, probeClient, CWP_SKIP_ALL);
            if (child == IntPtr.Zero || child == hwnd)
                break;

            hwnd = child;
        }

        NativePoint finalClient = screenPt;
        _ = ScreenToClient(hwnd, ref finalClient);
        return (hwnd, PackPointLParam(finalClient.X, finalClient.Y));
    }

    [SupportedOSPlatform("windows")]
    private IntPtr ResolveKeyboardTargetWindowWindows()
    {
        IntPtr rootHwnd = GetForegroundWindow();
        if (rootHwnd == IntPtr.Zero || !IsWindow(rootHwnd))
        {
            IntPtr hint = (IntPtr)Volatile.Read(ref _lastTargetWindowHint);
            if (hint != IntPtr.Zero && IsWindow(hint))
            {
                rootHwnd = hint;
            }
        }

        if (rootHwnd != IntPtr.Zero)
        {
            uint tid = GetWindowThreadProcessId(rootHwnd, out _);
            if (tid != 0)
            {
                var gti = new GuiThreadInfo { CbSize = (uint)Marshal.SizeOf<GuiThreadInfo>() };
                if (GetGUIThreadInfo(tid, ref gti) && gti.HwndFocus != IntPtr.Zero && IsWindow(gti.HwndFocus))
                {
                    return gti.HwndFocus;
                }
            }
        }

        IntPtr clickedChild = (IntPtr)Volatile.Read(ref _lastFallbackChildFocusHwnd);
        if (clickedChild != IntPtr.Zero && IsWindow(clickedChild))
        {
            if (rootHwnd == IntPtr.Zero || clickedChild == rootHwnd || IsChild(rootHwnd, clickedChild))
            {
                return clickedChild;
            }
        }

        return rootHwnd;
    }

    [SupportedOSPlatform("windows")]
    private static void SendOrPostMessageWindows(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        IntPtr result = SendMessageTimeoutW(
            hwnd,
            msg,
            wParam,
            lParam,
            SMTO_ABORTIFHUNG,
            uTimeout: 250,
            out _);

        if (result == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            if (err != 0)
            {
                _ = PostMessageW(hwnd, msg, wParam, lParam);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool WindowHasDoubleClickStyle(IntPtr hwnd)
    {
        nint style = IntPtr.Size == 8
            ? GetClassLongPtrW(hwnd, GCL_STYLE)
            : GetClassLongW(hwnd, GCL_STYLE);
        return (style & CS_DBLCLKS) != 0;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsStandardEditControl(IntPtr hwnd)
    {
        char[] buf = new char[64];
        int len = GetClassNameW(hwnd, buf, buf.Length);
        return len > 0 && new ReadOnlySpan<char>(buf, 0, len).Equals("Edit", StringComparison.OrdinalIgnoreCase);
    }

    [SupportedOSPlatform("windows")]
    private static IntPtr BuildKeyMessageLParam(ushort vk, bool isKeyUp, bool altHeld)
    {
        uint scan = MapVirtualKeyW(vk, MAPVK_VK_TO_VSC) & 0xFFu;
        uint bits = 1u | (scan << 16);
        if (IsExtendedVirtualKey(vk))
            bits |= 1u << 24;
        if (altHeld)
            bits |= 1u << 29;
        if (isKeyUp)
            bits |= (1u << 30) | (1u << 31);

        return (IntPtr)unchecked((nint)(int)bits);
    }

    private static IntPtr PackPointLParam(int x, int y)
    {
        uint lo = (ushort)(short)x;
        uint hi = (ushort)(short)y;
        return (IntPtr)unchecked((nint)(int)(lo | (hi << 16)));
    }

    private static IntPtr PackWheelWParam(uint keyStateMask, short wheelDelta)
    {
        uint raw = (keyStateMask & 0xFFFFu) | ((uint)(ushort)wheelDelta << 16);
        return (IntPtr)unchecked((nint)(int)raw);
    }

    private static bool IsExtendedVirtualKey(ushort vk) =>
        vk is VK_INSERT or VK_DELETE or VK_HOME or VK_END or VK_PRIOR or VK_NEXT
            or VK_LEFT or VK_UP or VK_RIGHT or VK_DOWN or VK_LWIN;

    private static NativeInput CreateMouseInput(int dx, int dy, uint mouseData, uint flags) =>
        new()
        {
            Type = INPUT_MOUSE,
            U = new InputUnion
            {
                Mi = new MouseInput
                {
                    Dx = dx,
                    Dy = dy,
                    MouseData = mouseData,
                    DwFlags = flags,
                    Time = 0,
                    DwExtraInfo = IntPtr.Zero
                }
            }
        };

    private static NativeInput CreateKeyInput(ushort wVk, ushort wScan, uint dwFlags) =>
        new()
        {
            Type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                Ki = new KeybdInput
                {
                    WVk = wVk,
                    WScan = wScan,
                    DwFlags = dwFlags,
                    Time = 0,
                    DwExtraInfo = IntPtr.Zero
                }
            }
        };

    // ==================== GDI / PrintWindow Screen Capture ====================

    [SupportedOSPlatform("windows")]
    private static ScreenCaptureResult CaptureWindowWindows(
        WorkspaceStore store,
        IntPtr hwnd,
        ArtifactRect? highlightRect,
        (int X, int Y)? highlightPoint)
    {
        if (!IsWindow(hwnd))
        {
            throw new WorkspaceNotFoundException(
                "window_not_found",
                $"Window '{M8AutomationFormatters.FormatHwndHex(hwnd.ToInt64())}' was not found.");
        }

        if (!GetWindowRect(hwnd, out NativeRect rect))
        {
            throw new WorkspaceValidationException(
                "capture_failed",
                $"Could not query window bounds for '{M8AutomationFormatters.FormatHwndHex(hwnd.ToInt64())}'.");
        }

        int width = Math.Clamp(rect.Right - rect.Left, 1, 8192);
        int height = Math.Clamp(rect.Bottom - rect.Top, 1, 8192);
        double dpiScale = WindowsUiaBackend.QueryWindowDpiScale(hwnd);
        string title = ReadWindowTitle(hwnd);
        string hwndHex = M8AutomationFormatters.FormatHwndHex(hwnd.ToInt64());

        byte[] bgra = CaptureRegionPixelsBgra32(
            targetWindowForPrint: hwnd,
            srcScreenX: rect.Left,
            srcScreenY: rect.Top,
            width: width,
            height: height);

        bool indicatorActive = highlightRect is not null || highlightPoint is not null;
        if (indicatorActive)
        {
            PngCodec.DrawHighlightOverlayBgra32(bgra, width, height, width * 4, highlightRect, highlightPoint);
        }

        byte[] pngBytes = PngCodec.EncodeBgra32ToPng(bgra, width, height, width * 4);
        var (relPath, sha256) = store.SaveAutomationSnapshotPng(pngBytes, "win");

        return new ScreenCaptureResult(
            PngBytes: pngBytes,
            Sha256: sha256,
            RelativeBlobPath: relPath,
            WidthPx: width,
            HeightPx: height,
            OriginPhysicalX: rect.Left,
            OriginPhysicalY: rect.Top,
            DpiScale: dpiScale,
            ScopeKind: "window",
            TargetHwndHex: hwndHex,
            TargetWindowTitle: title,
            IndicatorActive: indicatorActive);
    }

    [SupportedOSPlatform("windows")]
    private static ScreenCaptureResult CaptureDisplayWindows(
        WorkspaceStore store,
        int displayIndex,
        ArtifactRect? highlightRect,
        (int X, int Y)? highlightPoint)
    {
        var monitors = EnumerateDisplaysWindows();
        if (monitors.Count == 0)
        {
            var (vL, vT, vW, vH) = GetVirtualScreenBoundsWindows();
            monitors.Add(new DisplayMonitorDescriptor(IntPtr.Zero, vL, vT, vW, vH, 1.0, IsPrimary: true));
        }

        if (displayIndex >= monitors.Count)
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                $"Display index {displayIndex} is out of range (available displays: 0..{monitors.Count - 1}).");
        }

        var mon = monitors[displayIndex];
        int width = Math.Clamp(mon.Width, 1, 8192);
        int height = Math.Clamp(mon.Height, 1, 8192);

        byte[] bgra = CaptureRegionPixelsBgra32(
            targetWindowForPrint: IntPtr.Zero,
            srcScreenX: mon.Left,
            srcScreenY: mon.Top,
            width: width,
            height: height);

        bool indicatorActive = highlightRect is not null || highlightPoint is not null;
        if (indicatorActive)
        {
            PngCodec.DrawHighlightOverlayBgra32(bgra, width, height, width * 4, highlightRect, highlightPoint);
        }

        byte[] pngBytes = PngCodec.EncodeBgra32ToPng(bgra, width, height, width * 4);
        var (relPath, sha256) = store.SaveAutomationSnapshotPng(pngBytes, "disp");

        return new ScreenCaptureResult(
            PngBytes: pngBytes,
            Sha256: sha256,
            RelativeBlobPath: relPath,
            WidthPx: width,
            HeightPx: height,
            OriginPhysicalX: mon.Left,
            OriginPhysicalY: mon.Top,
            DpiScale: mon.DpiScale,
            ScopeKind: "display",
            TargetHwndHex: null,
            TargetWindowTitle: $"Display {displayIndex}",
            IndicatorActive: indicatorActive);
    }

    [SupportedOSPlatform("windows")]
    private static byte[] CaptureRegionPixelsBgra32(
        IntPtr targetWindowForPrint,
        int srcScreenX,
        int srcScreenY,
        int width,
        int height)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            throw new WorkspaceValidationException("capture_failed", "GetDC(NULL) failed during screen capture.");

        IntPtr memDc = IntPtr.Zero;
        IntPtr hDib = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;

        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
                throw new WorkspaceValidationException("capture_failed", "CreateCompatibleDC failed during screen capture.");

            var bmi = new BitmapInfoHeader
            {
                BiSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                BiWidth = width,
                BiHeight = -height, // Top-down DIB
                BiPlanes = 1,
                BiBitCount = 32,
                BiCompression = BI_RGB
            };

            hDib = CreateDIBSection(screenDc, ref bmi, DIB_RGB_COLORS, out IntPtr bitsPtr, IntPtr.Zero, 0);
            if (hDib == IntPtr.Zero || bitsPtr == IntPtr.Zero)
                throw new WorkspaceValidationException("capture_failed", "CreateDIBSection failed during screen capture.");

            oldObj = SelectObject(memDc, hDib);

            bool captured = false;
            if (targetWindowForPrint != IntPtr.Zero && !IsIconic(targetWindowForPrint))
            {
                captured = PrintWindow(targetWindowForPrint, memDc, PW_RENDERFULLCONTENT);
            }

            if (!captured)
            {
                _ = BitBlt(memDc, 0, 0, width, height, screenDc, srcScreenX, srcScreenY, SRCCOPY | CAPTUREBLT);
            }

            _ = GdiFlush();

            int totalBytes = checked(width * height * 4);
            byte[] bgra = new byte[totalBytes];
            Marshal.Copy(bitsPtr, bgra, 0, totalBytes);

            // GDI BitBlt / PrintWindow leaves alpha byte as 0 on non-layered surfaces; force opaque 255
            for (int i = 3; i < bgra.Length; i += 4)
            {
                bgra[i] = 255;
            }

            return bgra;
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero)
                _ = SelectObject(memDc, oldObj);
            if (hDib != IntPtr.Zero)
                _ = DeleteObject(hDib);
            if (memDc != IntPtr.Zero)
                _ = DeleteDC(memDc);
            _ = ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    [SupportedOSPlatform("windows")]
    private static List<DisplayMonitorDescriptor> EnumerateDisplaysWindows()
    {
        var list = new List<DisplayMonitorDescriptor>(4);
        _ = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMonitor, IntPtr _, ref NativeRect _, IntPtr _) =>
        {
            var mi = new MonitorInfo { CbSize = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfoW(hMonitor, ref mi))
            {
                double dpiScale = 1.0;
                try
                {
                    if (GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
                    {
                        dpiScale = Math.Round(dpiX / 96.0, 4);
                    }
                }
                catch
                {
                }

                int w = Math.Max(1, mi.RcMonitor.Right - mi.RcMonitor.Left);
                int h = Math.Max(1, mi.RcMonitor.Bottom - mi.RcMonitor.Top);
                bool isPrimary = (mi.DwFlags & MONITORINFOF_PRIMARY) != 0;
                list.Add(new DisplayMonitorDescriptor(hMonitor, mi.RcMonitor.Left, mi.RcMonitor.Top, w, h, dpiScale, isPrimary));
            }

            return true;
        }, IntPtr.Zero);

        list.Sort(static (a, b) =>
        {
            if (a.IsPrimary != b.IsPrimary)
                return a.IsPrimary ? -1 : 1;
            int cmpX = a.Left.CompareTo(b.Left);
            return cmpX != 0 ? cmpX : a.Top.CompareTo(b.Top);
        });

        return list;
    }

    [SupportedOSPlatform("windows")]
    private static string ReadWindowTitle(IntPtr hwnd)
    {
        int len = GetWindowTextLengthW(hwnd);
        if (len <= 0)
            return "";

        char[] buf = new char[Math.Min(len + 2, 1024)];
        int copied = GetWindowTextW(hwnd, buf, buf.Length);
        return copied > 0 ? new string(buf, 0, copied).Trim() : "";
    }

    // ==================== Helper Types & Win32 P/Invoke ====================

    private sealed record DisplayMonitorDescriptor(
        IntPtr Handle,
        int Left,
        int Top,
        int Width,
        int Height,
        double DpiScale,
        bool IsPrimary);

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const int SW_RESTORE = 9;
    private const int ERROR_ACCESS_DENIED = 5;
    private const uint ASFW_ANY = 0xFFFFFFFFu;

    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_CHAR = 0x0102;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_SYSKEYUP = 0x0105;

    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_RBUTTONDBLCLK = 0x0206;
    private const uint WM_MBUTTONDOWN = 0x0207;
    private const uint WM_MBUTTONUP = 0x0208;
    private const uint WM_MBUTTONDBLCLK = 0x0209;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_MOUSEHWHEEL = 0x020E;

    private const uint EM_SETSEL = 0x00B1;
    private const uint WM_CUT = 0x0300;
    private const uint WM_COPY = 0x0301;
    private const uint WM_PASTE = 0x0302;
    private const uint WM_UNDO = 0x0304;

    private const uint MK_LBUTTON = 0x0001;
    private const uint MK_RBUTTON = 0x0002;
    private const uint MK_MBUTTON = 0x0010;

    private const uint CWP_SKIP_ALL = 0x0001 | 0x0002 | 0x0004;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const int GCL_STYLE = -26;
    private const int GWL_EXSTYLE = -20;
    private const nint CS_DBLCLKS = 0x0008;
    private const uint MAPVK_VK_TO_VSC = 0;

    private static readonly IntPtr HWND_TOP = IntPtr.Zero;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const ushort VK_BACK = 0x08;
    private const ushort VK_TAB = 0x09;
    private const ushort VK_RETURN = 0x0D;
    private const ushort VK_SHIFT = 0x10;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_MENU = 0x12;
    private const ushort VK_ESCAPE = 0x1B;
    private const ushort VK_SPACE = 0x20;
    private const ushort VK_PRIOR = 0x21;
    private const ushort VK_NEXT = 0x22;
    private const ushort VK_END = 0x23;
    private const ushort VK_HOME = 0x24;
    private const ushort VK_LEFT = 0x25;
    private const ushort VK_UP = 0x26;
    private const ushort VK_RIGHT = 0x27;
    private const ushort VK_DOWN = 0x28;
    private const ushort VK_INSERT = 0x2D;
    private const ushort VK_DELETE = 0x2E;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_F1 = 0x70;

    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;
    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const uint MONITORINFOF_PRIMARY = 0x00000001;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint CbSize;
        public uint DwTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        public uint Type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mi;
        [FieldOffset(0)] public KeybdInput Ki;
        [FieldOffset(0)] public HardwareInput Hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint DwFlags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort WVk;
        public ushort WScan;
        public uint DwFlags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HardwareInput
    {
        public uint UMsg;
        public ushort WParamL;
        public ushort WParamH;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint BiSize;
        public int BiWidth;
        public int BiHeight;
        public ushort BiPlanes;
        public ushort BiBitCount;
        public uint BiCompression;
        public uint BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public uint BiClrUsed;
        public uint BiClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint CbSize;
        public NativeRect RcMonitor;
        public NativeRect RcWork;
        public uint DwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint CbSize;
        public uint Flags;
        public IntPtr HwndActive;
        public IntPtr HwndFocus;
        public IntPtr HwndCapture;
        public IntPtr HwndMenuOwner;
        public IntPtr HwndMoveSize;
        public IntPtr HwndCaret;
        public NativeRect RcCaret;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref NativeRect lprcMonitor, IntPtr dwData);

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetLastInputInfo(ref LastInputInfo plii);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr ChildWindowFromPointEx(IntPtr hwndParent, NativePoint pt, uint uFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool ScreenToClient(IntPtr hWnd, ref NativePoint lpPoint);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GuiThreadInfo lpgui);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        IntPtr lParam,
        uint fuFlags,
        uint uTimeout,
        out IntPtr lpdwResult);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, [Out] char[] lpClassName, int nMaxCount);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetClassLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetClassLongW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, [Out] char[] lpString, int nMaxCount);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint SendInput(uint cInputs, [In] NativeInput[] pInputs, int cbSize);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("shcore.dll", ExactSpelling = true)]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BitmapInfoHeader pbmi,
        uint usage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint offset);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool BitBlt(
        IntPtr hdc,
        int x,
        int y,
        int cx,
        int cy,
        IntPtr hdcSrc,
        int x1,
        int y1,
        uint rop);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool GdiFlush();
}
