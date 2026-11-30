#!/bin/bash

# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Desk Brightness Sync (Match to Mac)
# @raycast.mode compact

# Optional parameters:
# @raycast.icon 🔆
# @raycast.packageName Desk Control

if [ -x "/Applications/DeskLux.app/Contents/MacOS/DeskLux" ]; then
  exec /Applications/DeskLux.app/Contents/MacOS/DeskLux sync --osd
fi
exec "$HOME/.local/bin/desk-brightness" sync --osd
