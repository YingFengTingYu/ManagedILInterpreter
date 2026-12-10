#Requires -Version 7.4
param(
    [ValidateSet('managed','win-x64','win-x86')][string[]]$Platforms = @('managed'),
    [switch]$Members,
    [switch]$MembersOnly,
    [switch]$StageOnly,
    [string]$Work = (Join-Path $PSScriptRoot '../../artifacts/shop-check'),
    [string]$CoreSource = (Join-Path $PSScriptRoot '../../src/ManagedILInterpreter')
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$workPath = [IO.Path]::GetFullPath($Work)
$feed = Join-Path $workPath 'feed'
$packages = Join-Path $workPath 'packages'
$tests = Join-Path $PSScriptRoot '../../tests/Shop'
$catalog = Join-Path $PSScriptRoot 'catalog.json'
$version = '0.1.0-shop.' + [DateTime]::UtcNow.Ticks
$hostProject = Join-Path $PSScriptRoot 'Host/ShopHost.csproj'
$build = @('-c', 'Release', "-p:CorePackageVersion=$version", "-p:RestoreAdditionalProjectSources=$feed")
dotnet pack $CoreSource -c Release "-p:PackageVersion=$version" -o $feed
$stage = Join-Path $PSScriptRoot 'build-guests.ps1'
if ($MembersOnly) { & $stage -Output $packages -Language IronPython }
else {
    & $stage -Output $packages
    & (Join-Path $tests 'stage-replacements.ps1') -Packages $packages
}
$oracle = Join-Path $workPath 'oracle/Oracle.dll'
dotnet build (Join-Path $tests 'Oracle/Oracle.csproj') -c Release -o (Split-Path $oracle)
$managed = Join-Path $workPath 'managed/ShopHost.dll'
dotnet build $hostProject @build -o (Split-Path $managed)
$assets = Get-Content (Join-Path $PSScriptRoot 'Host/obj/project.assets.json') -Raw | ConvertFrom-Json -AsHashtable
$hash = [Convert]::ToBase64String([Security.Cryptography.SHA512]::HashData([IO.File]::ReadAllBytes(
    (Join-Path $feed "ManagedILInterpreter.$version.nupkg"))))
if ($hash -cne $assets.libraries["ManagedILInterpreter/$version"].sha512) { throw 'Host restored a different archive.' }
Write-Output "Verified local ManagedILInterpreter $version"

$cases = [Collections.Generic.List[object]]::new()
foreach ($pair in 'CSharp/CSharpShop','FSharp/FSharpShop','VisualBasic/VisualBasicShop','GSharp/GSharpShop','IronPython/PythonShop') {
    $language, $assembly = $pair.Split('/')
    $cases.Add(@((Join-Path $packages $language), "$assembly.dll", 'run', $catalog, '34/1/1|42/0/2'))
}
$csharp = Join-Path $packages 'CSharp'
$cases.Add(@($csharp, 'CSharpShop.dll', 'save', (Join-Path $tests 'backpack.json'), 'guest/2/4'))
$cases.Add(@($csharp, 'CSharpShop.dll', 'catalog', (Join-Path $tests 'bad-catalog.json'), 'JsonException $.Product.Price'))
$cases.Add(@($csharp, 'CSharpShop.dll', 'save', (Join-Path $tests 'bad-save.json'), "JsonException $.bags[1].Items['red.apple']"))
$sharedCaseCount = $cases.Count
$python = Join-Path $packages 'IronPython'
$reload = @('first/1/0/0','second/0/1/0','third/0/0/1')
$receipts = @('34/1/1|42/0/2','38/1/1|47/0/2','42/1/1|52/0/2')
for ($i = 1; $i -le 3; $i++) {
    $cases.Add(@((Join-Path $packages "reload$i"), 'Reload.dll', 'run', $catalog, $reload[$i - 1]))
    if ($i -gt 1) { $cases.Add(@((Join-Path $packages "python$i"), 'PythonShop.dll', 'run', $catalog, $receipts[$i - 1])) }
}
function Test-SavedStock([string]$platform, [string]$json, [string]$command, [string[]]$arguments) {
    $file = Join-Path $workPath "backpack-$platform.json"
    [IO.File]::WriteAllText($file, $json)
    # A new host process opens its own session and receives only the persisted JSON.
    & $command @arguments $csharp CSharpShop.dll stock $file 'guest/2/5/2'
}
if (!$MembersOnly) {
    $desktopCases = [Collections.Generic.List[object]]::new()
    foreach ($case in $cases) {
        $expected = & dotnet $oracle @case
        Write-Output $expected
        $desktopCases.Add(@{
            package = Split-Path $case[0] -Leaf
            entry = $case[1]
            operation = $case[2]
            input = Split-Path $case[3] -Leaf
            expected = [string]$expected
        })
    }
    $restock = @($csharp, 'CSharpShop.dll', 'restock', (Join-Path $tests 'backpack.json'))
    $desktopSave = & dotnet $oracle @restock
    $desktopStock = Test-SavedStock 'clr' $desktopSave 'dotnet' @($oracle)
    Write-Output $desktopStock
    @{
        version = $version
        shared = @($desktopCases | Select-Object -First $sharedCaseCount)
        pythonReplacement = @($desktopCases | Where-Object { $_.package -in 'IronPython', 'python2', 'python3' })
        dllReplacement = @($desktopCases | Where-Object { $_.package -in 'reload1', 'reload2', 'reload3' })
        stock = [string]$desktopStock
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $workPath 'shop-clr.json')
}
if ($Members -or $MembersOnly) {
    $names = & dotnet $oracle $python PythonShop.dll members
    if ($names -cne 'int32 members found') { throw "CLR member probe returned $names" }
    $set = New-Item -ItemType Directory -Force (Join-Path $packages 'member-names')
    dotnet build (Join-Path $tests 'MemberNames/MemberNames.csproj') -c Release
    Copy-Item (Join-Path $tests 'MemberNames/bin/Release/net10.0/MemberNames.dll') $set
    Get-ChildItem "$python/*.dll" | Where-Object BaseName -NotIn 'PythonShop','ShopContracts' | Copy-Item -Destination $set
    $snapshot = @($set.FullName, 'MemberNames.dll', 'run', $catalog)
    $expectedNames = & dotnet $oracle @snapshot
}

if ($StageOnly) { return }

foreach ($platform in $Platforms) {
    if ($platform -eq 'managed') { $command = 'dotnet'; $arguments = @($managed) }
    else {
        $destination = Join-Path $workPath $platform
        dotnet publish $hostProject @build -r $platform -p:PublishAot=true -p:RuntimeFrameworkVersion=10.0.15 -o $destination
        $command = Join-Path $destination 'ShopHost.exe'; $arguments = @()
    }
    if ($MembersOnly) {
        & $command @arguments $python PythonShop.dll members
        & $command @arguments $snapshot[0] MemberNames.dll memberSnapshot $catalog $expectedNames
        continue
    }
    # The CLR has already checked every variant. Within the interpreter also keep a neighbor live during reload.
    foreach ($case in $cases.GetRange(0, $sharedCaseCount)) {
        Write-Output "$platform $($case[1]) $($case[2])"
        $output = & $command @arguments @case
        $output
        if ($platform -ne 'managed' -and $output[0] -cne ($platform.Substring(4).ToUpperInvariant() + ', dynamic code False')) {
            throw "Unexpected host mode: $($output[0])"
        }
    }
    $saved = & $command @arguments @restock $desktopSave
    Test-SavedStock $platform $saved[-1] $command $arguments
    & $command @arguments $python PythonShop.dll isolation $catalog (Join-Path $packages 'python2') (Join-Path $packages 'python3') @receipts
    & $command @arguments (Join-Path $packages 'reload1') Reload.dll isolation $catalog (Join-Path $packages 'reload2') (Join-Path $packages 'reload3') @reload
    if ($Members) {
        & $command @arguments $python PythonShop.dll members
        & $command @arguments $snapshot[0] MemberNames.dll memberSnapshot $catalog $expectedNames
    }
}
