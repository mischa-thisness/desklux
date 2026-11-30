#!/bin/bash

# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Desk Brightness Status
# @raycast.mode fullOutput

# Optional parameters:
# @raycast.icon 🔆
# @raycast.packageName Desk Control

if [ -x "/Applications/DeskLux.app/Contents/MacOS/DeskLux" ]; then
  exec /Applications/DeskLux.app/Contents/MacOS/DeskLux status
fi
exec "$HOME/.local/bin/desk-brightness" status
