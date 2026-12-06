#Requires -Version 7.4
param([string]$Output = (Join-Path $PSScriptRoot '../../artifacts/shop/packages'))
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$projects = [ordered]@{
    CSharp = @('CSharpShop.csproj', 'ShopContracts')
    FSharp = @('FSharpShop.fsproj', 'ShopContracts', 'FSharp.Core')
    VisualBasic = @('VisualBasicShop.vbproj', 'ShopContracts')
    GSharp = @('GSharpShop.gsproj', 'ShopContracts', 'Gsharp.Runtime.Values')
    IronPython = @('PythonShop.csproj', 'ShopContracts', 'IronPython', 'IronPython.Modules', 'Microsoft.Dynamic',
        'Microsoft.Scripting', 'System.Linq.Expressions', 'Mono.Unix', 'Microsoft.Scripting.Metadata')
}
foreach ($language in $projects.Keys) {
    $project, $libraries = $projects[$language]
    $source = Join-Path $PSScriptRoot $language
    dotnet build (Join-Path $source $project) -c Release --nologo
    $folder = New-Item -ItemType Directory -Force (Join-Path $Output $language)
    $entry = [IO.Path]::GetFileNameWithoutExtension($project)
    foreach ($library in @($entry) + @($libraries)) {
        Copy-Item -LiteralPath (Join-Path $source "bin/Release/net10.0/$library.dll") -Destination $folder
    }
    if ($language -eq 'IronPython') {
        Copy-Item -LiteralPath (Join-Path $source 'main.py') -Destination $folder
        $inventory = New-Item -ItemType Directory -Force (Join-Path $folder 'inventory')
        Copy-Item (Join-Path $source 'inventory/*.py') -Destination $inventory
    }
}
