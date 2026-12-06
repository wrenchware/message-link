$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$toolchain = & (Join-Path $root 'tools\GoToolchain.ps1') -Root $root
$go = $toolchain.Go
$env:GOPATH = Join-Path $toolchain.Local 'go-work'
$env:GOCACHE = Join-Path $toolchain.Local 'go-cache'
Push-Location (Join-Path $PSScriptRoot 'helper')
try {
    & $go mod verify
    if ($LASTEXITCODE -ne 0) { throw 'Dependency verification failed.' }
    & $go test ./... go.mau.fi/mautrix-gmessages/pkg/libgm
    if ($LASTEXITCODE -ne 0) { throw 'Helper tests failed.' }
    & $go build -trimpath -o bin/gmessages-helper.exe .
    if ($LASTEXITCODE -ne 0) { throw 'Helper build failed.' }
    & (Join-Path $root 'tools\HelperStamp.ps1') -Provider GoogleMessages -Write
} finally { Pop-Location }
