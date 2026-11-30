# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title DeskLux Toggle Panel
# @raycast.mode silent

# Optional parameters:
# @raycast.icon ☀️
# @raycast.packageName Desk Control

$exe = Join-Path $env:USERPROFILE "Projects\desklux\windows\DeskLuxWin\publish\DeskLuxWin.exe"
if (Get-Process -Name DeskLuxWin -ErrorAction SilentlyContinue) {
    & $exe --toggle
} else {
    Start-Process -FilePath $exe
}
