---
name: ship-feature
description: Take a feature, fix or refactor from idea to an agreed GitHub issue, deciding code structure alone and asking the maintainer only about what a person sees, does or risks, then start its build. Use for /ship-feature, "build this" or "ship this".
---

# Ship a feature

This session talks it through, and a fresh session in its own worktree builds it with `build-issue`. The maintainer
appears at the round of questions, the plan gate and the build's report. AGENTS.md (and AGENTS.local.md, when present)
holds over every step here; its "Code design" section is the philosophy each design call follows.

## 1. Frame

- Read the issue and the `docs/PROVIDERS.md` section of any service touched.
- State the goal in one sentence, and done as something checkable (a suite passes, the dev copy shows X, mlink prints Y).
- Sort every open decision into code structure, which the agent decides, or what a person sees, does or risks, which
  the maintainer decides. Where `AGENTS.local.md` is present, it governs. Decide code structure now.
- Name the module that will own each rule the change adds (AGENTS.md "One owner per rule"). Read the code it joins: if
  the same steps are written out by hand in three or more places, the first unit (or sub-issue) deepens that module,
  and the feature goes on top of it.
- For a rule that more than one client shows (Windows, mlink, Android), choose its owner by ARCHITECTURE.md's "Rules
  more than one client shows" and write it in the spec.
- Read ARCHITECTURE.md's recipe for the kind of change, if there is one ("Adding a protocol method"). When the recipe
  is longer than the change should need, name the deepening that would shorten it.

## 2. Ask (the maintainer's decisions only)

Skip this step when there are none, as in a behavior-neutral refactor. Otherwise ask the maintainer about their
decisions alone, in rounds of numbered questions, each with a recommended answer worded so "yes" accepts it. Look facts
up yourself. Don't build until the maintainer confirms nothing is left open. With three decisions or fewer, the last
round's questions and the plan gate's go or no-go are asked together, the issue written first so the gate can link it.

## 3. Spec

Write a GitHub issue (`docs/agents/issue-tracker.md`, its privacy rule included): problem, solution, the maintainer's
decisions as settled, the agent's decisions with one-line reasons, the owning module of each new rule, the test seams,
out of scope. Label it `ready-for-agent` and `bug` or `enhancement` (and `architecture` for a refactor). Work over
about a day splits into sub-issues, each one shippable alone. A small fix with an existing issue adds the decisions to
it as a comment instead.

## 4. Plan gate

Show the maintainer the plan in a few lines (the spec's link, what a person will notice, the risky parts) and ask go or
no-go. A go approves the work up to and including the push. A no-go ends it. A reason that matters later goes into the
issue, which is closed as not planned.

After go, run `build-issue` on the issue, with any answer not yet in it. Done: the build is running and this session's
report links it.
