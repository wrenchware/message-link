// node tools/hooks/guard-command.test.js — the commands the guard must refuse, and everyday ones it must let through.
'use strict';
const assert = require('node:assert');
const { refusals } = require('./guard-command.js');

const exe = String.raw`src\MessageLink.App\bin\Debug\net10.0-windows10.0.22621.0\win-x64\MessageLink.exe`;
const mlink = String.raw`src\MessageLink.Terminal\bin\Debug\net10.0\mlink.exe`;
const blocked = [
  `& '${mlink}'`,
  `./src/MessageLink.Terminal/bin/Debug/net10.0/mlink.exe join 127.0.0.1:8790`,
  `dotnet run --project src/MessageLink.Terminal`,
  `Start-Process '${exe}'`,
  `& '${exe}' --preview`,
  `& "C:\\src\\Message Link\\.claude\\worktrees\\lane\\${exe}"`,
  `"/c/src/Message Link/src/MessageLink.App/bin/Debug/net10.0-windows10.0.22621.0/win-x64/MessageLink.exe" &`,
  `cd x && ./src/MessageLink.App/bin/Debug/net10.0-windows10.0.22621.0/win-x64/MessageLink.exe --preview`,
  `$exe = '${exe}'; Start-Process $exe -PassThru`,
  `dotnet run --project src/MessageLink.App -p:Platform=x64`,
  String.raw`Start-Process artifacts\publish\MessageLink.exe`,
  // A variable other than the data root is no data root.
  `$env:MESSAGELINK_PROTOCOL = 'local'; Start-Process '${exe}'`,
  `adb shell am start -n com.wrenchware.messages.dev/.MainActivity`,
  `adb install -r app-debug.apk`,
  `"/c/src/Message Link/.local/toolchains/android-sdk/platform-tools/adb.exe" logcat -d`,
  `& 'C:\\src\\Message Link\\.local\\toolchains\\android-sdk\\platform-tools\\adb.exe' shell input tap 1 2`,
  `echo start; adb shell pm list packages`,
  `x=$(adb shell getprop ro.build.version.sdk)`,
  `adb logcat -d -s MessageLink`,
  `adb shell dumpsys -t 10 battery`,
];
const allowed = [
  `$env:MESSAGELINK_DATA_ROOT = 'C:\\scratch'; $env:MLINK_HOME = 'C:\\scratch\\t'; & '${mlink}'`,
  `Get-Item '${mlink}'`,
  `dotnet build src/MessageLink.Terminal -p:Platform=x64`,
  `$env:MESSAGELINK_DATA_ROOT = 'C:\\scratch'; Start-Process '${exe}'`,
  `MESSAGELINK_DATA_ROOT=/tmp/x "${exe}"`,
  `Get-Item '${exe}' | Select-Object LastWriteTime`,
  `ls -la ${exe.replaceAll('\\', '/')}`,
  `powershell -NoProfile -File tools\\Run-DevBuild.ps1 -Preview`,
  `powershell -NoProfile -File tools\\Run-Probes.ps1 history -From quote`,
  `dotnet build MessageLink.slnx -p:Platform=x64`,
  `dotnet run --project tests/MessageLink.ContractTests --no-build -- --only Receipt`,
  `powershell -NoProfile -File tools\\Stop-MessageLink.ps1`,
  `adb -s emulator-5554 shell am start -n com.wrenchware.messages.dev/.MainActivity`,
  `adb -e install -r app-debug.apk`,
  `adb devices`,
  `adb -s emulator-5554 logcat -d -s MessageLink`,
  `adb -d logcat -d`,
  `adb kill-server && adb start-server`,
  `ANDROID_SERIAL=emulator-5554 adb shell pm list packages`,
  `grep -n "adb shell" AGENTS.md`,
  `git log --oneline -5 -- android/adb-notes.md`,
  `adb() { "/d/sdk/adb.exe" "$@"; }; adb -s emulator-5554 logcat -d`,
  `powershell -NoProfile -File android\\Build.ps1 -Install`,
  `dotnet run --project tests/MessageLink.ContractTests --no-build | tail -5; ls ${exe.replaceAll('\\', '/')}`,
  `$root = Join-Path $env:TEMP 'x'; & "C:\\src\\Message Link\\tools\\Run-DevBuild.ps1" -DataRoot $root; Get-Process | Where-Object Path -like '*${exe}'`,
  `$exe = '${exe}'; Start-Process $exe -ArgumentList '--history-layout-probe' -PassThru -Wait`,
  `& '${exe}' --chat-console-probe`,
  `grep -nE "Start-Process|env:" tools/Probe-Shell.ps1; ls -la ${exe.replaceAll('\\', '/')}`,
];

let failures = 0;
for (const command of blocked) {
  if (refusals(command).length === 0) { failures++; console.log('NOT BLOCKED: ' + command); }
}
for (const command of allowed) {
  const found = refusals(command);
  if (found.length) { failures++; console.log('WRONGLY BLOCKED: ' + command + '\n  ' + found.join(' ')); }
}
assert.strictEqual(failures, 0, failures + ' guard case(s) wrong');
console.log(`guard: ${blocked.length} blocked, ${allowed.length} allowed, all as expected`);
