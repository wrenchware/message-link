# Starts the Debug build as an isolated development copy: its own data folder (%LOCALAPPDATA%\MessageLink-Dev by default),
# its own single-instance identity and no Windows notifications. It can run beside the installed Message Link app without
# touching that app's sessions, caches, archive or logs. Build first: dotnet build MessageLink.slnx -p:Platform=x64
# -Colours (with -Preview) also opens the Debug text-colour picker beside it. -StoreShots (with -Preview) fills it with invented,
# ordinary-looking people and conversations for the Microsoft Store screenshots (ShellNavigationProbe.StoreShots), with stock photos
# of faces and photos in the conversations, downloaded to artifacts\store-pictures the first time (tools\StorePackage\Get-StorePictures.ps1).
# -ServerState (with -Preview) draws this copy as a client of a sample server that it can (connected) or can't (lost) reach, for Settings' server screen.
# -Setup (with -Preview) opens the setup pages a new install sees after its first sign-in, a moment after the window shows.
# With MESSAGELINK_SETUP_SHOTS naming a folder, it also saves each step there as a PNG, dark then light, drawn by the app itself.
# A copy without -Preview is a client of a server, as every copy is: by default its own MessageLinkServer.exe (the one the solution built), started for
# this copy's data folder and left running when the window closes, as an installed copy's is (stop it with tools\Stop-MessageLink.ps1). -Protocol local runs
# it as a client of that server without marking the folder as the server's own; remote connects to a Message Link Server on the
# network: -ServerUrl wss://host:port, -ServerFingerprint (the server's "server tls fingerprint" line) and, until this copy has paired, -PairingCode.
# -Preview has no server at all: it shows invented conversations only.
param([string]$DataRoot = (Join-Path $env:LOCALAPPDATA 'MessageLink-Dev'), [switch]$Preview, [switch]$Colours, [switch]$StoreShots, [switch]$Setup,
    [ValidateSet('', 'connected', 'lost')][string]$ServerState = '', [ValidateSet('', 'light', 'dark')][string]$Theme = '',
    [ValidateSet('', 'local', 'remote')][string]$Protocol = '',
    [string]$ServerUrl = '', [string]$ServerFingerprint = '', [string]$PairingCode = '',
    [string]$Exe = '')
$ErrorActionPreference = 'Stop'
# The pages write the settings they show, private reading among them, so only over the preview's invented inbox (the app ignores it otherwise).
if ($Setup -and -not $Preview) { throw '-Setup needs -Preview.' }
$root = Split-Path -Parent $PSScriptRoot
# -Exe runs an app built elsewhere (dotnet build src\MessageLink.App -p:Platform=x64 -p:OutDir=<folder>\), for when another
# running copy holds bin\Debug locked and the solution build cannot copy into it.
$exe = if ($Exe) { [IO.Path]::GetFullPath($Exe) } else { Join-Path $root 'src\MessageLink.App\bin\Debug\net10.0-windows10.0.22621.0\win-x64\MessageLink.exe' }
if (-not (Test-Path -LiteralPath $exe)) { throw "Build the solution first; $exe was not found." }
# The installed app's data is %LOCALAPPDATA%\Message Link, or a Store package's LocalState under %LOCALAPPDATA%\Packages. A
# development copy is never pointed at either, or anything inside them.
$candidate = [IO.Path]::GetFullPath($DataRoot).TrimEnd('\')
foreach ($real in @('Message Link', 'Packages') | ForEach-Object { [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA $_)) }) {
    if ($candidate -ieq $real -or $candidate.StartsWith($real + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to run the development copy on the installed app's data ($real)."
    }
}
if ($Preview) {
    if (-not $PSBoundParameters.ContainsKey('DataRoot')) { $DataRoot = Join-Path $env:TEMP ('Messages-Preview-' + [guid]::NewGuid().ToString('N')) }
    if ((Test-Path -LiteralPath $DataRoot) -and @(Get-ChildItem -LiteralPath $DataRoot -Force).Count -gt 0) { throw 'Sample previews require a fresh empty data folder.' }
}
New-Item -ItemType Directory -Force -Path $DataRoot | Out-Null
$env:MESSAGELINK_DATA_ROOT = $DataRoot
# The helper honors the same data-root for its account-partitioned history and device databases as well as its log.
$env:MESSAGELINK_MESSENGER_LOG = (Join-Path $DataRoot 'Messenger\helper.log')
$env:MESSAGELINK_PROTOCOL = $Protocol
$env:MESSAGELINK_PREVIEW_SERVER = $ServerState
# -Theme (with -Preview) starts the preview in that theme: it needs an empty data folder and cannot restart into a new one.
$env:MESSAGELINK_PREVIEW_THEME = $Theme
if ($Preview -and $StoreShots) {
    $pictures = Join-Path $root 'artifacts\store-pictures'
    if (-not (Test-Path -LiteralPath (Join-Path $pictures 'audio-courtney.wav'))) { & (Join-Path $PSScriptRoot 'StorePackage\Get-StorePictures.ps1') -Out $pictures }
    $env:MESSAGELINK_STORE_PICTURES = $pictures
}
if (-not $Preview -and $Protocol -ne 'remote') {
    $server = Join-Path $root 'src\MessageLink.Server.Windows\bin\Debug\net10.0-windows10.0.22621.0\win-x64\MessageLinkServer.exe'
    if (-not (Test-Path -LiteralPath $server)) { throw "Build the solution first; $server was not found." }
    $env:MESSAGELINK_SERVER_EXE = $server
}
if ($Protocol -eq 'remote') {
    if (-not $ServerUrl -or -not $ServerFingerprint) { throw 'Remote needs -ServerUrl and -ServerFingerprint.' }
    $env:MESSAGELINK_SERVER_URL = $ServerUrl
    $env:MESSAGELINK_SERVER_FINGERPRINT = $ServerFingerprint
    $env:MESSAGELINK_SERVER_PAIRING_CODE = $PairingCode
}
if ($Preview) { $process = Start-Process -FilePath $exe -ArgumentList (@('--shell-preview') + @(if ($StoreShots) { '--store-shots' }) + @(if ($Colours) { '--colour-picker' }) + @(if ($Setup) { '--setup-preview' })) -WorkingDirectory (Split-Path -Parent $exe) -PassThru }
else { $process = Start-Process -FilePath $exe -WorkingDirectory (Split-Path -Parent $exe) -PassThru }
# A copy that dies at start looks like nothing happened, or like a second copy handing over to a first. Watch it for a few
# seconds and say so, with the crash line its log left.
if ($process.WaitForExit(8000)) {
    $log = Join-Path $DataRoot 'app.log'
    $crash = if (Test-Path -LiteralPath $log) { Select-String -LiteralPath $log -Pattern 'unhandled exception' | Select-Object -Last 1 }
    throw "The development copy (process $($process.Id)) exited within 8 seconds, code $($process.ExitCode). $(if ($crash) { $crash.Line } else { "No crash line in $log." })"
}
"Started the development copy (process $($process.Id)) with data in $DataRoot"
