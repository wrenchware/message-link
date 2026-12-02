# Installs the Store test package (installer\Build-StorePackage.ps1 -LocalTest) into Windows Sandbox, a clean, elevated,
# throwaway Windows, and records whether it installs, starts as the package (also without administrator rights, as the Store's
# certification PC does), keeps its data where a package should, decides about notifications without crashing, quits when
# asked, and what the Windows App Certification Kit says about it. The test package is signed with a throwaway
# certificate that only the sandbox ever trusts: nothing on this PC is installed, trusted or changed.
#
# It puts a Sandbox window on screen for several minutes (the certification kit is most of it), so it is not run unasked. The
# sandbox has no accounts and no data, and nothing signs in anywhere.
#
#   powershell -NoProfile -File tools\Test-StorePackage.ps1               # newest artifacts\store\MessageLink-StoreTest-*.msix
#   powershell -NoProfile -File tools\Test-StorePackage.ps1 -NoCertificationKit
#   powershell -NoProfile -File tools\Test-StorePackage.ps1 -Package artifacts\store\MessageLink-StoreSigned-<version>.msix   # the Store identity itself (Build-StorePackage.ps1 -StoreIdentityTest)
#
# Results: artifacts\store-test\<time>\ (steps.txt, verdict.txt, the logs of each run, the kit's report). Exit code 0 on
# PASS, 1 on FAIL, 2 when the sandbox failed or timed out.
param([string]$Package, [switch]$NoCertificationKit, [int]$TimeoutSeconds = 1500)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not (Get-Command wsb -ErrorAction SilentlyContinue)) { throw 'Windows Sandbox (wsb.exe) is not available. It needs the Windows Sandbox optional feature.' }
if (-not $Package) {
    $Package = Get-ChildItem (Join-Path $root 'artifacts\store') -Filter 'MessageLink-StoreTest-*.msix' -ErrorAction SilentlyContinue |
        Sort-Object { [version]($_.BaseName -replace '^MessageLink-StoreTest-', '') } | Select-Object -Last 1 -ExpandProperty FullName
}
if (-not $Package -or -not (Test-Path -LiteralPath $Package)) { throw 'No test package found. Build one with installer\Build-StorePackage.ps1 -LocalTest.' }
$certificate = [IO.Path]::ChangeExtension($Package, '.cer')
if (-not (Test-Path -LiteralPath $certificate)) { throw "The test package's certificate is missing: $certificate." }

$run = Join-Path $root ('artifacts\store-test\' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$stage = Join-Path $run 'package'; $results = Join-Path $run 'results'
New-Item -ItemType Directory -Force $stage, $results | Out-Null
Copy-Item -LiteralPath $Package, $certificate $stage
$scripts = Join-Path $PSScriptRoot 'StorePackage'
# The whole kit folder, at the path it is installed at: appcert.exe starts test runners from elsewhere in it by full path (a map of its own folder alone stopped at "File association verbs").
$kits = "${env:ProgramFiles(x86)}\Windows Kits\10"
$kitFolder = if (-not $NoCertificationKit -and (Test-Path (Join-Path $kits 'App Certification Kit\appcert.exe'))) {
    "<MappedFolder><HostFolder>$kits</HostFolder><SandboxFolder>C:\Program Files (x86)\Windows Kits\10</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>"
} else { '' }
$config = @"
<Configuration>
  <Networking>Enable</Networking>
  <ClipboardRedirection>Disable</ClipboardRedirection>
  <MemoryInMB>6144</MemoryInMB>
  <MappedFolders>
    <MappedFolder><HostFolder>$stage</HostFolder><SandboxFolder>C:\package</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$scripts</HostFolder><SandboxFolder>C:\scripts</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$results</HostFolder><SandboxFolder>C:\results</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
    $kitFolder
  </MappedFolders>
  <LogonCommand><Command>powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Minimized -File C:\scripts\Inside-Sandbox.ps1</Command></LogonCommand>
</Configuration>
"@
Write-Host "Testing $(Split-Path -Leaf $Package) in Windows Sandbox; results in $run"
$started = wsb start --raw -c $config | Out-String
$id = ($started | ConvertFrom-Json).Id
if (-not $id) { Write-Host $started; exit 2 }
try {
    # Connecting logs the sandbox user on, which runs the LogonCommand. It stays open until the sandbox stops.
    Start-Process wsb -ArgumentList 'connect', '--id', $id -WindowStyle Hidden
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while (-not (Test-Path (Join-Path $results 'done.txt')) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 5 }
}
finally { wsb stop --id $id | Out-Null }
if (Test-Path (Join-Path $results 'steps.txt')) { Get-Content (Join-Path $results 'steps.txt') }
if (-not (Test-Path (Join-Path $results 'done.txt'))) { Write-Host "Timed out after $TimeoutSeconds s."; exit 2 }
$verdict = Get-Content (Join-Path $results 'verdict.txt')
Write-Host $verdict
if ($verdict -like 'PASS*') { exit 0 } else { exit 1 }
