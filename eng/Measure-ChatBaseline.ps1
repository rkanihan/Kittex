<#
.SYNOPSIS
Measures Kittex chat readiness and idle resource use on the current Windows machine.

.DESCRIPTION
Use an interactive Windows desktop with Windows PowerShell 5.1 or PowerShell 7+.
By default, give each measurement a fresh empty app profile (or pass -WarmStart
to prime a single profile once before measuring warm launches). OS caches are
neither controlled nor verified unless noted. The startup value is the elapsed
time from immediately before launching the app to UI Automation observing the
visible, enabled, keyboard-focusable Message field. It includes UI Automation
and polling latency.

By default, sample idle resources once, following the first launch. The process
tree is sampled at both ends of the idle CPU window. Both start and end private
bytes are reported. CPU is a percentage of all logical processors. Processes
that start and exit between snapshots can go uncounted, and a change in the
observed process tree invalidates the CPU comparison.

.EXAMPLE
./eng/Measure-ChatBaseline.ps1 -BinaryPath ./src/Kittex.Desktop/bin/Release/net10.0/Kittex.exe

.EXAMPLE
./eng/Measure-ChatBaseline.ps1 -BinaryPath ./src/Kittex.Desktop/bin/Release/net10.0/Kittex.exe `
    -LaunchCount 30 -WarmStart -SkipIdle -MachineLabel 'Reference laptop' -BuildLabel 'Release win-x64'
#>
#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $BinaryPath,
    [ValidateRange(1, 200)] [int] $LaunchCount = 1,
    [ValidateRange(1, 120)] [int] $ReadyTimeoutSeconds = 20,
    [ValidateRange(0, 600)] [int] $IdleSettleSeconds = 60,
    [ValidateRange(1, 600)] [int] $IdleSampleSeconds = 60,
    [switch] $SkipIdle,
    [switch] $WarmStart,
    [string] $ScratchRoot = '',
    [string] $MachineLabel = 'Current Windows machine',
    [string] $BuildLabel = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$isWindowsPlatform = ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT)
if (-not $isWindowsPlatform -or -not [Environment]::UserInteractive) {
    throw 'Run this benchmark from an interactive Windows desktop.'
}

$binary = Get-Item -LiteralPath $BinaryPath
if ($binary -isnot [IO.FileInfo] -or $binary.Extension -ine '.exe') {
    throw 'Provide the explicit path to the published Kittex executable.'
}

$repoDotnetDir = Join-Path (Split-Path -Parent $PSScriptRoot) '.dotnet'
$effectiveDotnetRoot = if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ROOT) -and (Test-Path -LiteralPath $env:DOTNET_ROOT)) {
    [IO.Path]::GetFullPath($env:DOTNET_ROOT)
}
elseif (Test-Path -LiteralPath (Join-Path $repoDotnetDir 'dotnet.exe')) {
    [IO.Path]::GetFullPath($repoDotnetDir)
}
else {
    $null
}

function Set-DotnetEnvironmentOnStartInfo($psi) {
    if ($null -ne $effectiveDotnetRoot) {
        $psi.EnvironmentVariables['DOTNET_ROOT'] = $effectiveDotnetRoot
        $psi.EnvironmentVariables['DOTNET_MULTILEVEL_LOOKUP'] = '0'
        $psi.EnvironmentVariables['DOTNET_NOLOGO'] = '1'
        $curPath = [string]$psi.EnvironmentVariables['PATH']
        if ($curPath -notlike "*$effectiveDotnetRoot*") {
            $psi.EnvironmentVariables['PATH'] = "$effectiveDotnetRoot;$curPath"
        }
    }
}

if (-not ('KittexBaseline.NativeUiaProbe' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;

namespace KittexBaseline
{
    public sealed class NativeUiaProbe : IDisposable
    {
        private const int UIA_ControlTypePropertyId = 30003;
        private const int UIA_NamePropertyId = 30005;
        private const int UIA_IsKeyboardFocusablePropertyId = 30009;
        private const int UIA_IsEnabledPropertyId = 30010;
        private const int UIA_IsOffscreenPropertyId = 30022;
        private const int UIA_EditControlTypeId = 50004;

        private const int Slot_ElementFromHandle = 6;
        private const int Slot_GetControlViewWalker = 14;
        private const int Slot_GetFirstChildElement = 4;
        private const int Slot_GetNextSiblingElement = 6;
        private const int Slot_GetCurrentPropertyValue = 10;

        private const ushort VT_I4 = 3;
        private const ushort VT_BSTR = 8;
        private const ushort VT_BOOL = 11;

        private static readonly Guid ClsidCUIAutomation = new Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E");
        private static readonly Guid IidIUIAutomation = new Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE");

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
        private delegate int GetControlViewWalkerDelegate(IntPtr thisPtr, out IntPtr walker);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetChildOrSiblingDelegate(IntPtr thisPtr, IntPtr element, out IntPtr result);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetCurrentPropertyValueDelegate(IntPtr thisPtr, int propertyId, ref ComVariant retVal);

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern void CoUninitialize();

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);

        [DllImport("oleaut32.dll", ExactSpelling = true)]
        private static extern int VariantClear(ref ComVariant pvarg);

        private sealed class ProbeRequest
        {
            public IntPtr Hwnd;
            public bool Result;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        }

        private readonly BlockingCollection<ProbeRequest> _queue = new BlockingCollection<ProbeRequest>(64);
        private readonly ManualResetEventSlim _ready = new ManualResetEventSlim(false);
        private readonly Thread _mtaThread;
        private Exception _initError;
        private bool _disposed;

        public NativeUiaProbe()
        {
            _mtaThread = new Thread(MtaWorkerLoop)
            {
                IsBackground = true,
                Name = "KittexBaseline-UIA-MTA"
            };
            _mtaThread.SetApartmentState(ApartmentState.MTA);
            _mtaThread.Start();
            if (!_ready.Wait(5000))
                throw new TimeoutException("Timed out initializing native Windows UI Automation MTA probe.");
            if (_initError != null)
                throw new InvalidOperationException("Failed to initialize native Windows UI Automation.", _initError);
        }

        public bool IsMessageComposerReady(IntPtr hwnd)
        {
            if (_disposed || hwnd == IntPtr.Zero)
                return false;

            var req = new ProbeRequest { Hwnd = hwnd };
            _queue.Add(req);
            try
            {
                if (!req.Done.Wait(3000))
                    return false;
                return req.Result;
            }
            finally
            {
                req.Done.Dispose();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _queue.CompleteAdding();
            _mtaThread.Join(2000);
            _queue.Dispose();
            _ready.Dispose();
        }

        private void MtaWorkerLoop()
        {
            int coHr = CoInitializeEx(IntPtr.Zero, 0u);
            bool coInit = coHr >= 0;
            IntPtr uia = IntPtr.Zero;
            IntPtr walker = IntPtr.Zero;
            try
            {
                Guid clsid = ClsidCUIAutomation;
                Guid iid = IidIUIAutomation;
                int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1u, ref iid, out uia);
                if (hr < 0 || uia == IntPtr.Zero)
                {
                    _initError = Marshal.GetExceptionForHR(hr);
                    _ready.Set();
                    return;
                }

                var getWalker = GetMethod<GetControlViewWalkerDelegate>(uia, Slot_GetControlViewWalker);
                int whr = getWalker(uia, out walker);
                if (whr < 0 || walker == IntPtr.Zero)
                {
                    _initError = Marshal.GetExceptionForHR(whr);
                    _ready.Set();
                    return;
                }

                var elemFromHwnd = GetMethod<ElementFromHandleDelegate>(uia, Slot_ElementFromHandle);
                var firstChild = GetMethod<GetChildOrSiblingDelegate>(walker, Slot_GetFirstChildElement);
                var nextSibling = GetMethod<GetChildOrSiblingDelegate>(walker, Slot_GetNextSiblingElement);

                _ready.Set();

                foreach (var req in _queue.GetConsumingEnumerable())
                {
                    try
                    {
                        IntPtr root;
                        if (elemFromHwnd(uia, req.Hwnd, out root) >= 0 && root != IntPtr.Zero)
                        {
                            try
                            {
                                int budget = 400;
                                req.Result = SearchReadyComposer(walker, firstChild, nextSibling, root, 0, ref budget);
                            }
                            finally
                            {
                                Marshal.Release(root);
                            }
                        }
                    }
                    catch
                    {
                        req.Result = false;
                    }
                    finally
                    {
                        req.Done.Set();
                    }
                }
            }
            catch (Exception ex)
            {
                _initError = ex;
                _ready.Set();
            }
            finally
            {
                if (walker != IntPtr.Zero) Marshal.Release(walker);
                if (uia != IntPtr.Zero) Marshal.Release(uia);
                if (coInit) CoUninitialize();
            }
        }

        private static bool SearchReadyComposer(
            IntPtr walker,
            GetChildOrSiblingDelegate firstChild,
            GetChildOrSiblingDelegate nextSibling,
            IntPtr elem,
            int depth,
            ref int budget)
        {
            if (elem == IntPtr.Zero || budget <= 0 || depth > 12)
                return false;
            budget--;

            var getProp = GetMethod<GetCurrentPropertyValueDelegate>(elem, Slot_GetCurrentPropertyValue);
            if (GetIntProperty(elem, getProp, UIA_ControlTypePropertyId) == UIA_EditControlTypeId)
            {
                string name = GetStringProperty(elem, getProp, UIA_NamePropertyId);
                if (string.Equals(name, "Message", StringComparison.Ordinal) &&
                    GetBoolProperty(elem, getProp, UIA_IsEnabledPropertyId) &&
                    GetBoolProperty(elem, getProp, UIA_IsKeyboardFocusablePropertyId) &&
                    !GetBoolProperty(elem, getProp, UIA_IsOffscreenPropertyId))
                {
                    return true;
                }
            }

            IntPtr child;
            if (firstChild(walker, elem, out child) >= 0 && child != IntPtr.Zero)
            {
                IntPtr cur = child;
                while (cur != IntPtr.Zero && budget > 0)
                {
                    IntPtr sib = IntPtr.Zero;
                    try
                    {
                        if (SearchReadyComposer(walker, firstChild, nextSibling, cur, depth + 1, ref budget))
                            return true;
                        if (nextSibling(walker, cur, out sib) < 0)
                            sib = IntPtr.Zero;
                    }
                    finally
                    {
                        Marshal.Release(cur);
                    }
                    cur = sib;
                }
            }
            return false;
        }

        private static int GetIntProperty(IntPtr elem, GetCurrentPropertyValueDelegate getProp, int propId)
        {
            var v = new ComVariant();
            try
            {
                if (getProp(elem, propId, ref v) >= 0 && v.Vt == VT_I4)
                    return unchecked((int)v.Data1.ToInt64());
                return 0;
            }
            finally
            {
                VariantClear(ref v);
            }
        }

        private static bool GetBoolProperty(IntPtr elem, GetCurrentPropertyValueDelegate getProp, int propId)
        {
            var v = new ComVariant();
            try
            {
                if (getProp(elem, propId, ref v) >= 0 && v.Vt == VT_BOOL)
                    return (short)(v.Data1.ToInt64() & 0xFFFF) != 0;
                return false;
            }
            finally
            {
                VariantClear(ref v);
            }
        }

        private static string GetStringProperty(IntPtr elem, GetCurrentPropertyValueDelegate getProp, int propId)
        {
            var v = new ComVariant();
            try
            {
                if (getProp(elem, propId, ref v) >= 0 && v.Vt == VT_BSTR && v.Data1 != IntPtr.Zero)
                    return Marshal.PtrToStringBSTR(v.Data1) ?? string.Empty;
                return string.Empty;
            }
            finally
            {
                VariantClear(ref v);
            }
        }

        private static T GetMethod<T>(IntPtr comObj, int slot) where T : class
        {
            IntPtr vtable = Marshal.ReadIntPtr(comObj);
            IntPtr fnPtr = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer(fnPtr, typeof(T)) as T;
        }
    }
}
"@
}

function Wait-ChatComposer($app, $launchClock, $uiaProbe) {
    while ($launchClock.Elapsed.TotalSeconds -lt $ReadyTimeoutSeconds) {
        $app.Refresh()
        if ($app.HasExited) {
            throw "Kittex exited before exposing the chat composer (exit code $($app.ExitCode))."
        }

        $windowHandle = $app.MainWindowHandle
        if ($windowHandle -ne [IntPtr]::Zero) {
            if ($uiaProbe.IsMessageComposerReady($windowHandle)) {
                return $launchClock.Elapsed.TotalMilliseconds
            }
        }

        Start-Sleep -Milliseconds 12
    }

    throw "The composer was not observed ready within $ReadyTimeoutSeconds seconds. Check that Kittex can open on the current desktop."
}

function Stop-AppProcessTree($app) {
    if ($null -eq $app) {
        return
    }
    try {
        $app.Refresh()
        if (-not $app.HasExited) {
            $closedCleanly = $false
            try {
                if ($app.CloseMainWindow()) {
                    $closedCleanly = $app.WaitForExit(3000)
                }
            }
            catch {
                $closedCleanly = $false
            }

            if (-not $closedCleanly -and -not $app.HasExited) {
                $killPsi = New-Object Diagnostics.ProcessStartInfo('taskkill.exe', "/PID $($app.Id) /T /F")
                $killPsi.UseShellExecute = $false
                $killPsi.CreateNoWindow = $true
                $killPsi.RedirectStandardOutput = $true
                $killPsi.RedirectStandardError = $true
                $killProc = [Diagnostics.Process]::Start($killPsi)
                if ($null -ne $killProc) {
                    try {
                        [void]$killProc.WaitForExit(5000)
                    }
                    finally {
                        $killProc.Dispose()
                    }
                }
                if (-not $app.HasExited) {
                    try { $app.Kill() } catch { }
                }
                [void]$app.WaitForExit(3000)
            }
        }
    }
    finally {
        $app.Dispose()
    }
}

function Get-ProcessTreeSample([int] $rootProcessId) {
    $processes = @(Get-CimInstance Win32_Process -Property ProcessId, ParentProcessId, CreationDate)
    $root = $processes | Where-Object { [int]$_.ProcessId -eq $rootProcessId } | Select-Object -First 1
    if ($null -eq $root) {
        throw 'Kittex exited before the idle sample completed.'
    }

    $childrenByParent = @{}
    foreach ($proc in $processes) {
        $parentKey = [string]$proc.ParentProcessId
        if (-not $childrenByParent.ContainsKey($parentKey)) {
            $childrenByParent[$parentKey] = New-Object 'Collections.Generic.List[object]'
        }
        $childrenByParent[$parentKey].Add($proc)
    }

    $pending = New-Object 'Collections.Generic.Queue[object]'
    $pending.Enqueue($root)
    $visitedPids = New-Object 'Collections.Generic.HashSet[int]'
    [void]$visitedPids.Add([int]$root.ProcessId)
    $privateBytes = 0L
    $cpuSeconds = @{}
    $started = [Diagnostics.Stopwatch]::GetTimestamp()
    while ($pending.Count -gt 0) {
        $entry = $pending.Dequeue()
        $entryPid = [int]$entry.ProcessId
        $appProcess = $null
        try {
            $appProcess = [Diagnostics.Process]::GetProcessById($entryPid)
            $privateBytes += $appProcess.PrivateMemorySize64
            $creationTicks = if ($null -ne $entry.CreationDate) { ([datetime]$entry.CreationDate).Ticks } else { 0L }
            $cpuSeconds["$entryPid/$creationTicks"] = $appProcess.TotalProcessorTime.TotalSeconds
        }
        catch [ArgumentException] {
            if ($entryPid -eq $rootProcessId) {
                throw 'Kittex exited before the idle sample completed.'
            }
            continue
        }
        finally {
            if ($null -ne $appProcess) {
                $appProcess.Dispose()
            }
        }

        $pidKey = [string]$entry.ProcessId
        if ($childrenByParent.ContainsKey($pidKey)) {
            foreach ($child in $childrenByParent[$pidKey]) {
                $childPid = [int]$child.ProcessId
                if ($childPid -ne $entryPid -and
                    ($null -eq $child.CreationDate -or $null -eq $entry.CreationDate -or $child.CreationDate -ge $entry.CreationDate) -and
                    $visitedPids.Add($childPid)) {
                    $pending.Enqueue($child)
                }
            }
        }
    }

    $finished = [Diagnostics.Stopwatch]::GetTimestamp()
    [pscustomobject]@{
        PrivateBytes = $privateBytes
        CpuSeconds = $cpuSeconds
        Timestamp = $started + [long](($finished - $started) / 2)
    }
}

function Measure-IdleResources($app, $logicalProcessors) {
    if ($IdleSettleSeconds -gt 0) {
        Start-Sleep -Seconds $IdleSettleSeconds
    }
    $first = Get-ProcessTreeSample $app.Id
    Start-Sleep -Seconds $IdleSampleSeconds
    $last = Get-ProcessTreeSample $app.Id
    $seconds = ($last.Timestamp - $first.Timestamp) / [double][Diagnostics.Stopwatch]::Frequency

    $cpuPercent = $null
    $changed = [bool](Compare-Object @($first.CpuSeconds.Keys) @($last.CpuSeconds.Keys))
    if (-not $changed -and $seconds -gt 0) {
        $cpuTotalSeconds = 0.0
        foreach ($id in $first.CpuSeconds.Keys) {
            $cpuTotalSeconds += ([double]$last.CpuSeconds[$id] - [double]$first.CpuSeconds[$id])
        }
        $cpuPercent = [Math]::Round(100.0 * $cpuTotalSeconds / $seconds / $logicalProcessors, 3)
    }

    [pscustomobject]@{
        Profile = if ($WarmStart) { 'Warm chat profile' } else { 'Empty chat profile' }
        SettleSeconds = $IdleSettleSeconds
        CpuSampleSeconds = [Math]::Round($seconds, 3)
        ProcessCountAtStart = $first.CpuSeconds.Count
        ProcessCountAtEnd = $last.CpuSeconds.Count
        PrivateBytesAtStart = $first.PrivateBytes
        PrivateMiBAtStart = [Math]::Round($first.PrivateBytes / 1MB, 2)
        PrivateBytesAtEnd = $last.PrivateBytes
        PrivateMiBAtEnd = [Math]::Round($last.PrivateBytes / 1MB, 2)
        PercentOfMachineCpu = $cpuPercent
        CpuSampling = if ($changed) { 'Process tree changed between snapshots' } else { 'Endpoint snapshots of matching process tree' }
    }
}

$startedAt = [DateTime]::UtcNow
$device = Get-CimInstance Win32_ComputerSystem
$logicalProcessors = [int]$device.NumberOfLogicalProcessors
if ($logicalProcessors -lt 1) {
    throw 'Could not determine the machine logical processor count.'
}

$resolvedScratchParent = if ([string]::IsNullOrWhiteSpace($ScratchRoot)) {
    [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
}
else {
    [IO.Path]::GetFullPath($ScratchRoot)
}
if (-not [IO.Directory]::Exists($resolvedScratchParent)) {
    [void][IO.Directory]::CreateDirectory($resolvedScratchParent)
}

$profileRootPath = Join-Path $resolvedScratchParent ("kittex-baseline-" + [Guid]::NewGuid().ToString('N'))
$profileRoot = [IO.Directory]::CreateDirectory($profileRootPath)
$launchTimes = New-Object 'Collections.Generic.List[double]'
$idle = $null
$uiaProbe = New-Object KittexBaseline.NativeUiaProbe
try {
    if ($WarmStart) {
        $sharedWarmProfile = Join-Path $profileRoot.FullName 'warm-profile'
        $warmupInfo = New-Object Diagnostics.ProcessStartInfo($binary.FullName)
        $warmupInfo.UseShellExecute = $false
        $warmupInfo.WorkingDirectory = $binary.DirectoryName
        Set-DotnetEnvironmentOnStartInfo $warmupInfo
        $warmupInfo.EnvironmentVariables['KITTEX_PROFILE_DIR'] = $sharedWarmProfile
        $warmupClock = [Diagnostics.Stopwatch]::StartNew()
        $warmupApp = [Diagnostics.Process]::Start($warmupInfo)
        try {
            [void](Wait-ChatComposer $warmupApp $warmupClock $uiaProbe)
        }
        finally {
            Stop-AppProcessTree $warmupApp
        }
    }

    for ($sample = 1; $sample -le $LaunchCount; $sample++) {
        $startInfo = New-Object Diagnostics.ProcessStartInfo($binary.FullName)
        $startInfo.UseShellExecute = $false
        $startInfo.WorkingDirectory = $binary.DirectoryName
        Set-DotnetEnvironmentOnStartInfo $startInfo
        $startInfo.EnvironmentVariables['KITTEX_PROFILE_DIR'] = if ($WarmStart) {
            Join-Path $profileRoot.FullName 'warm-profile'
        }
        else {
            Join-Path $profileRoot.FullName "run-$sample"
        }

        $launchClock = [Diagnostics.Stopwatch]::StartNew()
        $app = [Diagnostics.Process]::Start($startInfo)
        try {
            $launchTimes.Add([Math]::Round((Wait-ChatComposer $app $launchClock $uiaProbe), 2))
            if ($sample -eq 1 -and -not $SkipIdle) {
                $idle = Measure-IdleResources $app $logicalProcessors
            }
        }
        finally {
            Stop-AppProcessTree $app
        }
    }
}
finally {
    $uiaProbe.Dispose()
    $expectedParent = $resolvedScratchParent.TrimEnd('\', '/')
    $actualParent = $profileRoot.Parent.FullName.TrimEnd('\', '/')
    if ($actualParent -ieq $expectedParent -and
        $profileRoot.Name.StartsWith('kittex-baseline-', [StringComparison]::Ordinal)) {
        Remove-Item -LiteralPath $profileRoot.FullName -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$operatingSystem = Get-CimInstance Win32_OperatingSystem
$processors = @(Get-CimInstance Win32_Processor)
$powerScheme = (powercfg.exe /GETACTIVESCHEME | Out-String).Trim()
$runtimeConfigPath = [IO.Path]::ChangeExtension($binary.FullName, '.runtimeconfig.json')
$runtimeOptions = if (Test-Path -LiteralPath $runtimeConfigPath) {
    (Get-Content -LiteralPath $runtimeConfigPath -Raw | ConvertFrom-Json).runtimeOptions
}
$ordered = @($launchTimes | Sort-Object)
$p50Index = [Math]::Max(0, [int][Math]::Ceiling($ordered.Count * 0.50) - 1)
$p95Index = [Math]::Max(0, [int][Math]::Ceiling($ordered.Count * 0.95) - 1)

[pscustomobject]@{
    StartedUtc = $startedAt.ToString('o')
    MachineLabel = $MachineLabel
    Model = "$($device.Manufacturer) $($device.Model)".Trim()
    OS = "$($operatingSystem.Caption) $($operatingSystem.Version)"
    Processor = @($processors | ForEach-Object { $_.Name.Trim() })
    PhysicalCores = ($processors | Measure-Object NumberOfCores -Sum).Sum
    LogicalProcessors = $logicalProcessors
    InstalledRamGiB = [Math]::Round($device.TotalPhysicalMemory / 1GB, 2)
    ActivePowerPlan = $powerScheme
    BuildLabel = $BuildLabel
    Executable = $binary.FullName
    ExecutableFileVersion = $binary.VersionInfo.FileVersion
    AppRuntimeConfiguration = $runtimeOptions
    CacheCondition = if ($WarmStart) { 'Warm profile and warm OS file cache (1 prime launch before sample)' } else { 'Fresh profile per launch; OS cache uncontrolled and unverified' }
    StartupEndpoint = 'Visible, enabled, keyboard-focusable Message field exposed by UI Automation'
    StartupMilliseconds = $launchTimes.ToArray()
    StartupMinMilliseconds = if ($ordered.Count -gt 0) { $ordered[0] } else { $null }
    StartupP50Milliseconds = if ($ordered.Count -gt 0) { $ordered[$p50Index] } else { $null }
    StartupP95Milliseconds = if ($LaunchCount -gt 1) { $ordered[$p95Index] } else { $ordered[0] }
    StartupMaxMilliseconds = if ($ordered.Count -gt 0) { $ordered[$ordered.Count - 1] } else { $null }
    Idle = $idle
} | ConvertTo-Json -Depth 8
