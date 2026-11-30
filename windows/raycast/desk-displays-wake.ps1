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

$script = Join-Path $env:USERPROFILE ".local\bin\desk-off.py"
$py = @(
    (Join-Path $env:LOCALAPPDATA "Programs\Python\Python313\python.exe"),
    (Join-Path $env:LOCALAPPDATA "Programs\Python\Python312\python.exe"),
    (Join-Path $env:LOCALAPPDATA "Programs\Python\Python311\python.exe")
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if ($py) {
    & $py -X utf8 $script --wake
} else {
    & python -X utf8 $script --wake
}
