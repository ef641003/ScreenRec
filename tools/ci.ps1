# Build, test and package ScreenRec on the GitHub Actions Windows runner.
# Every stage writes its output to <OutDir>\*.log; tools/push-logs.ps1 publishes that folder to the ci-logs branch.
param(
    [string]$Version = '0.1.0-dev',
    [string]$Tag = 'build-dev',
    [string]$OutDir = (Join-Path $env:RUNNER_TEMP 'ci')
)
$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding = [System.Text.Encoding]::UTF8
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
New-Item -ItemType Directory -Force $OutDir | Out-Null

$ffmpegDir = Join-Path $env:RUNNER_TEMP 'ffmpeg'
$testOut = Join-Path $env:RUNNER_TEMP 'test-out'
$dist = Join-Path $root 'dist\ScreenRec'
$testsDll = Join-Path $root 'tests\ScreenRec.Tests\bin\Release\net10.0\ScreenRec.Tests.dll'
$env:SCREENREC_FFMPEG_DIR = $ffmpegDir
$env:SCREENREC_TEST_OUT = $testOut

$script:summary = [System.Collections.Generic.List[string]]::new()
$script:failed = $false

function Invoke-Stage {
    param([string]$Name, [string]$Log, [bool]$Required, [scriptblock]$Body)
    Write-Host "::group::$Name"
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $global:LASTEXITCODE = 0
    $ok = $true
    $logPath = Join-Path $OutDir $Log
    try {
        & $Body 2>&1 | ForEach-Object { "$_" } | Tee-Object -FilePath $logPath | Out-Host
        if ($LASTEXITCODE -ne 0) { $ok = $false; "exit code: $LASTEXITCODE" | Tee-Object -FilePath $logPath -Append | Out-Host }
    } catch {
        $ok = $false
        "EXCEPTION: $_" | Tee-Object -FilePath $logPath -Append | Out-Host
    }
    Write-Host '::endgroup::'
    $state = if ($ok) { 'OK' } elseif ($Required) { 'FAILED' } else { 'FAILED (informational)' }
    $line = '{0,-22} {1,-24} {2,7:0.0}s' -f $Name, $state, $sw.Elapsed.TotalSeconds
    $script:summary.Add($line)
    Write-Host $line
    if (-not $ok -and $Required) {
        $script:failed = $true
        Write-Host "::error::stage failed: $Name"
    }
    return $ok
}

$null = Invoke-Stage 'environment' 'environment.log' $false {
    dotnet --version
    Get-CimInstance Win32_OperatingSystem | Select-Object Caption, Version, BuildNumber | Format-List | Out-String
    Get-CimInstance Win32_VideoController | Select-Object Name, DriverVersion, CurrentHorizontalResolution, CurrentVerticalResolution, CurrentRefreshRate | Format-List | Out-String
    Get-CimInstance Win32_SoundDevice | Select-Object Name, Status | Format-List | Out-String
    Get-CimInstance Win32_Processor | Select-Object Name, NumberOfLogicalProcessors | Format-List | Out-String
    $global:LASTEXITCODE = 0
}

$okFfmpeg = Invoke-Stage 'fetch ffmpeg' 'ffmpeg-fetch.log' $true {
    & (Join-Path $PSScriptRoot 'fetch-ffmpeg.ps1') -Destination $ffmpegDir
    & (Join-Path $ffmpegDir 'ffmpeg.exe') -hide_banner -version
    if ($LASTEXITCODE -ne 0) { throw 'ffmpeg does not start' }
    '---- filters'
    & (Join-Path $ffmpegDir 'ffmpeg.exe') -hide_banner -filters | Select-String 'ddagrab|gfxcapture|hwdownload'
    '---- gfxcapture'
    & (Join-Path $ffmpegDir 'ffmpeg.exe') -hide_banner -h filter=gfxcapture
    '---- ddagrab'
    & (Join-Path $ffmpegDir 'ffmpeg.exe') -hide_banner -h filter=ddagrab
    '---- encoders'
    & (Join-Path $ffmpegDir 'ffmpeg.exe') -hide_banner -encoders | Select-String 'h264|aac'
    $global:LASTEXITCODE = 0
}

$okBuildTests = Invoke-Stage 'build tests' 'build-tests.log' $true {
    dotnet build tests/ScreenRec.Tests/ScreenRec.Tests.csproj -c Release -v minimal
}

$okBuildApp = Invoke-Stage 'build app' 'build-app.log' $true {
    dotnet build src/ScreenRec.App/ScreenRec.App.csproj -c Release -v minimal "-p:InformationalVersion=$Version"
}

if ($okBuildTests) {
    $null = Invoke-Stage 'unit tests' 'tests-unit.log' $true {
        dotnet $testsDll --category unit
    }
    if ($okFfmpeg) {
        $null = Invoke-Stage 'ffmpeg tests' 'tests-ffmpeg.log' $true {
            dotnet $testsDll --category ffmpeg
        }
        $null = Invoke-Stage 'windows tests' 'tests-windows.log' $true {
            dotnet $testsDll --category windows
        }
    }
}

$zipPath = Join-Path $root "ScreenRec-$Tag.zip"
if ($okBuildApp -and $okFfmpeg) {
    $okPublish = Invoke-Stage 'publish' 'publish.log' $true {
        if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
        dotnet publish src/ScreenRec.App/ScreenRec.App.csproj -c Release -r win-x64 --self-contained true -v minimal "-p:InformationalVersion=$Version" -p:DebugType=none -p:DebugSymbols=false -o $dist
        if ($LASTEXITCODE -ne 0) { throw 'publish failed' }
        New-Item -ItemType Directory -Force (Join-Path $dist 'ffmpeg') | Out-Null
        Copy-Item (Join-Path $ffmpegDir '*') -Destination (Join-Path $dist 'ffmpeg') -Recurse -Force
        Copy-Item README.md, THIRD-PARTY-NOTICES.md -Destination $dist
        $files = Get-ChildItem $dist -Recurse -File
        'published: {0} files, {1:N1} MB' -f $files.Count, (($files | Measure-Object Length -Sum).Sum / 1MB)
        $global:LASTEXITCODE = 0
    }

    if ($okPublish) {
        # The published app checks itself on this machine (the same check as the button in the app).
        # GPU capture methods may be unavailable on a runner without a GPU, so this stage is informational.
        $null = Invoke-Stage 'app self-check' 'app-selfcheck.log' $false {
            $out = Join-Path $OutDir 'app-selfcheck'
            New-Item -ItemType Directory -Force $out | Out-Null
            $p = Start-Process -FilePath (Join-Path $dist 'ScreenRec.exe') -ArgumentList '--selftest', '--out', "`"$out`"" -PassThru
            if (-not $p.WaitForExit(600000)) {
                try { $p.Kill() } catch { }
                throw 'the self-check did not finish within 10 minutes'
            }
            "exit code of the app: $($p.ExitCode)"
            $report = Join-Path $out 'selfcheck.txt'
            if (Test-Path $report) { Get-Content $report -Encoding utf8 } else { 'no report was written' }
            $logs = Join-Path $dist 'data\logs'
            if (Test-Path $logs) {
                New-Item -ItemType Directory -Force (Join-Path $OutDir 'app-logs') | Out-Null
                Copy-Item (Join-Path $logs '*') -Destination (Join-Path $OutDir 'app-logs') -Force
            }
            $global:LASTEXITCODE = $p.ExitCode
        }

        $null = Invoke-Stage 'package' 'package.log' $true {
            # settings, logs and check recordings made above must not ship
            $data = Join-Path $dist 'data'
            if (Test-Path $data) { Remove-Item $data -Recurse -Force }
            if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
            Compress-Archive -Path $dist -DestinationPath $zipPath -CompressionLevel Optimal
            'zip: {0} ({1:N1} MB)' -f (Split-Path $zipPath -Leaf), ((Get-Item $zipPath).Length / 1MB)
            $global:LASTEXITCODE = 0
        }
    }
}

# Collect what the tests wrote (reports, logs and the short recordings) for the ci-logs branch.
try {
    if (Test-Path $testOut) {
        $dest = Join-Path $OutDir 'test-out'
        New-Item -ItemType Directory -Force $dest | Out-Null
        Get-ChildItem $testOut -Recurse -File -Include *.txt, *.log | ForEach-Object {
            $rel = $_.FullName.Substring($testOut.Length).TrimStart('\')
            $target = Join-Path $dest $rel
            New-Item -ItemType Directory -Force (Split-Path $target -Parent) | Out-Null
            Copy-Item $_.FullName $target -Force
        }
        $budget = 40MB
        Get-ChildItem $testOut -Recurse -File -Include *.mp4 | Where-Object { $_.FullName -match 'win_' } | Sort-Object Length | ForEach-Object {
            if ($_.Length -lt $budget) {
                $budget -= $_.Length
                $rel = $_.FullName.Substring($testOut.Length).TrimStart('\')
                $target = Join-Path $dest $rel
                New-Item -ItemType Directory -Force (Split-Path $target -Parent) | Out-Null
                Copy-Item $_.FullName $target -Force
            }
        }
    }
} catch {
    Write-Host "could not collect the test output: $_"
}

$script:summary | Set-Content (Join-Path $OutDir 'summary.txt') -Encoding utf8
Write-Host ''
Write-Host '==== summary ===='
$script:summary | ForEach-Object { Write-Host $_ }
if ($script:failed) { exit 1 }
exit 0
