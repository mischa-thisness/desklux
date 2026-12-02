# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Desk Brightness Calibration Studio
# @raycast.mode silent

# Optional parameters:
# @raycast.icon 🎨
# @raycast.packageName Desk Control

$exe = Join-Path $env:LOCALAPPDATA "Programs\DeskLux\DeskLuxWin.exe"  # installed by windows/install.ps1
if (-not (Get-Process -Name DeskLuxWin -ErrorAction SilentlyContinue)) {
    Start-Process -FilePath $exe
    Start-Sleep -Milliseconds 600
}
& $exe calibrate-ui
