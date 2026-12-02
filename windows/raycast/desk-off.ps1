# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Desk Off (All Displays & Mute)
# @raycast.mode silent

# Optional parameters:
# @raycast.icon 🌙
# @raycast.packageName Desk Control

# Documentation:
# @raycast.description Turn off Legion, MacBook XDR, and ASUS PG32UCDP displays and mute Sonos Beam Gen 2
# @raycast.author DeskLux

# desk-off.cmd (installed next to DeskLuxWin.exe by windows/install.ps1) finds Python and desk-off.py.
& (Join-Path $env:LOCALAPPDATA "Programs\DeskLux\desk-off.cmd") --delay 300
exit $LASTEXITCODE
