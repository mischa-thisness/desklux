# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Wake All Mesh Displays
# @raycast.mode compact

# Optional parameters:
# @raycast.icon 🌅
# @raycast.packageName Desk Control

# Documentation:
# @raycast.description Release display-off keep-awake guards and wake all mesh displays (ASUS PG32UCDP, MacBook XDR, Legion Pro 7 OLED)
# @raycast.author DeskLux

# desk-off.cmd (installed next to DeskLuxWin.exe by windows/install.ps1) finds Python and desk-off.py.
& (Join-Path $env:LOCALAPPDATA "Programs\DeskLux\desk-off.cmd") --wake
exit $LASTEXITCODE
