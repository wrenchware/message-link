# Releases the Linux server: moves the image's latest tag to one build and publishes that build's Linux package as the
# repository's latest release, through messages-server-promote.yml and its checks (docs/release.md, "Server image
# channels"). No build does this by itself, so servers change only when a release is asked for.
#
#   powershell -NoProfile -File tools\Publish-ServerRelease.ps1             # the build of origin/main's newest commit
#   powershell -NoProfile -File tools\Publish-ServerRelease.ps1 -Commit <sha>   # the build of one commit
#   powershell -NoProfile -File tools\Publish-ServerRelease.ps1 -DryRun     # build and check the package; nothing moves
#
# A commit whose push built no image (it touched only the Windows app or docs) is released as the newest image built
# before it. A build still running is waited for. The script waits for the promotion and fails when it fails.
param(
    [string]$Commit,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# gh.exe by name: PowerShell matches function names without case, so a bare gh would call this function again.
function Gh {
    $output = & gh.exe @args
    if ($LASTEXITCODE -ne 0) { throw "gh $($args -join ' ') failed ($LASTEXITCODE)." }
    $output
}

$repo = Join-Path $PSScriptRoot '..'
if (-not $Commit) {
    git -C $repo fetch --quiet origin main
    if ($LASTEXITCODE -ne 0) { throw 'git fetch origin main failed.' }
    $Commit = (git -C $repo rev-parse origin/main).Trim()
}
$Commit = (git -C $repo rev-parse --verify "$Commit^{commit}").Trim()
if ($LASTEXITCODE -ne 0) { throw "$Commit is not a commit here; fetch first." }
git -C $repo merge-base --is-ancestor $Commit origin/main
if ($LASTEXITCODE -ne 0) { throw "$Commit is not on origin/main." }

$runs = Gh run list --workflow messages-server.yml --branch main --limit 100 --json 'databaseId,headSha,status,conclusion,attempt,createdAt' | ConvertFrom-Json
$run = $runs | Where-Object headSha -eq $Commit | Select-Object -First 1
if (-not $run) {
    # The newest image built from this commit's history: a later commit's image would carry code not being released.
    $run = $runs | Where-Object { $_.conclusion -eq 'success' } | Where-Object {
        git -C $repo merge-base --is-ancestor $_.headSha $Commit 2>$null; $LASTEXITCODE -eq 0
    } | Select-Object -First 1
    if (-not $run) { throw "No image build of $($Commit.Substring(0, 12)) or an earlier commit among the last 100 runs." }
    Write-Host "$($Commit.Substring(0, 12)) built no image; releasing the newest earlier build, $($run.headSha.Substring(0, 12))."
}
if ($run.status -ne 'completed') {
    Write-Host "Waiting for image build $($run.databaseId) of $($run.headSha.Substring(0, 12))..."
    & gh.exe run watch $run.databaseId --exit-status --interval 30 | Out-Null
    $run = Gh run view $run.databaseId --json 'databaseId,headSha,status,conclusion,attempt' | ConvertFrom-Json
}
if ($run.conclusion -ne 'success') { throw "Image build $($run.databaseId) of $($run.headSha.Substring(0, 12)) ended $($run.conclusion); fix it and push before releasing." }

$exact = "sha-$($run.headSha)-run-$($run.databaseId)-$($run.attempt)"
$started = (Get-Date).ToUniversalTime().AddSeconds(-5)
Write-Host "Promoting $exact$(if ($DryRun) { ' (dry run)' })..."
Gh workflow run messages-server-promote.yml --ref main -f "image=$exact" -f "dry_run=$($DryRun.IsPresent.ToString().ToLowerInvariant())" | Out-Null

$promotion = $null
for ($i = 0; $i -lt 20 -and -not $promotion; $i++) {
    Start-Sleep -Seconds 3
    # In parentheses: Windows PowerShell's ConvertFrom-Json passes a JSON array down the pipeline as one object, so an
    # empty list would reach Where-Object as an array with no createdAt, which strict mode refuses.
    $promotion = (Gh run list --workflow messages-server-promote.yml --branch main --event workflow_dispatch --limit 5 --json 'databaseId,createdAt' | ConvertFrom-Json) |
        Where-Object { [DateTime]::Parse($_.createdAt).ToUniversalTime() -ge $started } | Select-Object -Last 1
}
if (-not $promotion) { throw 'The promote run did not appear; look under Actions, "Message Link Server promote".' }
& gh.exe run watch $promotion.databaseId --exit-status --interval 30 | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Promote run $($promotion.databaseId) failed: gh run view $($promotion.databaseId) --log-failed" }
if ($DryRun) { Write-Host "Dry run $($promotion.databaseId) passed; its package is the run's artifact." }
else { Write-Host "Released: $((Gh release view --json 'url,name' | ConvertFrom-Json) | ForEach-Object { "$($_.name), $($_.url)" })" }
