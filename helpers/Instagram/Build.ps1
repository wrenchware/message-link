$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$portable = Join-Path $root '.local\toolchains\go\bin\go.exe'
$go = if (Test-Path -LiteralPath $portable) { $portable } else { (Get-Command go -ErrorAction Stop).Source }
$env:GOPATH = Join-Path $root '.local\go-work'
$env:GOCACHE = Join-Path $root '.local\go-cache'
Push-Location (Join-Path $PSScriptRoot 'helper')
try {
    & $go mod verify
    if ($LASTEXITCODE -ne 0) { throw 'Dependency verification failed.' }
    & $go vet .
    if ($LASTEXITCODE -ne 0) { throw 'Helper vet failed.' }
    & $go test ./...
    if ($LASTEXITCODE -ne 0) { throw 'Helper tests failed.' }
    & $go build -trimpath -o bin/instagram-helper.exe .
    if ($LASTEXITCODE -ne 0) { throw 'Helper build failed.' }
    & (Join-Path $root 'tools\HelperStamp.ps1') -Provider Instagram -Write
} finally { Pop-Location }
