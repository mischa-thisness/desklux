#!/bin/bash

# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Desk Off (All Displays & Mute)
# @raycast.mode silent

# Optional parameters:
# @raycast.icon 🌙
# @raycast.packageName Desk Control

# Documentation:
# @raycast.description Turn off Legion, MacBook, and ASUS PG32UCDP displays and mute Sonos Beam
# @raycast.author DeskLux

exec "$HOME/.local/bin/desk-off" --delay 300
