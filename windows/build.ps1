#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Build and publish DeskLuxWin (.NET 8 WPF single-file) into windows/DeskLuxWin/publish.
    Supports live hot-redeploy via publish_stage (-RestartTray), compiling display-off.exe
    (-BuildDisplayOff), and refreshing the multi-size app icon (-ExportIcon).
#>
param(
    [switch]$RestartTray,
    [switch]$BuildDisplayOff,
    [switch]$ExportIcon
)

$ErrorActionPreference = 'Stop'
$projectDir = Join-Path $PSScriptRoot 'DeskLuxWin'
$publishDir = Join-Path $projectDir 'publish'
$stageDir   = Join-Path $projectDir 'publish_stage'

if ($ExportIcon) {
    $iconPath = Join-Path $projectDir 'Assets\desklux.ico'
    Write-Host "==> Exporting multi-size AppIcon -> $iconPath ..."
    New-Item -ItemType Directory -Force -Path (Split-Path $iconPath) | Out-Null
    & dotnet run --project (Join-Path $projectDir 'DeskLuxWin.csproj') -c Release -- --export-icon $iconPath
    if ($LASTEXITCODE -ne 0) { throw "Icon export failed with exit code $LASTEXITCODE" }
}

Write-Host "==> Publishing DeskLuxWin to $stageDir ..."
& dotnet publish (Join-Path $projectDir 'DeskLuxWin.csproj') `
    -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $stageDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

if ($RestartTray) {
    Write-Host "==> Stopping \DeskLuxWin-Tray ..."
    schtasks /End /TN "\DeskLuxWin-Tray" 2>$null | Out-Null
    Get-Process DeskLuxWin -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400
}

New-Item -ItemType Directory -Force -Path $publishDir | Out-Null
Copy-Item -Path (Join-Path $stageDir '*') -Destination $publishDir -Recurse -Force
Remove-Item -Recurse -Force $stageDir -ErrorAction SilentlyContinue

Write-Host "==> Published: $(Join-Path $publishDir 'DeskLuxWin.exe')"

if ($BuildDisplayOff) {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }
    $binDir = Join-Path $env:USERPROFILE '.local\bin'
    New-Item -ItemType Directory -Force -Path $binDir | Out-Null
    $outExe = Join-Path $binDir 'display-off.exe'
    $srcCs  = Join-Path $PSScriptRoot 'display-off\DisplayOff.cs'
    Write-Host "==> Compiling native display-off.exe -> $outExe ..."
    & $csc /nologo /optimize+ /target:winexe /out:$outExe $srcCs
    if ($LASTEXITCODE -ne 0) { throw "csc.exe compile failed with exit code $LASTEXITCODE" }
    Write-Host "==> Built: $outExe"
}

if ($RestartTray) {
    Write-Host "==> Restarting \DeskLuxWin-Tray ..."
    schtasks /Run /TN "\DeskLuxWin-Tray" | Out-Null
    Start-Sleep -Milliseconds 900
    Get-Process DeskLuxWin -ErrorAction SilentlyContinue | Select-Object Name, Id, Path
}
