#Requires -Version 7.4
param(
    [string]$Work = (Join-Path $PSScriptRoot '../../../artifacts/shop-check'),
    [string]$Browser = "${env:ProgramFiles}/Google/Chrome/Application/chrome.exe",
    [ValidateRange(1, 7200)][int]$TimeoutSeconds = 3600
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$workPath = (Resolve-Path $Work).Path
$feed = Join-Path $workPath 'feed'
$archive = Get-ChildItem "$feed/ManagedILInterpreter.*.nupkg" | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
if (!$archive) { throw 'Run examples/Shop/verify.ps1 first to build the local package and guests.' }
$version = $archive.BaseName.Substring('ManagedILInterpreter.'.Length)
$baselineFile = Join-Path $workPath 'shop-clr.json'
if (!(Test-Path -LiteralPath $baselineFile)) {
    throw 'Run examples/Shop/verify.ps1 without -MembersOnly to stage the desktop CLR results.'
}
$baseline = Get-Content -LiteralPath $baselineFile -Raw | ConvertFrom-Json
if ($baseline.version -cne $version) { throw 'The desktop CLR results belong to a different package. Rerun examples/Shop/verify.ps1.' }
$site = New-Item -Force -ItemType Directory (Join-Path $workPath 'browser')
$project = Join-Path $PSScriptRoot 'ShopBrowser.csproj'
$build = @('-p:Configuration=Release', "-p:CorePackageVersion=$version", "-p:RestoreAdditionalProjectSources=$feed",
    "-p:BootsharpPublishDirectory=$site/runtime", "-p:BootsharpBinariesDirectory=$site/wasm", "-p:BootsharpPackageDirectory=$site")
dotnet restore $project @build
$bin = (dotnet msbuild $project @build -getProperty:EmscriptenUpstreamBinPath).Trim()
if (!(Test-Path -LiteralPath $bin)) { throw 'Install the .NET 10 WebAssembly build tools.' }
$oldPath = $env:Path
try {
    $env:Path = $bin + [IO.Path]::PathSeparator + $env:Path
    dotnet publish $project @build --no-restore
} finally { $env:Path = $oldPath }
foreach ($package in ($baseline.shared + $baseline.pythonReplacement + $baseline.dllReplacement).package | Sort-Object -Unique) {
    $zip = Join-Path $site "$package.zip"
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip }
    [IO.Compression.ZipFile]::CreateFromDirectory((Join-Path $workPath "packages/$package"), $zip)
}
$testFiles = @($baselineFile, (Join-Path $workPath 'backpack-clr.json'), (Join-Path $PSScriptRoot 'index.html'),
    (Join-Path $PSScriptRoot '../../../examples/Shop/catalog.json'))
$testFiles += foreach ($fixture in 'backpack.json', 'bad-catalog.json', 'bad-save.json') { Join-Path $PSScriptRoot "../$fixture" }
Copy-Item -LiteralPath $testFiles -Destination $site
python (Join-Path $PSScriptRoot 'run.py') $site $Browser --timeout $TimeoutSeconds
