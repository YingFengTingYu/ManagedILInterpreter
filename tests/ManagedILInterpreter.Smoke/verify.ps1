#Requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$Feed,
    [string]$RuntimeVersion = '10.0.15'
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$feedPath = (Resolve-Path -LiteralPath $Feed).Path
$archive = Join-Path $feedPath "ManagedILInterpreter.$Version.nupkg"
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    $dlls = @($zip.Entries.FullName | Where-Object { $_ -like '*.dll' })
    if ($dlls.Count -ne 1 -or $dlls[0] -cne 'lib/net10.0/ManagedILInterpreter.dll') {
        throw "Unexpected managed package contents: $dlls"
    }
    $reader = [IO.StreamReader]::new($zip.GetEntry('ManagedILInterpreter.nuspec').Open())
    try { [xml]$spec = $reader.ReadToEnd() } finally { $reader.Dispose() }
    $dependencies = @($spec.package.metadata.dependencies.group.dependency.id | Sort-Object)
    if (Compare-Object @('Mono.Cecil', 'System.Formats.Nrbf') $dependencies) {
        throw "Unexpected core dependencies: $dependencies"
    }
} finally { $zip.Dispose() }

$work = [IO.Directory]::CreateTempSubdirectory('managed-il-smoke-').FullName
Write-Output "Standalone project directory: $work"
foreach ($project in 'Host', 'Guest', 'Arithmetic') {
    $destination = New-Item -ItemType Directory -Path (Join-Path $work $project)
    Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot $project) -File |
        Where-Object Extension -In '.cs', '.csproj' | Copy-Item -Destination $destination
}
$hostProject = Join-Path $work 'Host/Host.csproj'
$guestProject = Join-Path $work 'Guest/Guest.csproj'
$guestBin = Join-Path $work 'guest-bin'
$managed = Join-Path $work 'managed'
$native = Join-Path $work 'native'
$restore = @('--source', $feedPath, '--source', 'https://api.nuget.org/v3/index.json')
$hostOptions = @('-c', 'Release', "-p:CorePackageVersion=$Version", '--nologo')

dotnet build $guestProject -c Release -o $guestBin @restore --nologo
dotnet build $hostProject @hostOptions @restore -o $managed
dotnet (Join-Path $managed 'Host.dll') $guestBin managed
dotnet publish $hostProject @hostOptions @restore -r win-x64 -p:PublishAot=true "-p:RuntimeFrameworkVersion=$RuntimeVersion" -o $native
& (Join-Path $native 'Host.exe') $guestBin native

foreach ($project in 'Host', 'Guest', 'Arithmetic') {
    $assets = Get-Content -Raw -LiteralPath (Join-Path $work "$project/obj/project.assets.json") | ConvertFrom-Json -AsHashtable
    $packages = @($assets.libraries.Keys)
    if ($packages -match '^WindEngine([./]|$)') { throw "$project resolved a WindEngine dependency." }
    if ($project -ne 'Host') { continue }
    if ($packages -notcontains "ManagedILInterpreter/$Version") { throw 'Host did not restore the specified core package.' }
    $package = $assets.libraries["ManagedILInterpreter/$Version"]
    $hash = [Convert]::ToBase64String([Security.Cryptography.SHA512]::HashData([IO.File]::ReadAllBytes($archive)))
    if ($hash -cne $package.sha512) { throw 'Restored core package differs from the local archive.' }
}
Write-Output "Verified local package $Version and zero WindEngine dependencies."
