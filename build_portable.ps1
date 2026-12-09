$ErrorActionPreference = "Stop"
$projDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$distDir = Join-Path $projDir "dist"

Write-Host "=== Building CircaTakt (Windows Single-File Portable) ===" -ForegroundColor Cyan
dotnet publish (Join-Path $projDir "CircaTakt.csproj") `
    -c Release `
    -r win-x64 `
    --self-contained false `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None `
    -o (Join-Path $distDir "portable-lite")

Write-Host ""
Write-Host "=== Done! ===" -ForegroundColor Green
Write-Host "Single-file exe: $(Join-Path $distDir 'portable-lite\CircaTakt.exe')"
Write-Host ""
Write-Host "For machines without .NET 8 Desktop Runtime, run:" -ForegroundColor Yellow
Write-Host "  dotnet publish CircaTakt.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -o dist\standalone"
