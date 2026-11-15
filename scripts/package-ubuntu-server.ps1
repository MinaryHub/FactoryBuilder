param(
    [string]$Version = "1.9.0"
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$RepoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $RepoRoot

$ReleaseName = "FactoryBuilder-v$Version-ubuntu-server-x64"
$DistRoot = Join-Path $RepoRoot "dist"
$StageDir = Join-Path $DistRoot $ReleaseName
$BinDir = Join-Path $StageDir "bin"
$ZipPath = Join-Path $DistRoot "$ReleaseName.zip"

Write-Host "=== FactoryBuilder Headless Ubuntu Server Cross-Release Packager (v$Version) ===" -ForegroundColor Cyan

if (Test-Path $StageDir) { Remove-Item -Recurse -Force $StageDir }
if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
New-Item -ItemType Directory -Force -Path $BinDir | Out-Null

Write-Host "[1/6] Cross-Compiling Static Linux ELF64 BangDB Historian & CLI (GOOS=linux GOARCH=amd64)..." -ForegroundColor Cyan
$PrevGoOs = $env:GOOS
$PrevGoArch = $env:GOARCH
$PrevCgo = $env:CGO_ENABLED
try {
    $env:GOOS = "linux"
    $env:GOARCH = "amd64"
    $env:CGO_ENABLED = "0"
    $BuiltUtc = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
    $BangLdFlags = "-s -w -X github.com/knoxxr/bangdb.Version=0.7.73 -X github.com/knoxxr/bangdb.Commit=ed8e7bd -X github.com/knoxxr/bangdb.BuildTime=$BuiltUtc"
    Push-Location "src/bangdb"
    go build -trimpath -ldflags $BangLdFlags -o (Join-Path $BinDir "bangdb_historian") ./cmd/bangdb-historian
    go build -trimpath -ldflags $BangLdFlags -o (Join-Path $BinDir "bangdb") ./cmd/bangdb
    Pop-Location
}
finally {
    $env:GOOS = $PrevGoOs
    $env:GOARCH = $PrevGoArch
    $env:CGO_ENABLED = $PrevCgo
}

Write-Host "[2/6] Publishing Portable .NET 9 Runtime Host & Roslyn Engine (Release, No Windows Apphost)..." -ForegroundColor Cyan
dotnet publish "src/runtime-dotnet/FactoryBuilder.Host/FactoryBuilder.Host.csproj" `
    -c Release `
    -p:UseAppHost=false `
    -o $BinDir `
    -m:1 `
    --disable-build-servers `
    --configfile "src/runtime-dotnet/NuGet.offline.Config" `
    -p:RestorePackagesPath="src/runtime-dotnet/.packages"

# Write POSIX LF launcher at bin/FactoryBuilder.Host for systemd ExecStart=/opt/factorybuilder/bin/FactoryBuilder.Host
$LinuxLauncher = "#!/usr/bin/env sh`nexec dotnet `"`$(dirname `"`$0`")/FactoryBuilder.Host.dll`" `"`$@`"`n"
[System.IO.File]::WriteAllBytes((Join-Path $BinDir "FactoryBuilder.Host"), [System.Text.UTF8Encoding]::new($false).GetBytes($LinuxLauncher))

Write-Host "[3/6] Bundling Ubuntu Server systemd Daemon, Installer (LF-normalized), Docker & Rust HAL Source..." -ForegroundColor Cyan
$DeployStage = Join-Path $StageDir "deploy/ubuntu"
New-Item -ItemType Directory -Force -Path $DeployStage | Out-Null

foreach ($f in @("factorybuilder.service", "install-ubuntu-server.sh", "kiosk-hmi.sh")) {
    $raw = [System.IO.File]::ReadAllText((Join-Path "deploy/ubuntu" $f)).Replace("`r`n", "`n")
    [System.IO.File]::WriteAllBytes((Join-Path $DeployStage $f), [System.Text.UTF8Encoding]::new($false).GetBytes($raw))
}

foreach ($df in @("Dockerfile", "docker-compose.yml")) {
    $raw = [System.IO.File]::ReadAllText($df).Replace("`r`n", "`n")
    [System.IO.File]::WriteAllBytes((Join-Path $StageDir $df), [System.Text.UTF8Encoding]::new($false).GetBytes($raw))
}

$HalStage = Join-Path $StageDir "src/hal-native"
New-Item -ItemType Directory -Force -Path (Join-Path $HalStage "src") | Out-Null
Copy-Item "src/hal-native/Cargo.toml" -Destination (Join-Path $HalStage "Cargo.toml") -Force
Copy-Item "src/hal-native/src/*" -Destination (Join-Path $HalStage "src") -Recurse -Force

Write-Host "[4/6] Bundling Schemas, Templates & L4 Web Studio/HMI..." -ForegroundColor Cyan
Copy-Item "schemas" -Destination (Join-Path $StageDir "schemas") -Recurse -Force
Copy-Item "templates" -Destination (Join-Path $StageDir "templates") -Recurse -Force
$StudioStageDir = Join-Path $StageDir "src/studio-app"
New-Item -ItemType Directory -Force -Path $StudioStageDir | Out-Null
Copy-Item "src/studio-app/public" -Destination (Join-Path $StudioStageDir "public") -Recurse -Force
$Layout3dStageDir = Join-Path $StageDir "layout-builder-3d"
New-Item -ItemType Directory -Force -Path $Layout3dStageDir | Out-Null
Copy-Item "layout-builder-3d/public" -Destination (Join-Path $Layout3dStageDir "public") -Recurse -Force
New-Item -ItemType Directory -Force -Path (Join-Path $StageDir "data") | Out-Null

Write-Host "[5/6] Generating Cryptographic SHA-256 BUILD_MANIFEST.json (ubuntu-server-x64)..." -ForegroundColor Cyan
$GitCommit = "unknown"
try { $GitCommit = (git rev-parse --short HEAD).Trim() } catch {}

$TrackedFiles = @(
    "bin/FactoryBuilder.Host",
    "bin/FactoryBuilder.Host.dll",
    "bin/FactoryBuilder.Core.dll",
    "bin/FactoryBuilder.Sequencer.dll",
    "bin/FactoryBuilder.Drivers.dll",
    "bin/bangdb_historian",
    "bin/bangdb",
    "deploy/ubuntu/factorybuilder.service",
    "deploy/ubuntu/install-ubuntu-server.sh",
    "deploy/ubuntu/kiosk-hmi.sh",
    "Dockerfile",
    "docker-compose.yml"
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
    targetPlatform = "ubuntu-server-x64"
    supportedDistros = @("Ubuntu Server 22.04 LTS", "Ubuntu Server 24.04 LTS")
    airGappedReady = $true
    builtAtUtc = (Get-Date).ToUniversalTime().ToString("o")
    gitCommit = $GitCommit
    artifacts = $ArtifactHashes
}

$ManifestPath = Join-Path $StageDir "BUILD_MANIFEST.json"
$Manifest | ConvertTo-Json -Depth 5 | Set-Content -Path $ManifestPath -Encoding UTF8

Write-Host "[6/6] Creating Ubuntu Server Deployment Archive ($ReleaseName.zip)..." -ForegroundColor Cyan
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($StageDir, $ZipPath)
Write-Host "DONE -> $ZipPath" -ForegroundColor Green
