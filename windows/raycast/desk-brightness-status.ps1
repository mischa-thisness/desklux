# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Desk Brightness Status
# @raycast.mode fullOutput

# Optional parameters:
# @raycast.icon 🔆
# @raycast.packageName Desk Control

$exe = Join-Path $env:USERPROFILE "Projects\desklux\windows\DeskLuxWin\publish\DeskLuxWin.exe"
& $exe status
