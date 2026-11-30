#!/bin/bash

# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Desk Brightness Calibration Studio
# @raycast.mode silent

# Optional parameters:
# @raycast.icon 🎨
# @raycast.packageName Desk Control

DESKLUX_BIN="/Applications/DeskLux.app/Contents/MacOS/DeskLux"
if ! pgrep -x DeskLux >/dev/null 2>&1; then
  open -a /Applications/DeskLux.app
  sleep 0.5
fi
exec "$DESKLUX_BIN" calibrate-ui
