@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start-Dev.ps1" -Pause %*
if errorlevel 1 pause
endlocal
