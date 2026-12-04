// SessionStart hook (Claude Code, Codex, Antigravity): put the maintainer's gitignored AGENTS.local.md into the session.
// AGENTS.md says to read it, but agents skipped that step, before and after compaction. A hook's output reaches every
// session, worktree threads and resumed sessions included. Worktrees have no copy, so it is read from the main
// checkout, the first path `git worktree list` prints. Prints nothing where the file doesn't exist (a public clone).
// Claude Code and Codex take plain text. `--antigravity` reads the session's cwd from the JSON on stdin (its hooks run
// in their config's folder) and answers with the injectSteps JSON Antigravity expects.
const { execFileSync } = require("child_process");
const fs = require("fs");
const path = require("path");

const antigravity = process.argv.includes("--antigravity");

// Claude Code caps a hook's session-start output at 10,000 characters; past that it saves the output to a file and
// shows only a ~2 KB preview, so the guide is lost. 9,500 leaves room for the console's newline and any wrapping the
// harness adds. Over it, plain text names the file to read instead. Antigravity's injectSteps has no such cap.
const PLAIN_TEXT_LIMIT = 9500;

function sessionDir() {
  if (antigravity) {
    try { return JSON.parse(fs.readFileSync(0, "utf8")).cwd || process.cwd(); } catch { return process.cwd(); }
  }
  return process.env.CLAUDE_PROJECT_DIR || process.cwd();
}

function mainCheckout(dir) {
  try {
    const list = execFileSync("git", ["worktree", "list", "--porcelain"], {
      cwd: dir, encoding: "utf8", timeout: 10000, stdio: ["ignore", "pipe", "pipe"],
    });
    const first = list.split(/\r?\n/).find((line) => line.startsWith("worktree "));
    return first ? path.resolve(first.slice("worktree ".length)) : dir;
  } catch {
    return dir;
  }
}

function main() {
  const root = mainCheckout(sessionDir());
  let guide;
  try { guide = fs.readFileSync(path.join(root, "AGENTS.local.md"), "utf8"); } catch { return; }
  const file = path.join(root, "AGENTS.local.md");
  const state = path.join(root, "private", "PROJECT_STATE.md");
  const text =
    `local-guide: the maintainer's local guide, ${file}, follows; with AGENTS.md, where more specific it wins. ` +
    `Before any work, also read ${state}.\n\n${guide.trim()}`;
  if (antigravity) {
    // No cap here, so the notes the guide says to read always come along: an Antigravity agent that read them by
    // pointer still missed their rules on the first pass.
    const notes = ["working-style.md", "workflows.md"].map((name) => {
      const file = path.join(root, "private", name);
      try { return `\n\n--- ${file} ---\n\n${fs.readFileSync(file, "utf8").trim()}`; } catch { return ""; }
    }).join("");
    console.log(JSON.stringify({ injectSteps: [{ systemMessage: { systemMessage: text + notes } }] }));
  } else if (text.length > PLAIN_TEXT_LIMIT) {
    console.log(
      `local-guide: the maintainer's local guide is too large to load at session start (${text.length} characters ` +
      `with this header; the limit is ${PLAIN_TEXT_LIMIT}). Read ${file} in full now, before anything else, then ` +
      `${state}. Trim the guide so it loads again.`);
  } else {
    console.log(text);
  }
}

main();
