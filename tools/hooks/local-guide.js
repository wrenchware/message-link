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
  const state = path.join(root, "private", "PROJECT_STATE.md");
  const text =
    `local-guide: the maintainer's local guide, ${path.join(root, "AGENTS.local.md")}, follows. Read it with ` +
    `AGENTS.md; where it is more specific, it wins. Before any work, also read ${state}.\n\n${guide.trim()}`;
  console.log(antigravity ? JSON.stringify({ injectSteps: [{ systemMessage: { systemMessage: text } }] }) : text);
}

main();
