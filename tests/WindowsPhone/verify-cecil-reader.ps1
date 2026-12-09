[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $CecilSource,
    [Parameter(Mandatory)][string] $Wp70References,
    [Parameter(Mandatory)][string] $Wp75References,
    [string] $OutputDirectory,
    [string] $DesktopReferences = "${env:ProgramFiles(x86)}\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8"
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$cecil = (Resolve-Path -LiteralPath $CecilSource).Path
if (!$OutputDirectory) { $OutputDirectory = Join-Path $root 'artifacts/wp7-cecil' }
$OutputDirectory = (New-Item -ItemType Directory -Force $OutputDirectory).FullName

function Read-ManagedReferences([string] $Directory) {
    $result = @(Get-ChildItem -LiteralPath $Directory -File -Filter '*.dll' |
        Sort-Object Name | Where-Object {
            try {
                $null = [System.Reflection.AssemblyName]::GetAssemblyName($_.FullName)
                $true
            } catch [System.BadImageFormatException] {
                $false
            }
        })
    foreach ($required in 'mscorlib.dll','System.dll','System.Core.dll') {
        if ($required -notin $result.Name) { throw "Missing $required in $Directory" }
    }
    return $result
}

function Invoke-Compile([string] $File, [string[]] $Arguments) {
    $response = [IO.Path]::ChangeExtension($File, '.rsp')
    $Arguments | Set-Content -LiteralPath $response -Encoding utf8
    & $dotnet $csc '-noconfig' "@$response"
    if ($LASTEXITCODE -ne 0) { throw "Compiler failed: $File" }
}

function Reference-Options($References) {
    return @($References | ForEach-Object { '-reference:"' + $_.FullName + '"' })
}

$meta = [xml](Get-Content -Raw -LiteralPath (Join-Path $cecil 'Mono.Cecil.csproj'))
$sources = @($meta.Project.ItemGroup.Compile | Where-Object { $_.Include } | ForEach-Object {
    '"' + (Resolve-Path -LiteralPath (Join-Path $cecil $_.Include)).Path + '"'
})
$settings = Get-Content -Raw -LiteralPath (Join-Path $cecil 'Mono.Cecil.settings')
if ($sources.Count -lt 100 -or !$settings.Contains('NET_3_5;NET_4_0;SILVERLIGHT;CF')) {
    throw 'Supply source for the upstream Cecil 0.9.6 tag with its original Windows Phone settings.'
}

$profiles = [ordered]@{
    wp70 = @(Read-ManagedReferences $Wp70References)
    wp75 = @(Read-ManagedReferences $Wp75References)
}
foreach ($profile in $profiles.Keys) {
    if ('Microsoft.Phone.dll' -notin $profiles[$profile].Name) {
        throw "Not a Windows Phone SDK reference profile: $profile"
    }
}
$coreHashes = @($profiles.Keys | ForEach-Object {
    Get-FileHash -Algorithm SHA256 -LiteralPath (($profiles[$_] | Where-Object Name -eq 'mscorlib.dll').FullName)
})
if ($coreHashes[0].Hash -eq $coreHashes[1].Hash) { throw 'Supply two distinct phone SDK profiles.' }

$desktopRefs = @(Read-ManagedReferences $DesktopReferences)
$baseOptions = @('-nologo','-preferreduilang:en-US','-nostdlib+','-optimize+','-deterministic+')
$records = @()

Push-Location $root
try {
    $sdk = (& dotnet --version | Select-Object -Last 1).Trim()
    if ($LASTEXITCODE) { throw 'dotnet --version failed.' }
    $dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
    $csc = Join-Path (Split-Path $dotnet) "sdk/$sdk/Roslyn/bincore/csc.dll"
    & $dotnet build "$PSScriptRoot/Guest/Guest.csproj" -c Release -p:NuGetAudit=false
    if ($LASTEXITCODE) { throw 'Guest build failed.' }
    $guest = Join-Path $PSScriptRoot 'Guest/bin/Release/net10.0/Wp7GuestProbe.dll'

    foreach ($name in $profiles.Keys) {
        $dir = (New-Item -ItemType Directory -Force (Join-Path $OutputDirectory $name)).FullName
        $library = Join-Path $dir 'Mono.Cecil.dll'
        $probe = Join-Path $dir 'Wp7CecilProbe.dll'
        $hostFile = Join-Path $dir 'CecilDesktopControl.exe'
        $refs = @(Reference-Options $profiles[$name])
        Invoke-Compile $library ($baseOptions + $refs + @('-target:library',
            '-define:TRACE;NET_3_5;NET_4_0;SILVERLIGHT;CF',
            ('-out:"' + $library + '"'),
            ('-keyfile:"' + (Join-Path $cecil 'mono.snk') + '"')) + $sources)
        Invoke-Compile $probe ($baseOptions + $refs + @('-target:library','-define:MANAGEDIL_LEGACY_HOST',
            ('-out:"' + $probe + '"'), ('-reference:"' + $library + '"'),
            ('"' + (Join-Path $PSScriptRoot 'CecilProbe/CecilProbe.cs') + '"'),
            ('"' + (Join-Path $PSScriptRoot 'CecilProbe/HostViewChecks.cs') + '"'),
            ('"' + (Join-Path $PSScriptRoot 'CecilProbe/FrameTimerChecks.cs') + '"'),
            ('"' + (Join-Path $root 'src/ManagedILInterpreter/LegacyHost/HostByteView.cs') + '"'),
            ('"' + (Join-Path $root 'src/ManagedILInterpreter/LegacyHost/FrameTimers.cs') + '"')))
        $cecilHash = (Get-FileHash -LiteralPath $library -Algorithm SHA256).Hash
        $probeHash = (Get-FileHash -LiteralPath $probe -Algorithm SHA256).Hash

        # Only the launcher targets desktop Framework. It loads the exact
        # phone-compiled reader/probe, never the modern guest as code.
        Invoke-Compile $hostFile ($baseOptions + @(Reference-Options $desktopRefs) + @('-target:exe',
            ('-out:"' + $hostFile + '"'), ('-reference:"' + $library + '"'), ('-reference:"' + $probe + '"'),
            ('"' + (Join-Path $PSScriptRoot 'CecilProbe/Desktop.cs') + '"')))
        $out = & $hostFile $guest $cecilHash $probeHash
        if ($LASTEXITCODE -or $out -notmatch '^ADD=[1-9]\d*\|LOOP=[1-9]\d*\|HANDLERS=1$') {
            throw "$name desktop reader control failed: $out"
        }
        $records += [ordered]@{ profile=$name; readerSha256=$cecilHash; probeSha256=$probeHash; result="$out" }
        Write-Output "$name desktop control: $out"
    }
    if ($records[0].result -ne $records[1].result) { throw 'The two readers decoded different IL counts.' }
    [ordered]@{ cecilTag='0.9.6'; guestSha256=(Get-FileHash $guest -Algorithm SHA256).Hash; results=$records } |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'results.json') -Encoding utf8
} finally {
    Pop-Location
}
