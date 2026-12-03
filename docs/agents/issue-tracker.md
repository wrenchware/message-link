# Issues and labels

This repository tracks its work in GitHub issues, and uses the `gh` CLI for them. Run inside a clone, `gh` finds the
repository from `git remote -v`. Run `gh` outside any command sandbox: inside one, `gh issue create` hangs without
output until it times out.

## What an issue is for

Every bug, feature, refactor and review finding is an issue, and each one gets a decision: it is built or it is closed.
Nothing waits as "maybe later". An idea that is turned down is closed as not planned, with the reason in a comment:

```powershell
gh issue close <n> --reason "not planned" --comment "<reason>"
```

Before proposing work, search the closed issues too:

```powershell
gh issue list --state closed --search "<words>"
```

Issues are public, so their text follows the Privacy section of `AGENTS.md`. An issue never carries message bodies,
contact names, phone numbers, credentials or the names of test conversations. Use counts, states and allowlisted
names instead.

## Labels

An issue gets its labels when it is filed: a category and a state. Nothing is filed unlabeled and sorted later, so the
repository has no triage labels. An issue that is turned down is closed as not planned rather than labeled `wontfix`.

| Label             | Meaning                                                                                       |
| ----------------- | --------------------------------------------------------------------------------------------- |
| `bug`             | Something doesn't work as it should.                                                          |
| `enhancement`     | A new feature or a change to one.                                                             |
| `architecture`    | A refactor, or a proposal to move a rule into the module that should own it.                  |
| `tooling`         | The project's own tools.                                                                      |
| `ready-for-agent` | Agreed, with a brief, and built once the maintainer approves.                                 |
| `deferred`        | Waiting on a named event, such as a build reaching a server or a release. The body names it.  |
| `upstream`        | A pinned helper library has new upstream commits. `upstream-watch.yml` files and closes these. |
| `go-watch`        | A new Go release or a govulncheck finding the helpers reach. `go-watch.yml` files and closes it. |

A `ready-for-agent` issue's brief states the current and the desired behavior, the acceptance criteria and what is out
of scope. An issue that needs a maintainer decision first carries the question in its body. Dependabot's pull
requests carry the labels Dependabot adds itself: `dependencies` and one for each package ecosystem.

An `architecture` issue is picked up when the maintainer names it, and the agreed plan is built with the issue as its
brief (`.claude/skills/build-issue/SKILL.md`). A code review files the problems it finds the same way: it checks each
one against the code first, and searches the closed issues before filing.

Pull requests from outside the project are not treated as feature requests and don't get these labels.

## Commands

```powershell
gh issue create --title "<title>" --label bug --label ready-for-agent --body-file <file>
gh issue view <n> --json number,title,body,labels,comments
gh issue list --state open --label <label> --json number,title,labels
gh issue comment <n> --body "<text>"
gh issue edit <n> --add-label <label> --remove-label <label>
gh issue close <n> --comment "<text>"
```

Work that takes more than about a day is split into sub-issues, each of which can ship alone. Create one with
`gh issue create --parent <parent>`, or attach an existing one with `gh issue edit <parent> --add-sub-issue <child>`
(`gh` 2.94 and later). Without sub-issues, put `Part of #<parent>` at the top of the child's body.

Issues and pull requests share one number sequence, so `#42` may be either. Try `gh pr view 42`, then
`gh issue view 42`.
