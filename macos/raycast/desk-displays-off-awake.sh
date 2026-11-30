#!/bin/bash

# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Displays Off — Keep Machines Awake (Mesh)
# @raycast.mode silent

# Optional parameters:
# @raycast.icon 🖥️
# @raycast.packageName Desk Control

# Documentation:
# @raycast.description Turn off all mesh displays (ASUS PG32UCDP, MacBook XDR, Legion Pro 7 OLED) while keeping both machines awake and audio unmuted
# @raycast.author DeskLux

exec "$HOME/.local/bin/desk-off" --displays-only --delay 300
