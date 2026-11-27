$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $RepoRoot

Write-Host "[1/4] Building L1 Rust Native HAL Kernel (factory_hal.dll)..." -ForegroundColor Cyan
cargo build --release --manifest-path "src/hal-native/Cargo.toml"

Write-Host "[2/4] Building Embedded BangDB Historian Engine (knoxxr/bangdb)..." -ForegroundColor Cyan
$env:CGO_ENABLED = "0"
$BuiltUtc = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
$BangLdFlags = "-s -w -X github.com/knoxxr/bangdb.Version=0.7.73 -X github.com/knoxxr/bangdb.Commit=ed8e7bd -X github.com/knoxxr/bangdb.BuildTime=$BuiltUtc"
Push-Location "src/bangdb"
New-Item -ItemType Directory -Force -Path "bin" | Out-Null
go build -trimpath -ldflags $BangLdFlags -o "bin/bangdb_historian.exe" ./cmd/bangdb-historian
go build -trimpath -ldflags $BangLdFlags -o "bin/bangdb.exe" ./cmd/bangdb
Pop-Location

Write-Host "[3/4] Building L2/L3 .NET 9 Control Framework & Codegen..." -ForegroundColor Cyan
dotnet build "src/runtime-dotnet/FactoryBuilder.sln" -m:1 --disable-build-servers --configfile "src/runtime-dotnet/NuGet.offline.Config" -p:RestorePackagesPath="src/runtime-dotnet/.packages"

Write-Host "[4/4] Starting FactoryBuilder Studio & BangDB Historian Host on http://127.0.0.1:5180 ..." -ForegroundColor Green
$HostExe = Get-ChildItem "$RepoRoot/src/runtime-dotnet/FactoryBuilder.Host/bin/Debug/*/FactoryBuilder.Host.exe" | Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
& $HostExe
