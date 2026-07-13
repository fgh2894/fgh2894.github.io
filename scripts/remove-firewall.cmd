@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0remove-firewall.ps1" %*
exit /b %ERRORLEVEL%
