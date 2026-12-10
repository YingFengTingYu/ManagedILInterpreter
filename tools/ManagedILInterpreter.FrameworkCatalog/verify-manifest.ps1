#Requires -Version 7.4
param([Parameter(Mandatory)][string]$PreviousPackDirectory, [string]$Packages = $env:NUGET_PACKAGES, [switch]$Write)
$ErrorActionPreference = 'Stop'
if (!$Packages) { $Packages = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget/packages' }
$framework = Join-Path $PSScriptRoot '../../src/ManagedILInterpreter/Framework'
$config = ([xml](Get-Content "$framework/RuntimePack.props" -Raw)).Project.PropertyGroup
$id = $config.BclPackageId.ToLowerInvariant()
$version = $config.BclPackageVersion
$pack = "$Packages/$id/$version"
$archive = "$id.$version.nupkg"
if ((Get-FileHash "$pack/$archive").Hash -cne $config.BclPackageSha256) { throw "Wrong package: $archive" }
$previous = (Resolve-Path -LiteralPath $PreviousPackDirectory).Path
$rows = @("# https://api.nuget.org/v3-flatcontainer/$id/$version/$archive", '# name, implementation identity, SHA-256, accepted .NET 10 identity (tab-separated)')
foreach ($dll in (Get-ChildItem "$pack/$($config.BclPackagePath)" -Filter '*.dll' | Sort-Object Name)) {
    $identity = [Reflection.AssemblyName]::GetAssemblyName($dll.FullName)
    $old = Join-Path $previous $dll.Name
    $alias = if (Test-Path -LiteralPath $old) {
        $prior = [Reflection.AssemblyName]::GetAssemblyName($old)
        if ($prior.Name -cne $identity.Name -or [Convert]::ToHexString($prior.GetPublicKeyToken()) -cne [Convert]::ToHexString($identity.GetPublicKeyToken())) { throw "Review identity change for $old" }
        $prior.FullName
    }
    $rows += @($identity.Name,$identity.FullName,(Get-FileHash $dll.FullName).Hash,$alias) -join [char]9
}
$path = Join-Path $framework 'Manifest.tsv'
if ($Write) { [IO.File]::WriteAllText($path, ($rows -join [char]10) + [char]10) }
elseif (Compare-Object $rows (Get-Content -LiteralPath $path) -SyncWindow 0) { throw 'Manifest differs from the runtime packs.' }
Write-Output "Verified $($rows.Count - 2) assembly records for $id $version"
