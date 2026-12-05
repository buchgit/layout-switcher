param(
    [string]$Cache = (Join-Path ([IO.Path]::GetTempPath()) 'LayoutSwitch-build'),
    [string]$Output = (Join-Path $PSScriptRoot 'Переключатель языка.exe'),
    [switch]$Smoke
)
$ErrorActionPreference = 'Stop'
$null = New-Item -ItemType Directory -Force -Path $Cache
$Cache = (Resolve-Path -LiteralPath $Cache).Path
$release = 'https://github.com/alphacep/vosk-api/releases/download/v0.3.38'
$models = 'https://alphacephei.com/vosk/models'
$assets = @(
    @('ru.zip', "$models/vosk-model-small-ru-0.22.zip", '961D5FF98A17F4AA6DE69864D0AA71FA5BAC682301D2B5D17A3F24C5C99A46D4'),
    @('en.zip', "$models/vosk-model-small-en-us-0.15.zip", '30F26242C4EB449F948E42CB302DD7A686CB29A3423A8367F99FF41780942498'),
    @('win32.zip', "$release/vosk-win32-0.3.38.zip", 'D45EC572138ADF7878E810E34258893EB3D157CCC2571D64CD3A9506185698E2'),
    @('win64.zip', "$release/vosk-win64-0.3.38.zip", 'F012D76A5FD29053C682DDBF84794C20130A7A8AD471BCE2424DC0649C65AA96'),
    @('naudio.zip', 'https://api.nuget.org/v3-flatcontainer/naudio/1.10.0/naudio.1.10.0.nupkg', 'E4A80EED41DAD794695F9C114432DE4667D20BDFA80825AA94D159708CF29217'),
    @('NAudio-license.txt', 'https://raw.githubusercontent.com/naudio/NAudio/v1.10.0/license.txt', '0027E744E6750BC02408B90C6909A7A33093477083D59A7E2660477E05307689'),
    @('Vosk-license.txt', 'https://raw.githubusercontent.com/alphacep/vosk-api/v0.3.38/COPYING', 'BB618AF833C817AB01C1564BD3EC75BA4B4F9CF30910A4A2168E30A674EE8CC6')
)
$flags = @('/nologo','/warnaserror+','/platform:anycpu','/optimize+','/codepage:65001',
    '/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:System.IO.Compression.dll','/r:System.Web.Extensions.dll',
    "/win32manifest:$PSScriptRoot\app.manifest")
foreach ($asset in $assets) {
    $name, $url, $hash = $asset
    $path = Join-Path $Cache $name
    if (!(Test-Path -LiteralPath $path) -or (Get-FileHash -LiteralPath $path).Hash -ne $hash) {
        & curl.exe -fsSL --retry 2 -o $path $url
        if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $path).Hash -ne $hash) { throw "Download failed: $name" }
    }
    if ($name -eq 'naudio.zip') {
        & tar.exe -xf $path -C $Cache 'lib/net35/NAudio.dll'
        if ($LASTEXITCODE -ne 0) { throw 'NAudio extraction failed' }
        $path = Join-Path $Cache 'lib\net35\NAudio.dll'
        $name = 'NAudio.dll'
        $flags += "/r:$path"
    }
    $flags += "/resource:$path,$name"
}
$sources = @("$PSScriptRoot\LayoutSwitch.cs", "$PSScriptRoot\VoiceCommands.cs")
if ($Smoke) {
    $speech = Get-ChildItem "$env:windir\Microsoft.NET\assembly\GAC_MSIL\System.Speech\*\System.Speech.dll" | Select-Object -First 1
    $flags += @("/r:$($speech.FullName)", '/r:Accessibility.dll', '/target:exe', '/main:Smoke')
    $sources += "$PSScriptRoot\tests\Smoke.cs"
} else { $flags += '/target:winexe' }
& "$env:windir\Microsoft.NET\Framework\v4.0.30319\csc.exe" @flags "/out:$Output" @sources
if ($LASTEXITCODE -ne 0) { throw 'Compilation failed' }
