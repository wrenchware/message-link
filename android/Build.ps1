# Builds Message Link for Android as a debug APK. The JDK, the Android SDK and Gradle come from the
# main checkout's .local, also when this runs in a worktree; Gradle's caches and the debug signing key stay there too.
# -Install puts the build on the one emulator or phone adb sees (or -Device <serial>) and opens it. -Phone builds the phone build instead
# (build.gradle.kts: not debuggable, shrunk, arm64 only), and -Install then compiles it as an installed release would be, without opening it.
# -Play builds the app bundle for Google Play's internal testing track (com.natvlabs.messagelink, signed with the upload key in .local\play, made the
# first time), numbered by the commit count so each upload is higher than the last. -Release builds that same app as an APK to sideload (-Install -Device),
# so a phone can run what a new user gets beside its development copy, with its own join, Tailscale and Firebase app.
# -Phone -Drive also copies the phone build to a synced Drive folder as MessageLink-Android-<version>.apk and removes the older ones
# there, so the folder holds only the newest, ready to install on a phone. The folder is set per PC (.local\drive-folder.txt).
param([switch]$Install, [string]$Device, [switch]$Phone, [switch]$Play, [switch]$Release, [switch]$Drive)
$ErrorActionPreference = 'Stop'
if ($Drive -and -not $Phone) { throw '-Drive copies the phone build: pass -Phone too.' }
$here = $PSScriptRoot
& (Join-Path $here 'Limit-HandleInheritance.ps1')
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

# The app's Tailscale node first, when its Go source changed.
& (Join-Path $here 'Build-Tailnet.ps1')
if (-not $?) { throw 'The Tailscale node did not build.' }

# Every build is numbered by the commit count, so Settings → About tells one build from another and each installs over the last.
# This repository started from one commit in place of the earlier history, whose builds reached 0.1.3695, so the count
# starts above them: Android refuses a lower number over an installed build.
$count = 3699 + [int](& git -C $here rev-list --count HEAD)

if ($Play -or $Release) {
    # The upload key: made once, kept only in .local (lose it and Play support has to accept a new one), never committed or printed.
    $keys = Join-Path $local 'play'
    $properties = Join-Path $keys 'upload.properties'
    if (-not (Test-Path -LiteralPath $properties)) {
        New-Item -ItemType Directory -Force $keys | Out-Null
        $bytes = [byte[]]::new(24); [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
        $secret = [Convert]::ToBase64String($bytes).Replace('+', 'A').Replace('/', 'B').Replace('=', '')
        & (Join-Path $env:JAVA_HOME 'bin\keytool.exe') -genkeypair -keystore (Join-Path $keys 'upload.jks') -alias upload -keyalg RSA -keysize 4096 -validity 10000 `
            -dname 'CN=Message Link for Android' -storepass $secret -keypass $secret | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'The upload key was not made.' }
        [IO.File]::WriteAllText($properties, "storeFile=upload.jks`nalias=upload`npassword=$secret`n", [Text.UTF8Encoding]::new($false))
    }
    $task = if ($Release) { ':app:assembleRelease' } else { ':app:bundleRelease' }
    & $gradle --console=plain -p $here '-Dorg.gradle.daemon.idletimeout=1800000' $task "-PplayKey=$properties" "-PversionCode=$count"
    if ($LASTEXITCODE -ne 0) { throw 'Gradle build failed.' }
}
if ($Play) {
    $bundle = Get-Item (Join-Path $here 'app\build\outputs\bundle\release\app-release.aab')
    "AAB {0} ({1:N1} MB, version {2})" -f $bundle.FullName, ($bundle.Length / 1MB), $count
    return
}

# The daemon makes a rebuild take seconds rather than a minute; it leaves by itself after 30 idle minutes.
$variant = if ($Release) { 'release' } elseif ($Phone) { 'phone' } else { 'debug' }
if (-not $Release) {
    & $gradle --console=plain -p $here '-Dorg.gradle.daemon.idletimeout=1800000' ":app:assemble$((Get-Culture).TextInfo.ToTitleCase($variant))" "-PversionCode=$count"
    if ($LASTEXITCODE -ne 0) { throw 'Gradle build failed.' }
}
$apk = Get-Item (Join-Path $here "app\build\outputs\apk\$variant\app-$variant.apk")
"APK {0} ({1:N1} MB, version 0.1.{2})" -f $apk.FullName, ($apk.Length / 1MB), $count
if ($Drive) {
    $setting = Join-Path $local 'drive-folder.txt'
    $folder = if (Test-Path -LiteralPath $setting) { (Get-Content -LiteralPath $setting -Encoding UTF8 | Where-Object { $_.Trim() } | Select-Object -First 1).Trim() }
    if (-not $folder -or -not (Test-Path -LiteralPath $folder -PathType Container)) { throw "The Drive folder '$folder' is not available (.local\drive-folder.txt, Google Drive running)." }
    $name = "MessageLink-Android-0.1.$count.apk"
    $target = Join-Path $folder $name
    $expected = (Get-FileHash -LiteralPath $apk.FullName -Algorithm SHA256).Hash
    # Written under a temporary name and renamed, so the folder never shows a half-written build under the real name.
    $partial = "$target.partial"
    Copy-Item -LiteralPath $apk.FullName -Destination $partial -Force
    if ((Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash -ne $expected) { Remove-Item -LiteralPath $partial -Force; throw "The copy in '$folder' did not match the build; nothing replaced." }
    Move-Item -LiteralPath $partial -Destination $target -Force
    $older = @(Get-ChildItem -LiteralPath $folder -Filter 'MessageLink-Android-*.apk' | Where-Object { $_.Name -ne $name })
    $older | ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }
    "Copied $name to $folder$(if ($older.Count) { '; removed ' + (($older | ForEach-Object Name) -join ', ') })"
}

if ($Install) {
    $adb = Join-Path $env:ANDROID_HOME 'platform-tools\adb.exe'
    $target = if ($Device) { @('-s', $Device) } else { @() }
    & $adb @target install -r $apk.FullName
    if ($LASTEXITCODE -ne 0) { throw 'Install failed.' }
    # A sideloaded app has no profile from the store, so Android would run it interpreted until it compiles it in its own time: compiled now, as an
    # installed release would be.
    $package = if ($Release) { 'com.natvlabs.messagelink' } else { 'com.natvlabs.messagelink.dev' }
    if ($Phone -or $Release) { & $adb @target shell cmd package compile -m speed -f $package | Out-Null }
    if (-not ($Phone -or $Release)) { & $adb @target shell am start -n 'com.natvlabs.messagelink.dev/com.natvlabs.messagelink.MainActivity' | Out-Null }
}
