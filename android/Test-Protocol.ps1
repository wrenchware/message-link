# Runs the Android client's protocol checks (app/src/test) on this PC's JVM against the sample-data server
# (tools/MessageLink.SampleServer): builds the server, names it in MESSAGES_SAMPLE_SERVER, and runs Gradle's
# unit tests, each of which starts its own server on 127.0.0.1 in a temporary folder. Nothing reaches a real server or account.
# The JDK, the Android SDK and Gradle come from the main checkout's .local, as Build.ps1's do.
# -NoBuild uses the sample server already built (one running locks its files).
param([string]$Tests, [switch]$NoBuild, [switch]$WriteFixture)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
& (Join-Path $here 'Limit-HandleInheritance.ps1')
$repo = Split-Path -Parent $here
$common = & git -C $here rev-parse --path-format=absolute --git-common-dir
if ($LASTEXITCODE -ne 0) { throw 'Not inside the repository.' }
$local = Join-Path (Split-Path -Parent ([IO.Path]::GetFullPath($common))) '.local'
$tools = Join-Path $local 'toolchains'
$env:JAVA_HOME = Join-Path $tools 'jdk-21.0.12.1+1'
$env:ANDROID_HOME = Join-Path $tools 'android-sdk'
$env:GRADLE_USER_HOME = Join-Path $local 'gradle-home'
$env:ANDROID_USER_HOME = Join-Path $local 'android-user-home'
$gradle = Join-Path $tools 'gradle-9.7.1\bin\gradle.bat'
foreach ($path in $env:JAVA_HOME, $env:ANDROID_HOME, $gradle) {
    if (-not (Test-Path -LiteralPath $path)) { throw "Missing $path; docs/android.md lists the tools." }
}

if (-not $NoBuild) { & dotnet build (Join-Path $repo 'tools\MessageLink.SampleServer\MessageLink.SampleServer.csproj') -p:Platform=x64 -v q -nologo
if ($LASTEXITCODE -ne 0) { throw 'The sample server did not build.' } }
$env:MESSAGES_SAMPLE_SERVER = Join-Path $repo 'tools\MessageLink.SampleServer\bin\Debug\net10.0\messages-sample-server.exe'
# The shared rows the phone writes are held against the fixture the PC's harness reads (AndroidSharedRowsChecks); -WriteFixture writes it afresh after a
# deliberate change.
$env:MESSAGES_ROW_FIXTURE = Join-Path $repo 'tests\MessageLink.ContractTests\Fixtures\android-shared-rows.json'
if ($WriteFixture) { $env:MESSAGES_ROW_FIXTURE_WRITE = '1' }
# Saved messages the PC's own SavedMessages wrote (the harness's AndroidSharedRowsChecks writes it), which the phone must list as the PC does.
$env:MESSAGES_SAVED_PC_FIXTURE = Join-Path $repo 'tests\MessageLink.ContractTests\Fixtures\android-saved-pc.json'
# The shared categories as the PC files them (the harness's ProtocolSharedCatalogChecks writes it), which the phone's own catalogue must match.
$env:MESSAGES_CATEGORY_FIXTURE = Join-Path $repo 'tests\MessageLink.ContractTests\Fixtures\shared-categories.json'
# The account health cases the PC's harness holds every place to (AccountHealthConformanceChecks), which the phone must read as the same states.
$env:MESSAGES_HEALTH_FIXTURE = Join-Path $repo 'tests\MessageLink.ContractTests\Fixtures\account-health.json'
# A push the server sealed (the harness's PushCryptoChecks), which the phone's own code must open.
$env:MESSAGES_PUSH_FIXTURE = Join-Path $repo 'tests\MessageLink.ContractTests\Fixtures\android-push.json'

# The app does not compile without its Tailscale node's classes, though no check on the JVM can load its native half.
& (Join-Path $here 'Build-Tailnet.ps1')
if (-not $?) { throw 'The Tailscale node did not build.' }

$filter = if ($Tests) { @('--tests', $Tests) } else { @() }
& $gradle --console=plain -p $here '-Dorg.gradle.daemon.idletimeout=1800000' ':app:testDebugUnitTest' @filter
if ($LASTEXITCODE -ne 0) { throw 'The protocol checks failed.' }
