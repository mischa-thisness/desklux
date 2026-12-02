@echo off
setlocal
rem desk-off.py ships in the same folder as this shim (the install folder or windows\bin).
set "SCRIPT=%~dp0desk-off.py"
set "PY="
if exist "%LOCALAPPDATA%\Programs\Python\Python313\python.exe" set "PY=%LOCALAPPDATA%\Programs\Python\Python313\python.exe"
if not defined PY if exist "%LOCALAPPDATA%\Programs\Python\Python312\python.exe" set "PY=%LOCALAPPDATA%\Programs\Python\Python312\python.exe"
if not defined PY if exist "%LOCALAPPDATA%\Programs\Python\Python311\python.exe" set "PY=%LOCALAPPDATA%\Programs\Python\Python311\python.exe"
if defined PY (
    "%PY%" -X utf8 "%SCRIPT%" %*
    exit /b %ERRORLEVEL%
)
where py >nul 2>&1
if %ERRORLEVEL%==0 (
    py -3 -X utf8 "%SCRIPT%" %*
    exit /b %ERRORLEVEL%
)
python -X utf8 "%SCRIPT%" %*
exit /b %ERRORLEVEL%
