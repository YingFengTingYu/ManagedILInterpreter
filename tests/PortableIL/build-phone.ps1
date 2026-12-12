#Requires -Version 7.4
param(
    [Parameter(Mandatory)][string] $CecilSource,
    [Parameter(Mandatory)][string] $Wp70References,
    [Parameter(Mandatory)][string] $Wp75References,
    [string] $ILVerify,
    [string] $DesktopReferences = "${env:ProgramFiles(x86)}\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8",
    [string] $OutputDirectory = "$PSScriptRoot/../../artifacts/portable-il"
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$out = (New-Item -ItemType Directory -Force $OutputDirectory).FullName
$phone = "$PSScriptRoot/Phone"
$cecil = (Resolve-Path $CecilSource).Path
$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$csc = Join-Path (Split-Path $dotnet) "sdk/$(& $dotnet --version)/Roslyn/bincore/csc.dll"
$profiles = [ordered]@{
    wp70 = @{ refs=$Wp70References; sdk='7.0'; id='{153488f5-c50a-4ea6-9e85-830503efe38f}' }
    wp75 = @{ refs=$Wp75References; sdk='7.1'; id='{4d69125f-094f-47a0-9619-dbda19931001}' }
}
if ((Get-FileHash "$Wp70References/mscorlib.dll").Hash -eq (Get-FileHash "$Wp75References/mscorlib.dll").Hash) {
    throw 'Supply distinct WindowsPhone and WindowsPhone71 SDK profiles.'
}

function Invoke-Compiler([string] $File, [string[]] $References, [string[]] $Sources, [string[]] $Options) {
    $response = [IO.Path]::ChangeExtension($File, '.rsp')
    $arguments = @('-nologo','-nostdlib+','-unsafe-','-optimize+','-deterministic+',('-out:"' + $File + '"')) + $Options
    $arguments += @($References | ForEach-Object { '-reference:"' + (Resolve-Path $_).Path + '"' })
    $arguments += @($Sources | ForEach-Object { '"' + (Resolve-Path $_).Path + '"' })
    $arguments | Set-Content -LiteralPath $response -Encoding utf8
    & $dotnet $csc '-noconfig' "@$response" | Out-Host
}

Add-Type -AssemblyName System.Drawing.Common
function New-PhoneIcon([int] $Size, [string] $Path) {
    $image = [Drawing.Bitmap]::new($Size, $Size)
    $graphics = [Drawing.Graphics]::FromImage($image)
    try {
        $graphics.Clear([Drawing.Color]::FromArgb(255, 37, 61, 122))
        $graphics.FillRectangle([Drawing.Brushes]::White, [int]($Size/4), [int]($Size/3), [int]($Size/2), [int]($Size/3))
        $image.Save($Path, [Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $graphics.Dispose()
        $image.Dispose()
    }
}

$meta = [xml](Get-Content -Raw "$cecil/Mono.Cecil.csproj")
$sources = @($meta.Project.ItemGroup.Compile | Where-Object { $_.Include } | ForEach-Object { Join-Path $cecil $_.Include })
if ($sources.Count -lt 100 -or !(Get-Content -Raw "$cecil/Mono.Cecil.settings").Contains('NET_3_5;NET_4_0;SILVERLIGHT;CF')) {
    throw 'Supply Cecil 0.9.6 source with its original Windows Phone settings.'
}
& $dotnet build "$PSScriptRoot/Guest/Guest.csproj" -c Release -p:NuGetAudit=false
$guest = "$PSScriptRoot/Guest/bin/Release/net10.0/PortableGuest.dll"
$resources = "$out/Wp7Smoke.g.resources"
$writer = [Resources.ResourceWriter]::new($resources)
try {
    $writer.AddResource('mainpage.xaml', [IO.File]::OpenRead("$phone/MainPage.xaml"), $true)
    $writer.AddResource('guest.bin', [IO.File]::OpenRead($guest), $true)
} finally { $writer.Dispose() }

$rows = foreach ($key in $profiles.Keys) {
    $p = $profiles[$key]
    $stage = (New-Item -ItemType Directory -Force "$out/$key").FullName
    $library = "$stage/Mono.Cecil.dll"
    $vm = "$stage/ManagedILInterpreter.WP7.dll"
    $refs = @('mscorlib.dll','System.dll','System.Core.dll' | ForEach-Object { Join-Path $p.refs $_ })
    Invoke-Compiler $library $refs $sources @('-target:library','-define:TRACE;NET_3_5;NET_4_0;SILVERLIGHT;CF',('-keyfile:"' + $cecil + '/mono.snk"'))
    Invoke-Compiler $vm ($refs + $library) @(
        "$root/src/ManagedILInterpreter/Portable/Int32Plan.cs",
        "$root/src/ManagedILInterpreter.WP7/Int32Session.cs"
    ) @('-target:library','-nullable:enable')

    # Only the control executable gets desktop references. The XAP uses the same
    # two mobile assemblies whose hashes the control verifies at runtime.
    $desktop = @('mscorlib.dll','System.dll','System.Core.dll','System.IO.Compression.dll' |
        ForEach-Object { Join-Path $DesktopReferences $_ })
    Invoke-Compiler "$stage/Control.exe" ($desktop + $library + $vm) @("$phone/Checks.cs","$phone/Control.cs") @('-target:exe')
    $readerHash = (Get-FileHash $library).Hash
    $vmHash = (Get-FileHash $vm).Hash

    $appRefs = $refs + $vm + (Join-Path $p.refs 'System.Windows.dll') + (Join-Path $p.refs 'Microsoft.Phone.dll')
    Invoke-Compiler "$stage/Wp7Smoke.dll" $appRefs @("$phone/App.cs","$phone/Checks.cs") @(
        '-target:library', ('-resource:"' + $resources + '",Wp7Smoke.g.resources')
    )
    if ($ILVerify) {
        $verifyRefs = @($appRefs | Where-Object { $_ -ne $vm } | ForEach-Object { '-r'; $_ })
        & $ILVerify $vm $library "$stage/Wp7Smoke.dll" @verifyRefs --statistics | Out-Host
    }
    Copy-Item "$phone/AppManifest.xaml" $stage
    (Get-Content -Raw "$phone/WMAppManifest.xml.in").Replace('@OS@',$p.sdk).Replace('@ID@',$p.id) |
        Set-Content "$stage/WMAppManifest.xml" -Encoding utf8
    Copy-Item "$cecil/LICENSE.md" "$stage/Mono.Cecil.LICENSE.txt"
    Copy-Item "$root/LICENSE" "$stage/LICENSE.txt"
    New-PhoneIcon 62 "$stage/ApplicationIcon.png"
    New-PhoneIcon 173 "$stage/Background.png"
    $xap = "$out/$key-rules.xap"
    $archive = [IO.Compression.ZipArchive]::new([IO.File]::Create($xap),[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in 'Wp7Smoke.dll','ManagedILInterpreter.WP7.dll','Mono.Cecil.dll','AppManifest.xaml',
                 'WMAppManifest.xml','Mono.Cecil.LICENSE.txt','LICENSE.txt','ApplicationIcon.png','Background.png') {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,"$stage/$file",$file) | Out-Null
        }
    } finally { $archive.Dispose() }
    $result = & "$stage/Control.exe" $xap $guest
    if ($result -notmatch '^health=75 loop=-?\d+ calls=-?\d+ ticks=\d+$') { throw "Unexpected control output $result" }
    Write-Host "$key desktop control $result"
    [ordered]@{ profile=$key; core=(Get-FileHash $refs[0]).Hash; cecil=$readerHash; interpreter=$vmHash;
        desktopControl=$result; ilVerified=[bool]$ILVerify; xap=(Get-FileHash $xap).Hash }
}
if ($rows[0].desktopControl -ne $rows[1].desktopControl) { throw 'Different results across phone profiles.' }
[ordered]@{guest=(Get-FileHash $guest).Hash; profiles=$rows; phoneRuntime='not run by build script'} |
    ConvertTo-Json -Depth 4 | Set-Content "$out/results.json" -Encoding utf8
