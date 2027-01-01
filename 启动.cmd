@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0src\build.ps1" -IfNeeded || (pause & exit /b 1)
start "" /d "%~dp0." "%~dp0AIQuota.exe" --open
