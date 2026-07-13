@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0package-delivery.ps1" %*
exit /b %ERRORLEVEL%
