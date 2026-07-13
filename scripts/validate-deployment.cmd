@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0validate-deployment.ps1" %*
exit /b %ERRORLEVEL%
