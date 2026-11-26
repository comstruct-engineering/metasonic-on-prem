@echo off
setlocal
cd /d "%~dp0"

if not exist logs mkdir logs

echo.>> logs\sync.log
echo ===== %DATE% %TIME% =====>> logs\sync.log
call run.bat --live >> logs\sync.log 2>&1
exit /b %ERRORLEVEL%
