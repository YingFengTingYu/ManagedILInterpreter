#Requires -Version 7.4
param([string]$Work = (Join-Path $PSScriptRoot '../../artifacts/shop-check'))
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$workPath = (Resolve-Path -LiteralPath $Work).Path
$oracle = Join-Path $workPath 'oracle/Oracle.dll'
$player = Join-Path $workPath 'win-x64/ShopHost.exe'
if (!(Test-Path $oracle) -or !(Test-Path $player)) { throw 'First run examples/Shop/verify.ps1 -Platforms win-x64.' }
# Isolate variant outputs so a previous run cannot supply a missing assembly.
$stage = [IO.Directory]::CreateTempSubdirectory('managed-il-packages-').FullName
Write-Output "DLL test packages: $stage"
$original = Join-Path $stage 'original'
$forwarded = Join-Path $stage 'forwarded'
$missing = Join-Path $stage 'missing'
$newer = Join-Path $stage 'newer'
$inputFile = Join-Path $stage 'culture.txt'

dotnet build "$PSScriptRoot/Entry/Entry.csproj" -c Release -o $original
dotnet build "$PSScriptRoot/Forwarder/Forwarder.csproj" -c Release -o $forwarded
Copy-Item "$original/PackageGuest.dll","$original/Consumer.dll" $forwarded
$null = New-Item -ItemType Directory $missing,$newer
foreach ($folder in $missing,$newer) {
    Copy-Item "$forwarded/PackageGuest.dll","$forwarded/Consumer.dll","$forwarded/Facade.dll" $folder
}
dotnet build "$PSScriptRoot/Leaf/Leaf.csproj" -c Release -p:AssemblyVersion=3.0.0.0 -o $newer

function Compare-Label($folder, $culture, $expected) {
    [IO.File]::WriteAllText($inputFile, $culture)
    $actual = & dotnet $oracle $folder PackageGuest.dll run $inputFile $expected
    & $player $folder PackageGuest.dll run $inputFile $actual
}
Compare-Label $original 'fr-CA' 'original'
Compare-Label $forwarded 'fr-CA' 'francais'
Compare-Label $forwarded 'de-DE' 'neutral'

function Test-Rejection([string]$command, [string[]]$arguments, [string]$pattern) {
    $PSNativeCommandUseErrorActionPreference = $false
    $diagnostic = & $command @arguments 2>&1 | Out-String
    if ($LASTEXITCODE -eq 0 -or $diagnostic -notmatch $pattern) {
        throw "Expected a dependency failure containing '$pattern'. Output: $diagnostic"
    }
}
Test-Rejection 'dotnet' @($oracle, $missing, 'PackageGuest.dll', 'run', $inputFile) 'Leaf, Version=2\.0\.0\.0'
Test-Rejection $player @($missing, 'PackageGuest.dll', 'run', $inputFile) 'Missing package dependency.*Leaf, Version=2\.0\.0\.0'
# The desktop resolver can bind a higher version. Package references require an exact identity.
& dotnet $oracle $newer PackageGuest.dll run $inputFile 'neutral'
Test-Rejection $player @($newer, 'PackageGuest.dll', 'run', $inputFile) 'Missing package dependency.*Leaf, Version=2\.0\.0\.0'
Write-Output 'Verified transitive references, type forwarding, satellite fallback, missing DLL and version conflict.'
exit 0
