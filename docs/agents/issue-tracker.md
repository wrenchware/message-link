# Issue tracker: GitHub

Issues and specs for this repo live as GitHub issues. Use the `gh` CLI for all operations.

## Conventions

- **Create an issue**: `gh issue create --title "..." --body "..."`. Use a heredoc for multi-line bodies.
- **Read an issue**: `gh issue view <number> --json number,title,body,labels,comments`.
- **List issues**: `gh issue list --state open --json number,title,body,labels,comments --jq '[.[] | {number, title, body, labels: [.labels[].name], comments: [.comments[].body]}]'` with appropriate `--label` and `--state` filters.
- **Make an issue a sub-issue of a parent**: `gh issue create --parent <parent> ...`, or `gh issue edit <parent> --add-sub-issue <child>` afterwards (`gh` 2.94+). Older `gh`: `gh api --method POST repos/<owner>/<repo>/issues/<parent>/sub_issues -F sub_issue_id=<child-db-id>` (database id, as in **Blocking** below). Without sub-issues, put `Part of #<parent>` at the top of the child body.
- **Comment on an issue**: `gh issue comment <number> --body "..."`
- **Apply / remove labels**: `gh issue edit <number> --add-label "..."` / `--remove-label "..."`
- **Close**: `gh issue close <number> --comment "..."`

Infer the repo from `git remote -v`; `gh` does this automatically when run inside a clone.

Run `gh` outside the command sandbox: inside it, `gh issue create` hangs with no output until it times out.

Issues are visible on GitHub, so their text follows AGENTS.md's Privacy section: no message bodies, contact names, phone numbers, credentials or test-thread names. Counts, states and allowlisted names only.

## What goes here

Every bug, feature, refactor and review finding is an issue, and each is decided: built (`ready-for-agent`) or closed.
A question for the maintainer is asked at once and the answer builds or closes the issue; nothing is parked as "maybe
later". `deferred` is only for an issue waiting on a named event (a build reaching a server, a release), which its body
names. A rejected idea is an issue closed as not planned (`gh issue close <n> --reason "not planned"`), with its
reason; before proposing work, search closed issues too (`gh issue list --state closed --search "<words>"`). Other
labels: `bug`, `enhancement`, `architecture` (review candidates), `tooling` (the project's own tools) and `upstream`
(a pinned mautrix library behind its upstream, opened and closed by `upstream-watch.yml`).

An `architecture` candidate is picked up when the maintainer names its issue, and the agreed plan is built with
`/build-issue`, the issue as its brief. A review files its candidates the same way, checks each against the code
first, and searches closed issues before proposing.

## Triage labels

Issues are labeled when filed (a category and a state), so `/triage` is an occasional sweep for any that slipped
through. Its roles map to:

| Triage role       | Here                                                                       |
| ----------------- | -------------------------------------------------------------------------- |
| `bug`             | `bug`                                                                      |
| `enhancement`     | `enhancement`                                                              |
| `needs-triage`    | none: an issue with no state label is untriaged                            |
| `needs-info`      | none: a question goes to the reporter or the maintainer at once            |
| `ready-for-agent` | `ready-for-agent`, with an agent brief; built by `/build-issue` on the maintainer's go |
| `ready-for-human` | none: a maintainer decision is asked now, then the issue is built or closed |
| `wontfix`         | closed as not planned, with its reason (no `.out-of-scope/`)                |

## Pull requests as a triage surface

**PRs as a request surface: no.** _(Set to `yes` if this repo treats external PRs as feature requests; `/triage` reads this flag.)_

When set to `yes`, PRs run through the same labels and states as issues, using the `gh pr` equivalents:

- **Read a PR**: `gh pr view <number> --comments` and `gh pr diff <number>` for the diff.
- **List external PRs for triage**: `gh api --paginate 'repos/{owner}/{repo}/pulls?state=open' --jq '.[] | select(.author_association | IN("OWNER","MEMBER","COLLABORATOR") | not) | {number, title, author: .user.login, author_association, labels: [.labels[].name]}'`.
- **Comment / label / close**: `gh pr comment`, `gh pr edit --add-label`/`--remove-label`, `gh pr close`.

GitHub shares one number space across issues and PRs, so a bare `#42` may be either: resolve with `gh pr view 42` and fall back to `gh issue view 42`.

## When a skill says "publish to the issue tracker"

Create a GitHub issue.

## When a skill says "fetch the relevant ticket"

Read it as in **Read an issue** above.

## Wayfinding operations

Used by `/wayfinder`. The **map** is a single issue with **child** issues as tickets.

- **Map**: a single issue labelled `wayfinder:map`, holding the Notes / Decisions-so-far / Fog body. `gh issue create --label wayfinder:map`.
- **Child ticket**: an issue linked to the map as a GitHub sub-issue (see **Make an issue a sub-issue of a parent**). Where sub-issues aren't enabled, add the child to a task list in the map body and put `Part of #<map>` at the top of the child body. Labels: `wayfinder:<type>` (`research`/`prototype`/`grilling`/`task`). Once claimed, the ticket is assigned to the driving dev.
- **Blocking**: GitHub's **native issue dependencies**, the canonical, UI-visible representation. Add an edge with `gh api --method POST repos/<owner>/<repo>/issues/<child>/dependencies/blocked_by -F issue_id=<blocker-db-id>`, where `<blocker-db-id>` is the blocker's numeric **database id** (`gh api repos/<owner>/<repo>/issues/<n> --jq .id`, _not_ the `#number` or `node_id`). GitHub reports `issue_dependencies_summary.blocked_by` (open blockers only, the live gate). Where dependencies aren't available, fall back to a `Blocked by: #<n>, #<n>` line at the top of the child body. A ticket is unblocked when every blocker is closed.
- **Frontier query**: list the map's open children (`gh issue list --state open`, scoped to the map's sub-issues / task list), drop any with an open blocker (`issue_dependencies_summary.blocked_by > 0`, or an open issue in the `Blocked by` line) or an assignee; first in map order wins.
- **Claim**: `gh issue edit <n> --add-assignee @me`, the session's first write.
- **Resolve**: `gh issue comment <n> --body "<answer>"`, then `gh issue close <n>`, then append a context pointer (gist + link) to the map's Decisions-so-far.
