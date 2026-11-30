#!/bin/bash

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

exec "$HOME/.local/bin/desk-off" --wake
