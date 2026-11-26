@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start-Client.ps1" -Pause %*
set "clientExitCode=%errorlevel%"
endlocal & exit /b %clientExitCode%
