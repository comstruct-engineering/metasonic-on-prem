@echo off
setlocal
cd /d "%~dp0"
call run.bat dms-find-invoices
exit /b %ERRORLEVEL%
