# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Desk Brightness (All 3 Displays)
# @raycast.mode compact

# Optional parameters:
# @raycast.icon ☀️
# @raycast.packageName Desk Control
# @raycast.argument1 { "type": "text", "placeholder": "nits (15-500), +20/-20, or preset (night/dim/desk/match/bright/max)" }

param([string]$Level)
$exe = Join-Path $env:LOCALAPPDATA "Programs\DeskLux\DeskLuxWin.exe"  # installed by windows/install.ps1
& $exe set $Level --osd
