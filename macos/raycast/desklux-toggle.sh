#!/bin/bash

# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title DeskLux Toggle Panel
# @raycast.mode silent

# Optional parameters:
# @raycast.icon ☀️
# @raycast.packageName Desk Control

DESKLUX_BIN="/Applications/DeskLux.app/Contents/MacOS/DeskLux"
if pgrep -x DeskLux >/dev/null 2>&1; then
  exec "$DESKLUX_BIN" --toggle
else
  open -a /Applications/DeskLux.app
fi
