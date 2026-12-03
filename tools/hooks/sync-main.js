// SessionStart hook: keep the main checkout's `main` level with GitHub.
// Worktree threads push straight to origin/main, so the shared checkout's `main` falls behind and a session reading
// its files plans from stale docs and can redo work already on GitHub. This fetches,
// fast-forwards when that is safe (on `main`, no tracked changes, nothing unpushed), and otherwise tells the session
// how far off it is. It never merges, rebases or touches a working tree with edits in it.
const { execFileSync } = require("child_process");

const dir = process.env.CLAUDE_PROJECT_DIR || process.cwd();
const git = (...args) =>
  execFileSync("git", args, { cwd: dir, encoding: "utf8", timeout: 15000, stdio: ["ignore", "pipe", "pipe"] }).trim();

function main() {
  let branch;
  try { branch = git("rev-parse", "--abbrev-ref", "HEAD"); } catch { return; }
  if (branch !== "main") return; // a worktree thread's own branch starts from origin/main already

  try { git("fetch", "--quiet", "origin", "main"); }
  catch { console.log("sync-main: couldn't fetch origin; local main may be behind GitHub. Compare with origin/main."); return; }

  const [ahead, behind] = git("rev-list", "--left-right", "--count", "main...origin/main").split(/\s+/).map(Number);
  if (behind === 0) return;

  const dirty = git("status", "--porcelain", "--untracked-files=no") !== "";
  if (ahead === 0 && !dirty) {
    try {
      git("merge", "--ff-only", "--quiet", "origin/main");
      console.log(`sync-main: fast-forwarded main ${behind} commit(s) to origin/main.`);
      return;
    } catch { /* an untracked file in the way: fall through to the warning */ }
  }

  const why = [ahead ? `${ahead} unpushed commit(s)` : "", dirty ? "uncommitted changes" : ""].filter(Boolean).join(" and ");
  console.log(
    `sync-main: local main is ${behind} commit(s) behind origin/main and was left as is (${why || "fast-forward refused"}). ` +
    "Read current repo docs from origin/main (git show origin/main:<file>) and search GitHub issues, not the stale files.");
}

main();
