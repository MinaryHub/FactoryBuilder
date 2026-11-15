param(
    [string]$Version = "1.9.0"
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$RepoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $RepoRoot

$ReleaseName = "FactoryBuilder-v$Version-win-x64"
$DistRoot = Join-Path $RepoRoot "dist"
$StageDir = Join-Path $DistRoot $ReleaseName
$BinDir = Join-Path $StageDir "bin"
$ZipPath = Join-Path $DistRoot "$ReleaseName.zip"

Write-Host "=== FactoryBuilder Standalone Air-Gapped Fab Release Packager (v$Version) ===" -ForegroundColor Cyan

if (Test-Path $StageDir) { Remove-Item -Recurse -Force $StageDir }
if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
New-Item -ItemType Directory -Force -Path $BinDir | Out-Null

Write-Host "[1/6] Building L1 Rust Native HAL Kernel (Release)..." -ForegroundColor Cyan
cargo build --release --manifest-path "src/hal-native/Cargo.toml"

Write-Host "[2/6] Building Embedded BangDB Historian Engine (knoxxr/bangdb v0.7.73)..." -ForegroundColor Cyan
$env:CGO_ENABLED = "0"
$BuiltUtc = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
$BangLdFlags = "-s -w -X github.com/knoxxr/bangdb.Version=0.7.73 -X github.com/knoxxr/bangdb.Commit=ed8e7bd -X github.com/knoxxr/bangdb.BuildTime=$BuiltUtc"
Push-Location "src/bangdb"
New-Item -ItemType Directory -Force -Path "bin" | Out-Null
go build -trimpath -ldflags $BangLdFlags -o "bin/bangdb_historian.exe" ./cmd/bangdb-historian
go build -trimpath -ldflags $BangLdFlags -o "bin/bangdb.exe" ./cmd/bangdb
Pop-Location

Write-Host "[3/6] Publishing L2/L3 .NET 9 Host & Roslyn Scripting Engine (Release)..." -ForegroundColor Cyan
dotnet publish "src/runtime-dotnet/FactoryBuilder.Host/FactoryBuilder.Host.csproj" `
    -c Release `
    -o $BinDir `
    -m:1 `
    --disable-build-servers `
    --configfile "src/runtime-dotnet/NuGet.offline.Config" `
    -p:RestorePackagesPath="src/runtime-dotnet/.packages"

Copy-Item "src/hal-native/target/release/factory_hal.dll" -Destination (Join-Path $BinDir "factory_hal.dll") -Force
Copy-Item "src/bangdb/bin/bangdb_historian.exe" -Destination (Join-Path $BinDir "bangdb_historian.exe") -Force
Copy-Item "src/bangdb/bin/bangdb.exe" -Destination (Join-Path $BinDir "bangdb.exe") -Force

Write-Host "[4/6] Bundling Schemas, Multi-Domain Templates & L4 Studio Web Assets..." -ForegroundColor Cyan
Copy-Item "schemas" -Destination (Join-Path $StageDir "schemas") -Recurse -Force
Copy-Item "templates" -Destination (Join-Path $StageDir "templates") -Recurse -Force

$StudioStageDir = Join-Path $StageDir "src/studio-app"
New-Item -ItemType Directory -Force -Path $StudioStageDir | Out-Null
Copy-Item "src/studio-app/public" -Destination (Join-Path $StudioStageDir "public") -Recurse -Force
$Layout3dStageDir = Join-Path $StageDir "layout-builder-3d"
New-Item -ItemType Directory -Force -Path $Layout3dStageDir | Out-Null
Copy-Item "layout-builder-3d/public" -Destination (Join-Path $Layout3dStageDir "public") -Recurse -Force
New-Item -ItemType Directory -Force -Path (Join-Path $StageDir "data") | Out-Null

$LauncherBat = @"
@echo off
title FactoryBuilder v$Version — Equipment Control & Digital Twin Runtime
echo Starting FactoryBuilder Studio & Runtime Host on http://127.0.0.1:5180 ...
start "" http://127.0.0.1:5180
"%~dp0bin\FactoryBuilder.Host.exe"
"@
Set-Content -Path (Join-Path $StageDir "Start-FactoryBuilder.bat") -Value $LauncherBat -Encoding ASCII

Write-Host "[5/6] Generating Cryptographic SHA-256 BUILD_MANIFEST.json..." -ForegroundColor Cyan
$GitCommit = "unknown"
try { $GitCommit = (git rev-parse --short HEAD).Trim() } catch {}

$TrackedFiles = @(
    "bin/FactoryBuilder.Host.exe",
    "bin/FactoryBuilder.Core.dll",
    "bin/FactoryBuilder.Sequencer.dll",
    "bin/FactoryBuilder.Drivers.dll",
    "bin/FactoryBuilder.SimEngine.dll",
    "bin/FactoryBuilder.Codegen.dll",
    "bin/factory_hal.dll",
    "bin/bangdb_historian.exe",
    "bin/bangdb.exe",
    "templates/semi-pick-and-place/project.json",
    "templates/inline-conveyor-cell/project.json",
    "src/studio-app/public/index.html",
    "src/studio-app/public/hmi.html",
    "src/studio-app/public/app.js",
    "src/studio-app/public/hmi.js",
    "src/studio-app/public/resizer.js",
    "src/studio-app/public/tooltip.js",
    "layout-builder-3d/public/index.html",
    "layout-builder-3d/public/app.js",
    "layout-builder-3d/public/renderer3d.js"
)

$ArtifactHashes = @()
foreach ($rel in $TrackedFiles) {
    $full = Join-Path $StageDir $rel
    if (Test-Path $full) {
        $hash = (Get-FileHash -Path $full -Algorithm SHA256).Hash
        $size = (Get-Item $full).Length
        $ArtifactHashes += [ordered]@{
            path = $rel
            sizeBytes = $size
            sha256 = $hash
        }
    }
}

$Manifest = [ordered]@{
    product = "FactoryBuilder"
    version = $Version
    targetPlatform = "win-x64"
    airGappedReady = $true
    builtAtUtc = (Get-Date).ToUniversalTime().ToString("o")
    gitCommit = $GitCommit
    artifacts = $ArtifactHashes
}

$ManifestPath = Join-Path $StageDir "BUILD_MANIFEST.json"
$Manifest | ConvertTo-Json -Depth 5 | Set-Content -Path $ManifestPath -Encoding UTF8

Write-Host "[6/6] Creating Fab Deployment Archive ($ReleaseName.zip)..." -ForegroundColor Cyan
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($StageDir, $ZipPath)

$ZipSizeMb = [Math]::Round(((Get-Item $ZipPath).Length / 1MB), 2)
Write-Host "SUCCESS: Fab Release Package created at $ZipPath ($ZipSizeMb MB)" -ForegroundColor Green
