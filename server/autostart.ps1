# Started by the Startup shortcut: run the local service without opening a window.
param([string]$Node = 'node')
Start-Process -FilePath $Node -ArgumentList '--disable-warning=ExperimentalWarning', 'server\main.js' -WorkingDirectory (Split-Path -Parent $PSScriptRoot) -WindowStyle Hidden
