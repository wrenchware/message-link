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
    & $go test ./... go.mau.fi/mautrix-meta/pkg/messagix
    if ($LASTEXITCODE -ne 0) { throw 'Helper tests failed.' }
    & $go build -trimpath -o bin/messenger-helper.exe .
    if ($LASTEXITCODE -ne 0) { throw 'Helper build failed.' }
    & (Join-Path $root 'tools\HelperStamp.ps1') -Provider Messenger -Write
} finally { Pop-Location }
dotnet build (Join-Path $PSScriptRoot 'MessageLink.Messenger.Diagnostics\MessageLink.Messenger.Diagnostics.csproj') -p:RestoreLockedMode=true
if ($LASTEXITCODE -ne 0) { throw 'Messenger diagnostics build failed.' }
