#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Installs DeskLuxWin for the current user: builds it (build.ps1 -BuildDisplayOff), copies
    the app and its helpers to %LOCALAPPDATA%\Programs\DeskLux, registers the \DeskLuxWin-Tray
    logon task (current user, least privilege) and starts the tray app.

.DESCRIPTION
    Installed files (all in %LOCALAPPDATA%\Programs\DeskLux):
      DeskLuxWin.exe       tray app, CLI and MCP server
      display-off.exe      native display power helper
      desk-off.py          display power orchestration (needs Python 3.9+ for peer/Sonos features)
      desk-off.cmd         shim that finds Python and runs desk-off.py
      desk-brightness.cmd  shim that runs DeskLuxWin.exe with the given arguments

    The app resolves these helpers from its own folder, the peer Mac runs DeskLuxWin.exe and
    display-off.exe from this folder, and the Raycast scripts in windows\raycast call it too, so
    the location is fixed. The scheduled task runs with RunLevel Limited (never elevated).
    Nothing is written outside that folder and the task, unless -AddToPath is given.

.PARAMETER SkipBuild
    Install the existing windows\DeskLuxWin\publish folder instead of building first.
.PARAMETER NoAutostart
    Do not register the \DeskLuxWin-Tray logon task.
.PARAMETER NoStart
    Do not start the tray app after installing.
.PARAMETER AddToPath
    Add the install folder to the user PATH so desk-brightness and desk-off work in any shell.
.PARAMETER Uninstall
    Stop the app, remove the task, the install folder and its PATH entry.
#>
param(
    [switch]$SkipBuild,
    [switch]$NoAutostart,
    [switch]$NoStart,
    [switch]$AddToPath,
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$installDir = Join-Path $env:LOCALAPPDATA 'Programs\DeskLux'
$publishDir = Join-Path $PSScriptRoot 'DeskLuxWin\publish'
$taskName   = 'DeskLuxWin-Tray'
$taskPath   = '\'
$userId     = "$env:USERDOMAIN\$env:USERNAME"
$exe        = Join-Path $installDir 'DeskLuxWin.exe'
$helpers    = @('display-off.exe', 'desk-off.py', 'desk-off.cmd', 'desk-brightness.cmd')

function Stop-DeskLux {
    $task = Get-ScheduledTask -TaskPath $taskPath -TaskName $taskName -ErrorAction SilentlyContinue
    if ($task) { Stop-ScheduledTask -InputObject $task -ErrorAction SilentlyContinue }
    Get-Process DeskLuxWin -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400
}

function Get-UserPathEntries {
    $current = [Environment]::GetEnvironmentVariable('Path', 'User')
    if ([string]::IsNullOrEmpty($current)) { return @() }
    return @($current -split ';' | Where-Object { $_ })
}

function Set-UserPathEntries([string[]]$entries) {
    [Environment]::SetEnvironmentVariable('Path', ($entries -join ';'), 'User')
}

if ($Uninstall) {
    Write-Host "==> Stopping DeskLuxWin ..."
    Stop-DeskLux
    if (Get-ScheduledTask -TaskPath $taskPath -TaskName $taskName -ErrorAction SilentlyContinue) {
        Write-Host "==> Removing task \$taskName ..."
        Unregister-ScheduledTask -TaskPath $taskPath -TaskName $taskName -Confirm:$false
    }
    $entries = Get-UserPathEntries
    if ($entries -contains $installDir) {
        Write-Host "==> Removing $installDir from the user PATH ..."
        Set-UserPathEntries @($entries | Where-Object { $_ -ne $installDir })
    }
    if (Test-Path $installDir) {
        Write-Host "==> Removing $installDir ..."
        Remove-Item -Recurse -Force $installDir
    }
    Write-Host "==> DeskLuxWin uninstalled. ~/.config/desk-brightness/config.json was left in place."
    return
}

if (-not $SkipBuild) {
    & (Join-Path $PSScriptRoot 'build.ps1') -BuildDisplayOff
}
foreach ($name in @('DeskLuxWin.exe') + $helpers) {
    if (-not (Test-Path (Join-Path $publishDir $name))) {
        throw "$name is missing from $publishDir. Run windows\build.ps1 -BuildDisplayOff (or drop -SkipBuild)."
    }
}

Write-Host "==> Stopping any running DeskLuxWin ..."
Stop-DeskLux

Write-Host "==> Copying $publishDir -> $installDir ..."
New-Item -ItemType Directory -Force -Path $installDir | Out-Null
Copy-Item -Path (Join-Path $publishDir '*') -Destination $installDir -Recurse -Force

$taskRegistered = $false
$existingTask = Get-ScheduledTask -TaskPath $taskPath -TaskName $taskName -ErrorAction SilentlyContinue
if ($existingTask -and $existingTask.Principal.RunLevel -eq 'Highest') {
    # An elevated tray would run user-writable helpers with high integrity; replace or remove it.
    Write-Warning "The existing \$taskName task runs with highest privileges; it is replaced by a least-privilege task."
}
if ($NoAutostart -and $existingTask) {
    Write-Warning "-NoAutostart: the existing \$taskName task was left as it is ($($existingTask.Actions[0].Execute))."
}
if (-not $NoAutostart) {
    Write-Host "==> Registering logon task \$taskName (user $userId, RunLevel Limited) ..."
    $action    = New-ScheduledTaskAction -Execute $exe -Argument '--tray' -WorkingDirectory $installDir
    $trigger   = New-ScheduledTaskTrigger -AtLogOn -User $userId
    $principal = New-ScheduledTaskPrincipal -UserId $userId -LogonType Interactive -RunLevel Limited
    $settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
        -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
    try {
        Register-ScheduledTask -TaskPath $taskPath -TaskName $taskName -Action $action -Trigger $trigger `
            -Principal $principal -Settings $settings -Force | Out-Null
        $registered = Get-ScheduledTask -TaskPath $taskPath -TaskName $taskName
        if ($registered.Principal.RunLevel -ne 'Limited') {
            Unregister-ScheduledTask -TaskPath $taskPath -TaskName $taskName -Confirm:$false
            throw "\$taskName was registered with RunLevel $($registered.Principal.RunLevel); removed it."
        }
        $taskRegistered = $true
    } catch {
        Write-Warning ("Could not register \$taskName ($($_.Exception.Message)). An older task with the same " +
            "name may have been created from an elevated prompt; delete it there with " +
            "'schtasks /Delete /TN \$taskName /F' and run this script again (not elevated).")
    }
}

if (-not $NoStart) {
    Write-Host "==> Starting DeskLuxWin ..."
    if ($taskRegistered) {
        Start-ScheduledTask -TaskPath $taskPath -TaskName $taskName
    } else {
        Start-Process -FilePath $exe -ArgumentList '--tray' -WorkingDirectory $installDir
    }
    Start-Sleep -Milliseconds 900
    if (-not (Get-Process DeskLuxWin -ErrorAction SilentlyContinue)) {
        Write-Warning "DeskLuxWin did not start; run '$exe' to see why."
    }
}

if ($AddToPath) {
    $entries = Get-UserPathEntries
    if ($entries -notcontains $installDir) {
        Write-Host "==> Adding $installDir to the user PATH (new shells only) ..."
        Set-UserPathEntries (@($entries) + $installDir)
    }
}

$legacyBin = Join-Path $env:USERPROFILE '.local\bin'
$legacy = @('display-off.exe', 'desk-off.py', 'desk-off.cmd', 'desk-brightness.cmd') |
    ForEach-Object { Join-Path $legacyBin $_ } | Where-Object { Test-Path $_ }

Write-Host ""
Write-Host "Installed DeskLuxWin to $installDir"
foreach ($name in @('DeskLuxWin.exe') + $helpers) { Write-Host "  $name" }
if ($taskRegistered) { Write-Host "Autostart: task \$taskName runs '$exe --tray' at logon (RunLevel Limited)." }
elseif ($NoAutostart) { Write-Host "Autostart: not registered (-NoAutostart)." }
Write-Host "Peer display power and Sonos mute need Python 3.9+ from python.org; local display power works without it."
if ($legacy) {
    Write-Host "Older hand-copied helpers are no longer used and can be deleted:"
    $legacy | ForEach-Object { Write-Host "  $_" }
}
