// SessionStart hook (Claude Code and Codex): put the maintainer's gitignored AGENTS.local.md into the session.
// AGENTS.md says to read it, but agents skipped that step, before and after compaction. A hook's output reaches every
// session, worktree threads and resumed sessions included. Worktrees have no copy, so it is read from the main
// checkout, the first path `git worktree list` prints. Prints nothing where the file doesn't exist (a public clone).
const { execFileSync } = require("child_process");
const fs = require("fs");
const path = require("path");

const dir = process.env.CLAUDE_PROJECT_DIR || process.cwd();

function mainCheckout() {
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
  const root = mainCheckout();
  let guide;
  try { guide = fs.readFileSync(path.join(root, "AGENTS.local.md"), "utf8"); } catch { return; }
  const state = path.join(root, "private", "PROJECT_STATE.md");
  console.log(
    `local-guide: the maintainer's local guide, ${path.join(root, "AGENTS.local.md")}, follows. Read it with ` +
    `AGENTS.md; where it is more specific, it wins. Before any work, also read ${state}.\n\n${guide.trim()}`);
}

main();
