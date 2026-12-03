# Also copied beside the published app folder. This launcher always uses its own data and identity.
param()
$ErrorActionPreference = 'Stop'
$bundleRoot = if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'app\MessageLink.exe')) { $PSScriptRoot } else { Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\merged-conversations' }
$exe = Join-Path $bundleRoot 'app\MessageLink.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw 'Run tools\Build-MergedDev.ps1 first.' }
$devRoot = Join-Path $env:LOCALAPPDATA 'MessageLink-MergedDev'
$env:MESSAGELINK_DATA_ROOT = $devRoot
$env:MESSAGELINK_MESSENGER_LOG = (Join-Path $devRoot 'Messenger\helper.log')
Start-Process -FilePath $exe -WorkingDirectory (Split-Path -Parent $exe) -WindowStyle Hidden
Write-Output 'Started Messages development copy with separate accounts, drafts and caches.'
