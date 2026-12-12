# Makes Message Link for Android's Baseline and Startup Profiles (app/src/main/generated/baselineProfiles) from the app
# journeys in this folder, or with -Measure times cold start and the two scrolls with nothing, the profile and everything compiled.
# It runs on one emulator, named by -Device (an emulator-NNNN serial; it refuses anything else, so a plugged-in phone is never touched), joined to a
# sample server it starts itself: messages-sample-server on 127.0.0.1:-Port with -Data, grown to 2,000 conversations and a 1,000-message thread. The
# first run joins the emulator's copy of the app to it (the sample server approves at once and says the finish code, read here from its output); later
# runs find it joined. Gradle installs and runs on -Device alone (ANDROID_SERIAL; its device library still reads every attached device's
# properties), and leaves the app installed so the join survives between runs.
#   powershell -NoProfile -File android\baselineprofile\Profiles.ps1 -Device emulator-5556            # regenerate the profiles, then commit them
#   powershell -NoProfile -File android\baselineprofile\Profiles.ps1 -Device emulator-5556 -Measure   # time them
param([Parameter(Mandatory)] [string]$Device, [int]$Port = 8793, [string]$Data = (Join-Path $env:TEMP 'messages-profile-server'), [switch]$Measure)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$android = Split-Path -Parent $here
$repo = Split-Path -Parent $android
$common = & git -C $here rev-parse --path-format=absolute --git-common-dir
if ($LASTEXITCODE -ne 0) { throw 'Not inside the repository.' }
$local = Join-Path (Split-Path -Parent ([IO.Path]::GetFullPath($common))) '.local'
$tools = Join-Path $local 'toolchains'
$env:JAVA_HOME = Join-Path $tools 'jdk-21.0.12.1+1'
$env:ANDROID_HOME = Join-Path $tools 'android-sdk'
$env:GRADLE_USER_HOME = Join-Path $local 'gradle-home'
$env:ANDROID_USER_HOME = Join-Path $local 'android-user-home'
$gradle = Join-Path $tools 'gradle-9.7.1\bin\gradle.bat'
$adb = Join-Path $env:ANDROID_HOME 'platform-tools\adb.exe'
foreach ($path in $env:JAVA_HOME, $env:ANDROID_HOME, $gradle) {
    if (-not (Test-Path -LiteralPath $path)) { throw "Missing $path; docs/android.md lists the tools." }
}
$package = 'com.natvlabs.messagelink.dev'

# An emulator, and only the one named: a real phone may be plugged in.
if ($Device -notmatch '^emulator-\d+$') { throw "-Device must be an emulator's serial (emulator-NNNN), not $Device." }
if ((& $adb -s $Device shell getprop ro.kernel.qemu 2>$null) -ne '1') { throw "$Device is not a running emulator." }
$env:ANDROID_SERIAL = $Device
function Shell([string]$command) { & $adb -s $Device shell $command }

# The app and the journeys, for the emulator's processor; the phone build itself stays arm64 (Build.ps1 -Phone).
& (Join-Path $android 'Build-Tailnet.ps1')
if (-not $?) { throw 'The Tailscale node did not build.' }
$output = Join-Path ([IO.Path]::GetTempPath()) 'messages-profiles'
$gradleArgs = @('--console=plain', '-p', $android, '-Dorg.gradle.daemon.idletimeout=1800000', '-PphoneAbi=x86_64',
    '-Pandroid.injected.androidTest.leaveApksInstalledAfterRun=true', "-PprofilesBuildDir=$output")
& $gradle @gradleArgs ':app:assembleNonMinifiedPhone'
if ($LASTEXITCODE -ne 0) { throw 'Gradle build failed.' }

# The sample server, its output kept to read the finish code from.
& dotnet build (Join-Path $repo 'tools\MessageLink.SampleServer\MessageLink.SampleServer.csproj') -p:Platform=x64 -v q -nologo
if ($LASTEXITCODE -ne 0) { throw 'The sample server did not build.' }
New-Item -ItemType Directory -Force -Path $Data | Out-Null
$log = Join-Path $Data 'server.out'
$server = Start-Process -PassThru -WindowStyle Hidden -RedirectStandardOutput $log -RedirectStandardError (Join-Path $Data 'server.err') `
    -FilePath (Join-Path $repo 'tools\MessageLink.SampleServer\bin\Debug\net10.0\messages-sample-server.exe') `
    -ArgumentList @('--port', $Port, '--data', "`"$Data`"", '--scale', 2000, '--history', 1000)
try {
    $deadline = (Get-Date).AddSeconds(60)
    while (-not (Select-String -LiteralPath $log -Pattern 'Message Link sample server on' -Quiet -ErrorAction SilentlyContinue)) {
        if ($server.HasExited -or (Get-Date) -gt $deadline) { throw "The sample server did not start; see $log." }
        Start-Sleep -Milliseconds 300
    }

    function Screen {
        Shell 'uiautomator dump /data/local/tmp/profiles-ui.xml' | Out-Null
        [xml](& $adb -s $Device exec-out cat /data/local/tmp/profiles-ui.xml)
    }
    function Tap($node) {
        $b = [int[]]([regex]::Matches($node.bounds, '\d+') | ForEach-Object { $_.Value })
        Shell "input tap $([int](($b[0] + $b[2]) / 2)) $([int](($b[1] + $b[3]) / 2))"
    }
    function Await([scriptblock]$found, [string]$what, [int]$seconds = 30) {
        $deadline = (Get-Date).AddSeconds($seconds)
        while ($true) {
            $screen = Screen
            $node = & $found $screen
            if ($node) { return $node }
            if ((Get-Date) -gt $deadline) { throw "The app did not show $what within $seconds s." }
            Start-Sleep -Seconds 1
        }
    }
    $inbox = { param($s) $s.SelectSingleNode("//node[@resource-id='row.name']") }
    $joinScreen = { param($s) $s.SelectSingleNode("//node[@text='Connect to your Message Link Server']") }

    & $adb -s $Device install -r (Join-Path $android 'app\build\outputs\apk\nonMinifiedPhone\app-nonMinifiedPhone.apk')
    if ($LASTEXITCODE -ne 0) { throw 'Install failed.' }
    # A data folder without this server's devices cannot be what the app joined: start it afresh.
    $joined = Test-Path -LiteralPath (Join-Path $Data 'devices.json')
    if ($joined) {
        Shell "am start -W -n $package/com.natvlabs.messagelink.MainActivity" | Out-Null
        try { Await { param($s) if (& $inbox $s) { $true } else { & $joinScreen $s } } 'the inbox or the join screen' | Out-Null } catch { }
        $joined = [bool](& $inbox (Screen))
    }
    if (-not $joined) {
        'Joining the emulator to the sample server.'
        Shell "pm clear $package" | Out-Null
        # Android 17's leave to reach the PC at 10.0.2.2, and notifications, so neither question covers a journey.
        Shell "pm grant $package android.permission.ACCESS_LOCAL_NETWORK"
        Shell "pm grant $package android.permission.POST_NOTIFICATIONS"
        Shell "am start -W -n $package/com.natvlabs.messagelink.MainActivity" | Out-Null
        $field = Await { param($s) $s.SelectSingleNode("//node[@class='android.widget.EditText']") } 'the join screen'
        Tap $field
        Shell 'input keyevent KEYCODE_MOVE_END'
        Shell ('input keyevent' + (' KEYCODE_DEL' * 40))
        Shell "input text 10.0.2.2:$Port"
        $asked = (Get-Content -LiteralPath $log).Count
        Tap (Await { param($s) $s.SelectSingleNode("//node[@text='Ask to join']") } 'Ask to join')
        $code = $null
        $deadline = (Get-Date).AddSeconds(30)
        while (-not $code) {
            if ((Get-Date) -gt $deadline) { throw "The sample server said no finish code; see $log." }
            Start-Sleep -Milliseconds 500
            $said = Get-Content -LiteralPath $log | Select-Object -Skip $asked | Select-String -Pattern 'finish code ([A-Z0-9]{3}-[A-Z0-9]{3})' | Select-Object -Last 1
            if ($said) { $code = $said.Matches[0].Groups[1].Value }
        }
        $finish = Await { param($s) if ($s.SelectSingleNode("//node[@text='Approved']")) { $s.SelectSingleNode("//node[@class='android.widget.EditText']") } } 'the finish code'
        Tap $finish
        Shell "input text $code"
        Tap (Await { param($s) $s.SelectSingleNode("//node[@text='Finish']") } 'Finish')
        Await $inbox 'the inbox' 60 | Out-Null
        'Joined.'
    }
    Shell "am force-stop $package"

    if ($Measure) {
        $results = Join-Path $output 'outputs\connected_android_test_additional_output'
        if (Test-Path -LiteralPath $results) { Get-ChildItem -LiteralPath $results -Recurse -Filter '*benchmarkData.json' | ForEach-Object { [IO.File]::Delete($_.FullName) } }
        & $gradle @gradleArgs ':baselineprofile:connectedBenchmarkPhoneAndroidTest'
        if ($LASTEXITCODE -ne 0) { throw 'The benchmarks failed.' }
        # Medians: time to first frame for cold start; for the scrolls, the CPU time of each frame and how far past its deadline it ran (negative is early).
        $json = Get-ChildItem -LiteralPath $results -Recurse -Filter '*benchmarkData.json' | Select-Object -First 1
        foreach ($b in (Get-Content -Raw -LiteralPath $json.FullName | ConvertFrom-Json).benchmarks) {
            $m = $b.metrics; $s = $b.sampledMetrics
            $line = if ($m.timeToInitialDisplayMs) { 'timeToInitialDisplay median {0:N1} ms' -f $m.timeToInitialDisplayMs.median }
                else { 'frameDurationCpu P50 {0:N1} P90 {1:N1} P99 {2:N1} ms; frameOverrun P50 {3:N1} P90 {4:N1} P99 {5:N1} ms; frames {6:N0}' -f $s.frameDurationCpuMs.P50,
                    $s.frameDurationCpuMs.P90, $s.frameDurationCpuMs.P99, $s.frameOverrunMs.P50, $s.frameOverrunMs.P90, $s.frameOverrunMs.P99, $m.frameCount.median }
            '{0} {1}: {2}' -f $b.name, (($b.params.PSObject.Properties | ForEach-Object { $_.Value }) -join ','), $line
        }
        "Results: $($json.FullName)"
    } else {
        & $gradle @gradleArgs ':app:generateBaselineProfile'
        if ($LASTEXITCODE -ne 0) { throw 'Making the profiles failed.' }
        Get-ChildItem -LiteralPath (Join-Path $android 'app\src\main\generated\baselineProfiles') |
            ForEach-Object { '{0}: {1:N0} rules' -f $_.Name, @(Get-Content -LiteralPath $_.FullName).Count }
    }
} finally {
    if (-not $server.HasExited) { Stop-Process -Id $server.Id }
}
