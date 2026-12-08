---
name: dependency-audit
description: Judge the week's dependency updates with a blind three-reviewer panel, then land what it clears. Use for /dependency-audit, the weekly scheduled audit, or "should we merge the Dependabot pull requests".
---

# Dependency audit

Every library stays at upstream's latest unless a stated reason says otherwise (AGENTS.md "Build and test"). Each week
this audit decides which updates land: one **facts sheet**, three **blind** verdicts on it, then a comparison.
AGENTS.md holds over every step; AGENTS.local.md, when present, says who decides and where builds run.

Steps 1 to 4 are read-only: change no files in the checkout, and merge, close, comment on or push nothing.

## 1. Gather

- Open Dependabot pull requests, earlier weeks' included: `gh pr list --author app/dependabot --state open`.
- The watch issues: `gh issue list --label go-watch` (each Go module's toolchain against Go's newest release, and
  govulncheck, from `.github/workflows/go-watch.yml`) and `gh issue list --label upstream` (the vendored helper
  libraries' upstream commits ahead of their pins, from `upstream-watch.yml`).
- What no watch covers, by hand: go.mau.fi/whatsmeow's pin in `helpers/Messenger/helper/go.mod` (it carries
  Messenger's encrypted chats; upstream tulir/whatsmeow) and `third_party/SMBLibrary` (upstream TalAloni/SMBLibrary):
  upstream commits since the pin.
- The comments in `.github/dependabot.yml`: each ignore and group carries its reason.

## 2. Facts sheet

One Markdown file in the scratchpad, one section per open pull request and per open watch item, each giving:

- what moves, from which version to which, and what it reaches: the Windows app, the server image, the Android app, a
  helper, the tests, or CI only;
- the upstream release notes or commits between the two versions, read and summarized in a few lines, every security
  advisory named;
- `gh pr checks`: the `Checks` workflow's `locked-restore`, `go-modules` and `sdk-pin` jobs fail the mechanical breaks
  (a lock file another project needs, a Go module that no longer builds read-only, an SDK image apart from
  `global.json`); name a red job and its message;
- overlap: other pull requests touching the same files or needing to land together.

Facts only, no verdicts: the reviewers judge them. Done: every open pull request and watch item has a section with its
release notes read.

## 3. Panel

Three reviewers, started together. Each gets the facts sheet's path and this file's "Verdict rules" section, and nothing
from the others (**blind**):

- Claude: the `Agent` tool, model `opus`;
- Codex: T3's `delegate_task`, provider `codex`;
- Neon: T3's `delegate_task`, provider `antigravity`, model `gemini-4-neon`.

Each answers one line per item: the verdict, its confidence (high, medium or low) and one sentence of reason. Done:
three complete answers, or a reviewer reported missing with its error after one retry.

## 4. Report

A table: item, what moves, reaches, Claude, Codex, Neon, **consensus**.

- Three alike: that verdict is the consensus.
- A split: the consensus is the most cautious verdict whose reason names a concrete break or risk in the facts sheet,
  otherwise **owner**. Under the table, one line per split giving each side's reason.

Then two lists:

- **Landing now**: consensus **merge**, every reviewer's confidence high or medium, no major version or prerelease, and
  the change inside `android/` or `tests/` alone. Step 5 lands these in this run.
- **Needs your go**: every other consensus **merge** or **take**, anything reaching the server image first.

Short: the table, the splits, the two lists, each line plain.

## 5. Land

"Landing now", then in the owner's reply turn whatever the owner names, each through AGENTS.md "Build and test":

- In a worktree off `origin/main` (AGENTS.local.md says which), merge each pull request's branch with `--no-ff`, so
  GitHub marks it merged.
- Finish what the pull request left: every lock file the package reaches
  (`dotnet restore MessageLink.slnx --force-evaluate -p:Platform=x64`), and every Go module that builds over another
  through a `replace` (`helpers/Tailnet/pc` over `android/tailnet`).
- The checks the change needs: `android\Build.ps1` and `android\Test-Protocol.ps1` for `android/` alone. Otherwise
  each changed helper's `Build.ps1`, the solution build, `tools\New-ThirdPartyNotices.ps1` (commit the file when it
  changes) and the full harness, pushing only inside an `if` on its `ALL <n> checks passed` line. A push that builds
  the server image: report that run's `image` job; `latest` moves only at a release (`docs/release.md`).
- A watch item taken: a vendored copy records its synced commit in its `NATIVE_MESSAGES_PATCH.md`; a Go toolchain move
  changes every go.mod's `go` line, the Dockerfile's Go stages (tag and digest) and the build PC's toolchain.
- A pull request not landing: close it with its one-line reason. A reason that stays true becomes an `ignore` in
  `dependabot.yml`, so the pull request stops coming back.

Done: each landed item named with its commit, each closed one with its reason.

## Verdict rules

For a pull request, **merge**, **hold** or **close**; for a watch item, **take** or **skip**.

- **merge**: worth having (a security fix, a fix in code this project runs, or staying at latest) and nothing in the
  facts says it breaks.
- **hold**: worth having, but waiting on something named: a second change, a red check the pull request caused, an
  upstream fix. Name what ends the hold.
- **close**: superseded, or wrong for this repository for a reason that stays true. Name the reason.
- **take**: an upstream commit in code the helper builds, unless it conflicts with a patch the copy's
  `NATIVE_MESSAGES_PATCH.md` lists. **Urgent** when it follows a protocol change by Google or Meta (a message format,
  IDs, pairing, a refused request): it reaches users within days.
- **skip**: code the helper doesn't build, or a conflict with a listed patch. Name which.
- Weigh by reach: the server image reaches every server the day `main` builds it; the Windows app at its next release;
  the Android app at its next phone build; tests and CI reach no user.
- Known breaks: the SDK image moves only together with `global.json`; `Microsoft.Extensions.*` and
  `Microsoft.Data.Sqlite` stay on the .NET runtime's release line; SkiaSharp's packages move as one.
