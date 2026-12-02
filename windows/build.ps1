#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Build and publish DeskLuxWin (.NET 10 WPF single-file) into windows/DeskLuxWin/publish.
    The publish folder is a complete app folder: DeskLuxWin.exe plus the helpers it resolves
    from its own directory (desk-off.py, desk-off.cmd, desk-brightness.cmd and, with
    -BuildDisplayOff, display-off.exe). To install it for daily use (per-user Programs folder,
    autostart task, helpers) run windows/install.ps1, which calls this script.
    -RestartTray restarts the \DeskLuxWin-Tray task (or starts the published exe when no task
    exists); -ExportIcon refreshes the multi-size app icon.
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

$trayTask = $null
if ($RestartTray) {
    $trayTask = Get-ScheduledTask -TaskPath '\' -TaskName 'DeskLuxWin-Tray' -ErrorAction SilentlyContinue
    if ($trayTask -and $trayTask.Principal.RunLevel -eq 'Highest') {
        Write-Warning "\DeskLuxWin-Tray runs with highest privileges; the app then refuses to run its display-power helpers. Run windows\install.ps1 (not elevated) to replace it with a least-privilege task."
    }
    if ($trayTask) {
        Write-Host "==> Stopping \DeskLuxWin-Tray ..."
        Stop-ScheduledTask -InputObject $trayTask -ErrorAction SilentlyContinue
    }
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
    # Next to DeskLuxWin.exe, where the app, desk-off.py and install.ps1 look for it.
    $outExe = Join-Path $publishDir 'display-off.exe'
    $srcCs  = Join-Path $PSScriptRoot 'display-off\DisplayOff.cs'
    Write-Host "==> Compiling native display-off.exe -> $outExe ..."
    & $csc /nologo /optimize+ /target:winexe /out:$outExe $srcCs
    if ($LASTEXITCODE -ne 0) { throw "csc.exe compile failed with exit code $LASTEXITCODE" }
    Write-Host "==> Built: $outExe"
}

if ($RestartTray) {
    $publishedExe = Join-Path $publishDir 'DeskLuxWin.exe'
    if ($trayTask) {
        $taskExe = [Environment]::ExpandEnvironmentVariables(($trayTask.Actions | Select-Object -First 1).Execute).Trim('"')
        Write-Host "==> Restarting \DeskLuxWin-Tray ($taskExe) ..."
        Start-ScheduledTask -InputObject $trayTask
        if ($taskExe -and -not [string]::Equals([IO.Path]::GetFullPath($taskExe), $publishedExe, [StringComparison]::OrdinalIgnoreCase)) {
            Write-Warning "The task runs $taskExe, not this build. Run windows\install.ps1 to deploy it there."
        }
    } else {
        Write-Warning "No \DeskLuxWin-Tray task is registered (windows\install.ps1 creates it); starting $publishedExe directly."
        Start-Process -FilePath $publishedExe -ArgumentList '--tray'
    }
    Start-Sleep -Milliseconds 900
    $running = Get-Process DeskLuxWin -ErrorAction SilentlyContinue
    if (-not $running) { throw 'DeskLuxWin did not start.' }
    $running | Select-Object Name, Id, Path
}
