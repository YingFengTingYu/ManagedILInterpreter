#Requires -Version 7.4
param([string]$Browser = "${env:ProgramFiles}/Google/Chrome/Application/chrome.exe")
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$site = Join-Path $PSScriptRoot '../../artifacts/scheduling-browser'
dotnet publish (Join-Path $PSScriptRoot 'Browser/Browser.csproj') -c Release -o $site
Copy-Item (Join-Path $PSScriptRoot 'Guest/bin/Release/net10.0/SchedulingGuest.dll') (Join-Path $site 'wwwroot')
python (Join-Path $PSScriptRoot '../Shop/Browser/run.py') (Join-Path $site 'wwwroot') $Browser --timeout 90
