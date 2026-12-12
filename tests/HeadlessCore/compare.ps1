#Requires -Version 7.2
param(
    [Parameter(Mandatory)][string]$Snapshot,
    [Parameter(Mandatory)][string]$Baseline,
    [ValidateRange(1, 2660)][int]$Ticks = 5,
    [ValidateRange(1, 100)][int]$Rounds = 4,
    [switch]$Portable
)

$ErrorActionPreference = 'Stop'
$target = if ($Portable) { 'netstandard2.0' } else { 'net10.0' }
$root = Join-Path $PSScriptRoot '../../artifacts/headless-core'
$runner = Join-Path $root "runner-$target"
$snapshotPath = (Resolve-Path -LiteralPath $Snapshot).Path
$previous = (Get-Item -LiteralPath $Baseline).FullName
if (!(Test-Path -LiteralPath "$runner/HeadlessHost.dll")) {
    throw "Run run.ps1 for $target with the same snapshot first"
}
# Use identical guest bytes, host and dependencies for both implementations.
$out = (New-Item -ItemType Directory -Path (Join-Path $root ("comparison-" + [IO.Path]::GetRandomFileName()))).FullName
Write-Host "Logs and runners in $out"
foreach ($name in 'baseline', 'candidate') {
    Copy-Item -LiteralPath $runner -Destination "$out/$name" -Recurse
}
Copy-Item -LiteralPath $previous -Destination "$out/baseline/ManagedILInterpreter.dll" -Force
foreach ($name in 'baseline', 'candidate') {
    $hash = (Get-FileHash -LiteralPath "$out/$name/ManagedILInterpreter.dll").Hash
    Write-Host "$name SHA256 $hash"
}

function Get-ReplayMedian([double[]]$Values) {
    $sorted = @($Values | Sort-Object)
    $mid = [int][math]::Floor($sorted.Count / 2)
    if ($sorted.Count % 2) { return $sorted[$mid] }
    return ($sorted[$mid - 1] + $sorted[$mid]) / 2
}

$reference = $null
$results = foreach ($i in 1..$Rounds) {
    $order = if ($i % 2) { 'baseline', 'candidate' } else { 'candidate', 'baseline' }
    foreach ($name in $order) {
        $log = "$out/$name-$i.log"
        dotnet "$out/$name/HeadlessHost.dll" $snapshotPath race $Ticks $target *> $log
        if ($LASTEXITCODE) { throw "Replay failed. See $log" }
        $stats = & "$PSScriptRoot/summarize.ps1" -Log $log | Select-Object -Last 1
        $ticksAndCounts = @(Get-Content -LiteralPath $log | Where-Object { $_ -match '^\s*Tick tick=' } |
            ForEach-Object { $_ -replace ' CLR=.*? instructions=', ' ' -replace ' allocated=.*', '' })
        if ($ticksAndCounts.Count -ne $Ticks) { throw "Unexpected tick count in $log" }
        if ($null -eq $reference) { $reference = $ticksAndCounts }
        elseif (Compare-Object $reference $ticksAndCounts) { throw "Checksum or instruction count changed in $log" }
        Write-Host "$name round $i   $($stats.IlMedianMs) ms   $($stats.MeanAllocatedMB) MB"
        [pscustomobject]@{ Name = $name; Time = $stats.IlMedianMs; Allocation = $stats.MeanAllocatedMB }
    }
}
foreach ($name in 'baseline', 'candidate') {
    $group = @($results | Where-Object Name -eq $name)
    [pscustomobject]@{
        Name = $name
        Rounds = $group.Count
        Ticks = $Ticks
        MedianOfMediansMs = [math]::Round((Get-ReplayMedian $group.Time), 2)
        MedianOfMeanAllocatedMB = [math]::Round((Get-ReplayMedian $group.Allocation), 2)
    }
}
