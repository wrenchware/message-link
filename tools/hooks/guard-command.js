// Claude Code PreToolUse hook for the Bash and PowerShell tools and T3's issue and pull request tools (registered in
// .claude/settings.json). It turns three AGENTS.md rules into refusals, because a slip in any reaches real people, a
// personal phone or the public:
//   1. a repo build of Message Link started without MESSAGELINK_DATA_ROOT opens the real data (and can mark chats read);
//   2. an adb command that names no device goes to whichever one is attached, often a personal phone;
//   3. a gh command or issue tool carrying a word from the maintainer's private list publishes it (the repository is
//      public; .githooks/private-words covers commits).
// It reads only the call's own text (and a gh --body-file), so it is a backstop for honest mistakes, not a sandbox: a
// path hidden in a variable set by an earlier call gets through. Exit 2 refuses the call and shows stderr to the agent;
// anything else allows it.
'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { execFileSync } = require('node:child_process');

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

// gh commands that can write to GitHub; their text is public once sent.
// In command position as adbCall's is, a quoted path allowing spaces.
const ghCall = /(?:^|[;\n|(`&]|\$\()\s*(?:(['"])(?:[^'"\n]*[\\/])?gh(?:\.exe)?\1|(?:[^\s'";|&]*[\\/])?gh(?:\.exe)?)\s+(?:issue|pr|api|release|gist|repo)\b/im;
const bodyFile = /--body-file[=\s]+(?:"([^"\n]+)"|'([^'\n]+)'|(\S+))/g;

// The words of <main checkout>/private/blocked-words.txt (format in .githooks/private-words); none when there is none.
function loadPrivateWords(cwd) {
  try {
    const common = execFileSync('git', ['rev-parse', '--path-format=absolute', '--git-common-dir'],
      { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'], timeout: 5000 }).trim();
    return fs.readFileSync(path.join(path.dirname(common), 'private', 'blocked-words.txt'), 'utf8')
      .split(/\r?\n/).map(line => line.trim()).filter(line => line && !line.startsWith('#'));
  } catch {
    return [];
  }
}

// The words are not repeated in the refusal: it lands in the transcript.
function privateWordRefusals(text, words) {
  const lower = text.toLowerCase();
  const count = words.filter(word => lower.includes(word.toLowerCase())).length;
  return count === 0 ? [] : [`This publishes ${count} word(s) from private/blocked-words.txt to the public repository ` +
    '(AGENTS.md, Privacy). Reword it without the maintainer\'s own setup.'];
}

// The text a call would publish: a gh command with any --body-file it names, or an issue or pull request tool's input.
function publishedText(event) {
  const tool = String(event?.tool_name ?? '');
  if (tool.startsWith('mcp__')) return JSON.stringify(event?.tool_input ?? {});
  const command = String(event?.tool_input?.command ?? '');
  if (!ghCall.test(command)) return '';
  let text = command;
  for (const match of command.matchAll(bodyFile)) {
    try { text += '\n' + fs.readFileSync(path.resolve(event?.cwd ?? '.', match[1] ?? match[2] ?? match[3]), 'utf8'); } catch {}
  }
  return text;
}

function main(input) {
  let event;
  try {
    event = JSON.parse(input);
  } catch {
    return 0; // Unreadable input is not a reason to block work.
  }
  const found = String(event?.tool_name ?? '').startsWith('mcp__') ? [] : refusals(String(event?.tool_input?.command ?? ''));
  const text = publishedText(event);
  if (text) found.push(...privateWordRefusals(text, loadPrivateWords(event?.cwd || process.cwd())));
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
  module.exports = { refusals, privateWordRefusals, publishedText };
}
