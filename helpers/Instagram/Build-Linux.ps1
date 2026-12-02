# The Instagram helper for the Linux server (messages-server), cross-compiled from Windows: a static linux-amd64
# binary at helper\bin\linux-amd64\instagram-helper, which the Linux server's publish places beside it. The Windows helper and its stamp
# (Build.ps1) are untouched. The tests are compiled for Linux here but not run, since Windows cannot run them; run them under WSL with
# `go test ./...` in the helper folder. The same script as helpers\Messenger\Build-Linux.ps1, for the other helper.
#
# Go is found as Build.ps1 finds it: .local\toolchains\go in this checkout, or on PATH. A worktree has no .local of its own, so -Go names a
# toolchain elsewhere; its module cache is read with downloads off (-ModCache), so nothing is written outside this checkout.
param([string]$Go, [string]$ModCache)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$portable = Join-Path $root '.local\toolchains\go\bin\go.exe'
if (-not $Go) { $Go = if (Test-Path -LiteralPath $portable) { $portable } else { (Get-Command go -ErrorAction Stop).Source } }
$env:GOPATH = Join-Path $root '.local\go-work'
$env:GOCACHE = Join-Path $root '.local\go-cache-linux'
if ($ModCache) { $env:GOMODCACHE = $ModCache; $env:GOPROXY = 'off'; $env:GOFLAGS = '-mod=readonly' }
$env:GOOS = 'linux'
$env:GOARCH = 'amd64'
$env:CGO_ENABLED = '0'
Push-Location (Join-Path $PSScriptRoot 'helper')
try {
    & $Go mod verify
    if ($LASTEXITCODE -ne 0) { throw 'Dependency verification failed.' }
    & $Go vet .
    if ($LASTEXITCODE -ne 0) { throw 'Helper vet failed.' }
    & $Go build -trimpath -o bin/linux-amd64/instagram-helper .
    if ($LASTEXITCODE -ne 0) { throw 'Helper build failed.' }
} finally {
    Pop-Location
    $env:GOOS = $null; $env:GOARCH = $null; $env:CGO_ENABLED = $null
}
