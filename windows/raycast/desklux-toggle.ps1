# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title DeskLux Toggle Panel
# @raycast.mode silent

# Optional parameters:
# @raycast.icon ☀️
# @raycast.packageName Desk Control

$exe = Join-Path $env:LOCALAPPDATA "Programs\DeskLux\DeskLuxWin.exe"  # installed by windows/install.ps1
if (Get-Process -Name DeskLuxWin -ErrorAction SilentlyContinue) {
    & $exe --toggle
} else {
    Start-Process -FilePath $exe
}
