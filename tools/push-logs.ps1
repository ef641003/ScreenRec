# Publishes the CI output folder to the "ci-logs" branch (a single commit, replaced on every run),
# so the logs of a failed build can be read with plain git.
param([string]$OutDir = (Join-Path $env:RUNNER_TEMP 'ci'))
$ErrorActionPreference = 'Continue'
if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Force $OutDir | Out-Null }
"run $env:GITHUB_RUN_NUMBER (attempt $env:GITHUB_RUN_ATTEMPT) / commit $env:GITHUB_SHA / $(Get-Date -Format o)" | Set-Content (Join-Path $OutDir 'run.txt') -Encoding utf8
Set-Location $OutDir
git init -q -b ci-logs
git config user.name 'github-actions[bot]'
git config user.email '41898282+github-actions[bot]@users.noreply.github.com'
git config core.autocrlf false
git add -A
git commit -q -m "logs of build $env:GITHUB_RUN_NUMBER"
git push -f "https://x-access-token:$($env:GH_TOKEN)@github.com/$($env:GITHUB_REPOSITORY).git" ci-logs
if ($LASTEXITCODE -ne 0) { Write-Host '::warning::could not push the logs'; exit 0 }
Write-Host 'logs pushed to the ci-logs branch'
