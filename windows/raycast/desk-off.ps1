# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Desk Off (All Displays & Mute)
# @raycast.mode silent

# Optional parameters:
# @raycast.icon 🌙
# @raycast.packageName Desk Control

# Documentation:
# @raycast.description Turn off Legion, MacBook XDR, and ASUS PG32UCDP displays and mute Sonos Beam Gen 2
# @raycast.author DeskLux

$script = Join-Path $env:USERPROFILE ".local\bin\desk-off.py"
$py = @(
    (Join-Path $env:LOCALAPPDATA "Programs\Python\Python313\python.exe"),
    (Join-Path $env:LOCALAPPDATA "Programs\Python\Python312\python.exe"),
    (Join-Path $env:LOCALAPPDATA "Programs\Python\Python311\python.exe")
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if ($py) {
    & $py -X utf8 $script --delay 300
} else {
    & python -X utf8 $script --delay 300
}
