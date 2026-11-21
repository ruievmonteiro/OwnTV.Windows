param(
    [string]$Configuration = 'Release',
    [string]$Version = ''
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

if (-not $Version) {
    $props = [xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw)
    $Version = $props.SelectSingleNode('//Version').InnerText
}

$mpv = Join-Path $root 'native\mpv\x64\mpv-2.dll'
if (-not (Test-Path $mpv)) {
    throw 'mpv-2.dll is missing. Follow native/mpv/README.md to fetch the pinned build.'
}

$expectedHash = '88504ee5560942a955405e99dfb5971368e4cf851321f36565bf2a667271db1b'
$actualHash = (Get-FileHash -Algorithm SHA256 -Path $mpv).Hash.ToLowerInvariant()
if ($actualHash -ne $expectedHash) {
    throw "mpv-2.dll SHA256 mismatch: $actualHash"
}

$publishDir = Join-Path $root "artifacts\portable\OwnTV-$Version-portable"
if (Test-Path $publishDir) {
    Remove-Item $publishDir -Recurse -Force
}

$project = Join-Path $root 'src\OwnTV.Desktop.App\OwnTV.Desktop.App.csproj'
dotnet publish $project -c $Configuration -r win-x64 --self-contained true `
    -o $publishDir -p:PublishSingleFile=false --nologo
if ($LASTEXITCODE -ne 0) {
    throw 'dotnet publish failed.'
}

if (-not (Test-Path (Join-Path $publishDir 'mpv-2.dll'))) {
    throw 'mpv-2.dll was not copied to the publish folder.'
}

Set-Content -Path (Join-Path $publishDir 'portable.txt') -Value `
    'OwnTV portable mode: data is stored in .\data next to this executable.'
Copy-Item (Join-Path $root 'native\mpv\THIRD_PARTY_NOTICES.md') -Destination $publishDir -Force

$zip = Join-Path $root "artifacts\OwnTV-$Version-portable.zip"
if (Test-Path $zip) {
    Remove-Item $zip -Force
}
Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zip -CompressionLevel Optimal

Write-Output "PORTABLE_ZIP=$zip"
