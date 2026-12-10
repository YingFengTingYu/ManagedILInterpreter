#Requires -Version 7.4
param(
    [string]$FrozenShop,
    [string]$FrozenPackages,
    [ValidateSet('net10.0','net11.0')][string]$GuestFramework = 'net10.0',
    [switch]$WindowsDebugX64,
    [switch]$SkipMemberProbes
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$temp = [IO.Directory]::CreateTempSubdirectory('original-bcl-examples-').FullName
Write-Output "Verification inputs and logs: $temp"
$hostConfiguration = if ($WindowsDebugX64) { 'Debug' } else { 'Release' }
$hostProperties = @(if ($WindowsDebugX64) { '-p:PlatformTarget=x64' })
dotnet build "$PSScriptRoot/ShopHost/ShopHost.csproj" -c $hostConfiguration @hostProperties --nologo --artifacts-path "$temp/build"
$player = "$temp/build/bin/ShopHost/$($hostConfiguration.ToLowerInvariant())/ShopHost.dll"
$shop = "$temp/shop"
if ($FrozenShop) {
    Copy-Item -LiteralPath $FrozenShop -Destination $shop -Recurse
    # Earlier sample outputs bundled an 8.0 framework DLL. Only copy guest dependencies into the new session.
    foreach ($name in 'IronPython','python2','python3','reload1','reload2','reload3') {
        $old = Join-Path "$shop/$name" 'System.Linq.Expressions.dll'
        if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old }
    }
} else {
    & "$repo/examples/Shop/build-guests.ps1" -Output $shop -GuestFramework $GuestFramework
    & "$repo/tests/Shop/stage-replacements.ps1" -Packages $shop -GuestFramework $GuestFramework
}
if (!$FrozenPackages) {
    $FrozenPackages = "$temp/packages"
    $argsForGuest = @("-p:GuestTargetFramework=$GuestFramework")
    $fixtures = "$repo/tests/ManagedILInterpreter.Packages"
    dotnet build "$fixtures/Entry" @argsForGuest -c Release -o "$FrozenPackages/original" --nologo
    dotnet build "$fixtures/Forwarder" @argsForGuest -c Release -o "$FrozenPackages/forwarded" --nologo
    Copy-Item "$FrozenPackages/original/PackageGuest.dll","$FrozenPackages/original/Consumer.dll" "$FrozenPackages/forwarded"
    foreach ($variant in 'newer','missing') {
        $null = New-Item -ItemType Directory "$FrozenPackages/$variant"
        Copy-Item "$FrozenPackages/forwarded/PackageGuest.dll","$FrozenPackages/forwarded/Consumer.dll","$FrozenPackages/forwarded/Facade.dll" "$FrozenPackages/$variant"
    }
    dotnet build "$fixtures/Leaf" @argsForGuest -c Release -p:AssemblyVersion=3.0.0.0 -o "$FrozenPackages/newer" --nologo
}
$tests = "$repo/tests/Shop"
dotnet build "$tests/Oracle" -c Release -o "$temp/oracle" --nologo
$oracleVersion = ([xml](Get-Content "$repo/src/ManagedILInterpreter/Framework/RuntimePack.props" -Raw)).Project.PropertyGroup.BclPackageVersion
$oracle = @('exec','--fx-version',$oracleVersion,"$temp/oracle/Oracle.dll")
# Compile the supplemental member snapshot only when it was not included with the frozen guests.
$members = "$shop/member-names"
if (!$SkipMemberProbes -and !(Test-Path "$members/MemberNames.dll")) {
    dotnet build "$tests/MemberNames" -c Release "-p:GuestTargetFramework=$GuestFramework" -o "$temp/member-build" --nologo
    $null = New-Item -Force -ItemType Directory $members
    Copy-Item "$temp/member-build/MemberNames.dll" $members
    Get-ChildItem "$shop/IronPython/*.dll" | Where-Object BaseName -NotIn 'PythonShop','ShopContracts' | Copy-Item -Destination $members
}
$PSNativeCommandUseErrorActionPreference = $false
$failures = [Collections.Generic.List[string]]::new()
function Check([string]$label, [string[]]$arguments, [string]$rejection) {
    $output = & dotnet $player @arguments 2>&1
    $code = $LASTEXITCODE
    $output | Out-File -LiteralPath "$temp/$label.log" -Encoding utf8
    if ((!$rejection -and $code -eq 0) -or ($rejection -and $code -ne 0 -and ($output -match $rejection))) {
        Write-Output "PASS $label"
    } else {
        $failures.Add($label)
        Write-Output "FAIL $label  $($output | Select-Object -Skip 1 -First 1)"
    }
}
$catalog = "$repo/examples/Shop/catalog.json"
foreach ($pair in 'CSharp/CSharpShop','FSharp/FSharpShop','VisualBasic/VisualBasicShop','GSharp/GSharpShop','IronPython/PythonShop') {
    $lang, $entry = $pair.Split('/')
    Check $lang @("$shop/$lang", "$entry.dll", 'run', $catalog, '34/1/1|42/0/2')
}
Check save @("$shop/CSharp", 'CSharpShop.dll', 'save', "$tests/backpack.json", 'guest/2/4')
Check badCatalog @("$shop/CSharp", 'CSharpShop.dll', 'catalog', "$tests/bad-catalog.json", 'JsonException $.Product.Price')
Check badSave @("$shop/CSharp", 'CSharpShop.dll', 'save', "$tests/bad-save.json", "JsonException $.bags[1].Items['red.apple']")
$restock = @("$shop/CSharp", 'CSharpShop.dll', 'restock', "$tests/backpack.json")
$officialSave = & dotnet @oracle @restock 2> "$temp/restock-clr.log"
if ($LASTEXITCODE -ne 0) { throw "CLR restock oracle failed. See $temp/restock-clr.log" }
Check restock ($restock + [string]$officialSave)
[IO.File]::WriteAllText("$temp/saved-backpack.json", [string]$officialSave)
if (!$failures.Contains('restock')) {
    [IO.File]::WriteAllText("$temp/saved-backpack.json", (Get-Content "$temp/restock.log" -Tail 1))
}
Check stock @("$shop/CSharp",'CSharpShop.dll','stock',"$temp/saved-backpack.json",'guest/2/5/2')
foreach ($variant in 'reload1/Reload/first/1/0/0','reload2/Reload/second/0/1/0','reload3/Reload/third/0/0/1',
    'python2/PythonShop/38/1/1|47/0/2','python3/PythonShop/42/1/1|52/0/2') {
    $folder,$dll,$expected = $variant -split '/',3
    Check $folder @("$shop/$folder", "$dll.dll", 'run', $catalog, $expected)
}
if (!$SkipMemberProbes) {
    $names = & dotnet @oracle $members MemberNames.dll run $catalog 2> "$temp/member-snapshot-clr.log"
    if ($LASTEXITCODE -ne 0) { throw "CLR member snapshot failed. See $temp/member-snapshot-clr.log" }
    Check memberSnapshot @($members,'MemberNames.dll','memberSnapshot',$catalog,[string]$names)
    Check reflection @("$shop/IronPython",'PythonShop.dll','members')
}
Check replace @("$shop/reload1",'Reload.dll','isolation',$catalog,"$shop/reload2","$shop/reload3",'first/1/0/0','second/0/1/0','third/0/0/1')
Check pythonReplace @("$shop/IronPython",'PythonShop.dll','isolation',$catalog,"$shop/python2","$shop/python3",'34/1/1|42/0/2','38/1/1|47/0/2','42/1/1|52/0/2')
$inputFile = "$temp/culture.txt"
foreach ($case in 'original/fr-CA/original','forwarded/fr-CA/francais','forwarded/de-DE/neutral','missing/fr-CA/error','newer/fr-CA/error') {
    $variant,$culture,$expected = $case.Split('/')
    [IO.File]::WriteAllText($inputFile, $culture)
    $pattern = if ($expected -eq 'error') { 'Missing package dependency.*Leaf, Version=2\.0\.0\.0' }
    Check "$variant-$culture" @("$FrozenPackages/$variant",'PackageGuest.dll','run',$inputFile,$expected) $pattern
}
if ($failures.Count) { throw "$($failures.Count) failed checks. See $temp" }
exit 0
