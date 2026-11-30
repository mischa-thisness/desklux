@echo off
setlocal
set "PY="
if exist "%LOCALAPPDATA%\Programs\Python\Python313\python.exe" set "PY=%LOCALAPPDATA%\Programs\Python\Python313\python.exe"
if not defined PY if exist "%LOCALAPPDATA%\Programs\Python\Python312\python.exe" set "PY=%LOCALAPPDATA%\Programs\Python\Python312\python.exe"
if not defined PY if exist "%LOCALAPPDATA%\Programs\Python\Python311\python.exe" set "PY=%LOCALAPPDATA%\Programs\Python\Python311\python.exe"
if defined PY (
    "%PY%" -X utf8 "%USERPROFILE%\.local\bin\desk-off.py" %*
    exit /b %ERRORLEVEL%
)
where py >nul 2>&1
if %ERRORLEVEL%==0 (
    py -3 -X utf8 "%USERPROFILE%\.local\bin\desk-off.py" %*
    exit /b %ERRORLEVEL%
)
python -X utf8 "%USERPROFILE%\.local\bin\desk-off.py" %*
exit /b %ERRORLEVEL%
