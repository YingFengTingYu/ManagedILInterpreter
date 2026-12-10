#Requires -Version 7.4
param(
    [string]$Output = (Join-Path $PSScriptRoot '../../artifacts/shop/packages'),
    [ValidateSet('net10.0','net11.0')][string]$GuestFramework = 'net10.0',
    [ValidateSet('CSharp','FSharp','VisualBasic','GSharp','IronPython')][string[]]$Language =
        @('CSharp','FSharp','VisualBasic','GSharp','IronPython')
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$buildOptions = @("-p:GuestTargetFramework=$GuestFramework")
$projects = [ordered]@{
    CSharp = @('CSharpShop.csproj', 'ShopContracts')
    FSharp = @('FSharpShop.fsproj', 'ShopContracts', 'FSharp.Core')
    VisualBasic = @('VisualBasicShop.vbproj', 'ShopContracts')
    GSharp = @('GSharpShop.gsproj', 'ShopContracts', 'Gsharp.Runtime.Values')
    IronPython = @('PythonShop.csproj', 'ShopContracts', 'IronPython', 'IronPython.Modules', 'Microsoft.Dynamic',
        'Microsoft.Scripting', 'System.CodeDom', 'System.Configuration.ConfigurationManager',
        'System.Diagnostics.EventLog', 'System.Security.Cryptography.ProtectedData', 'Mono.Unix', 'Microsoft.Scripting.Metadata')
}
foreach ($name in $Language) {
    $project, $libraries = $projects[$name]
    $source = Join-Path $PSScriptRoot $name
    dotnet build (Join-Path $source $project) -c Release --nologo @buildOptions
    $folder = New-Item -ItemType Directory -Force (Join-Path $Output $name)
    $entry = [IO.Path]::GetFileNameWithoutExtension($project)
    foreach ($library in @($entry) + @($libraries)) {
        Copy-Item -LiteralPath (Join-Path $source "bin/Release/$GuestFramework/$library.dll") -Destination $folder
    }
    if ($name -eq 'IronPython') {
        # Older staging runs included a private framework DLL in this directory.
        $oldFramework = Join-Path $folder 'System.Linq.Expressions.dll'
        if (Test-Path -LiteralPath $oldFramework) { Remove-Item -LiteralPath $oldFramework }
        Copy-Item -LiteralPath (Join-Path $source 'main.py') -Destination $folder
        $inventory = New-Item -ItemType Directory -Force (Join-Path $folder 'inventory')
        Copy-Item (Join-Path $source 'inventory/*.py') -Destination $inventory
    }
}
