@echo off
rem Runs DeskLuxWin.exe from the folder this shim lives in (the install folder written by
rem windows\install.ps1), or from the publish folder when run inside a checkout (windows\bin).
setlocal
set "EXE=%~dp0DeskLuxWin.exe"
if not exist "%EXE%" set "EXE=%~dp0..\DeskLuxWin\publish\DeskLuxWin.exe"
if not exist "%EXE%" (
    echo desk-brightness: DeskLuxWin.exe not found next to this script. Run windows\install.ps1. 1>&2
    exit /b 1
)
"%EXE%" %*
exit /b %ERRORLEVEL%
