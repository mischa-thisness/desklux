# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Desk Brightness Status
# @raycast.mode fullOutput

# Optional parameters:
# @raycast.icon 🔆
# @raycast.packageName Desk Control

$exe = Join-Path $env:LOCALAPPDATA "Programs\DeskLux\DeskLuxWin.exe"  # installed by windows/install.ps1
& $exe status
