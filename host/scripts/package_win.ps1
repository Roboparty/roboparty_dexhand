<#
.SYNOPSIS
    Build, test, license-audit, and package RP Hand Studio (.NET 10 LTS + Avalonia UI MIT)
    as a self-contained Windows x64 directory bundle (zero Qt, zero single-file extraction traps).
#>
[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$SlnPath = Join-Path $RepoRoot "RPHandStudio.sln"
$StudioProj = Join-Path $RepoRoot "src\RpHand.Studio\RpHand.Studio.csproj"
$DistDir = Join-Path $RepoRoot "dist\RPHandStudio-Avalonia-$Runtime"
$NoticesFile = Join-Path $RepoRoot "THIRD_PARTY_NOTICES.txt"
$VersionFile = Join-Path $RepoRoot "VERSION"
$CheckScript = Join-Path $RepoRoot "scripts\check_licenses.py"
$HostVersion = if (Test-Path $VersionFile) { (Get-Content -Raw $VersionFile).Trim() } else { "0.0.0" }

# Resolve Python interpreter for license gate
$PythonExe = Join-Path (Split-Path -Parent $RepoRoot) "rphand_host\.venv\Scripts\python.exe"
if (-not (Test-Path $PythonExe)) { $PythonExe = "python" }

Write-Host "=== [1/5] Restoring & Checking NuGet License Compliance ===" -ForegroundColor Cyan
dotnet restore $SlnPath
if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed" }

& $PythonExe $CheckScript $RepoRoot --write-notices $NoticesFile
if ($LASTEXITCODE -ne 0) { throw "License compliance gate FAILED!" }

if (-not $SkipTests) {
    Write-Host "`n=== [2/5] Running xUnit Test Suite ===" -ForegroundColor Cyan
    dotnet test $SlnPath -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw "dotnet test failed" }
}

Write-Host "`n=== [3/5] Publishing Self-Contained --onedir Bundle ($Runtime) ===" -ForegroundColor Cyan
if (Test-Path $DistDir) {
    Remove-Item -Recurse -Force $DistDir
}

dotnet publish $StudioProj `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=false `
    -p:PublishTrimmed=false `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $DistDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# Ensure THIRD_PARTY_NOTICES.txt and VERSION are at bundle root
Copy-Item -Force $NoticesFile (Join-Path $DistDir "THIRD_PARTY_NOTICES.txt")
if (Test-Path $VersionFile) {
    Copy-Item -Force $VersionFile (Join-Path $DistDir "VERSION")
}

Write-Host "`n=== [4/5] Verifying Required Deliverables & Zero Forbidden Files ===" -ForegroundColor Cyan
$RequiredFiles = @(
    "RPHandStudio.exe",
    "rphand_c.dll",
    "VERSION",
    "THIRD_PARTY_NOTICES.txt",
    "tools\vision_sidecar.py",
    "assets\rphand.ico",
    "assets\config_params_DH116S.csv",
    "assets\config_params_sdo_address.csv",
    "assets\yaml_preset_gestures.yaml",
    "assets\urdf\right\hand.urdf",
    "assets\urdf\left\hand.urdf",
    "assets\models\hand_landmarker.task"
)
foreach ($rel in $RequiredFiles) {
    $full = Join-Path $DistDir $rel
    if (-not (Test-Path $full)) {
        throw "MISSING REQUIRED ARTIFACT: $rel"
    }
}

$ForbiddenPatterns = @(
    "Qt6*.dll",
    "PySide6*",
    "shiboken6*",
    "avcodec*.dll",
    "avformat*.dll",
    "opencv_videoio_ffmpeg*.dll",
    "model_DH116S_model_config.yaml",
    "*Avalonia.Accelerate*"
)
$AllFiles = Get-ChildItem -Path $DistDir -Recurse -File
foreach ($pat in $ForbiddenPatterns) {
    $hits = $AllFiles | Where-Object { $_.Name -like $pat }
    if ($hits) {
        $names = ($hits | ForEach-Object { $_.FullName }) -join ", "
        throw "FORBIDDEN ARTIFACT DETECTED ($pat): $names"
    }
}

if (Test-Path (Join-Path $DistDir "assets\models\DH116S")) {
    throw "FORBIDDEN LEGACY DIRECTORY DETECTED: assets\models\DH116S"
}

Write-Host "`n=== [5/5] Bundle Summary ===" -ForegroundColor Green
$TotalBytes = ($AllFiles | Measure-Object -Property Length -Sum).Sum
$TotalMB = [math]::Round($TotalBytes / 1MB, 2)
Write-Host "Version          : host-v$HostVersion"
Write-Host "Output Directory : $DistDir"
Write-Host "File Count       : $($AllFiles.Count)"
Write-Host "Total Size       : $TotalMB MB"
Write-Host "Compliance Audit : PASS (0 Qt / 0 LGPL / 0 GPL / 0 Commercial UI packages)" -ForegroundColor Green
