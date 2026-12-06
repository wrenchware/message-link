# The Instagram helper for the Linux server (messages-server), cross-compiled from Windows: a static linux-amd64
# binary at helper\bin\linux-amd64\instagram-helper, which the Linux server's publish places beside it. The Windows helper and its stamp
# (Build.ps1) are untouched. The tests are compiled for Linux here but not run, since Windows cannot run them; run them under WSL with
# `go test ./...` in the helper folder. The same script as helpers\Messenger\Build-Linux.ps1, for the other helper.
#
# Go and its caches are found by tools\GoToolchain.ps1: the main checkout's .local, from a worktree too, or Go on PATH.
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$toolchain = & (Join-Path $root 'tools\GoToolchain.ps1') -Root $root
$Go = $toolchain.Go
$env:GOPATH = Join-Path $toolchain.Local 'go-work'
$env:GOCACHE = Join-Path $toolchain.Local 'go-cache-linux'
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
