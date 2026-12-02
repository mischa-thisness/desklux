# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Desk Brightness Sync (Match to Local)
# @raycast.mode compact

# Optional parameters:
# @raycast.icon 🔆
# @raycast.packageName Desk Control

$exe = Join-Path $env:LOCALAPPDATA "Programs\DeskLux\DeskLuxWin.exe"  # installed by windows/install.ps1
& $exe sync --osd
