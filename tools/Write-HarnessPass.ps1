# Records a harness pass for the pre-push hook (.githooks/pre-push). The contract harness runs it on its
# ALL <n> checks passed line, and tools\Release.ps1 -Suites after its suites pass.
#
# The marker is <git common dir>\harness-pass\<tree>, so a pass in any worktree counts for every checkout of this clone.
# <tree> is the tree of the tracked files as the run saw them, made in a scratch index as if every tracked change were
# committed. A clean checkout gives HEAD's own tree. A release run, with the version bumped and not yet
# committed, gives the tree the release commit will have before its docs, which the hook accepts as a docs-only difference.
# Another session's uncommitted edits give a tree nobody commits, so they prove nothing about anyone's commit. Untracked
# files are not part of the tree.
#
#   powershell -NoProfile -File tools\Write-HarnessPass.ps1 -Line "ALL 3463 checks passed (...)"
param([Parameter(Mandatory = $true)][string]$Line)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
function Invoke-Git { $out = & git -C $repo @args; if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') exited with code $LASTEXITCODE." }; $out }

$common = Invoke-Git rev-parse --path-format=absolute --git-common-dir
$index = Invoke-Git rev-parse --path-format=absolute --git-path index
$scratch = Join-Path ([IO.Path]::GetTempPath()) ("harness-pass-{0}.index" -f [guid]::NewGuid().ToString('N'))
$previousIndex = $env:GIT_INDEX_FILE
try {
    # A copy of the checkout's own index keeps its stat cache, so only changed files are hashed again.
    if (Test-Path -LiteralPath $index) { Copy-Item -LiteralPath $index -Destination $scratch }
    $env:GIT_INDEX_FILE = $scratch
    if (-not (Test-Path -LiteralPath $scratch)) { Invoke-Git read-tree HEAD | Out-Null }
    Invoke-Git add --update | Out-Null
    $tree = Invoke-Git write-tree
} finally {
    if ($null -eq $previousIndex) { Remove-Item Env:GIT_INDEX_FILE -ErrorAction SilentlyContinue } else { $env:GIT_INDEX_FILE = $previousIndex }
    Remove-Item -LiteralPath $scratch -Force -ErrorAction SilentlyContinue
}
$head = Invoke-Git rev-parse HEAD
$folder = Join-Path $common 'harness-pass'
New-Item -ItemType Directory -Force -Path $folder | Out-Null
$clean = if ((Invoke-Git rev-parse 'HEAD^{tree}') -eq $tree) { 'matches HEAD' } else { 'HEAD plus uncommitted tracked changes' }
$text = @(
    $Line,
    "head $head ($clean)",
    "checkout $repo",
    "at $((Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ'))"
) -join "`n"
[IO.File]::WriteAllText((Join-Path $folder $tree), $text + "`n", (New-Object Text.UTF8Encoding $false))
# Old passes only slow the hook's search for a near tree.
Get-ChildItem -LiteralPath $folder -File | Where-Object { $_.LastWriteTimeUtc -lt (Get-Date).ToUniversalTime().AddDays(-28) } |
    Remove-Item -Force -ErrorAction SilentlyContinue
Write-Host "PASS RECORDED for tree $($tree.Substring(0, 12)) ($clean); a push of it to main is let through."
