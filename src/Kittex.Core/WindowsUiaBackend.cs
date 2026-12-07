using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Kittex.Core;

public sealed class WindowsUiaBackend : IUiaBackend, IDisposable
{
    // UIA Property IDs (UIAutomationClient.h)
    private const int UIA_BoundingRectanglePropertyId = 30001;
    private const int UIA_ControlTypePropertyId = 30003;
    private const int UIA_NamePropertyId = 30005;
    private const int UIA_IsEnabledPropertyId = 30010;
    private const int UIA_AutomationIdPropertyId = 30011;
    private const int UIA_ClassNamePropertyId = 30012;
    private const int UIA_IsPasswordPropertyId = 30019;
    private const int UIA_NativeWindowHandlePropertyId = 30020;
    private const int UIA_IsOffscreenPropertyId = 30022;

    // UIA Pattern IDs (UIAutomationClient.h)
    private const int UIA_InvokePatternId = 10000;
    private const int UIA_ValuePatternId = 10002;
    private const int UIA_TogglePatternId = 10015;

    // Verified low-slot UIAutomationClient.h vtable indices
    private const int Slot_IUIAutomation_ElementFromHandle = 6;
    private const int Slot_IUIAutomation_GetFocusedElement = 8;
    private const int Slot_IUIAutomation_GetControlViewWalker = 14;

    private const int Slot_ITreeWalker_GetFirstChildElement = 4;
    private const int Slot_ITreeWalker_GetNextSiblingElement = 6;

    private const int Slot_IElement_SetFocus = 3;
    private const int Slot_IElement_GetRuntimeId = 4;
    private const int Slot_IElement_GetCurrentPropertyValue = 10;
    private const int Slot_IElement_GetCurrentPattern = 16;

    private const int Slot_IInvokePattern_Invoke = 3;

    private const int Slot_IValuePattern_SetValue = 3;
    private const int Slot_IValuePattern_GetCurrentValue = 4;

    private const int Slot_ITogglePattern_Toggle = 3;
    private const int Slot_ITogglePattern_GetCurrentToggleState = 4;

    // COM & VARIANT constants
    private const uint COINIT_MULTITHREADED = 0x0;
    private const uint CLSCTX_INPROC_SERVER = 0x1;
    private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);

    private const ushort VT_I4 = 3;
    private const ushort VT_R8 = 5;
    private const ushort VT_BSTR = 8;
    private const ushort VT_BOOL = 11;
    private const ushort VT_ARRAY = 0x2000;

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int WorkerTimeoutMs = 10_000;

    private static readonly Guid ClsidCUIAutomation = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");
    private static readonly Guid IidIUIAutomation = new("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE");

    private static readonly ConcurrentDictionary<long, byte> GlobalAllowedSelfTestWindows = new();

    private static readonly HashSet<string> BlockedSecurityProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "consent",
        "logonui",
        "credwiz",
        "credentialuibroker",
        "lsass",
        "winlogon",
        "csrss",
        "1password",
        "bitwarden",
        "keepass",
        "keepassxc",
        "lastpass",
        "dashlane",
        "roboform",
        "enpass"
    };

    private static readonly HashSet<string> IgnoredHelperWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "IME",
        "MSCTFIME UI",
        "tooltips_class32",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Progman",
        "WorkerW"
    };

    private readonly Lock _workerStartGate = new();
    private readonly Func<long, bool>? _extraAllowedSelfWindowCheck;
    private BlockingCollection<MtaWorkItem>? _workQueue;
    private Thread? _mtaThread;
    private ManualResetEventSlim? _workerReadyEvent;
    private Exception? _workerInitError;
    private int _disposed;

    public WindowsUiaBackend(Func<long, bool>? allowedSelfWindowCheck = null)
    {
        _extraAllowedSelfWindowCheck = allowedSelfWindowCheck;
    }

    public static void RegisterGlobalAllowedSelfTestWindow(nint hwnd)
    {
        if (hwnd != 0)
        {
            GlobalAllowedSelfTestWindows[(long)hwnd] = 1;
        }
    }

    public static void UnregisterGlobalAllowedSelfTestWindow(nint hwnd)
    {
        if (hwnd != 0)
        {
            GlobalAllowedSelfTestWindows.TryRemove((long)hwnd, out _);
        }
    }

    public static bool IsGlobalAllowedSelfTestWindow(long hwnd) =>
        hwnd != 0 && GlobalAllowedSelfTestWindows.ContainsKey(hwnd);

    public static bool IsKittexOwnApplicationProcess(
        int processId,
        string? processName,
        string? executablePath)
    {
        if (processId == Environment.ProcessId)
            return true;

        string normProc = NormalizeProcessStem(processName);
        if (string.Equals(normProc, "kittex", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normProc, "kittex.desktop", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            string exeStem = NormalizeProcessStem(Path.GetFileNameWithoutExtension(executablePath));
            if (string.Equals(exeStem, "kittex", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(exeStem, "kittex.desktop", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsBlockedSecuritySurface(
        string? processName,
        string? executablePath,
        string? className = null,
        string? windowTitle = null)
    {
        string normProc = NormalizeProcessStem(processName);
        if (normProc.Length > 0 && BlockedSecurityProcessNames.Contains(normProc))
            return true;

        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            string exeStem = NormalizeProcessStem(Path.GetFileNameWithoutExtension(executablePath));
            if (exeStem.Length > 0 && BlockedSecurityProcessNames.Contains(exeStem))
                return true;
        }

        if (!string.IsNullOrWhiteSpace(className))
        {
            string cls = className.Trim();
            if (string.Equals(cls, "Credential Dialog Xaml Host", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cls, "AuthUI.DLL: LogonUI Logon Window", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(windowTitle) &&
            windowTitle.Contains("Windows Security", StringComparison.OrdinalIgnoreCase) &&
            (normProc.Equals("credentialuibroker", StringComparison.OrdinalIgnoreCase) ||
             normProc.Equals("consent", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    public IReadOnlyList<UiaWindowSummary> ListTopLevelWindows(bool includeMinimized = false)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!OperatingSystem.IsWindows())
            return [];

        return ListTopLevelWindowsWindows(includeMinimized);
    }

    public UiaWindowSummary? TryGetWindowInfo(long hwnd)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (hwnd == 0 || !OperatingSystem.IsWindows())
            return null;

        return TryGetWindowInfoWindows((IntPtr)hwnd);
    }

    public UiaControlNode InspectWindowTree(long hwnd, int maxDepth = 4, int maxNodes = 120)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (hwnd == 0)
            throw new WorkspaceValidationException("invalid_argument", "Window handle (hwnd) is required.");
        if (!OperatingSystem.IsWindows())
            throw new WorkspaceValidationException("platform_not_supported", "Windows UI Automation is only available on Windows.");

        var info = TryGetWindowInfoWindows((IntPtr)hwnd)
            ?? throw new WorkspaceNotFoundException("window_not_found", $"Window '{M8AutomationFormatters.FormatHwndHex(hwnd)}' was not found.");

        if (IsBlockedSecuritySurface(info.ProcessName, info.ExecutablePath, info.ClassName, info.WindowTitle))
        {
            throw new WorkspaceValidationException(
                "blocked_security_surface",
                $"UI Automation inspection of protected security surface '{info.ProcessName}' is blocked.");
        }

        int clampedDepth = Math.Clamp(maxDepth, 1, 12);
        int clampedNodes = Math.Clamp(maxNodes, 1, 1000);

        return DispatchInspectWindowTreeWindows(hwnd, info, clampedDepth, clampedNodes);
    }

    [SupportedOSPlatform("windows")]
    private UiaControlNode DispatchInspectWindowTreeWindows(long hwnd, UiaWindowSummary info, int clampedDepth, int clampedNodes) =>
        RunOnMtaWorkerWindows((uiaPtr, walkerPtr) =>
            InspectWindowTreeOnMta(uiaPtr, walkerPtr, (IntPtr)hwnd, info, clampedDepth, clampedNodes));

    public UiaActionOutcome ExecuteControlAction(
        long hwnd,
        string action,
        string? automationId,
        string? controlName,
        string? controlType,
        string? valueText)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (hwnd == 0)
            throw new WorkspaceValidationException("invalid_argument", "Window handle (hwnd) is required.");

        string normalizedAction = NormalizeUiaAction(action);
        if (!OperatingSystem.IsWindows())
            throw new WorkspaceValidationException("platform_not_supported", "Windows UI Automation is only available on Windows.");

        var info = TryGetWindowInfoWindows((IntPtr)hwnd)
            ?? throw new WorkspaceNotFoundException("window_not_found", $"Window '{M8AutomationFormatters.FormatHwndHex(hwnd)}' was not found.");

        if (IsKittexOwnApplicationProcess(info.ProcessId, info.ProcessName, info.ExecutablePath) &&
            !(info.ProcessId == Environment.ProcessId && IsSelfWindowAllowed(hwnd)))
        {
            throw new WorkspaceValidationException(
                "blocked_self_control",
                "UI Automation actions targeting Kittex's own windows are blocked to prevent self-approval click-jacking.");
        }

        if (IsBlockedSecuritySurface(info.ProcessName, info.ExecutablePath, info.ClassName, info.WindowTitle))
        {
            throw new WorkspaceValidationException(
                "blocked_security_surface",
                $"UI Automation actions targeting protected security surface '{info.ProcessName}' are blocked.");
        }

        return DispatchExecuteControlActionWindows(hwnd, normalizedAction, automationId, controlName, controlType, valueText);
    }

    [SupportedOSPlatform("windows")]
    private UiaActionOutcome DispatchExecuteControlActionWindows(
        long hwnd,
        string normalizedAction,
        string? automationId,
        string? controlName,
        string? controlType,
        string? valueText) =>
        RunOnMtaWorkerWindows((uiaPtr, walkerPtr) =>
            ExecuteControlActionOnMta(
                uiaPtr,
                walkerPtr,
                (IntPtr)hwnd,
                normalizedAction,
                automationId,
                controlName,
                controlType,
                valueText));

    internal bool IsFocusedControlPasswordInWindow(long hwnd)
    {
        if (hwnd == 0 || Volatile.Read(ref _disposed) != 0 || !OperatingSystem.IsWindows())
            return false;

        try
        {
            return DispatchCheckFocusedPasswordWindows(hwnd);
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private bool DispatchCheckFocusedPasswordWindows(long hwnd) =>
        RunOnMtaWorkerWindows((uiaPtr, _) => CheckFocusedElementIsPasswordOnMta(uiaPtr, (IntPtr)hwnd));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        BlockingCollection<MtaWorkItem>? queue;
        Thread? thread;
        ManualResetEventSlim? readyEvent;

        lock (_workerStartGate)
        {
            queue = _workQueue;
            thread = _mtaThread;
            readyEvent = _workerReadyEvent;
            _workQueue = null;
            _mtaThread = null;
            _workerReadyEvent = null;
        }

        if (queue is not null)
        {
            try { queue.CompleteAdding(); } catch { }
        }

        if (thread is not null && thread.IsAlive && Thread.CurrentThread.ManagedThreadId != thread.ManagedThreadId)
        {
            try { _ = thread.Join(millisecondsTimeout: 1500); } catch { }
        }

        try { queue?.Dispose(); } catch { }
        try { readyEvent?.Dispose(); } catch { }
    }

    private bool IsSelfWindowAllowed(long hwnd) =>
        IsGlobalAllowedSelfTestWindow(hwnd) || (_extraAllowedSelfWindowCheck?.Invoke(hwnd) == true);

    private static string NormalizeUiaAction(string? rawAction)
    {
        if (string.IsNullOrWhiteSpace(rawAction))
            throw new WorkspaceValidationException("invalid_argument", "UIA action is required (invoke, set_value, focus, or toggle).");

        return WorkspaceFormatters.NormalizeToken(rawAction) switch
        {
            "invoke" or "click" or "press" => "invoke",
            "setvalue" or "value" => "set_value",
            "focus" or "setfocus" => "focus",
            "toggle" => "toggle",
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported UIA action '{rawAction}'.")
        };
    }

    private static string NormalizeProcessStem(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return "";

        string trimmed = processName.Trim();
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4]
            : trimmed;
    }

    // ==================== Win32 Window Enumeration ====================

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<UiaWindowSummary> ListTopLevelWindowsWindows(bool includeMinimized)
    {
        IntPtr fgHwnd = (IntPtr)WindowsDesktopAndCaptureBackend.GetEffectiveForegroundWindowHandleWindows();
        var results = new List<UiaWindowSummary>();

        _ = EnumWindows((hwnd, _) =>
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd))
                return true;

            bool isMinimized = IsIconic(hwnd);
            if (isMinimized && !includeMinimized)
                return true;

            string className = ReadWindowClassName(hwnd);
            if (IgnoredHelperWindowClasses.Contains(className))
                return true;

            string title = ReadWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title))
                return true;

            if (!GetWindowRect(hwnd, out NativeRect rect))
                return true;

            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;
            if (!isMinimized && (width <= 0 || height <= 0))
                return true;

            var summary = BuildWindowSummaryCore(hwnd, fgHwnd, title, className, rect);
            if (summary is not null)
            {
                results.Add(summary);
            }

            return true;
        }, IntPtr.Zero);

        return results;
    }

    [SupportedOSPlatform("windows")]
    private static UiaWindowSummary? TryGetWindowInfoWindows(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            return null;

        IntPtr fgHwnd = (IntPtr)WindowsDesktopAndCaptureBackend.GetEffectiveForegroundWindowHandleWindows();
        string title = ReadWindowTitle(hwnd);
        string className = ReadWindowClassName(hwnd);
        _ = GetWindowRect(hwnd, out NativeRect rect);

        return BuildWindowSummaryCore(hwnd, fgHwnd, title, className, rect);
    }

    [SupportedOSPlatform("windows")]
    private static UiaWindowSummary? BuildWindowSummaryCore(
        IntPtr hwnd,
        IntPtr foregroundHwnd,
        string title,
        string className,
        NativeRect rect)
    {
        _ = GetWindowThreadProcessId(hwnd, out uint pidVal);
        int pid = unchecked((int)pidVal);
        var (procName, exePath) = QueryProcessIdentity(pidVal);
        double dpiScale = QueryWindowDpiScale(hwnd);
        long hwndLong = hwnd.ToInt64();

        return new UiaWindowSummary(
            HwndHex: M8AutomationFormatters.FormatHwndHex(hwndLong),
            HwndValue: hwndLong,
            ProcessId: pid,
            ProcessName: procName,
            ExecutablePath: exePath,
            WindowTitle: title,
            ClassName: className,
            Left: rect.Left,
            Top: rect.Top,
            Width: Math.Max(0, rect.Right - rect.Left),
            Height: Math.Max(0, rect.Bottom - rect.Top),
            DpiScale: dpiScale,
            IsForeground: hwnd == foregroundHwnd);
    }

    [SupportedOSPlatform("windows")]
    private static string ReadWindowTitle(IntPtr hwnd)
    {
        int len = GetWindowTextLengthW(hwnd);
        if (len <= 0)
            return "";

        char[] buf = new char[Math.Min(len + 2, 2048)];
        int copied = GetWindowTextW(hwnd, buf, buf.Length);
        return copied > 0 ? new string(buf, 0, copied).Trim() : "";
    }

    [SupportedOSPlatform("windows")]
    private static string ReadWindowClassName(IntPtr hwnd)
    {
        char[] buf = new char[256];
        int copied = GetClassNameW(hwnd, buf, buf.Length);
        return copied > 0 ? new string(buf, 0, copied) : "";
    }

    [SupportedOSPlatform("windows")]
    private static (string ProcessName, string ExecutablePath) QueryProcessIdentity(uint pid)
    {
        if (pid == 0)
            return ("", "");

        string exePath = "";
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, bInheritHandle: false, pid);
        if (hProc != IntPtr.Zero)
        {
            try
            {
                char[] buf = new char[1024];
                uint size = (uint)buf.Length;
                if (QueryFullProcessImageNameW(hProc, 0, buf, ref size) && size > 0)
                {
                    exePath = new string(buf, 0, (int)size);
                }
            }
            finally
            {
                _ = CloseHandle(hProc);
            }
        }

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            string stem = Path.GetFileNameWithoutExtension(exePath);
            return (stem, exePath);
        }

        try
        {
            using var proc = Process.GetProcessById(unchecked((int)pid));
            return (proc.ProcessName ?? "", "");
        }
        catch
        {
            return ("", "");
        }
    }

    [SupportedOSPlatform("windows")]
    internal static double QueryWindowDpiScale(IntPtr hwnd)
    {
        try
        {
            uint dpi = GetDpiForWindow(hwnd);
            if (dpi > 0)
                return Math.Round(dpi / 96.0, 4);
        }
        catch
        {
        }

        return 1.0;
    }

    // ==================== Dedicated MTA UIA Worker Thread ====================

    [SupportedOSPlatform("windows")]
    private T RunOnMtaWorkerWindows<T>(Func<IntPtr, IntPtr, T> callback)
    {
        var queue = EnsureMtaWorkerStartedWindows();
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var item = new MtaWorkItem((uiaPtr, walkerPtr) =>
        {
            try
            {
                T res = callback(uiaPtr, walkerPtr);
                tcs.TrySetResult(res);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        try
        {
            queue.Add(item);
        }
        catch (InvalidOperationException ex)
        {
            throw new ObjectDisposedException(nameof(WindowsUiaBackend), ex);
        }

        if (!tcs.Task.Wait(WorkerTimeoutMs))
        {
            throw new WorkspaceValidationException(
                "uia_timeout",
                $"Windows UI Automation operation timed out after {WorkerTimeoutMs} ms.");
        }

        return (T)tcs.Task.GetAwaiter().GetResult()!;
    }

    [SupportedOSPlatform("windows")]
    private BlockingCollection<MtaWorkItem> EnsureMtaWorkerStartedWindows()
    {
        ManualResetEventSlim readyEvent;
        BlockingCollection<MtaWorkItem> queue;

        lock (_workerStartGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_workQueue is not null && _workerReadyEvent is not null)
            {
                queue = _workQueue;
                readyEvent = _workerReadyEvent;
            }
            else
            {
                queue = new BlockingCollection<MtaWorkItem>(boundedCapacity: 256);
                readyEvent = new ManualResetEventSlim(initialState: false);
                _workerInitError = null;
                _workQueue = queue;
                _workerReadyEvent = readyEvent;

                var thread = new Thread(() => RunMtaLoop(queue, readyEvent))
                {
                    Name = "Kittex-UIA-MTA-Worker",
                    IsBackground = true
                };
                thread.SetApartmentState(ApartmentState.MTA);
                _mtaThread = thread;
                thread.Start();
            }
        }

        if (!readyEvent.Wait(millisecondsTimeout: 5000))
        {
            throw new WorkspaceValidationException("uia_init_failed", "Timed out initializing Windows UI Automation MTA worker.");
        }

        if (_workerInitError is { } initErr)
        {
            throw new WorkspaceValidationException("uia_init_failed", $"Failed to initialize Windows UI Automation: {initErr.Message}", initErr);
        }

        return queue;
    }

    [SupportedOSPlatform("windows")]
    private void RunMtaLoop(BlockingCollection<MtaWorkItem> queue, ManualResetEventSlim readyEvent)
    {
        int coHr = CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
        bool coInitialized = coHr >= 0;
        if (coHr < 0 && coHr != RPC_E_CHANGED_MODE)
        {
            _workerInitError = Marshal.GetExceptionForHR(coHr) ?? new InvalidOperationException($"CoInitializeEx failed (0x{coHr:X8}).");
            readyEvent.Set();
            return;
        }

        IntPtr uiaPtr = IntPtr.Zero;
        IntPtr walkerPtr = IntPtr.Zero;
        try
        {
            Guid clsid = ClsidCUIAutomation;
            Guid iid = IidIUIAutomation;
            int createHr = CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, ref iid, out uiaPtr);
            if (createHr < 0 || uiaPtr == IntPtr.Zero)
            {
                _workerInitError = Marshal.GetExceptionForHR(createHr)
                    ?? new InvalidOperationException($"CoCreateInstance(CUIAutomation) failed (0x{createHr:X8}).");
                readyEvent.Set();
                return;
            }

            var getWalker = GetVtableDelegate<GetControlViewWalkerDelegate>(uiaPtr, Slot_IUIAutomation_GetControlViewWalker);
            int walkerHr = getWalker(uiaPtr, out walkerPtr);
            if (walkerHr < 0 || walkerPtr == IntPtr.Zero)
            {
                _workerInitError = Marshal.GetExceptionForHR(walkerHr)
                    ?? new InvalidOperationException($"IUIAutomation::get_ControlViewWalker failed (0x{walkerHr:X8}).");
                readyEvent.Set();
                return;
            }

            readyEvent.Set();

            foreach (var item in queue.GetConsumingEnumerable())
            {
                item.Execute(uiaPtr, walkerPtr);
            }
        }
        catch (Exception ex)
        {
            _workerInitError ??= ex;
            readyEvent.Set();
        }
        finally
        {
            ReleaseComPtr(walkerPtr);
            ReleaseComPtr(uiaPtr);
            if (coInitialized)
            {
                CoUninitialize();
            }
        }
    }

    // ==================== MTA Tree Inspection & Control Actions ====================

    [SupportedOSPlatform("windows")]
    private static UiaControlNode InspectWindowTreeOnMta(
        IntPtr uiaPtr,
        IntPtr walkerPtr,
        IntPtr hwnd,
        UiaWindowSummary windowInfo,
        int maxDepth,
        int maxNodes)
    {
        var elementFromHandle = GetVtableDelegate<ElementFromHandleDelegate>(uiaPtr, Slot_IUIAutomation_ElementFromHandle);
        int hr = elementFromHandle(uiaPtr, hwnd, out IntPtr rootPtr);
        if (hr < 0 || rootPtr == IntPtr.Zero)
        {
            // Fallback root node from Win32 window summary if UIA provider failed on HWND
            return new UiaControlNode(
                RuntimeOrPathId: $"hwnd:{windowInfo.HwndHex}",
                ControlType: "Window",
                Name: windowInfo.WindowTitle,
                AutomationId: "",
                ClassName: windowInfo.ClassName,
                Left: windowInfo.Left,
                Top: windowInfo.Top,
                Width: windowInfo.Width,
                Height: windowInfo.Height,
                IsEnabled: true,
                IsOffscreen: false,
                IsPassword: false,
                SupportedPatterns: ["Focus"],
                Children: []);
        }

        try
        {
            int remainingNodes = maxNodes;
            return BuildControlNodeRecursive(walkerPtr, rootPtr, "0", 0, maxDepth, ref remainingNodes);
        }
        finally
        {
            ReleaseComPtr(rootPtr);
        }
    }

    [SupportedOSPlatform("windows")]
    private static UiaControlNode BuildControlNodeRecursive(
        IntPtr walkerPtr,
        IntPtr elementPtr,
        string pathId,
        int currentDepth,
        int maxDepth,
        ref int remainingNodes)
    {
        remainingNodes--;

        var meta = ReadElementMetadata(elementPtr, pathId);
        var children = new List<UiaControlNode>();

        if (currentDepth < maxDepth && remainingNodes > 0)
        {
            var getFirstChild = GetVtableDelegate<GetFirstChildElementDelegate>(walkerPtr, Slot_ITreeWalker_GetFirstChildElement);
            var getNextSibling = GetVtableDelegate<GetNextSiblingElementDelegate>(walkerPtr, Slot_ITreeWalker_GetNextSiblingElement);

            int childIndex = 0;
            int hr = getFirstChild(walkerPtr, elementPtr, out IntPtr childPtr);
            while (hr >= 0 && childPtr != IntPtr.Zero && remainingNodes > 0)
            {
                IntPtr nextPtr = IntPtr.Zero;
                try
                {
                    string childPath = $"{pathId}.{childIndex}";
                    children.Add(BuildControlNodeRecursive(walkerPtr, childPtr, childPath, currentDepth + 1, maxDepth, ref remainingNodes));
                    if (remainingNodes > 0)
                    {
                        int nextHr = getNextSibling(walkerPtr, childPtr, out nextPtr);
                        if (nextHr < 0)
                            nextPtr = IntPtr.Zero;
                    }
                }
                finally
                {
                    ReleaseComPtr(childPtr);
                }

                childPtr = nextPtr;
                childIndex++;
            }

            if (childPtr != IntPtr.Zero)
            {
                ReleaseComPtr(childPtr);
            }
        }

        return new UiaControlNode(
            RuntimeOrPathId: meta.RuntimeOrPathId,
            ControlType: meta.ControlType,
            Name: meta.Name,
            AutomationId: meta.AutomationId,
            ClassName: meta.ClassName,
            Left: meta.Left,
            Top: meta.Top,
            Width: meta.Width,
            Height: meta.Height,
            IsEnabled: meta.IsEnabled,
            IsOffscreen: meta.IsOffscreen,
            IsPassword: meta.IsPassword,
            SupportedPatterns: meta.SupportedPatterns,
            Children: children);
    }

    [SupportedOSPlatform("windows")]
    private static UiaActionOutcome ExecuteControlActionOnMta(
        IntPtr uiaPtr,
        IntPtr walkerPtr,
        IntPtr hwnd,
        string normalizedAction,
        string? automationId,
        string? controlName,
        string? controlType,
        string? valueText)
    {
        var elementFromHandle = GetVtableDelegate<ElementFromHandleDelegate>(uiaPtr, Slot_IUIAutomation_ElementFromHandle);
        int hr = elementFromHandle(uiaPtr, hwnd, out IntPtr rootPtr);
        if (hr < 0 || rootPtr == IntPtr.Zero)
        {
            return new UiaActionOutcome(
                Ok: false,
                Action: normalizedAction,
                ControlName: "",
                ControlType: "Window",
                AutomationId: "",
                CurrentValuePreview: null,
                ToggleState: null,
                Bounds: null,
                ErrorCode: "uia_element_unavailable",
                Summary: $"Could not obtain UI Automation element for window 0x{(ulong)hwnd.ToInt64():X}.");
        }

        IntPtr targetPtr = IntPtr.Zero;
        try
        {
            targetPtr = FindTargetElementOnMta(walkerPtr, rootPtr, automationId, controlName, controlType);
            if (targetPtr == IntPtr.Zero)
            {
                return new UiaActionOutcome(
                    Ok: false,
                    Action: normalizedAction,
                    ControlName: controlName ?? "",
                    ControlType: controlType ?? "",
                    AutomationId: automationId ?? "",
                    CurrentValuePreview: null,
                    ToggleState: null,
                    Bounds: null,
                    ErrorCode: "control_not_found",
                    Summary: $"No matching UIA control found (automationId='{automationId}', name='{controlName}', type='{controlType}').");
            }

            var meta = ReadElementMetadata(targetPtr, "0");
            ArtifactRect? bounds = meta.Width > 0 && meta.Height > 0
                ? new ArtifactRect(meta.Left, meta.Top, meta.Width, meta.Height)
                : null;

            if (meta.IsPassword)
            {
                return new UiaActionOutcome(
                    Ok: false,
                    Action: normalizedAction,
                    ControlName: meta.Name,
                    ControlType: meta.ControlType,
                    AutomationId: meta.AutomationId,
                    CurrentValuePreview: "[REDACTED]",
                    ToggleState: null,
                    Bounds: bounds,
                    ErrorCode: "blocked_security_surface",
                    Summary: $"Refusing UIA '{normalizedAction}' on password control '{meta.Name}'.");
            }

            if (!meta.IsEnabled)
            {
                return new UiaActionOutcome(
                    Ok: false,
                    Action: normalizedAction,
                    ControlName: meta.Name,
                    ControlType: meta.ControlType,
                    AutomationId: meta.AutomationId,
                    CurrentValuePreview: null,
                    ToggleState: null,
                    Bounds: bounds,
                    ErrorCode: "control_disabled",
                    Summary: $"Control '{meta.Name}' ({meta.ControlType}) is currently disabled.");
            }

            switch (normalizedAction)
            {
                case "focus":
                {
                    var setFocus = GetVtableDelegate<SetFocusDelegate>(targetPtr, Slot_IElement_SetFocus);
                    int focusHr = setFocus(targetPtr);
                    if (focusHr < 0)
                    {
                        // Best-effort Win32 fallback if native HWND is available
                        int nativeHwnd = ReadIntProperty(targetPtr, UIA_NativeWindowHandlePropertyId, 0);
                        if (nativeHwnd != 0)
                        {
                            _ = SetForegroundWindow((IntPtr)nativeHwnd);
                        }
                        else
                        {
                            return new UiaActionOutcome(
                                Ok: false,
                                Action: normalizedAction,
                                ControlName: meta.Name,
                                ControlType: meta.ControlType,
                                AutomationId: meta.AutomationId,
                                CurrentValuePreview: null,
                                ToggleState: null,
                                Bounds: bounds,
                                ErrorCode: "uia_action_failed",
                                Summary: $"IUIAutomationElement::SetFocus failed (0x{focusHr:X8}).");
                        }
                    }

                    return new UiaActionOutcome(
                        Ok: true,
                        Action: normalizedAction,
                        ControlName: meta.Name,
                        ControlType: meta.ControlType,
                        AutomationId: meta.AutomationId,
                        CurrentValuePreview: null,
                        ToggleState: null,
                        Bounds: bounds,
                        ErrorCode: null,
                        Summary: $"Focused control '{DisplayLabel(meta)}' ({meta.ControlType}).");
                }

                case "invoke":
                {
                    IntPtr invokePtr = QueryPatternPtr(targetPtr, UIA_InvokePatternId);
                    if (invokePtr == IntPtr.Zero)
                    {
                        return new UiaActionOutcome(
                            Ok: false,
                            Action: normalizedAction,
                            ControlName: meta.Name,
                            ControlType: meta.ControlType,
                            AutomationId: meta.AutomationId,
                            CurrentValuePreview: null,
                            ToggleState: null,
                            Bounds: bounds,
                            ErrorCode: "unsupported_pattern",
                            Summary: $"Control '{DisplayLabel(meta)}' ({meta.ControlType}) does not support IUIAutomationInvokePattern.");
                    }

                    try
                    {
                        var invokeFn = GetVtableDelegate<InvokePatternInvokeDelegate>(invokePtr, Slot_IInvokePattern_Invoke);
                        int invHr = invokeFn(invokePtr);
                        if (invHr < 0)
                        {
                            return new UiaActionOutcome(
                                Ok: false,
                                Action: normalizedAction,
                                ControlName: meta.Name,
                                ControlType: meta.ControlType,
                                AutomationId: meta.AutomationId,
                                CurrentValuePreview: null,
                                ToggleState: null,
                                Bounds: bounds,
                                ErrorCode: "uia_action_failed",
                                Summary: $"IUIAutomationInvokePattern::Invoke failed (0x{invHr:X8}).");
                        }

                        return new UiaActionOutcome(
                            Ok: true,
                            Action: normalizedAction,
                            ControlName: meta.Name,
                            ControlType: meta.ControlType,
                            AutomationId: meta.AutomationId,
                            CurrentValuePreview: null,
                            ToggleState: null,
                            Bounds: bounds,
                            ErrorCode: null,
                            Summary: $"Invoked control '{DisplayLabel(meta)}' ({meta.ControlType}).");
                    }
                    finally
                    {
                        ReleaseComPtr(invokePtr);
                    }
                }

                case "set_value":
                {
                    string textToSet = valueText ?? "";
                    IntPtr valuePtr = QueryPatternPtr(targetPtr, UIA_ValuePatternId);
                    if (valuePtr == IntPtr.Zero)
                    {
                        // Win32 WM_SETTEXT fallback for plain Win32 EDIT HWNDs if ValuePattern wasn't exposed
                        int childHwnd = ReadIntProperty(targetPtr, UIA_NativeWindowHandlePropertyId, 0);
                        if (childHwnd != 0 && string.Equals(meta.ControlType, "Edit", StringComparison.OrdinalIgnoreCase))
                        {
                            _ = SendMessageSetTextW((IntPtr)childHwnd, WM_SETTEXT, IntPtr.Zero, textToSet);
                            return new UiaActionOutcome(
                                Ok: true,
                                Action: normalizedAction,
                                ControlName: meta.Name,
                                ControlType: meta.ControlType,
                                AutomationId: meta.AutomationId,
                                CurrentValuePreview: TruncatePreview(textToSet, 120),
                                ToggleState: null,
                                Bounds: bounds,
                                ErrorCode: null,
                                Summary: $"Set value on '{DisplayLabel(meta)}' ({meta.ControlType}).");
                        }

                        return new UiaActionOutcome(
                            Ok: false,
                            Action: normalizedAction,
                            ControlName: meta.Name,
                            ControlType: meta.ControlType,
                            AutomationId: meta.AutomationId,
                            CurrentValuePreview: null,
                            ToggleState: null,
                            Bounds: bounds,
                            ErrorCode: "unsupported_pattern",
                            Summary: $"Control '{DisplayLabel(meta)}' ({meta.ControlType}) does not support IUIAutomationValuePattern.");
                    }

                    try
                    {
                        var setValueFn = GetVtableDelegate<ValuePatternSetValueDelegate>(valuePtr, Slot_IValuePattern_SetValue);
                        IntPtr bstr = Marshal.StringToBSTR(textToSet);
                        int setHr;
                        try
                        {
                            setHr = setValueFn(valuePtr, bstr);
                        }
                        finally
                        {
                            Marshal.FreeBSTR(bstr);
                        }

                        if (setHr < 0)
                        {
                            return new UiaActionOutcome(
                                Ok: false,
                                Action: normalizedAction,
                                ControlName: meta.Name,
                                ControlType: meta.ControlType,
                                AutomationId: meta.AutomationId,
                                CurrentValuePreview: null,
                                ToggleState: null,
                                Bounds: bounds,
                                ErrorCode: "uia_action_failed",
                                Summary: $"IUIAutomationValuePattern::SetValue failed (0x{setHr:X8}).");
                        }

                        string? currentPreview = ReadCurrentValueFromPattern(valuePtr) ?? textToSet;
                        return new UiaActionOutcome(
                            Ok: true,
                            Action: normalizedAction,
                            ControlName: meta.Name,
                            ControlType: meta.ControlType,
                            AutomationId: meta.AutomationId,
                            CurrentValuePreview: TruncatePreview(currentPreview, 120),
                            ToggleState: null,
                            Bounds: bounds,
                            ErrorCode: null,
                            Summary: $"Set value on '{DisplayLabel(meta)}' ({meta.ControlType}).");
                    }
                    finally
                    {
                        ReleaseComPtr(valuePtr);
                    }
                }

                case "toggle":
                {
                    IntPtr togglePtr = QueryPatternPtr(targetPtr, UIA_TogglePatternId);
                    if (togglePtr == IntPtr.Zero)
                    {
                        return new UiaActionOutcome(
                            Ok: false,
                            Action: normalizedAction,
                            ControlName: meta.Name,
                            ControlType: meta.ControlType,
                            AutomationId: meta.AutomationId,
                            CurrentValuePreview: null,
                            ToggleState: null,
                            Bounds: bounds,
                            ErrorCode: "unsupported_pattern",
                            Summary: $"Control '{DisplayLabel(meta)}' ({meta.ControlType}) does not support IUIAutomationTogglePattern.");
                    }

                    try
                    {
                        var toggleFn = GetVtableDelegate<TogglePatternToggleDelegate>(togglePtr, Slot_ITogglePattern_Toggle);
                        int togHr = toggleFn(togglePtr);
                        if (togHr < 0)
                        {
                            return new UiaActionOutcome(
                                Ok: false,
                                Action: normalizedAction,
                                ControlName: meta.Name,
                                ControlType: meta.ControlType,
                                AutomationId: meta.AutomationId,
                                CurrentValuePreview: null,
                                ToggleState: null,
                                Bounds: bounds,
                                ErrorCode: "uia_action_failed",
                                Summary: $"IUIAutomationTogglePattern::Toggle failed (0x{togHr:X8}).");
                        }

                        var getStateFn = GetVtableDelegate<TogglePatternGetCurrentToggleStateDelegate>(
                            togglePtr,
                            Slot_ITogglePattern_GetCurrentToggleState);
                        string stateStr = getStateFn(togglePtr, out int rawState) >= 0
                            ? FormatToggleState(rawState)
                            : "Unknown";

                        return new UiaActionOutcome(
                            Ok: true,
                            Action: normalizedAction,
                            ControlName: meta.Name,
                            ControlType: meta.ControlType,
                            AutomationId: meta.AutomationId,
                            CurrentValuePreview: null,
                            ToggleState: stateStr,
                            Bounds: bounds,
                            ErrorCode: null,
                            Summary: $"Toggled control '{DisplayLabel(meta)}' ({meta.ControlType}) to '{stateStr}'.");
                    }
                    finally
                    {
                        ReleaseComPtr(togglePtr);
                    }
                }

                default:
                    throw new WorkspaceValidationException("invalid_argument", $"Unsupported UIA action '{normalizedAction}'.");
            }
        }
        finally
        {
            ReleaseComPtr(targetPtr);
            ReleaseComPtr(rootPtr);
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool CheckFocusedElementIsPasswordOnMta(IntPtr uiaPtr, IntPtr targetHwnd)
    {
        IntPtr effectiveFg = (IntPtr)WindowsDesktopAndCaptureBackend.GetEffectiveForegroundWindowHandleWindows();
        if (effectiveFg != IntPtr.Zero && effectiveFg != targetHwnd)
            return false;

        var getFocused = GetVtableDelegate<GetFocusedElementDelegate>(uiaPtr, Slot_IUIAutomation_GetFocusedElement);
        int hr = getFocused(uiaPtr, out IntPtr focusedPtr);
        if (hr < 0 || focusedPtr == IntPtr.Zero)
            return false;

        try
        {
            return ReadBoolProperty(focusedPtr, UIA_IsPasswordPropertyId, defaultValue: false);
        }
        finally
        {
            ReleaseComPtr(focusedPtr);
        }
    }

    [SupportedOSPlatform("windows")]
    private static IntPtr FindTargetElementOnMta(
        IntPtr walkerPtr,
        IntPtr rootPtr,
        string? automationId,
        string? controlName,
        string? controlType)
    {
        string? normAutoId = string.IsNullOrWhiteSpace(automationId) ? null : automationId.Trim();
        string? normName = string.IsNullOrWhiteSpace(controlName) ? null : controlName.Trim();
        string? normType = NormalizeControlTypeFilter(controlType);

        if (normAutoId is null && normName is null && normType is null)
        {
            Marshal.AddRef(rootPtr);
            return rootPtr;
        }

        var getFirstChild = GetVtableDelegate<GetFirstChildElementDelegate>(walkerPtr, Slot_ITreeWalker_GetFirstChildElement);
        var getNextSibling = GetVtableDelegate<GetNextSiblingElementDelegate>(walkerPtr, Slot_ITreeWalker_GetNextSiblingElement);

        // Breadth-first search (prefer exact match first, retain first partial-name match as fallback)
        var bfsQueue = new Queue<(IntPtr Ptr, int Depth)>();
        Marshal.AddRef(rootPtr);
        bfsQueue.Enqueue((rootPtr, 0));

        IntPtr fallbackMatch = IntPtr.Zero;
        int visited = 0;

        try
        {
            while (bfsQueue.Count > 0 && visited < 600)
            {
                var (currPtr, depth) = bfsQueue.Dequeue();
                visited++;

                try
                {
                    string elAutoId = ReadStringProperty(currPtr, UIA_AutomationIdPropertyId);
                    string elName = ReadStringProperty(currPtr, UIA_NamePropertyId);
                    string elType = MapControlTypeName(ReadIntProperty(currPtr, UIA_ControlTypePropertyId, 50025));

                    bool typeOk = normType is null || string.Equals(elType, normType, StringComparison.OrdinalIgnoreCase);
                    bool autoExact = normAutoId is null || string.Equals(elAutoId, normAutoId, StringComparison.Ordinal);
                    bool autoCaseInsensitive = normAutoId is null || string.Equals(elAutoId, normAutoId, StringComparison.OrdinalIgnoreCase);
                    bool nameExact = normName is null || string.Equals(elName, normName, StringComparison.OrdinalIgnoreCase);
                    bool nameContains = normName is null || elName.Contains(normName, StringComparison.OrdinalIgnoreCase);

                    if (typeOk && autoExact && nameExact)
                    {
                        Marshal.AddRef(currPtr);
                        ReleaseComPtr(fallbackMatch);
                        return currPtr;
                    }

                    if (fallbackMatch == IntPtr.Zero && typeOk && autoCaseInsensitive && nameContains)
                    {
                        Marshal.AddRef(currPtr);
                        fallbackMatch = currPtr;
                    }

                    if (depth < 10)
                    {
                        int cHr = getFirstChild(walkerPtr, currPtr, out IntPtr childPtr);
                        while (cHr >= 0 && childPtr != IntPtr.Zero)
                        {
                            bfsQueue.Enqueue((childPtr, depth + 1));
                            int nHr = getNextSibling(walkerPtr, childPtr, out IntPtr nextPtr);
                            childPtr = nHr >= 0 ? nextPtr : IntPtr.Zero;
                        }
                    }
                }
                finally
                {
                    ReleaseComPtr(currPtr);
                }
            }

            return fallbackMatch;
        }
        finally
        {
            while (bfsQueue.Count > 0)
            {
                var (queuedPtr, _) = bfsQueue.Dequeue();
                ReleaseComPtr(queuedPtr);
            }
        }
    }

    // ==================== Element Property & Pattern Helpers ====================

    [SupportedOSPlatform("windows")]
    private static ElementMetadata ReadElementMetadata(IntPtr elementPtr, string fallbackPathId)
    {
        string runtimeId = ReadRuntimeIdString(elementPtr) ?? $"path:{fallbackPathId}";
        int controlTypeId = ReadIntProperty(elementPtr, UIA_ControlTypePropertyId, 50025);
        string controlType = MapControlTypeName(controlTypeId);
        string name = ReadStringProperty(elementPtr, UIA_NamePropertyId);
        string automationId = ReadStringProperty(elementPtr, UIA_AutomationIdPropertyId);
        string className = ReadStringProperty(elementPtr, UIA_ClassNamePropertyId);
        bool isEnabled = ReadBoolProperty(elementPtr, UIA_IsEnabledPropertyId, defaultValue: true);
        bool isOffscreen = ReadBoolProperty(elementPtr, UIA_IsOffscreenPropertyId, defaultValue: false);
        bool isPassword = ReadBoolProperty(elementPtr, UIA_IsPasswordPropertyId, defaultValue: false);
        var (left, top, width, height) = ReadBoundingRectProperty(elementPtr);

        var patterns = new List<string>(4);
        if (HasPattern(elementPtr, UIA_InvokePatternId))
            patterns.Add("Invoke");
        if (HasPattern(elementPtr, UIA_ValuePatternId))
            patterns.Add("Value");
        if (HasPattern(elementPtr, UIA_TogglePatternId))
            patterns.Add("Toggle");
        if (isEnabled)
            patterns.Add("Focus");

        return new ElementMetadata(
            RuntimeOrPathId: runtimeId,
            ControlType: controlType,
            Name: name,
            AutomationId: automationId,
            ClassName: className,
            Left: left,
            Top: top,
            Width: width,
            Height: height,
            IsEnabled: isEnabled,
            IsOffscreen: isOffscreen,
            IsPassword: isPassword,
            SupportedPatterns: patterns);
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadRuntimeIdString(IntPtr elementPtr)
    {
        var getRuntimeId = GetVtableDelegate<GetRuntimeIdDelegate>(elementPtr, Slot_IElement_GetRuntimeId);
        int hr = getRuntimeId(elementPtr, out IntPtr psa);
        if (hr < 0 || psa == IntPtr.Zero)
            return null;

        try
        {
            if (SafeArrayGetLBound(psa, 1, out int lbound) < 0 ||
                SafeArrayGetUBound(psa, 1, out int ubound) < 0 ||
                ubound < lbound)
            {
                return null;
            }

            int count = Math.Min(ubound - lbound + 1, 16);
            if (count <= 0 || SafeArrayAccessData(psa, out IntPtr pData) < 0 || pData == IntPtr.Zero)
                return null;

            try
            {
                int[] ids = new int[count];
                Marshal.Copy(pData, ids, 0, count);
                var sb = new StringBuilder("rid:");
                for (int i = 0; i < count; i++)
                {
                    if (i > 0)
                        sb.Append('.');
                    sb.Append(ids[i].ToString(CultureInfo.InvariantCulture));
                }

                return sb.ToString();
            }
            finally
            {
                _ = SafeArrayUnaccessData(psa);
            }
        }
        finally
        {
            _ = SafeArrayDestroy(psa);
        }
    }

    [SupportedOSPlatform("windows")]
    private static string ReadStringProperty(IntPtr elementPtr, int propertyId)
    {
        var getProp = GetVtableDelegate<GetCurrentPropertyValueDelegate>(elementPtr, Slot_IElement_GetCurrentPropertyValue);
        ComVariant v = default;
        try
        {
            int hr = getProp(elementPtr, propertyId, ref v);
            if (hr >= 0 && v.Vt == VT_BSTR && v.Data1 != IntPtr.Zero)
            {
                return Marshal.PtrToStringBSTR(v.Data1) ?? "";
            }

            return "";
        }
        finally
        {
            _ = VariantClear(ref v);
        }
    }

    [SupportedOSPlatform("windows")]
    private static int ReadIntProperty(IntPtr elementPtr, int propertyId, int defaultValue)
    {
        var getProp = GetVtableDelegate<GetCurrentPropertyValueDelegate>(elementPtr, Slot_IElement_GetCurrentPropertyValue);
        ComVariant v = default;
        try
        {
            int hr = getProp(elementPtr, propertyId, ref v);
            if (hr >= 0 && v.Vt == VT_I4)
            {
                return unchecked((int)v.Data1.ToInt64());
            }

            return defaultValue;
        }
        finally
        {
            _ = VariantClear(ref v);
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool ReadBoolProperty(IntPtr elementPtr, int propertyId, bool defaultValue)
    {
        var getProp = GetVtableDelegate<GetCurrentPropertyValueDelegate>(elementPtr, Slot_IElement_GetCurrentPropertyValue);
        ComVariant v = default;
        try
        {
            int hr = getProp(elementPtr, propertyId, ref v);
            if (hr >= 0 && v.Vt == VT_BOOL)
            {
                short boolVal = unchecked((short)v.Data1.ToInt64());
                return boolVal != 0;
            }

            return defaultValue;
        }
        finally
        {
            _ = VariantClear(ref v);
        }
    }

    [SupportedOSPlatform("windows")]
    private static (int Left, int Top, int Width, int Height) ReadBoundingRectProperty(IntPtr elementPtr)
    {
        var getProp = GetVtableDelegate<GetCurrentPropertyValueDelegate>(elementPtr, Slot_IElement_GetCurrentPropertyValue);
        ComVariant v = default;
        try
        {
            int hr = getProp(elementPtr, UIA_BoundingRectanglePropertyId, ref v);
            if (hr < 0 || v.Vt != (VT_ARRAY | VT_R8) || v.Data1 == IntPtr.Zero)
                return (0, 0, 0, 0);

            IntPtr psa = v.Data1;
            if (SafeArrayGetLBound(psa, 1, out int lbound) < 0 ||
                SafeArrayGetUBound(psa, 1, out int ubound) < 0 ||
                ubound - lbound + 1 < 4)
            {
                return (0, 0, 0, 0);
            }

            if (SafeArrayAccessData(psa, out IntPtr pData) < 0 || pData == IntPtr.Zero)
                return (0, 0, 0, 0);

            try
            {
                double[] coords = new double[4];
                Marshal.Copy(pData, coords, 0, 4);
                if (!double.IsFinite(coords[0]) || !double.IsFinite(coords[1]) ||
                    !double.IsFinite(coords[2]) || !double.IsFinite(coords[3]))
                {
                    return (0, 0, 0, 0);
                }

                return (
                    (int)Math.Round(coords[0]),
                    (int)Math.Round(coords[1]),
                    Math.Max(0, (int)Math.Round(coords[2])),
                    Math.Max(0, (int)Math.Round(coords[3])));
            }
            finally
            {
                _ = SafeArrayUnaccessData(psa);
            }
        }
        finally
        {
            _ = VariantClear(ref v);
        }
    }

    [SupportedOSPlatform("windows")]
    private static IntPtr QueryPatternPtr(IntPtr elementPtr, int patternId)
    {
        var getPattern = GetVtableDelegate<GetCurrentPatternDelegate>(elementPtr, Slot_IElement_GetCurrentPattern);
        int hr = getPattern(elementPtr, patternId, out IntPtr patternPtr);
        return hr >= 0 ? patternPtr : IntPtr.Zero;
    }

    [SupportedOSPlatform("windows")]
    private static bool HasPattern(IntPtr elementPtr, int patternId)
    {
        IntPtr ptr = QueryPatternPtr(elementPtr, patternId);
        if (ptr == IntPtr.Zero)
            return false;

        ReleaseComPtr(ptr);
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadCurrentValueFromPattern(IntPtr valuePatternPtr)
    {
        var getValFn = GetVtableDelegate<ValuePatternGetCurrentValueDelegate>(
            valuePatternPtr,
            Slot_IValuePattern_GetCurrentValue);
        int hr = getValFn(valuePatternPtr, out IntPtr bstr);
        if (hr < 0 || bstr == IntPtr.Zero)
            return null;

        try
        {
            return Marshal.PtrToStringBSTR(bstr);
        }
        finally
        {
            Marshal.FreeBSTR(bstr);
        }
    }

    [SupportedOSPlatform("windows")]
    private static TDelegate GetVtableDelegate<TDelegate>(IntPtr comPtr, int slot)
        where TDelegate : Delegate
    {
        IntPtr vtbl = Marshal.ReadIntPtr(comPtr);
        IntPtr fnPtr = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(fnPtr);
    }

    [SupportedOSPlatform("windows")]
    private static void ReleaseComPtr(IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
        {
            try { _ = Marshal.Release(ptr); } catch { }
        }
    }

    private static string? NormalizeControlTypeFilter(string? rawType)
    {
        if (string.IsNullOrWhiteSpace(rawType))
            return null;

        string trimmed = rawType.Trim();
        if (trimmed.StartsWith("ControlType.", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["ControlType.".Length..];
        else if (trimmed.StartsWith("UIA_", StringComparison.OrdinalIgnoreCase) && trimmed.EndsWith("ControlTypeId", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[4..^"ControlTypeId".Length];

        return trimmed;
    }

    private static string MapControlTypeName(int controlTypeId) => controlTypeId switch
    {
        50000 => "Button",
        50001 => "Calendar",
        50002 => "CheckBox",
        50003 => "ComboBox",
        50004 => "Edit",
        50005 => "Hyperlink",
        50006 => "Image",
        50007 => "ListItem",
        50008 => "List",
        50009 => "Menu",
        50010 => "MenuBar",
        50011 => "MenuItem",
        50012 => "ProgressBar",
        50013 => "RadioButton",
        50014 => "ScrollBar",
        50015 => "Slider",
        50016 => "Spinner",
        50017 => "StatusBar",
        50018 => "Tab",
        50019 => "TabItem",
        50020 => "Text",
        50021 => "ToolBar",
        50022 => "ToolTip",
        50023 => "Tree",
        50024 => "TreeItem",
        50025 => "Custom",
        50026 => "Group",
        50027 => "Thumb",
        50028 => "DataGrid",
        50029 => "DataItem",
        50030 => "Document",
        50031 => "SplitButton",
        50032 => "Window",
        50033 => "Pane",
        50034 => "Header",
        50035 => "HeaderItem",
        50036 => "Table",
        50037 => "TitleBar",
        50038 => "Separator",
        50039 => "SemanticZoom",
        50040 => "AppBar",
        _ => $"Control_{controlTypeId.ToString(CultureInfo.InvariantCulture)}"
    };

    private static string FormatToggleState(int rawState) => rawState switch
    {
        0 => "Off",
        1 => "On",
        2 => "Indeterminate",
        _ => "Unknown"
    };

    private static string DisplayLabel(ElementMetadata meta) =>
        !string.IsNullOrWhiteSpace(meta.Name)
            ? meta.Name
            : (!string.IsNullOrWhiteSpace(meta.AutomationId) ? meta.AutomationId : meta.ControlType);

    private static string TruncatePreview(string text, int maxChars) =>
        text.Length <= maxChars ? text : string.Concat(text.AsSpan(0, maxChars), "…");

    // ==================== Helper Types & Native Interop ====================

    private sealed class MtaWorkItem(Action<IntPtr, IntPtr> callback)
    {
        public void Execute(IntPtr uiaPtr, IntPtr walkerPtr) => callback(uiaPtr, walkerPtr);
    }

    private sealed record ElementMetadata(
        string RuntimeOrPathId,
        string ControlType,
        string Name,
        string AutomationId,
        string ClassName,
        int Left,
        int Top,
        int Width,
        int Height,
        bool IsEnabled,
        bool IsOffscreen,
        bool IsPassword,
        IReadOnlyList<string> SupportedPatterns);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    // Blittable 16-byte (x86) / 24-byte (x64) OAIDL VARIANT
    [StructLayout(LayoutKind.Sequential)]
    private struct ComVariant
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public IntPtr Data1;
        public IntPtr Data2;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ElementFromHandleDelegate(IntPtr thisPtr, IntPtr hwnd, out IntPtr element);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetFocusedElementDelegate(IntPtr thisPtr, out IntPtr element);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetControlViewWalkerDelegate(IntPtr thisPtr, out IntPtr walker);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetFirstChildElementDelegate(IntPtr thisPtr, IntPtr element, out IntPtr firstChild);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetNextSiblingElementDelegate(IntPtr thisPtr, IntPtr element, out IntPtr nextSibling);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetFocusDelegate(IntPtr thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetRuntimeIdDelegate(IntPtr thisPtr, out IntPtr runtimeIdSafeArray);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetCurrentPropertyValueDelegate(IntPtr thisPtr, int propertyId, ref ComVariant retVal);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetCurrentPatternDelegate(IntPtr thisPtr, int patternId, out IntPtr patternObject);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int InvokePatternInvokeDelegate(IntPtr thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ValuePatternSetValueDelegate(IntPtr thisPtr, IntPtr bstrVal);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ValuePatternGetCurrentValueDelegate(IntPtr thisPtr, out IntPtr bstrRetVal);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int TogglePatternToggleDelegate(IntPtr thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int TogglePatternGetCurrentToggleStateDelegate(IntPtr thisPtr, out int retVal);

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    private const uint WM_SETTEXT = 0x000C;

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, [Out] char[] lpString, int nMaxCount);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, [Out] char[] lpClassName, int nMaxCount);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageSetTextW(IntPtr hWnd, uint msg, IntPtr wParam, string lParam);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out IntPtr ppv);

    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int VariantClear(ref ComVariant pvarg);

    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int SafeArrayGetLBound(IntPtr psa, uint nDim, out int plLbound);

    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int SafeArrayGetUBound(IntPtr psa, uint nDim, out int plUbound);

    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int SafeArrayAccessData(IntPtr psa, out IntPtr ppvData);

    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int SafeArrayUnaccessData(IntPtr psa);

    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int SafeArrayDestroy(IntPtr psa);
}
