[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $CecilSource,
    [Parameter(Mandatory)][string] $Wp70References,
    [Parameter(Mandatory)][string] $Wp75References,
    [string] $OutputDirectory
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if (!$OutputDirectory) { $OutputDirectory = Join-Path $root 'artifacts/wp7-phone-smoke' }
$out = (New-Item -ItemType Directory -Force $OutputDirectory).FullName
$phone = Join-Path $PSScriptRoot 'PhoneSmoke'
$profiles = [ordered]@{
   wp70 = @{ refs=$Wp70References; sdk='7.0'; id='{998ac047-f839-462a-af3c-f9c098c8cc41}' }
   wp75 = @{ refs=$Wp75References; sdk='7.1'; id='{90822828-bc0a-4bd7-8029-4593d8c83949}' }
}
$reader = Join-Path $out 'reader'
& (Join-Path $PSScriptRoot 'verify-cecil-reader.ps1') -CecilSource $CecilSource -Wp70References $Wp70References -Wp75References $Wp75References -OutputDirectory $reader
if ($LASTEXITCODE -ne 0) { throw 'Reader compilation/control failed.' }

Add-Type -AssemblyName System.Drawing.Common
function Make-Icon([int] $Size, [string] $Path) {
    $img = [Drawing.Bitmap]::new($Size,$Size)
    $graphics = [Drawing.Graphics]::FromImage($img)
    try {
        $graphics.Clear([Drawing.Color]::FromArgb(255, 37, 61, 122))
        $graphics.FillRectangle([Drawing.Brushes]::White, [int]($Size/4), [int]($Size/3), [int]($Size/2), [int]($Size/3))
        $img.Save($Path, [Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $graphics.Dispose()
        $img.Dispose()
    }
}

Push-Location $root
try {
    $sdk = (& dotnet --version | Select-Object -Last 1).Trim()
    if ($LASTEXITCODE) { throw 'dotnet --version failed.' }
    $dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
    $csc = Join-Path (Split-Path $dotnet) "sdk/$sdk/Roslyn/bincore/csc.dll"
    $guest = Join-Path $PSScriptRoot 'Guest/bin/Release/net10.0/Wp7GuestProbe.dll'
    $expected = (Get-FileHash -LiteralPath $guest -Algorithm SHA256).Hash
    $rows = @()
    foreach ($key in $profiles.Keys) {
        $p = $profiles[$key]
        $stage = (New-Item -ItemType Directory -Force (Join-Path $out "package-$key")).FullName
        foreach ($file in 'Mono.Cecil.dll','Wp7CecilProbe.dll') {
            Copy-Item -LiteralPath (Join-Path $reader "$key/$file") -Destination $stage
        }
        $resources = Join-Path $out "Wp7Smoke-$key.g.resources"
        $streams = @([IO.File]::OpenRead((Join-Path $phone 'MainPage.xaml')), [IO.File]::OpenRead($guest))
        $writer = [Resources.ResourceWriter]::new($resources)
        try {
            $writer.AddResource('mainpage.xaml', $streams[0], $false)
            $writer.AddResource('guest.bin', $streams[1], $false)
        } finally {
            $writer.Dispose()
            foreach ($stream in $streams) { $stream.Dispose() }
        }
        $rr = [Resources.ResourceReader]::new($resources)
        try {
            $iter=$rr.GetEnumerator()
            $verified = $false
            while($iter.MoveNext()){
                if($iter.Key -eq 'guest.bin'){
                    $buffer=[IO.MemoryStream]::new()
                    try {
                        $iter.Value.CopyTo($buffer)
                        $actual=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($buffer.ToArray()))
                        $verified=$actual -eq $expected
                    } finally { $buffer.Dispose() }
                }
            }
            if(!$verified){throw 'Embedded guest differs from the verified build.'}
        } finally { $rr.Dispose() }
        $rsp = Join-Path $out "$key-app.rsp"
        $refs = @(Get-ChildItem -LiteralPath $p.refs -Filter '*.dll' -File | Where-Object Name -in 'mscorlib.dll','System.dll','System.Core.dll','System.Windows.dll','Microsoft.Phone.dll')
        if($refs.Count -ne 5){ throw "Incomplete SDK reference profile for $key." }
        $opts = @('-nologo','-preferreduilang:en-US','-nostdlib+','-target:library','-optimize+','-deterministic+',
            ('-out:"' + (Join-Path $stage 'Wp7Smoke.dll') + '"'),
            ('-resource:"' + $resources + '",Wp7Smoke.g.resources'),
            ('-reference:"' + (Join-Path $stage 'Wp7CecilProbe.dll') + '"'),
            ('"' + (Join-Path $phone 'App.cs') + '"'))
        $opts += @($refs | ForEach-Object { '-reference:"' + $_.FullName + '"' })
        $opts | Set-Content -LiteralPath $rsp -Encoding utf8
        & $dotnet $csc '-noconfig' "@$rsp"
        if ($LASTEXITCODE -ne 0) { throw "WP app compilation failed for $key." }
        Copy-Item -LiteralPath (Join-Path $phone 'AppManifest.xaml') -Destination $stage
        $manifest = (Get-Content -Raw -LiteralPath (Join-Path $phone 'WMAppManifest.xml.in')).Replace('@OS@',$p.sdk).Replace('@ID@',$p.id)
        Set-Content -LiteralPath (Join-Path $stage 'WMAppManifest.xml') -Value $manifest -Encoding utf8
        Copy-Item -LiteralPath (Join-Path $CecilSource 'LICENSE.md') -Destination (Join-Path $stage 'Mono.Cecil.LICENSE.txt')
        Make-Icon 62 (Join-Path $stage 'ApplicationIcon.png')
        Make-Icon 173 (Join-Path $stage 'Background.png')
        $xap = Join-Path $out "$key-reader-probe.xap"
        $zip = [IO.File]::Open($xap, [IO.FileMode]::Create)
        $archive = [IO.Compression.ZipArchive]::new($zip,[IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($name in 'Wp7Smoke.dll','Wp7CecilProbe.dll','Mono.Cecil.dll','AppManifest.xaml','WMAppManifest.xml','Mono.Cecil.LICENSE.txt','ApplicationIcon.png','Background.png'){
                [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,(Join-Path $stage $name),$name) | Out-Null
            }
        } finally { $archive.Dispose() }
        $hash = (Get-FileHash -LiteralPath $xap -Algorithm SHA256).Hash
        Write-Output "$key XAP: $hash"
        $rows += [ordered]@{profile=$key;sha256=$hash;name=[IO.Path]::GetFileName($xap)}
    }
    [ordered]@{guestSha256=$expected;packages=$rows;phoneRuntimeResult='not run by build script'} |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $out 'phone-packages.json') -Encoding utf8
} finally { Pop-Location }
