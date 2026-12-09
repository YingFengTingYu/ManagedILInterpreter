[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Wp70References,
    [Parameter(Mandatory)][string] $Wp75References,
    [string] $Wp70Cecil,
    [string] $Wp75Cecil,
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if (!$OutputDirectory) { $OutputDirectory = Join-Path $root 'artifacts/wp7-compare' }
$OutputDirectory = (New-Item -Path $OutputDirectory -ItemType Directory -Force).FullName
$project = Join-Path $root 'src/ManagedILInterpreter'
$profiles = [ordered]@{}
foreach ($profile in @(@('wp70', $Wp70References), @('wp75', $Wp75References))) {
    $profilePath = (Resolve-Path -LiteralPath $profile[1]).Path
    $refs = @(Get-ChildItem -LiteralPath $profilePath -Filter '*.dll' -File |
        Sort-Object Name | Where-Object {
            try {
                $null = [System.Reflection.AssemblyName]::GetAssemblyName($_.FullName)
                $true
            } catch [System.BadImageFormatException] {
                Write-Verbose "Skipping native SDK binary $($_.Name)."
                $false
            }
        })
    foreach ($required in @('mscorlib.dll', 'System.dll', 'System.Core.dll', 'System.Windows.dll', 'Microsoft.Phone.dll')) {
        if ($required -notin $refs.Name) { throw "$profilePath is missing $required; use the real WP SDK profile directory." }
    }
    $cecil = if ($profile[0] -eq 'wp70') { $Wp70Cecil } else { $Wp75Cecil }
    if ($cecil) {
        $assembly = Get-Item -LiteralPath $cecil
        if ([System.Reflection.AssemblyName]::GetAssemblyName($assembly.FullName).Name -ne 'Mono.Cecil') {
            throw "$cecil is not a Mono.Cecil assembly."
        }
        $refs += $assembly
    }
    $profiles[$profile[0]] = $refs
}
$coreHashes = foreach ($profileName in $profiles.Keys) {
    $core = $profiles[$profileName] | Where-Object Name -eq 'mscorlib.dll'
    (Get-FileHash -LiteralPath $core.FullName -Algorithm SHA256).Hash
}
if ($coreHashes[0] -eq $coreHashes[1]) { throw 'The two mscorlib inputs are identical. Supply two distinct WP SDK profiles.' }

Push-Location $root
try {
    $sdk = (& dotnet --version | Select-Object -Last 1).Trim()
    if ($LASTEXITCODE) { throw 'dotnet --version failed.' }
    $dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
    $csc = Join-Path (Split-Path $dotnet) "sdk/$sdk/Roslyn/bincore/csc.dll"
    if (!(Test-Path -LiteralPath $csc)) { throw "Roslyn not found: $csc" }
    & dotnet build "$project/ManagedILInterpreter.csproj" -c Release -m:1 -p:PortableBuildProbe=true -p:EmitCompilerGeneratedFiles=true -p:NuGetAudit=false
    if ($LASTEXITCODE) { throw 'Baseline portable build failed.' }

    $obj = Join-Path $project 'obj/Release/netstandard2.0'
    $projectSources = Get-ChildItem -LiteralPath $project -Filter '*.cs' -File -Recurse |
        Where-Object { $_.FullName.Substring($project.Length + 1) -notmatch '^(bin|obj)[/\\]' }
    $generatedSources = Get-ChildItem -LiteralPath (Join-Path $obj 'generated') -Filter '*.cs' -File -Recurse
    $globalUsings = Get-Item -LiteralPath (Join-Path $obj 'ManagedILInterpreter.GlobalUsings.g.cs')
    $sources = @($projectSources) + @($generatedSources) + @($globalUsings)
    if (!$generatedSources) { throw 'The portable source generator produced no files.' }

    # A diagnostic, not a supported build target. Deliberately use only phone SDK
    # references plus an explicitly supplied phone Cecil, if requested. Do not use desktop NuGet assets.
    $summaries = [ordered]@{}
    foreach ($name in $profiles.Keys) {
        $outputAssembly = Join-Path $OutputDirectory "$name.dll"
        $response = Join-Path $OutputDirectory "$name.rsp"
        $log = Join-Path $OutputDirectory "$name.log"
        $options = @('-nologo','-preferreduilang:en-US','-target:library','-nostdlib+','-langversion:14.0',
            '-unsafe+','-deterministic+','-nullable:enable','-define:NETSTANDARD;NETSTANDARD2_0',
            ('-out:"' + $outputAssembly + '"'),
            ('-resource:"' + (Join-Path $obj 'FrameworkCatalog.deflate') + '",ManagedILInterpreter.FrameworkCatalog'))
        $options += @($profiles[$name] | ForEach-Object { '-reference:"' + $_.FullName + '"' })
        $options += @($sources | Sort-Object FullName | ForEach-Object { '"' + $_.FullName + '"' })
        $options | Set-Content -LiteralPath $response -Encoding utf8
        & dotnet $csc '-noconfig' "@$response" 2>&1 | Set-Content -LiteralPath $log -Encoding utf8
        $compilerExit = $LASTEXITCODE
        $diagnostics = @(Get-Content -LiteralPath $log | ForEach-Object {
            if ($_ -match '(error CS\d+):\s*(.*)$') { $Matches[1] + ': ' + $Matches[2] }
        } | Sort-Object -Unique)
        if ($compilerExit -ne 0 -and !$diagnostics) { throw "$name compiler failed without C# diagnostics; see $log" }
        $hashes = @($profiles[$name] | ForEach-Object {
            [ordered]@{ name = $_.Name; sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
        })
        $summaries[$name] = [ordered]@{
            compilerExit = $compilerExit
            distinctErrors = $diagnostics.Count
            diagnostics = $diagnostics
            references = $hashes
        }
        Write-Output "$name : exit=$compilerExit distinct errors=$($diagnostics.Count)"
    }

    $only70 = @($summaries.wp70.diagnostics | Where-Object { $_ -notin $summaries.wp75.diagnostics })
    $only75 = @($summaries.wp75.diagnostics | Where-Object { $_ -notin $summaries.wp70.diagnostics })
    [ordered]@{
        sdk = $sdk
        sourceFiles = $sources.Count
        wp70 = $summaries.wp70
        wp75 = $summaries.wp75
        onlyWp70 = $only70
        onlyWp75 = $only75
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'comparison.json') -Encoding utf8
    Write-Output "Only WP7.0: $($only70.Count); only WP7.5: $($only75.Count). This is compile-time evidence only."
    if ($summaries.wp70.compilerExit -ne 0 -or $summaries.wp75.compilerExit -ne 0) { exit 1 }
} finally {
    Pop-Location
}
