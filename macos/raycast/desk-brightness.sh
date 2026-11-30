#!/bin/bash

# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Desk Brightness (All 3 Displays)
# @raycast.mode compact

# Optional parameters:
# @raycast.icon ☀️
# @raycast.packageName Desk Control
# @raycast.argument1 { "type": "text", "placeholder": "nits (15-500), +20/-20, or preset (night/dim/desk/match/bright/max)" }

if [ -x "/Applications/DeskLux.app/Contents/MacOS/DeskLux" ]; then
  exec /Applications/DeskLux.app/Contents/MacOS/DeskLux set "$1" --osd
fi
exec "$HOME/.local/bin/desk-brightness" set "$1" --osd
