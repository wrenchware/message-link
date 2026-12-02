# The server's tailnet door (messages-tailnet), cross-compiled from Windows: a static linux-amd64 binary at
# door\bin\linux-amd64\messages-tailnet. The images build it themselves from source (docker/messages-server/Dockerfile*), so this is for
# trying it outside Docker; nothing on the PC uses it. Its tests run here on Windows first (all but the Linux parent watch), and are
# compiled for Linux beside it as door.test, which runs under WSL: `wsl -d <distro> -- <path>/door.test -test.v` (copy it into the distro first).
#
# Go is found as the helpers' Build.ps1 finds it: .local\toolchains\go in this checkout, or on PATH. A worktree has no .local of its own, so -Go
# names a toolchain elsewhere; its module cache is read with downloads off (-ModCache), so nothing is written outside this checkout.
param([string]$Go, [string]$ModCache)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$portable = Join-Path $root '.local\toolchains\go\bin\go.exe'
if (-not $Go) { $Go = if (Test-Path -LiteralPath $portable) { $portable } else { (Get-Command go -ErrorAction Stop).Source } }
$env:GOPATH = Join-Path $root '.local\go-work'
$env:GOCACHE = Join-Path $root '.local\go-cache'
if ($ModCache) { $env:GOMODCACHE = $ModCache; $env:GOPROXY = 'off'; $env:GOFLAGS = '-mod=readonly' }
Push-Location (Join-Path $PSScriptRoot 'door')
try {
    & $Go mod verify
    if ($LASTEXITCODE -ne 0) { throw 'Dependency verification failed.' }
    & $Go test -count=1 .
    if ($LASTEXITCODE -ne 0) { throw 'Door tests failed.' }
    $env:GOOS = 'linux'
    $env:GOARCH = 'amd64'
    $env:CGO_ENABLED = '0'
    $env:GOCACHE = Join-Path $root '.local\go-cache-linux'
    & $Go vet .
    if ($LASTEXITCODE -ne 0) { throw 'Door vet failed.' }
    & $Go build -trimpath -ldflags='-s -w' -o bin/linux-amd64/messages-tailnet .
    if ($LASTEXITCODE -ne 0) { throw 'Door build failed.' }
    & $Go test -c -o bin/linux-amd64/door.test .
    if ($LASTEXITCODE -ne 0) { throw 'Door test build failed.' }
} finally {
    Pop-Location
    $env:GOOS = $null; $env:GOARCH = $null; $env:CGO_ENABLED = $null
}
