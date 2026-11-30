# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Desk Brightness Calibration Studio
# @raycast.mode silent

# Optional parameters:
# @raycast.icon 🎨
# @raycast.packageName Desk Control

$exe = Join-Path $env:USERPROFILE "Projects\desklux\windows\DeskLuxWin\publish\DeskLuxWin.exe"
if (-not (Get-Process -Name DeskLuxWin -ErrorAction SilentlyContinue)) {
    Start-Process -FilePath $exe
    Start-Sleep -Milliseconds 600
}
& $exe calibrate-ui
