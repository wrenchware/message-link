// node tools/hooks/guard-command.test.js — the commands the guard must refuse, and everyday ones it must let through.
'use strict';
const assert = require('node:assert');
const { refusals, privateWordRefusals, publishedText } = require('./guard-command.js');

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
  `adb shell am start -n com.natvlabs.messagelink.dev/.MainActivity`,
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
  `adb -s emulator-5554 shell am start -n com.natvlabs.messagelink.dev/.MainActivity`,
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
// Private words: the text a call would publish, checked against a made-up list.
const words = ['Hostname-Kestrel', 'Jane Example'];
const os = require('node:os');
const fsTest = require('node:fs');
const pathTest = require('node:path');
const scratch = fsTest.mkdtempSync(pathTest.join(os.tmpdir(), 'guard-'));
fsTest.writeFileSync(pathTest.join(scratch, 'body.md'), 'Seen on HOSTNAME-KESTREL at night.');
const bash = command => ({ tool_name: 'Bash', cwd: scratch, tool_input: { command } });
const publishing = [
  bash('gh issue create --title "Sync stalls" --body "Seen on hostname-kestrel"'),
  bash('gh issue comment 12 --body-file body.md'),
  bash('"C:/Program Files/GitHub CLI/gh.exe" pr create --body \'from jane example\''),
  bash('cd x && gh api repos/o/r/issues -f body="Jane Example said"'),
  { tool_name: 'mcp__t3-code__create_issue', tool_input: { title: 't', body: 'jane example' } },
];
const quiet = [
  bash('gh issue create --title "Sync stalls" --body "Seen on the server"'),
  bash('grep -n "Jane Example" private/notes.md'), // not a gh call: nothing published
  bash('gh issue view 12'),
  { tool_name: 'mcp__t3-code__create_issue', tool_input: { title: 't', body: 'counts only' } },
];
for (const event of publishing) {
  if (privateWordRefusals(publishedText(event), words).length === 0) { failures++; console.log('NOT BLOCKED: ' + JSON.stringify(event.tool_input)); }
}
for (const event of quiet) {
  if (privateWordRefusals(publishedText(event), words).length) { failures++; console.log('WRONGLY BLOCKED: ' + JSON.stringify(event.tool_input)); }
}
assert.ok(!privateWordRefusals('jane example', words).join('').toLowerCase().includes('jane'), 'a refusal repeats the word');
fsTest.rmSync(scratch, { recursive: true });

assert.strictEqual(failures, 0, failures + ' guard case(s) wrong');
console.log(`guard: ${blocked.length + publishing.length} blocked, ${allowed.length + quiet.length} allowed, all as expected`);
