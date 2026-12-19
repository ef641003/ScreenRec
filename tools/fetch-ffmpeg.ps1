# Downloads the Windows build of FFmpeg (BtbN, GPL, shared libraries) and lays it out as a flat folder:
#   <Destination>\ffmpeg.exe, ffprobe.exe, *.dll, LICENSE.txt, BUILD.txt
# Runs on the GitHub Actions Windows runner (needs the gh CLI and GH_TOKEN).
param(
    [Parameter(Mandatory = $true)][string]$Destination,
    [string]$Preferred = '9.1'
)
$ErrorActionPreference = 'Stop'
$repo = 'BtbN/FFmpeg-Builds'

$names = gh release view latest --repo $repo --json assets --jq '.assets[].name'
if ($LASTEXITCODE -ne 0) { throw "could not list the assets of $repo" }
$names = @($names -split "`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ })
Write-Host "assets in the latest release: $($names.Count)"

# 1) the release branch this app was tested with, 2) the newest release branch, 3) master
$escaped = [regex]::Escape($Preferred)
$pick = $names | Where-Object { $_ -match "^ffmpeg-n$escaped-latest-win64-gpl-shared-$escaped\.zip$" } | Select-Object -First 1
if (-not $pick) {
    $pick = $names |
        Where-Object { $_ -match '^ffmpeg-n\d+\.\d+-latest-win64-gpl-shared-\d+\.\d+\.zip$' } |
        Sort-Object { [version]($_ -replace '^ffmpeg-n(\d+\.\d+)-.*$', '$1') } -Descending |
        Select-Object -First 1
}
if (-not $pick) { $pick = $names | Where-Object { $_ -eq 'ffmpeg-master-latest-win64-gpl-shared.zip' } | Select-Object -First 1 }
if (-not $pick) {
    $names | Where-Object { $_ -match 'win64' } | ForEach-Object { Write-Host "  $_" }
    throw 'no suitable FFmpeg build found'
}
Write-Host "selected: $pick"

$work = Join-Path ([System.IO.Path]::GetTempPath()) ("ffmpeg-dl-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $work | Out-Null
gh release download latest --repo $repo --pattern $pick --dir $work --clobber
if ($LASTEXITCODE -ne 0) { throw "download failed: $pick" }
$zip = Join-Path $work $pick
Write-Host ("downloaded: {0:N1} MB" -f ((Get-Item $zip).Length / 1MB))

$extract = Join-Path $work 'x'
if (Get-Command 7z -ErrorAction SilentlyContinue) {
    7z x $zip "-o$extract" -y | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'extraction failed' }
} else {
    Expand-Archive -Path $zip -DestinationPath $extract -Force
}

$bin = Get-ChildItem $extract -Recurse -Filter ffmpeg.exe | Select-Object -First 1
if (-not $bin) { throw 'ffmpeg.exe is not in the archive' }
$binDir = $bin.Directory.FullName
$rootDir = $bin.Directory.Parent.FullName

if (Test-Path $Destination) { Remove-Item $Destination -Recurse -Force }
New-Item -ItemType Directory -Force $Destination | Out-Null
Copy-Item (Join-Path $binDir 'ffmpeg.exe'), (Join-Path $binDir 'ffprobe.exe') -Destination $Destination
Get-ChildItem $binDir -Filter *.dll | Copy-Item -Destination $Destination
foreach ($doc in 'LICENSE.txt', 'LICENSE', 'README.txt') {
    $p = Join-Path $rootDir $doc
    if (Test-Path $p) { Copy-Item $p -Destination $Destination }
}
@(
    "FFmpeg build bundled with ScreenRec"
    "file:   $pick"
    "source: https://github.com/$repo/releases (tag: latest)"
    "fetched: $(Get-Date -Format 'yyyy-MM-dd HH:mm') UTC" 
    "license: GPL (see LICENSE.txt). FFmpeg source code: https://ffmpeg.org/download.html"
) | Set-Content (Join-Path $Destination 'BUILD.txt') -Encoding utf8

Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
$size = (Get-ChildItem $Destination | Measure-Object Length -Sum).Sum
Write-Host ("ffmpeg folder: {0} files, {1:N1} MB" -f (Get-ChildItem $Destination).Count, ($size / 1MB))
