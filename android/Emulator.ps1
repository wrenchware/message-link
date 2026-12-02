# Starts the virtual phone Message Link for Android is tested on: Android 17 with Google
# APIs, at a Galaxy S-series Ultra's default display (1080 x 2340 at density 450, 384 dp wide). It lives in
# %LOCALAPPDATA%\MessagesBuild\avd, away from the space in the repo path, and is made the first time this runs.
# -Headless runs it without a window, for screenshots; -Wipe starts it from a clean phone.
param([switch]$Headless, [switch]$Wipe)
$ErrorActionPreference = 'Stop'
$common = & git -C $PSScriptRoot rev-parse --path-format=absolute --git-common-dir
if ($LASTEXITCODE -ne 0) { throw 'Not inside the repository.' }
$sdk = Join-Path (Split-Path -Parent ([IO.Path]::GetFullPath($common))) '.local\toolchains\android-sdk'
$image = Join-Path $sdk 'system-images\android-37.0\google_apis\x86_64'
if (-not (Test-Path -LiteralPath (Join-Path $sdk 'emulator\emulator.exe')) -or -not (Test-Path -LiteralPath $image)) {
    throw 'The emulator or its Android 17 image is missing; docs/android.md lists the tools.'
}
$env:ANDROID_HOME = $sdk
$env:ANDROID_AVD_HOME = Join-Path $env:LOCALAPPDATA 'MessagesBuild\avd'
$name = 'MessagesPhone'
$avd = Join-Path $env:ANDROID_AVD_HOME "$name.avd"

if (-not (Test-Path -LiteralPath (Join-Path $avd 'config.ini'))) {
    New-Item -ItemType Directory -Force -Path $avd | Out-Null
    $utf8 = [Text.UTF8Encoding]::new($false)
    [IO.File]::WriteAllLines((Join-Path $env:ANDROID_AVD_HOME "$name.ini"), [string[]]@(
        'avd.ini.encoding=UTF-8', "path=$avd", 'target=android-37.0'), $utf8)
    [IO.File]::WriteAllLines((Join-Path $avd 'config.ini'), [string[]]@(
        "AvdId=$name", 'avd.ini.displayname=Message Link phone', 'avd.ini.encoding=UTF-8',
        'abi.type=x86_64', 'hw.cpu.arch=x86_64', 'hw.cpu.ncore=4', 'hw.ramSize=4096',
        'image.sysdir.1=system-images\android-37.0\google_apis\x86_64\', 'tag.id=google_apis', 'tag.display=Google APIs',
        'hw.lcd.width=1080', 'hw.lcd.height=2340', 'hw.lcd.density=450', 'hw.initialOrientation=portrait',
        'hw.keyboard=yes', 'hw.mainKeys=no', 'hw.gpu.enabled=yes', 'hw.gpu.mode=host',
        'disk.dataPartition.size=6G', 'skin.dynamic=yes', 'showDeviceFrame=no', 'PlayStore.enabled=false',
        'fastboot.forceColdBoot=no'), $utf8)
    "Made the virtual phone in $avd"
}

$configPath = Join-Path $avd 'config.ini'
$config = [IO.File]::ReadAllText($configPath)
$renamed = $config.Replace('avd.ini.displayname=Messages phone', 'avd.ini.displayname=Message Link phone')
if ($renamed -ne $config) { [IO.File]::WriteAllText($configPath, $renamed, [Text.UTF8Encoding]::new($false)) }

$arguments = @('-avd', $name, '-gpu', 'host', '-no-boot-anim', '-no-audio')
if ($Headless) { $arguments += '-no-window' }
if ($Wipe) { $arguments += '-wipe-data' }
$start = @{ FilePath = (Join-Path $sdk 'emulator\emulator.exe'); ArgumentList = $arguments }
if ($Headless) { $start.WindowStyle = 'Hidden' }
Start-Process @start
$adb = Join-Path $sdk 'platform-tools\adb.exe'
# -e: the emulator, never a phone that is also plugged in (a bare adb would ask that phone whether it has started).
& $adb -e wait-for-device
$deadline = (Get-Date).AddMinutes(4)
while ((& $adb -e shell getprop sys.boot_completed 2>$null) -ne '1') {
    if ((Get-Date) -gt $deadline) { throw 'The virtual phone did not finish starting within 4 minutes.' }
    Start-Sleep -Seconds 2
}
'The virtual phone is ready.'
