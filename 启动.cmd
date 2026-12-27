@echo off
where node >nul 2>nul || (echo Node.js not found. Please install Node.js 22.15 or newer. & pause & exit /b 1)
powershell -NoProfile -Command "Start-Process -FilePath node -ArgumentList '--disable-warning=ExperimentalWarning','server\main.js','--open' -WorkingDirectory '%~dp0.' -WindowStyle Hidden"
