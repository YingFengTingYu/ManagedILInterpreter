#Requires -Version 7.4
param([Parameter(Mandatory)][string]$Packages, [ValidateSet('net10.0','net11.0')][string]$GuestFramework = 'net10.0')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$buildOptions = @("-p:GuestTargetFramework=$GuestFramework")
for ($i = 1; $i -le 3; $i++) {
    $revision = @('FIRST', 'SECOND', 'THIRD')[$i - 1]
    $project = Join-Path $PSScriptRoot 'Reload/Reload.csproj'
    $folder = New-Item -ItemType Directory -Force (Join-Path $Packages "reload$i")
    dotnet build $project -c Release "-p:Revision=$revision" @buildOptions
    Copy-Item (Join-Path $PSScriptRoot "Reload/bin/Release/$GuestFramework/Reload.dll") $folder
    Get-ChildItem (Join-Path $Packages 'IronPython/*.dll') |
        Where-Object BaseName -NotIn 'PythonShop', 'ShopContracts' | Copy-Item -Destination $folder

    if ($i -eq 1) { continue }
    $variant = New-Item -ItemType Directory -Force (Join-Path $Packages "python$i")
    Copy-Item (Join-Path $Packages 'IronPython/*') $variant -Recurse -Force
    # Same import names and DLLs. Only this shop's unit price changes.
    $items = Join-Path $variant 'inventory/items.py'
    $fee = $i - 1
    Add-Content -LiteralPath $items -Value @"

_base_rule = apply_round
def apply_round(orders, paid, price, discount, total, stock, declined):
    return _base_rule(orders, paid, price + $fee, discount, total, stock, declined)
"@
}
