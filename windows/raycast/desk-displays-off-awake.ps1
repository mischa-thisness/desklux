# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Displays Off — Keep Machines Awake (Mesh)
# @raycast.mode silent

# Optional parameters:
# @raycast.icon 🖥️
# @raycast.packageName Desk Control

# Documentation:
# @raycast.description Turn off all mesh displays (ASUS PG32UCDP, MacBook XDR, Legion Pro 7 OLED) while keeping both machines awake and audio unmuted
# @raycast.author DeskLux

# desk-off.cmd (installed next to DeskLuxWin.exe by windows/install.ps1) finds Python and desk-off.py.
& (Join-Path $env:LOCALAPPDATA "Programs\DeskLux\desk-off.cmd") --displays-only --delay 300
exit $LASTEXITCODE
