$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $RepoRoot

Write-Host "[1/3] Building L1 Rust Native HAL Kernel (factory_hal.dll)..." -ForegroundColor Cyan
cargo build --release --manifest-path "src/hal-native/Cargo.toml"

Write-Host "[2/3] Building L2/L3 .NET 9 Control Framework & Codegen..." -ForegroundColor Cyan
dotnet build "src/runtime-dotnet/FactoryBuilder.sln" -m:1 --disable-build-servers --configfile "src/runtime-dotnet/NuGet.offline.Config" -p:RestorePackagesPath="src/runtime-dotnet/.packages"

Write-Host "[3/3] Starting FactoryBuilder Studio & SIL Runtime Host on http://127.0.0.1:5180 ..." -ForegroundColor Green
& "$RepoRoot/src/runtime-dotnet/FactoryBuilder.Host/bin/Debug/net9.0/FactoryBuilder.Host.exe"
