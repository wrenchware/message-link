# Repository working guide

Message Link is a native Windows 11 app (WinUI 3, .NET 10) for Google Messages, Messenger, Google Voice, Instagram and
Hermes Agent, with a server (`MessageLinkServer.exe` on Windows, the `messages-server` image on Linux), an Android
client and a terminal client (`mlink`). Each messaging service runs in its own Go helper process; Hermes is plain HTTP.

A maintainer may keep personal setup in a gitignored `AGENTS.local.md` beside this file. Read it when it exists (in a
git worktree, the main checkout's copy: the first path `git worktree list` prints); where it is more specific, it wins.

## Server rules

- **There is always a server.** An installed PC runs `MessageLinkServer.exe` beside the app, as the signed-in user,
  with the same page, network door and services as the Linux image. Only the welcome's samples, the development
  previews and the probes run without one, on invented data. Changing servers is a backup restore, then signing in.
- **One backend codebase.** Both servers run `MessageLink.Server`; one conformance suite (the contract harness) proves
  they respond the same.
- **One version number** for app and server; a Linux image is tagged with its version. Compatibility across machines is
  a separate integer protocol version, negotiated on connect.
- **The protocol is language-neutral:** HTTP + JSON, a WebSocket event stream, string enums.
- **Shared state belongs to the server** (merges, labels, read state, drafts, snoozes, saved messages, outbox,
  scheduled sends); per-device state stays on the client (windows, layout, notifications, tray, hotkeys, local cache).
- **The chosen server is the only connection to the services.** No replication between servers; each device keeps a
  local copy of the server's shared state.
- **The real app and a server are never signed in to the same account at once.**

## Names

The product is **Message Link** wherever a person looks (`MessageLink.exe`, `%LOCALAPPDATA%\Message Link`); earlier
names are in `docs/GLOSSARY.md`. Code uses `MessageLink.*`, `messagelink.local/*` and `MESSAGELINK_*`. Names nobody
sees keep "Messages" where saved data or signatures depend on them (the `messages-server` image, the Android package
`com.wrenchware.messages`, the `Messages server private state v1` seal, `messages-join-v1`, `MESSAGES_*`). Nothing
names Beeper or the project's earlier code name.

## Read first

1. GitHub issues, closed as not planned included, before proposing work.
2. `docs/PROVIDERS.md`: what each service allows and how it behaved; the section of the service you touch.
3. `docs/research/`: the evidence behind an area, only the relevant file.
4. Area guides: `docs/development.md`, `docs/android.md`, `docs/release.md`, `docs/probes.md`.
5. `docs/GLOSSARY.md`: words used with one meaning here.

## Layout

- `src/MessageLink.Core` (models, ports), `.Presentation` (view models, mlink's console logic), `.Storage` (SQLite
  state, media cache, the server's `history.db`), `.Protocol` (the wire contract), `.Client` (the replica of the
  server's shared rows and the client composition), `.Backends` (the five backends and helper transport),
  `.Server` and `.Server.Network` (engine, door, page), `.Server.Windows`, `.Server.Linux`, `.Windows` (Windows-only
  platform code), `.App` (the WinUI app), `.Terminal` (`mlink`). Core, Client and Backends use no Windows APIs.
- `helpers/<GoogleMessages|Messenger|GoogleVoice|Instagram>/helper`: the pinned Go helpers (mautrix-gmessages,
  mautrix-meta, mautrix-gvoice); `helpers/Tailnet`: the tailnet door. `third_party`: vendored library copies.
- `android`: the Android client (Kotlin, Compose). Every adb command names its device (`adb -s emulator-5554` or `-e`).
- `tests/MessageLink.ContractTests`: the contract harness. `tools/MessageLink.SampleServer`: a server over made-up
  people, for development only. `tools/MessageLink.WindowsChecks`: checks that need Windows' own APIs.
- `website`: the website, plain HTML published by `.github/workflows/website.yml` (its `README.md`).

## Build and test

Windows 11 x64, the .NET SDK in `global.json`, Go. Helpers and worktrees: `docs/development.md`.

```powershell
powershell -NoProfile -File tools\Stop-MessageLink.ps1         # not Stop-Process; development copies only (-Installed: before an install)
powershell -NoProfile -File helpers\<Name>\Build.ps1             # each helper whose source changed
dotnet build MessageLink.slnx -p:Platform=x64
dotnet run --project tests/MessageLink.ContractTests --no-build                  # full, ~5 min
dotnet run --project tests/MessageLink.ContractTests --no-build -- --only Instagram,Receipt
```

- While working, run the suites the change touches (`--only`). `android/` alone: `android\Build.ps1` and
  `android\Test-Protocol.ps1`. Docs alone: nothing.
- The full harness passes before a push to `main` outside `android/` and before a Windows release; a change to the
  Windows app's look alone needs only its suites. Push inside an `if` on the run's `ALL <n> checks passed` line. A
  failed run never pushes: rerun once, then report. `.githooks/pre-push` refuses a push to `main` with no recorded pass,
  except a push that changes only docs or `android/`.
- Harness runs on one PC take turns (`WAIT` means queued). A check over 5 s fails with `SLOW`: shorten the timer
  property in the check instead of waiting it out.
- Native probes (`docs/probes.md`) open windows. Pick them by the area a change touches, run them once per batch, never
  in a loop. Server, protocol, storage and helper changes run none.
- Keep libraries at upstream's latest, vendored copies and pseudo-version pins included, and say why when one can't
  be. Every project commits `packages.lock.json`; publishing uses locked restore. NuGet audit fails the build.
- Releasing: `docs/release.md`.

## Live-account safety

Message Link talks to real accounts with real people on the other end.

- Look at UI on an isolated dev copy (`tools\Run-DevBuild.ps1`, `-Preview` for sample data). Never start a build
  without `MESSAGELINK_DATA_ROOT`: a plain build opens the real data. For Claude Code, `tools/hooks/guard-command.js`
  refuses that and any adb command naming no device; Codex has no such backstop.
- Opening the app can reopen the last conversation and mark it read, as can a conversation scrolled to the bottom.
- Never send, reply, react, edit, unsend, delete, type into or mark read a real contact's conversation as a test; test
  sends go only to conversations set aside for testing. Typing in an Instagram composer shows the other person you are
  typing. What a test conversation can't exercise is reported as untested.
- `mlink` sends for real; use the sample server. Never pair, register a device, sign into Tailscale or replace a saved
  session as a test. Instagram's New chat sends a first message, and a new group appears to every member at once: never
  as a test, never retried.
- Rate limits are safety, not tuning (`RemoteContactSearch.cs`, `InstagramReadBudget`, the helpers' resume schedules).
  Add no faster retry loop and no new Instagram read without the maintainer's go. Diagnostics use the Instagram
  helper's `--read-only` mode.
- An interrupted send's outcome is unknown: report it, never resend it automatically.
- Hermes test sends go only to a throwaway profile. Backup restore runs only against a scratch `MESSAGELINK_DATA_ROOT`.

## Privacy

- The repository is public: anyone reads its files, history, issues, pull requests and comments, and a pushed secret
  stays exposed after deletion (forks, caches). A maintainer's own setup (names, email, machines, hostnames, addresses,
  paths, accounts, test-thread names, other people's installs) goes only in `AGENTS.local.md` or a gitignored folder.
  The words of a gitignored `private/blocked-words.txt` are refused in commits (`.githooks/private-words`) and, for
  Claude Code, in `gh` commands and issue tools (`tools/hooks/guard-command.js`).
- Never read, print or log credentials, cookies, session files, message bodies, contact details or phone numbers.
  Diagnostics carry counts, states, one-way tags and allowlisted names.
- `%LOCALAPPDATA%\Message Link` is never committed. Messenger's device databases and `<data root>\Tailnet` are
  identities: never copy them or put them in backups.
- Outside `.claude/`, `tools/hooks/` and the Markdown guides, nothing names an AI tool, model or reviewer
  (`.github/scripts/word-check.py`, run in CI and by the harness's `Provenance` suite). Generated images ship without
  C2PA chunks. Commits carry no AI attribution.

## Product and wording

- A polished native interface; WebView2 only for sign-in and the PC's server page. Unknown capability means
  unavailable.
- Every string a person sees reads like Windows' own setup pages: a title saying what the person does, then one or two
  sentences of fact in their terms. No slogans, reassurance or filler. "Learn more" for links; services in the order
  Google Messages, Messenger, Google Voice, Instagram, Hermes; American spelling.
- The in-app guide `src/MessageLink.Presentation/Help/guide.md` (F1) changes with anything a user sees;
  `HelpGuideChecks` fails when a shortcut or an mlink command is missing from it.

## Code design

Agents decide code structure (modules, seams, names, layout, internal types, tests, dependencies) and give a
non-obvious reason in the commit or beside the code. The maintainer decides what a person sees or does, what data is
stored, synced or sent, anything touching a live account or a service's limits, a protocol change an older client
can't accept, and scope, in a `grilling` round. Unsure: the maintainer's.

- **Deep modules** behind small interfaces, tested through them (`codebase-design`). One adapter is a hypothetical
  seam; two make it real.
- **Subtract first.** Remove dead code, one-caller wrappers and stale guards before building on them.
- **One owner per rule.** Name the module that owns each new rule; when the same steps repeat in three places, deepen
  that module first. Two fixes on one rule mean the owning module changes, not another guard.
- **Leftovers are issues**, never a line in a commit.
- **Fix the cause.** A guard is a fix only when the state it handles is legitimate.
- **Model the domain.** Typed models and state machines; parse at the boundaries and trust the types inside.
- **Migrate, then delete.** No compatibility layers; saved data gets a migration.

## Working in this repo

- Sessions may share a checkout: stage files by name, check `git branch --show-current` and `git log origin/main..`
  before committing, and leave others' edits alone. Parallel work goes in its own worktree.
- Before deleting a worktree or folder, unlink its reparse points with `[IO.Directory]::Delete(link, $false)`: removing
  a junction's folder can empty its target.
- Keep each file's line endings. Use UTF-8 for PowerShell text writes.

## Documentation

Write down only what the code can't say: what a service did when observed, measurements, failed approaches, project
decisions and their reasons, safety rules. A fact keeps the version it was seen on, not the day. Every bug, feature and
finding is a GitHub issue, built or closed as not planned with its reason. No `docs/adr/` (`docs/agents/domain.md`).

## Agent skills

- Features and refactors: `.claude/skills/ship-feature/SKILL.md`, then `.claude/skills/build-issue/SKILL.md`. Where
  two installed skills share a name, use mattpocock's (`tdd`, `prototype`); pstack's `blast-radius`, `interrogate` and
  `thermo-nuclear-review` by name.
- Issues: `docs/agents/issue-tracker.md`. Domain docs: `docs/agents/domain.md`.
