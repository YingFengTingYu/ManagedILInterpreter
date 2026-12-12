#Requires -Version 7.2
param([Parameter(Mandatory)][string]$Log, [string]$ReferenceLog)

$ErrorActionPreference = "Stop"
function Read-ReplayLog([string]$Path) {
    $done = $false
    $frames = [Collections.Generic.List[object]]::new()
    foreach ($line in Get-Content -LiteralPath $Path) {
        if ($line -match '^FAIL ') { throw $line }
        if ($line -match '^\s*Tick tick=') {
            if ($done -or $line -notmatch '^\s*Tick tick=(\d+) ([0-9A-F]{8}) CLR=(\d+[.,]\d+)ms IL=(\d+[.,]\d+)ms instructions=(\d+) allocated=(\d+)\s*$') {
                throw "Unexpected tick record $line"
            }
            if ([int]$Matches[1] -ne $frames.Count + 1) { throw "Missing or repeated tick at $line" }
            $frames.Add([pscustomobject]@{
                Hash = $Matches[2]
                Clr = [double]$Matches[3].Replace(',', '.')
                Il = [double]$Matches[4].Replace(',', '.')
                Instructions = [long]$Matches[5]
                Allocated = [long]$Matches[6]
            })
        }
        if ($line -match '^PASS race ticks=(\d+) checksum=([0-9A-F]{8}) ') {
            if ($done -or !$frames.Count -or [int]$Matches[1] -ne $frames.Count -or $Matches[2] -ne $frames[-1].Hash) {
                throw "Expected one completed replay with at least one matching tick"
            }
            $done = $true
        }
    }
    if (!$done) { throw "No completed race in $Path" }
    return ,$frames
}

$frames = Read-ReplayLog $Log
if ($ReferenceLog) {
    $expected = Read-ReplayLog $ReferenceLog
    if ($expected.Count -lt $frames.Count) {
        throw "Reference log ends at tick $($expected.Count), expected at least $($frames.Count)"
    }
    for ($i = 0; $i -lt $frames.Count; $i++) {
        $a = $expected[$i]
        $b = $frames[$i]
        if ($a.Hash -ne $b.Hash -or $a.Instructions -ne $b.Instructions) {
            throw "Replay mismatch at tick $($i + 1) in $Log. Expected $($a.Hash) / $($a.Instructions), got $($b.Hash) / $($b.Instructions)"
        }
    }
}

function Get-ReplayStats([int]$First, [int]$Last) {
    $sample = $frames.GetRange($First - 1, $Last - $First + 1)
    $il = @($sample.Il | Sort-Object)
    $mid = [int][math]::Floor($il.Count / 2)
    $median = if ($il.Count % 2) { $il[$mid] } else { ($il[$mid - 1] + $il[$mid]) / 2 }
    [pscustomobject]@{
        Ticks = "$First-$Last"
        EndHash = $sample[-1].Hash
        ClrMeanMs = [math]::Round(($sample.Clr | Measure-Object -Average).Average, 2)
        IlMeanMs = [math]::Round(($il | Measure-Object -Average).Average, 2)
        IlMedianMs = [math]::Round($median, 2)
        IlP95Ms = $il[[math]::Ceiling($il.Count * 0.95) - 1]
        MeanInstructions = [math]::Round(($sample.Instructions | Measure-Object -Average).Average)
        MeanAllocatedMB = [math]::Round(($sample.Allocated | Measure-Object -Average).Average / 1000000, 2)
    }
}
if ($frames.Count -gt 5) { Get-ReplayStats 1 5 }
if ($frames.Count -gt 120) {
    Get-ReplayStats 1 120
    Get-ReplayStats 121 $frames.Count
}
Get-ReplayStats 1 $frames.Count
