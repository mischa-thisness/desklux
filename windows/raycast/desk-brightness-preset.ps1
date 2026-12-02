# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Desk Brightness Preset
# @raycast.mode compact

# Optional parameters:
# @raycast.icon 🎚️
# @raycast.packageName Desk Control
# @raycast.argument1 { "type": "dropdown", "placeholder": "Preset", "data": [{"title": "Night (90 nits)", "value": "night"}, {"title": "Dim (140 nits)", "value": "dim"}, {"title": "Desk (200 nits)", "value": "desk"}, {"title": "Match (240 nits)", "value": "match"}, {"title": "Bright (265 nits)", "value": "bright"}, {"title": "Max (450 nits)", "value": "max"}] }

param([string]$Preset)
$exe = Join-Path $env:LOCALAPPDATA "Programs\DeskLux\DeskLuxWin.exe"  # installed by windows/install.ps1
& $exe preset $Preset --osd
