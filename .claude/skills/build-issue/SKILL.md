---
name: build-issue
description: Build, review, push and report one agreed GitHub issue, on its own branch in its own worktree. Use for /build-issue <n>, or a `ready-for-agent` issue the maintainer said go to.
---

# Build an issue

The issue is the contract: its body, and an agent brief or the maintainer's decisions in its comments. Starting this
skill is the maintainer's go through the push (a `ship-feature` plan gate, or a triaged issue the maintainer named):
from here it runs to the report without asking, inside "Stop and ask" below. AGENTS.md holds over every step (and
AGENTS.local.md, when present, says where builds run, who reviews and how to report); its "Code design" section is the
philosophy each design call follows.

It builds in its own git worktree off `origin/main`, never in a checkout other sessions share. Only a small fix in a
session that is still nearly empty builds where it is.

## 1. Read

The issue and all its comments, and the `docs/PROVIDERS.md` section of any service touched. Name the module that owns
each rule the change adds (AGENTS.md "One owner per rule"). Done: every acceptance criterion in the brief has a check
or a live step that will show it.

## 2. Build

- Subtract first (before or in the same change as what replaces it), then build in units that each end in their
  suites passing (`--only`, always with `Provenance`, which catches a tool's name in a comment). Test first (`tdd`)
  where a cheap seam exists; test through the interface, not the internals. Prove each new check fails with its fix
  taken out, then put the fix back.
- An existing check that pinned the old behavior is rewritten in the same change. If what it pinned is something a
  person sees, does or risks, the change is the maintainer's (one grilling round); otherwise say why in the commit.
- Before changing the server, protocol, storage, outbox or anything that sends: `blast-radius` on the change. A
  contested design call between two shapes: `interrogate`, or prototype both and keep the simpler.
- User-visible change: update `guide.md`, follow "Product and wording", and say what it does to a window (probes).

## 3. Review

One independent review (a different agent or model from the builder), briefed with the goal, the diff range and the
risks you see, never your conclusions. Every review brief also asks: does this change add another copy of steps or a
rule that already exists elsewhere? Verify each finding against the code; fix the real ones and note why each other
one doesn't hold. When two findings or fixes land on the same rule, the fix is the module that owns it, not another
guard: in this change if the rule is this change's, otherwise an `architecture` issue. Two review rounds at most; a
finding still standing after the second goes to the maintainer with its evidence. A second round is skipped when every
fix is small and has a check proven to fail without it. The same holds for fixes made after the reviews (a probe's):
small and proven, they need no review; anything larger gets one round on its own diff.

A real finding older than the change is not fixed in it. It goes in a new issue, linked in a comment on this one, filed
ready to pick up so it never needs triage: `bug` or `enhancement` and `ready-for-agent`, with an agent brief (current
and desired behavior, acceptance criteria, out of scope). One that needs a maintainer decision first carries the
question in its body and is asked in the report (step 5). `deferred` only for one waiting on a named event, which the
body names.

A fix's comment says why, never which review or reviewer found it: no tool or model name in code (AGENTS.md
"Privacy").

## 4. Ship

- In this order: probes per AGENTS.md (a probe fix changes the tree, so they go before the checks); rebase onto
  `origin/main`; outside `android/`, rebuild `MessageLink.slnx` (a rebase leaves the binaries older than their source,
  which the harness fails); then the checks AGENTS.md "Build and test" names for this change (docs alone: none;
  `android/` alone: its two scripts; the Windows app's look alone: its suites; else the full harness, in the
  background).
- Push only after they pass, a full harness's push inside the `if` on its `ALL <n> checks passed` line. A failure:
  rerun once, then stop and report. If `origin/main` moved again before the push: a move only in `android/` or docs
  needs nothing (the push hook accepts it); any other move means rebase, rebuild and the harness again.
- Close the issue (and any the brief covers) with the commit.
- Anything the change left out of a concept it touched (another platform's copy, a field left loose) is filed as a
  `ready-for-agent` issue with its category, or as the maintainer's question (step 3), before the report.

## 5. Report

Concise. Open with the parts of the product the change reaches, each one that applies: Windows app, Windows server,
Linux server (image), Android, mlink, helpers (which service), server page, website, docs only. Judge by what each part
runs, not by folder: a change in a shared library (`MessageLink.Server`, `Protocol`, `Client`, `Backends`) reaches
every part that ships it. Then what changed for a person, the notable decisions, what's untested, each issue filed
(link and labels; one waiting on a maintainer decision asks that question here, with a recommended answer), and what's
uncommitted.

## Stop and ask

Only for: a decision found mid-build that is the maintainer's (one grilling round, then continue), a live-account
action, a second failed harness run, or a review finding standing after round two.
