#Requires -Version 7.4
param([switch]$Trace, [switch]$WindowsDebugX64)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = $PSScriptRoot
$frozen = Join-Path $root 'Frozen10'
foreach ($line in (Get-Content "$frozen/SHA256SUMS")) {
    $digest, $name = $line -split '  '
    if ((Get-FileHash -LiteralPath "$frozen/$name").Hash -cne $digest) { throw "Frozen guest changed: $name" }
}
dotnet build "$root/Guest/Guest.csproj" -f net11.0 -c Release --nologo
dotnet build "$root/Probes/Probes.csproj" -f net11.0 -c Release --nologo
$hostConfiguration = if ($WindowsDebugX64) { 'Debug' } else { 'Release' }
$hostProperties = @(if ($WindowsDebugX64) { '-p:PlatformTarget=x64' })
dotnet build "$root/Runner/Runner.csproj" -c $hostConfiguration @hostProperties --nologo
$runner = "$root/Runner/bin/$hostConfiguration/net10.0/Runner.dll"
$PSNativeCommandUseErrorActionPreference = $false
$previousTrace = $env:BCL_TRACE
try {
    if ($Trace) { $env:BCL_TRACE = '1' }
    Write-Output 'Frozen net10.0 guest'
    dotnet $runner $frozen $frozen
    $old = $LASTEXITCODE
    Write-Output 'Independently built net11.0 guest'
    dotnet $runner "$root/Guest/bin/Release/net11.0" "$root/Probes/bin/Release/net11.0" --extended
    $new = $LASTEXITCODE
    if ($old -or $new) { throw "Compatibility checks failed. net10.0 exit=$old, net11.0 exit=$new" }
} finally { $env:BCL_TRACE = $previousTrace }
