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

$script = Join-Path $env:USERPROFILE ".local\bin\desk-off.py"
$py = @(
    (Join-Path $env:LOCALAPPDATA "Programs\Python\Python313\python.exe"),
    (Join-Path $env:LOCALAPPDATA "Programs\Python\Python312\python.exe"),
    (Join-Path $env:LOCALAPPDATA "Programs\Python\Python311\python.exe")
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if ($py) {
    & $py -X utf8 $script --displays-only --delay 300
} else {
    & python -X utf8 $script --displays-only --delay 300
}
