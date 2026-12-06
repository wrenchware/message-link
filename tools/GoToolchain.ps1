# Finds Go and its caches for a build script. Returns Go (the go.exe to run) and Local (the .local folder whose go-work is GOPATH and
# whose go-cache or go-cache-linux is GOCACHE).
#
# Both live in the main checkout's gitignored .local, which a git worktree doesn't have. The main checkout is found from git's common
# directory, so a worktree builds with its toolchain and shares its caches without a junction (removing a worktree that holds a junction
# can empty the junction's target). Outside a clone, or without git, it is the checkout -Root names. Go on PATH stands in when .local has
# no toolchain, as on the CI runners.
param([Parameter(Mandatory)][string]$Root)
$ErrorActionPreference = 'Stop'
$checkout = [IO.Path]::GetFullPath($Root)
if (Get-Command git -ErrorAction SilentlyContinue) {
    # Windows PowerShell turns a native command's stderr into a terminating error under Stop, and git writes there outside a clone.
    $ErrorActionPreference = 'Continue'
    $common = & git -C $checkout rev-parse --path-format=absolute --git-common-dir 2>$null
    $found = $LASTEXITCODE -eq 0 -and $common
    $ErrorActionPreference = 'Stop'
    if ($found) { $checkout = Split-Path -Parent ([IO.Path]::GetFullPath("$common".Trim())) }
}
$local = Join-Path $checkout '.local'
$portable = Join-Path $local 'toolchains\go\bin\go.exe'
$go = if (Test-Path -LiteralPath $portable) { $portable } else { (Get-Command go -ErrorAction Stop).Source }
[pscustomobject]@{ Go = $go; Local = $local }
