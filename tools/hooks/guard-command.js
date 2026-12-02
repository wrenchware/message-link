// Claude Code PreToolUse hook for the Bash and PowerShell tools (registered in .claude/settings.json). It turns two
// AGENTS.md live-account rules into refusals, because a slip in either reaches real people or a personal phone:
//   1. a repo build of Message Link started without MESSAGELINK_DATA_ROOT opens the real data (and can mark chats read);
//   2. an adb command that names no device goes to whichever one is attached, often a personal phone.
// It reads only the command text, so it is a backstop for honest mistakes, not a sandbox: a path hidden in a variable
// set by an earlier call gets through. Exit 2 refuses the call and shows stderr to the agent; anything else allows it.
'use strict';

const sep = String.raw`[\\/]`;
// The app project's own build output (any worktree) and the installer's publish folder. Naming the exe is not enough
// (ls, Get-Item and hash checks name it too): something must also start a program.
const repoExe = new RegExp(String.raw`MessageLink\.App${sep}bin${sep}\S*?(?:MessageLink|Messages)\.exe` +
    String.raw`|artifacts${sep}publish${sep}(?:MessageLink|Messages)\.exe` +
    // mlink, the terminal console: with no data folder named it reaches the real server.
    String.raw`|MessageLink\.Terminal${sep}bin${sep}\S*?mlink(?:\.exe)?\b`, 'i');
const dotnetRunApp = /dotnet(?:\.exe)?\s+run\b[^\n;|]*MessageLink\.(?:App|Terminal)(?![.\w]*Tests)/i;
const dataRootNamed = /MESSAGELINK_DATA_ROOT/i;
// Start-Process and friends, cmd's start, PowerShell's call operator on the exe or on a variable, or the exe itself at
// the start of a command. `& "...\Run-DevBuild.ps1"` is a script, not the exe.
// The words are matched outside quoted strings, so `grep "Start-Process" x.ps1` is not a launch.
const launchWords = /\bStart-Process\b|\bsaps\b|\bInvoke-Item\b|\bii\s|\bcmd(?:\.exe)?\s+\/c\b|(?:^|[\s;(])&\s+\$/im;
const exeInCommandPosition = new RegExp(String.raw`(?:^|[;\n|(]|&&|(?:^|[\s;(])&)\s*(?:start\s+)?(?:(['"])[^'"\n]*|[^\s'";|]*)` +
    String.raw`(?:(?:MessageLink|Messages)\.exe|mlink(?:\.exe)?)\b`, 'im');
const launches = { test: command => launchWords.test(command.replace(/'[^'\n]*'|"[^"\n]*"/g, "''")) || exeInCommandPosition.test(command) };
// A DEBUG probe (`--history-layout-probe`, `--chat-console-probe`...) picks a scratch data root by itself.
const probeRun = /(?:^|[\s'"])--[a-z][\w-]*-probe\b/i;

// adb in command position: start of a line or after ; | && || ( $( ` or PowerShell's & call operator, optionally
// quoted (a quoted path may hold spaces, as a checkout folder's name can) and with a path in front.
const adbCall = /(?:^|[;\n|(`]|&&|\$\(|(?:^|[\s;(])&)\s*(?:(['"])(?:[^'"\n]*[\\/])?adb(?:\.exe)?\1|(?:[^\s'";|&]*[\\/])?adb(?:\.exe)?)(?=\s|$)(?<rest>[^\n;|&]*)/gim;
const adbTargetFree = new Set(['devices', 'version', 'start-server', 'kill-server', 'help', 'keygen']);

// adb's own options come before the subcommand; a later `-d` (logcat's dump flag) or `-s` is the subcommand's.
function adbNamesDevice(rest) {
  const words = rest.trim().split(/\s+/).filter(Boolean);
  for (let index = 0; index < words.length; index++) {
    const word = words[index].replace(/^['"]|['"]$/g, '');
    if (!word.startsWith('-')) return adbTargetFree.has(word.toLowerCase());
    if (word === '-e' || word === '-d' || /^--serial=./.test(word)) return true;
    if (word === '-s' || word === '-t' || word === '--serial') return index + 1 < words.length;
    if (word === '--version' || word === '--help' || word === '-h') return true;
    if (['-H', '-P', '-L'].includes(word)) index++; // server host, port and socket take a value
  }
  return false; // a bare `adb` prints help
}

function refusals(command) {
  const found = [];
  const startsRepoBuild = dotnetRunApp.test(command) || (repoExe.test(command) && launches.test(command) && !probeRun.test(command));
  if (startsRepoBuild && !dataRootNamed.test(command)) {
    found.push('This starts a repo build of Message Link or mlink without MESSAGELINK_DATA_ROOT, so it would open the real data ' +
      '(AGENTS.md, Live-account safety). Use tools\\Run-DevBuild.ps1, tools\\Run-Probes.ps1 or a Probe-*.ps1 script, ' +
      'or set MESSAGELINK_DATA_ROOT to a scratch folder in the same command.');
  }
  if (!/ANDROID_SERIAL\s*=/i.test(command)) {
    for (const match of command.matchAll(adbCall)) {
      if (adbNamesDevice(match.groups.rest)) continue;
      found.push('This adb command names no device, so it goes to whatever is attached, possibly a personal phone ' +
        '(AGENTS.md, Layout: android). Name the emulator: adb -s emulator-5554 ... (or -e).');
      break;
    }
  }
  return found;
}

function main(input) {
  let command = '';
  try {
    const event = JSON.parse(input);
    command = String(event?.tool_input?.command ?? '');
  } catch {
    return 0; // Unreadable input is not a reason to block work.
  }
  const found = refusals(command);
  if (found.length === 0) return 0;
  process.stderr.write('Blocked by tools/hooks/guard-command.js: ' + found.join(' ') + '\n');
  return 2;
}

if (require.main === module) {
  let input = '';
  process.stdin.setEncoding('utf8');
  process.stdin.on('data', chunk => { input += chunk; });
  process.stdin.on('end', () => { process.exitCode = main(input); });
} else {
  module.exports = { refusals };
}
