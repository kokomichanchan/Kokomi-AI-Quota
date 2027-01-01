# Compiles AIQuota.exe with the C# compiler that ships with Windows. No downloads, nothing to install.
#   powershell -ExecutionPolicy Bypass -File src\build.ps1 [-Out folder] [-IfNeeded]
param([string]$Out = '', [switch]$IfNeeded)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Out) { $Out = $root }
$exe = Join-Path $Out 'AIQuota.exe'
$sources = Get-ChildItem -LiteralPath $PSScriptRoot -Filter *.cs
$version = [IO.File]::ReadAllText((Join-Path $root 'version.txt')).Trim()
if ($IfNeeded -and (Test-Path -LiteralPath $exe)) {
  $newest = ($sources + (Get-Item -LiteralPath (Join-Path $root 'version.txt')) | Measure-Object LastWriteTimeUtc -Maximum).Maximum
  if ((Get-Item -LiteralPath $exe).LastWriteTimeUtc -ge $newest) { exit 0 }
}
$net = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path "$net\csc.exe")) { $net = Join-Path $env:SystemRoot 'Microsoft.NET\Framework\v4.0.30319' }
$work = Join-Path ([IO.Path]::GetTempPath()) ('aiq-build-' + $PID)
[void](New-Item -ItemType Directory -Force $work)
try {
  $number = "$version.0.0"
  [IO.File]::WriteAllText("$work\version.cs", "using System.Reflection;`r`n[assembly: AssemblyVersion(`"$number`")]`r`n[assembly: AssemblyFileVersion(`"$number`")]`r`n[assembly: AssemblyInformationalVersion(`"$version`")]`r`n")
  $list = @('/nologo', '/target:winexe', '/platform:anycpu', '/optimize+', '/unsafe+', '/codepage:65001', '/main:Program', "/out:`"$work\AIQuota.exe`"", "/win32icon:`"$root\web\icon.ico`"")
  foreach ($r in 'System.dll', 'System.Core.dll', 'System.Net.Http.dll', 'System.IO.Compression.dll', "$net\WPF\UIAutomationClient.dll", "$net\WPF\UIAutomationTypes.dll", "$net\WPF\WindowsBase.dll") { $list += "/r:`"$r`"" }
  foreach ($s in $sources) { $list += '"' + $s.FullName + '"' }
  $list += "`"$work\version.cs`""
  [IO.File]::WriteAllLines("$work\build.rsp", [string[]]$list, (New-Object Text.UTF8Encoding $true))
  & "$net\csc.exe" /noconfig "@$work\build.rsp"
  if ($LASTEXITCODE) { exit 1 }
  [void](New-Item -ItemType Directory -Force $Out)
  # a running program cannot be overwritten, but it can be renamed
  $old = "$exe.old"
  Remove-Item -LiteralPath $old -Force -ErrorAction SilentlyContinue
  if (Test-Path -LiteralPath $exe) { Move-Item -LiteralPath $exe -Destination $old -Force }
  Move-Item -LiteralPath "$work\AIQuota.exe" -Destination $exe
  Remove-Item -LiteralPath $old -Force -ErrorAction SilentlyContinue
} finally { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
exit 0
