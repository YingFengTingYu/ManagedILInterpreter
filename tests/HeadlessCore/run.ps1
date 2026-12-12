#Requires -Version 7.2
param(
    [string]$Flipside = (Join-Path $PSScriptRoot "../../../Flipside"),
    [string]$NuGet = $(if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME ".nuget/packages" }),
    [string]$InterpreterProject = (Join-Path $PSScriptRoot "../../src/ManagedILInterpreter/ManagedILInterpreter.csproj"),
    [string]$Snapshot,
    [switch]$Portable,
    [ValidateSet("all", "guards", "address", "binary", "vector", "drop", "tracks", "race")]
    [string]$Case = "all",
    [ValidateRange(0,2660)][int]$Ticks = 5
)

$ErrorActionPreference = "Stop"
$InterpreterProject = (Resolve-Path -LiteralPath $InterpreterProject).Path
$work = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../artifacts/headless-core"))
if ($Snapshot) {
    $stage = (Resolve-Path -LiteralPath $Snapshot).Path
} else {
    $game = Join-Path $Flipside "src/Flipside.Game/bin/Release/net10.0"
    $deps = Get-Content -Raw -LiteralPath "$game/Flipside.Game.deps.json" | ConvertFrom-Json -AsHashtable
    $target = $deps.targets[$deps.runtimeTarget.name]
    $stage = Join-Path $work ("input-" + [IO.Path]::GetRandomFileName())
    New-Item -ItemType Directory -Path "$stage/levels" -Force | Out-Null
    Copy-Item -LiteralPath "$game/Flipside.Game.dll" -Destination $stage
    foreach ($name in $target.Keys) {
        if ($deps.libraries[$name].type -ne "package") { continue }
        foreach ($dll in $target[$name].runtime.Keys) {
            if ($dll -like "lib/*.dll") {
                Copy-Item -LiteralPath "$NuGet/$($deps.libraries[$name].path)/$dll" -Destination $stage
            }
        }
    }
    foreach ($i in 0..15) {
        Copy-Item -LiteralPath ("$Flipside/assets/levels/{0:D2}.xml" -f $i) -Destination "$stage/levels"
    }
    Copy-Item -LiteralPath "$Flipside/tests/Flipside.Checks/Fixtures/track1-dual.inputs" -Destination $stage
}
Write-Host "Snapshot $stage"
Get-FileHash -LiteralPath "$stage/WindEngine.dll","$stage/Flipside.Game.dll" | ForEach-Object {
    Write-Host "$([IO.Path]::GetFileName($_.Path)) $($_.Hash)"
}
$targetName = if ($Portable) { "netstandard2.0" } else { "net10.0" }
$output = Join-Path $work "runner-$targetName"
dotnet build "$PSScriptRoot/Host/HeadlessHost.csproj" -c Release "-p:CoreInput=$stage" "-p:InterpreterProject=$InterpreterProject" "-p:PortableBuildProbe=$($Portable.IsPresent)" -o $output
if ($LASTEXITCODE) { exit $LASTEXITCODE }
dotnet "$output/HeadlessHost.dll" $stage $Case.ToLowerInvariant() $Ticks $targetName
exit $LASTEXITCODE
