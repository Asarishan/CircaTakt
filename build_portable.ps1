$ErrorActionPreference = "Stop"
$projDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$distDir = Join-Path $projDir "dist"

Write-Host "=== Building TimeGrid (Frameless Win11 Fluent Single File) ===" -ForegroundColor Cyan
dotnet publish (Join-Path $projDir "TimeGrid.csproj") `
    -c Release `
    -r win-x64 `
    --self-contained false `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -o (Join-Path $distDir "portable-lite")

Write-Host ""
Write-Host "=== Done! ===" -ForegroundColor Green
Write-Host "Single-file exe: $(Join-Path $distDir 'portable-lite\TimeGrid.exe')"
Write-Host ""
Write-Host "For friends without .NET 8 Desktop Runtime, run:" -ForegroundColor Yellow
Write-Host "  dotnet publish TimeGrid.csproj -c Release -r win-x64 --self-contained true --source https://api.nuget.org/v3/index.json -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o dist\standalone"
