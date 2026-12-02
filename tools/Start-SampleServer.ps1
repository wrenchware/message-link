# Runs the sample-data server (tools/MessageLink.SampleServer): a Message Link Server over made-up people, for the
# Android client. It listens on 127.0.0.1:8790, which the emulator reaches as 10.0.2.2:8790 (the address the phone's join screen offers on an
# emulator), approves each request to join at once and prints both codes, and keeps its data in %TEMP%\messages-sample-server so a joined phone stays
# joined. Type "<name or conversation id> <words>" in its window to make someone write. Nothing in it is anybody's: it reaches no service and reads no session.
# -Network listens on every address, for a phone on the home network (it then also needs Android's permission to reach the local network).
# -ListWait <ms> makes each page of the conversation list wait first, as a real server waits on Google Messages (3600), to time how the phone opens.
# -SendWait <ms> makes each send wait before it is taken, as a Messenger helper's upload does, to time how a send feels on the phone.
# -Latency <ms> makes every round trip to the server that much slower, as over a slow tailnet path, to see what the phone waits on.
# -Page draws the server's page as one in use is (four accounts, two devices, a tailnet and backups, none of them real), on a data folder of its own, for working on how the page looks.
param([switch]$Network, [int]$Port = 8790, [switch]$Ask, [int]$ListWait, [int]$SendWait, [int]$Latency, [switch]$Page)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'tools\MessageLink.SampleServer\MessageLink.SampleServer.csproj'
& dotnet build $project -p:Platform=x64 -v q -nologo
if ($LASTEXITCODE -ne 0) { throw 'The sample server did not build.' }
$arguments = @('--port', $Port, '--data', (Join-Path $env:TEMP $(if ($Page) { 'messages-sample-page' } else { 'messages-sample-server' })))
if ($Page) { $arguments += '--page' }
if ($Network) { $arguments += @('--bind', '0.0.0.0') }
if ($Ask) { $arguments += '--ask' }
if ($ListWait) { $arguments += @('--list-wait', $ListWait) }
if ($SendWait) { $arguments += @('--send-wait', $SendWait) }
if ($Latency) { $arguments += @('--latency', $Latency) }
& (Join-Path $repo 'tools\MessageLink.SampleServer\bin\Debug\net10.0\messages-sample-server.exe') @arguments
