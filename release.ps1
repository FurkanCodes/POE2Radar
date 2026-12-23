# Build a distributable POE2Radar release folder + zip.
# Dev builds use `dotnet build` (bin/Debug or bin/Release). This script is for shipping only.
#
# Usage:
#   ./release.ps1                    # version from POE2Radar.Overlay.csproj
#   ./release.ps1 -Version 0.15.2
#   ./release.ps1 -Version 0.15.2 -SkipZip
#   ./release.ps1 -SkipTests         # when the tests already ran
#
# Steps: tests -> publish both apps -> bundle -> zip + SHA-256 -> unpack the zip and start both apps.
# Never edit the published exes: the single-file bundle finds its assemblies by name.
param(
    [string]$Version = "",
    [switch]$SkipZip,
    [switch]$SkipTests,
    [switch]$NoPause
)

$ErrorActionPreference = "Stop"

function Test-LaunchedFromExplorer {
    try {
        $parentId = (Get-CimInstance Win32_Process -Filter "ProcessId=$PID").ParentProcessId
        $parentName = (Get-CimInstance Win32_Process -Filter "ProcessId=$parentId").Name
        return $parentName -in @('explorer.exe', 'OpenWith.exe')
    }
    catch {
        return $false
    }
}

function Wait-IfNeeded {
    param([int]$ExitCode = 0)
    if ($NoPause) { return }
    if ($env:CI -eq 'true' -or $env:GITHUB_ACTIONS -eq 'true') { return }
    if (-not (Test-LaunchedFromExplorer)) { return }
    Write-Host ""
    if ($ExitCode -ne 0) {
        Write-Host "Release FAILED (exit $ExitCode)." -ForegroundColor Red
    }
    else {
        Write-Host "Release finished." -ForegroundColor Green
    }
    Read-Host "Press Enter to close"
}

trap {
    Write-Host ""
    Write-Host "ERROR: $($_.Exception.Message)" -ForegroundColor Red
    Wait-IfNeeded 1
    exit 1
}
$root = $PSScriptRoot
$project = Join-Path $root "src/POE2Radar.Overlay/POE2Radar.Overlay.csproj"
$overlaySrc = Join-Path $root "src/POE2Radar.Overlay/Overlay"

function Get-ProjectVersion {
    param([string]$ProjectPath)
    $value = dotnet msbuild $ProjectPath -getProperty:Version
    if ([string]::IsNullOrWhiteSpace($value)) { throw "Could not read Version from $ProjectPath" }
    return $value.Trim()
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = Get-ProjectVersion $project
}
$Version = $Version.TrimStart('v', 'V')
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { throw "'$Version' is not a version like 0.16.1" }

$releaseRoot = Join-Path $root "release"
$bundleName = "POE2Radar-v$Version-win-x64"
$outDir = Join-Path $releaseRoot $bundleName
$zipPath = Join-Path $releaseRoot "$bundleName.zip"
$runtimeBackup = Join-Path $releaseRoot ".$bundleName-runtime-backup"

Write-Host "POE2Radar release build v$Version"
Write-Host "  output: $outDir"

# Preserve only local imgui layout across rebuilds. Shipped config always comes from Config/Defaults.
if (Test-Path (Join-Path $runtimeBackup "imgui.ini")) {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    Copy-Item (Join-Path $runtimeBackup "imgui.ini") (Join-Path $outDir "imgui.ini") -Force
}
if (Test-Path $runtimeBackup) {
    Remove-Item $runtimeBackup -Recurse -Force
}
if (Test-Path (Join-Path $outDir "imgui.ini")) {
    New-Item -ItemType Directory -Path $runtimeBackup -Force | Out-Null
    Copy-Item (Join-Path $outDir "imgui.ini") (Join-Path $runtimeBackup "imgui.ini") -Force
}

if (-not $SkipTests) {
    Write-Host "Running tests..."
    foreach ($name in "Core", "Overlay") {
        dotnet test (Join-Path $root "tests/POE2Radar.$name.Tests/POE2Radar.$name.Tests.csproj") -c Release --nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "POE2Radar.$name.Tests failed" }
    }
}

if (Test-Path $outDir) {
    Remove-Item $outDir -Recurse -Force
}
New-Item -ItemType Directory -Path $outDir -Force | Out-Null

Write-Host "Publishing self-contained overlay..."
$publishArgs = @(
    "-c", "Release", "-r", "win-x64", "--self-contained", "true",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:EnableCompressionInSingleFile=true",
    "-p:Version=$Version",
    "-p:DebugType=none", "-p:DebugSymbols=false",
    "-p:Deterministic=true", "-p:ContinuousIntegrationBuild=true"
)
dotnet publish $project @publishArgs -o $outDir

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Remove-Item (Join-Path $outDir "*.pdb") -Force -ErrorAction SilentlyContinue

$releaseExeName = "AppHost.exe"

$finderExeName = "OffsetFinder.exe"

# AppHost.exe is a windowed app, and PowerShell does not wait for those with '&'.
function Invoke-Checked {
    param([string]$Exe, [string[]]$Arguments, [string]$What)
    $p = Start-Process -FilePath $Exe -ArgumentList $Arguments -PassThru -WindowStyle Hidden
    $null = $p.Handle   # keeps ExitCode readable after exit
    if (-not $p.WaitForExit(60000)) { $p.Kill(); throw "$What did not finish within 60 seconds" }
    if ($p.ExitCode -ne 0) { throw "$What failed with exit code $($p.ExitCode)" }
}

# Run both apps from the finished package, the way a user gets them.
function Test-Package {
    param([string]$SourceDir, [string]$Zip)
    $testDir = Join-Path ([System.IO.Path]::GetTempPath()) "poe2radar-release-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $testDir | Out-Null
    try {
        if ($Zip) { Expand-Archive -Path $Zip -DestinationPath $testDir }
        else { Copy-Item (Join-Path $SourceDir "*") $testDir -Recurse }
        $report = Join-Path $testDir "self-test.txt"
        try { Invoke-Checked (Join-Path $testDir $releaseExeName) @("--self-test", "`"$report`"") "Overlay self-test" }
        finally { if (Test-Path $report) { Get-Content $report | ForEach-Object { Write-Host "  $_" } } }
        Invoke-Checked (Join-Path $testDir $finderExeName) @("--offset-finder", "--smoke") "Offset Finder start check"
        Write-Host "  PASS offset finder starts"
    }
    finally {
        Remove-Item $testDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Stage-OverlayAssets {
    param([string]$TargetDir)
    $overlayOut = Join-Path $TargetDir "Overlay"
    $texturesOut = Join-Path $overlayOut "Textures"
    New-Item -ItemType Directory -Path $texturesOut -Force | Out-Null

    Copy-Item (Join-Path $overlaySrc "icons.png") (Join-Path $overlayOut "icons.png") -Force
    Copy-Item (Join-Path $overlaySrc "Textures\*.png") $texturesOut -Force
}

function Stage-DefaultConfig {
    param([string]$TargetDir)
    $defaultsDir = Join-Path $root "src/POE2Radar.Overlay/Config/Defaults"
    if (-not (Test-Path $defaultsDir)) {
        throw "Missing shipped defaults folder: $defaultsDir"
    }

    $configOut = Join-Path $TargetDir "config"
    New-Item -ItemType Directory -Path $configOut -Force | Out-Null

    $requiredDefaults = @(
        "radar_settings.json",
        "display_rules.json",
        "watched_entities.json",
        "hidden_entities.json",
        "zone_entity_overrides.json"
    )
    foreach ($name in $requiredDefaults) {
        $from = Join-Path $defaultsDir $name
        if (-not (Test-Path $from)) {
            throw "Missing shipped default config: $from"
        }
        Copy-Item $from (Join-Path $configOut $name) -Force
    }
}

function Test-ReleaseLayout {
    param([string]$TargetDir)
    $required = @(
        (Join-Path $TargetDir $releaseExeName),
        (Join-Path $TargetDir $finderExeName),
        (Join-Path $TargetDir "Overlay\icons.png"),
        (Join-Path $TargetDir "Overlay\Textures\full_bar.png"),
        (Join-Path $TargetDir "Overlay\Textures\hollow_bar.png"),
        (Join-Path $TargetDir "icons\Circle.svg"),
        (Join-Path $TargetDir "config\radar_settings.json"),
        (Join-Path $TargetDir "config\display_rules.json"),
        (Join-Path $TargetDir "config\watched_entities.json"),
        (Join-Path $TargetDir "README.md"),
        (Join-Path $TargetDir "LICENSE"),
        (Join-Path $TargetDir "VERSION.txt")
    )
    foreach ($path in $required) {
        if (-not (Test-Path $path)) {
            throw "Release verification failed - missing: $path"
        }
    }
}

function Wait-ForReleaseAsset {
    param(
        [string]$Path,
        [int]$TimeoutMs = 3000
    )

    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    while (-not (Test-Path $Path)) {
        if ([DateTime]::UtcNow -ge $deadline) { return $false }
        Start-Sleep -Milliseconds 50
    }
    return $true
}

Write-Host "Staging overlay textures and sprite atlas..."
Stage-OverlayAssets $outDir

Write-Host "Materializing built-in SVG icon library..."
$exe = Join-Path $outDir $releaseExeName
Invoke-Checked $exe @("--export-release-assets", "`"$outDir`"") "Icon export"
$circleIcon = Join-Path $outDir "icons\Circle.svg"
if (-not (Wait-ForReleaseAsset $circleIcon)) {
    throw "Icon export finished but did not create: $circleIcon"
}

Write-Host "Publishing Offset Finder..."
$finderTemp = Join-Path $releaseRoot ".finder-publish"
if (Test-Path $finderTemp) { Remove-Item $finderTemp -Recurse -Force }
dotnet publish (Join-Path $root "src/POE2Radar.Research/POE2Radar.Research.csproj") @publishArgs -o $finderTemp
if ($LASTEXITCODE -ne 0) { throw "Offset Finder publish failed with exit code $LASTEXITCODE" }
Copy-Item (Join-Path $finderTemp "POE2Radar.Research.exe") (Join-Path $outDir $finderExeName) -Force
Remove-Item $finderTemp -Recurse -Force

Write-Host "Bundling shipped default config..."
Stage-DefaultConfig $outDir

Copy-Item (Join-Path $root "README.md"), (Join-Path $root "LICENSE") $outDir -Force
@"
POE2Radar $Version
Windows x64 self-contained build

Layout:
  $releaseExeName           - run as Administrator with PoE2 already open
  $finderExeName        - finds new offsets after a game patch
  Overlay/icons.png       - entity sprite atlas
  Overlay/Textures/       - HP/ES bar textures
  icons/                  - editable SVG shape library
  config/                 - shipped defaults (settings, display rules, watched/hidden entities)
  cache/                  - created at runtime (terrain bitmap cache)
  logs/                   - crash log

Built: $([DateTime]::UtcNow.ToString("yyyy-MM-dd HH:mm:ss")) UTC
"@ | Set-Content -Path (Join-Path $outDir "VERSION.txt") -Encoding UTF8

Test-ReleaseLayout $outDir

if (-not $SkipZip) {
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Compress-Archive -Path (Join-Path $outDir "*") -DestinationPath $zipPath -Force
    $hash = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -Path "$zipPath.sha256" -Value "$hash  $bundleName.zip" -Encoding ASCII
    Write-Host "Zip: $zipPath"
}

Write-Host "Checking that the packaged apps start..."
if ($SkipZip) { Test-Package -SourceDir $outDir } else { Test-Package -Zip $zipPath }

# Keep local imgui layout across rebuilds; never overlay personal config onto shipped defaults.
if (Test-Path (Join-Path $runtimeBackup "imgui.ini")) {
    Copy-Item (Join-Path $runtimeBackup "imgui.ini") (Join-Path $outDir "imgui.ini") -Force
}
if (Test-Path $runtimeBackup) {
    Remove-Item $runtimeBackup -Recurse -Force
}

Write-Host "Release ready: $outDir"
Wait-IfNeeded 0
