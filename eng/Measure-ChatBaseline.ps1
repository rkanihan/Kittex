<#
.SYNOPSIS
Measures Kittex chat readiness and idle resource use on the current Windows machine.

.DESCRIPTION
Use an interactive desktop with PowerShell 7.4 or later. Give each measurement a
fresh empty app profile. OS caches are neither controlled nor verified. The
startup value is the elapsed time from immediately before launching the app to
UI Automation observing the visible, enabled, keyboard-focusable Message field.
It includes UI Automation and polling latency.

By default, sample idle resources once, following the first launch. The process
tree is sampled at both ends of the idle CPU window. The reported private bytes
are from the start of the window. CPU is a percentage of all logical processors.
Processes that start and exit between snapshots can go uncounted, and a change
in the observed process tree invalidates the CPU comparison.

.EXAMPLE
./eng/Measure-ChatBaseline.ps1 -BinaryPath ./artifacts/win-x64/Kittex.exe

.EXAMPLE
./eng/Measure-ChatBaseline.ps1 -BinaryPath ./artifacts/win-x64/Kittex.exe `
    -LaunchCount 30 -SkipIdle -MachineLabel 'Reference laptop' -BuildLabel 'Release win-x64'
#>
#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $BinaryPath,
    [ValidateRange(1, 50)] [int] $LaunchCount = 1,
    [ValidateRange(1, 120)] [int] $ReadyTimeoutSeconds = 20,
    [ValidateRange(0, 600)] [int] $IdleSettleSeconds = 60,
    [ValidateRange(1, 600)] [int] $IdleSampleSeconds = 60,
    [switch] $SkipIdle,
    [string] $MachineLabel = 'Current Windows machine',
    [string] $BuildLabel = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (!$IsWindows -or ![Environment]::UserInteractive) {
    throw 'Run this benchmark from an interactive Windows desktop.'
}

$binary = Get-Item -LiteralPath $BinaryPath
if ($binary -isnot [IO.FileInfo] -or $binary.Extension -ine '.exe') {
    throw 'Provide the explicit path to the published Kittex executable.'
}

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$messageField = [Windows.Automation.AndCondition]::new(
    [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'Message'),
    [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)
)

function Wait-ChatComposer($app, $launchClock) {
    while ($launchClock.Elapsed.TotalSeconds -lt $ReadyTimeoutSeconds) {
        $app.Refresh()
        if ($app.HasExited) {
            throw "Kittex exited before exposing the chat composer (exit code $($app.ExitCode))."
        }

        $windowHandle = $app.MainWindowHandle
        if ($windowHandle -ne [IntPtr]::Zero) {
            try {
                $window = [Windows.Automation.AutomationElement]::FromHandle($windowHandle)
                $composer = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $messageField)
                if ($null -ne $composer) {
                    $state = $composer.Current
                    if ($state.IsEnabled -and $state.IsKeyboardFocusable -and !$state.IsOffscreen) {
                        return $launchClock.Elapsed.TotalMilliseconds
                    }
                }
            }
            catch [Windows.Automation.ElementNotAvailableException] {
                # The accessibility tree can change during initialization.
            }
        }

        Start-Sleep -Milliseconds 15
    }

    throw "The composer was not observed ready within $ReadyTimeoutSeconds seconds. Check that Kittex can open on the current desktop."
}

function Get-ProcessTreeSample($rootProcessId) {
    $processes = Get-CimInstance Win32_Process -Property ProcessId, ParentProcessId, CreationDate
    $root = $processes | Where-Object ProcessId -eq $rootProcessId | Select-Object -First 1
    if ($null -eq $root) {
        throw 'Kittex exited before the idle sample completed.'
    }

    $children = $processes | Group-Object ParentProcessId -AsHashTable
    $pending = [Collections.Generic.Queue[object]]::new()
    $pending.Enqueue($root)
    $privateBytes = 0L
    $cpuSeconds = @{}
    $started = [Diagnostics.Stopwatch]::GetTimestamp()
    while ($pending.Count -gt 0) {
        $entry = $pending.Dequeue()
        $appProcess = [Diagnostics.Process]::GetProcessById($entry.ProcessId)
        try {
            $privateBytes += $appProcess.PrivateMemorySize64
            $cpuSeconds["$($entry.ProcessId)/$($entry.CreationDate.Ticks)"] = $appProcess.TotalProcessorTime.TotalSeconds
        }
        finally {
            $appProcess.Dispose()
        }

        foreach ($child in $children[$entry.ProcessId]) {
            if ($child.CreationDate -ge $entry.CreationDate -and $child.ProcessId -ne $entry.ProcessId) {
                $pending.Enqueue($child)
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
    Start-Sleep -Seconds $IdleSettleSeconds
    $first = Get-ProcessTreeSample $app.Id
    Start-Sleep -Seconds $IdleSampleSeconds
    $last = Get-ProcessTreeSample $app.Id
    $seconds = [Diagnostics.Stopwatch]::GetElapsedTime($first.Timestamp, $last.Timestamp).TotalSeconds

    $cpuPercent = $null
    $changed = [bool](Compare-Object @($first.CpuSeconds.Keys) @($last.CpuSeconds.Keys))
    if (!$changed) {
        $cpuSeconds = 0.0
        foreach ($id in $first.CpuSeconds.Keys) {
            $cpuSeconds += $last.CpuSeconds[$id] - $first.CpuSeconds[$id]
        }
        $cpuPercent = [Math]::Round(100 * $cpuSeconds / $seconds / $logicalProcessors, 3)
    }

    [pscustomobject]@{
        Profile = 'Empty chat profile'
        SettleSeconds = $IdleSettleSeconds
        CpuSampleSeconds = [Math]::Round($seconds, 3)
        ProcessCountAtStart = $first.CpuSeconds.Count
        ProcessCountAtEnd = $last.CpuSeconds.Count
        PrivateBytesAtStart = $first.PrivateBytes
        PrivateMiBAtStart = [Math]::Round($first.PrivateBytes / 1MB, 2)
        PercentOfMachineCpu = $cpuPercent
        CpuSampling = if ($changed) { 'Process tree changed between snapshots' } else { 'Endpoint snapshots of matching process tree' }
    }
}

$startedAt = [DateTime]::UtcNow
$device = Get-CimInstance Win32_ComputerSystem
$logicalProcessors = $device.NumberOfLogicalProcessors
if ($logicalProcessors -lt 1) {
    throw 'Could not determine the machine logical processor count.'
}

$profileRoot = [IO.Directory]::CreateTempSubdirectory('kittex-baseline-')
$launchTimes = [Collections.Generic.List[double]]::new()
$idle = $null
try {
    for ($sample = 1; $sample -le $LaunchCount; $sample++) {
        $startInfo = [Diagnostics.ProcessStartInfo]::new($binary.FullName)
        $startInfo.UseShellExecute = $false
        $startInfo.WorkingDirectory = $binary.DirectoryName
        $startInfo.Environment['KITTEX_PROFILE_DIR'] = Join-Path $profileRoot.FullName "run-$sample"

        $launchClock = [Diagnostics.Stopwatch]::StartNew()
        $app = [Diagnostics.Process]::Start($startInfo)
        try {
            $launchTimes.Add([Math]::Round((Wait-ChatComposer $app $launchClock), 2))
            if ($sample -eq 1 -and !$SkipIdle) {
                $idle = Measure-IdleResources $app $logicalProcessors
            }
        }
        finally {
            try {
                if (!$app.HasExited -and (!$app.CloseMainWindow() -or !$app.WaitForExit(3000))) {
                    $app.Kill($true)
                    $app.WaitForExit()
                }
            }
            finally {
                $app.Dispose()
            }
        }
    }
}
finally {
    $tempPrefix = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    if ($profileRoot.Parent.FullName -ieq [IO.Path]::TrimEndingDirectorySeparator($tempPrefix) -and
        $profileRoot.Name.StartsWith('kittex-baseline-', [StringComparison]::Ordinal)) {
        Remove-Item -LiteralPath $profileRoot.FullName -Recurse -Force
    }
}

$operatingSystem = Get-CimInstance Win32_OperatingSystem
$processors = Get-CimInstance Win32_Processor
$powerScheme = (powercfg.exe /GETACTIVESCHEME | Out-String).Trim()
$runtimeConfigPath = [IO.Path]::ChangeExtension($binary.FullName, '.runtimeconfig.json')
$runtimeOptions = if (Test-Path -LiteralPath $runtimeConfigPath) {
    (Get-Content -LiteralPath $runtimeConfigPath -Raw | ConvertFrom-Json).runtimeOptions
}
$ordered = @($launchTimes | Sort-Object)
$p95Index = [int][Math]::Ceiling($ordered.Count * 0.95) - 1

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
    CacheCondition = 'OS cache uncontrolled and unverified'
    StartupEndpoint = 'Visible, enabled, keyboard-focusable Message field exposed by UI Automation'
    StartupMilliseconds = $launchTimes.ToArray()
    StartupP95Milliseconds = if ($LaunchCount -gt 1) { $ordered[$p95Index] }
    Idle = $idle
} | ConvertTo-Json -Depth 8
