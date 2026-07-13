@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0configure-firewall.ps1" %*
exit /b %ERRORLEVEL%
