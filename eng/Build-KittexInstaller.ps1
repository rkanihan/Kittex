[CmdletBinding()]
param(
    [string]$OutputDir = 'artifacts/installer',
    [string]$Configuration = 'Release',
    [switch]$SkipReadyToRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

$localDotnetDir = Join-Path $repoRoot '.dotnet'
$localDotnetExe = Join-Path $localDotnetDir 'dotnet.exe'
$dotnetCommand = 'dotnet'
if (Test-Path -LiteralPath $localDotnetExe) {
    $env:DOTNET_ROOT = $localDotnetDir
    $env:PATH = "$localDotnetDir;$env:PATH"
    $env:DOTNET_MULTILEVEL_LOOKUP = '0'
    $dotnetCommand = $localDotnetExe
}
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

$publishReadyToRun = if ($SkipReadyToRun.IsPresent) { 'false' } else { 'true' }

if ([System.IO.Path]::IsPathRooted($OutputDir)) {
    $resolvedOutputDir = [System.IO.Path]::GetFullPath($OutputDir)
} else {
    $resolvedOutputDir = [System.IO.Path]::GetFullPath((Join-Path $repoRoot $OutputDir))
}

$stageRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('kittex-installer-build-' + [Guid]::NewGuid().ToString('N'))
$workerPubDir = Join-Path $stageRoot 'pub-worker'
$pluginPubDir = Join-Path $stageRoot 'pub-pluginhost'
$uninstallerPubDir = Join-Path $stageRoot 'pub-uninstaller'
$stageAppDir = Join-Path $stageRoot 'payload-app'
$setupPubDir = Join-Path $stageRoot 'pub-setup'
$lockScratchDir = Join-Path $stageRoot 'temp-locks'
$payloadZipPath = Join-Path $stageRoot 'KittexPayload.zip'

function Invoke-DotNet {
    param(
        [Parameter(Mandatory = $true)]
        [string]$StepName,
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments
    )

    Write-Host "==> $StepName"
    & $dotnetCommand @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet failed during '$StepName' with exit code $LASTEXITCODE."
    }
}

try {
    $null = New-Item -ItemType Directory -Path $stageRoot -Force
    $null = New-Item -ItemType Directory -Path $lockScratchDir -Force
    $null = New-Item -ItemType Directory -Path $stageAppDir -Force

    $workerLock = Join-Path $lockScratchDir 'documentworker.lock.json'
    Invoke-DotNet -StepName 'Publishing Kittex.DocumentWorker (win-x64, self-contained)' -Arguments @(
        'publish',
        (Join-Path $repoRoot 'src\Kittex.DocumentWorker\Kittex.DocumentWorker.csproj'),
        '--configuration', $Configuration,
        '--runtime', 'win-x64',
        '--self-contained', 'true',
        "-p:PublishReadyToRun=$publishReadyToRun",
        '-p:DebugType=none',
        '-p:DebugSymbols=false',
        '-p:RestorePackagesWithLockFile=false',
        "-p:NuGetLockFilePath=$workerLock",
        '-warnaserror',
        '--output', $workerPubDir
    )

    $pluginLock = Join-Path $lockScratchDir 'pluginhost.lock.json'
    Invoke-DotNet -StepName 'Publishing Kittex.PluginHost (win-x64, self-contained)' -Arguments @(
        'publish',
        (Join-Path $repoRoot 'src\Kittex.PluginHost\Kittex.PluginHost.csproj'),
        '--configuration', $Configuration,
        '--runtime', 'win-x64',
        '--self-contained', 'true',
        "-p:PublishReadyToRun=$publishReadyToRun",
        '-p:DebugType=none',
        '-p:DebugSymbols=false',
        '-p:RestorePackagesWithLockFile=false',
        "-p:NuGetLockFilePath=$pluginLock",
        '-warnaserror',
        '--output', $pluginPubDir
    )

    $desktopLock = Join-Path $lockScratchDir 'desktop.lock.json'
    Invoke-DotNet -StepName 'Publishing Kittex.Desktop (win-x64, self-contained)' -Arguments @(
        'publish',
        (Join-Path $repoRoot 'src\Kittex.Desktop\Kittex.Desktop.csproj'),
        '--configuration', $Configuration,
        '--runtime', 'win-x64',
        '--self-contained', 'true',
        "-p:PublishReadyToRun=$publishReadyToRun",
        '-p:DebugType=none',
        '-p:DebugSymbols=false',
        '-p:RestorePackagesWithLockFile=false',
        "-p:NuGetLockFilePath=$desktopLock",
        '-warnaserror',
        '--output', $stageAppDir
    )

    Write-Host '==> Staging companion workers'
    foreach ($pubDir in @($workerPubDir, $pluginPubDir)) {
        foreach ($pubFile in @(Get-ChildItem -LiteralPath $pubDir -File)) {
            if ($null -ne $pubFile -and $pubFile.Extension -ne '.pdb') {
                $destPath = Join-Path $stageAppDir $pubFile.Name
                if (-not (Test-Path -LiteralPath $destPath) -or $pubFile.Name -like 'Kittex.*') {
                    Copy-Item -LiteralPath $pubFile.FullName -Destination $destPath -Force
                }
            }
        }
    }

    $stageDocsDir = Join-Path $stageAppDir 'docs'
    if (Test-Path -LiteralPath $stageDocsDir) {
        Remove-Item -LiteralPath $stageDocsDir -Recurse -Force
    }

    $uninstallerLock = Join-Path $lockScratchDir 'uninstaller.lock.json'
    Invoke-DotNet -StepName 'Publishing slim KittexUninstall.exe (win-x64, single-file)' -Arguments @(
        'publish',
        (Join-Path $repoRoot 'src\Kittex.Installer\Kittex.Installer.csproj'),
        '--configuration', $Configuration,
        '--runtime', 'win-x64',
        '--self-contained', 'true',
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        "-p:PublishReadyToRun=$publishReadyToRun",
        '-p:DebugType=none',
        '-p:DebugSymbols=false',
        '-p:RestorePackagesWithLockFile=false',
        "-p:NuGetLockFilePath=$uninstallerLock",
        '-warnaserror',
        '--output', $uninstallerPubDir
    )

    $publishedUninstallerSource = Join-Path $uninstallerPubDir 'KittexSetup.exe'
    if (-not (Test-Path -LiteralPath $publishedUninstallerSource)) {
        throw "Expected single-file uninstaller output '$publishedUninstallerSource' was not found."
    }
    Copy-Item -LiteralPath $publishedUninstallerSource -Destination (Join-Path $stageAppDir 'KittexUninstall.exe') -Force

    foreach ($pdbFile in @(Get-ChildItem -LiteralPath $stageAppDir -Recurse -Filter '*.pdb' -File -ErrorAction SilentlyContinue)) {
        if ($null -ne $pdbFile) {
            Remove-Item -LiteralPath $pdbFile.FullName -Force
        }
    }

    $requiredStagedFiles = @(
        'Kittex.exe',
        'Kittex.DocumentWorker.exe',
        'Kittex.PluginHost.exe',
        'KittexUninstall.exe'
    )
    foreach ($relPath in $requiredStagedFiles) {
        $checkPath = Join-Path $stageAppDir $relPath
        if (-not (Test-Path -LiteralPath $checkPath)) {
            throw "Staging verification failed: missing '$relPath' in '$stageAppDir'."
        }
    }

    Write-Host '==> Compressing staged payload into KittexPayload.zip'
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    if (Test-Path -LiteralPath $payloadZipPath) {
        Remove-Item -LiteralPath $payloadZipPath -Force
    }
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $stageAppDir,
        $payloadZipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false)

    $setupLock = Join-Path $lockScratchDir 'setup.lock.json'
    Invoke-DotNet -StepName 'Publishing self-contained single-file KittexSetup.exe with embedded payload' -Arguments @(
        'publish',
        (Join-Path $repoRoot 'src\Kittex.Installer\Kittex.Installer.csproj'),
        '--configuration', $Configuration,
        '--runtime', 'win-x64',
        '--self-contained', 'true',
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        "-p:PublishReadyToRun=$publishReadyToRun",
        "-p:EmbeddedPayloadZipPath=$payloadZipPath",
        '-p:DebugType=none',
        '-p:DebugSymbols=false',
        '-p:RestorePackagesWithLockFile=false',
        "-p:NuGetLockFilePath=$setupLock",
        '-warnaserror',
        '--output', $setupPubDir
    )

    $builtSetupExe = Join-Path $setupPubDir 'KittexSetup.exe'
    if (-not (Test-Path -LiteralPath $builtSetupExe)) {
        throw "Expected single-file installer '$builtSetupExe' was not produced."
    }

    $null = New-Item -ItemType Directory -Path $resolvedOutputDir -Force
    $finalSetupExe = Join-Path $resolvedOutputDir 'KittexSetup.exe'
    Copy-Item -LiteralPath $builtSetupExe -Destination $finalSetupExe -Force

    $finalInfo = Get-Item -LiteralPath $finalSetupExe
    $sizeMb = [Math]::Round(($finalInfo.Length / 1MB), 2)
    Write-Host "==> Successfully built KittexSetup.exe ($sizeMb MB) -> $finalSetupExe"
}
finally {
    if (Test-Path -LiteralPath $stageRoot) {
        Remove-Item -LiteralPath $stageRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
