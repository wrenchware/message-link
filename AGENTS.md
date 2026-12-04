# Repository working guide

Message Link is a native Windows 11 app (WinUI 3, .NET 10) for Google Messages, Messenger, Google Voice, Instagram and
Hermes Agent, with a server (`MessageLinkServer.exe` on Windows, the `messages-server` image on Linux), an Android
client and a terminal client (`mlink`). Each messaging service runs in its own Go helper process; Hermes is plain HTTP.

A maintainer may keep personal setup in a gitignored `AGENTS.local.md` beside this file. Read it when it exists. In a
git worktree, read the main checkout's copy, which is the first path `git worktree list` prints. Where it is more
specific than this file, it wins.

## Server rules

- **There is always a server.** An installed PC runs `MessageLinkServer.exe` beside the app, as the signed-in user,
  with the same page, network door and services as the Linux image. Only the welcome's samples, the development
  previews and the probes run without one, on invented data. Changing servers is a backup restore, then signing in.
- **One backend codebase.** Both servers run `MessageLink.Server`; one conformance suite (the contract harness) proves
  they respond the same.
- **One version number** for app and server; a Linux image is tagged with its version. Compatibility across machines is
  a separate integer protocol version, negotiated on connect.
- **The protocol is language-neutral.** It uses HTTP with JSON, a WebSocket event stream and string enums.
- **Shared state belongs to the server.** That covers merges, labels, read state, drafts, snoozes, saved messages, the
  outbox and scheduled sends. Per-device state stays on the client: windows, layout, notifications, tray, hotkeys and
  the local cache.
- **The chosen server is the only connection to the services.** Servers don't replicate to each other, and each device
  keeps a local copy of the server's shared state.
- **The real app and a server are never signed in to the same account at once.**

## Names

The product is **Message Link** wherever a person looks (`MessageLink.exe`, `%LOCALAPPDATA%\Message Link`); earlier
names are in `docs/GLOSSARY.md`. Code uses `MessageLink.*`, `messagelink.local/*` and `MESSAGELINK_*`. Names nobody
sees keep "Messages" where saved data or signatures depend on them (the `messages-server` image, the Android package
`com.wrenchware.messages`, the `Messages server private state v1` seal, `messages-join-v1`, `MESSAGES_*`). Nothing
names Beeper or the project's earlier code name.

## Read first

1. Search the GitHub issues, including those closed as not planned, before proposing work.
2. Read the section of `docs/PROVIDERS.md` for the service you touch. It records what each service allows and how it
   behaved.
3. Read the file in `docs/research/` that covers your area, if there is one. It holds the evidence behind decisions.
4. Read the area guide: `docs/development.md`, `docs/android.md`, `docs/release.md` or `docs/probes.md`.
5. Use the words in `docs/GLOSSARY.md` with the meaning given there.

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

You need Windows 11 x64, the .NET SDK version named in `global.json`, and Go. `docs/development.md` covers the helpers
and worktrees.

```powershell
powershell -NoProfile -File tools\Stop-MessageLink.ps1         # not Stop-Process; development copies only (-Installed: before an install)
powershell -NoProfile -File helpers\<Name>\Build.ps1             # each helper whose source changed
dotnet build MessageLink.slnx -p:Platform=x64
dotnet run --project tests/MessageLink.ContractTests --no-build                  # full, ~5 min
dotnet run --project tests/MessageLink.ContractTests --no-build -- --only Instagram,Receipt
```

- While working, run the suites the change touches (`--only`). A change only under `android/` runs
  `android\Build.ps1` and `android\Test-Protocol.ps1`. A docs-only change runs nothing.
- The full harness passes before a push to `main` that changes anything besides docs, `android/` and `.claude/`, and
  before a Windows release. A change to the Windows app's look alone needs only its own suites. Push from a script that
  checks for the run's `ALL <n> checks passed` line first. A failed run never pushes: rerun it once, then report the
  failure. `.githooks/pre-push` refuses a push to `main` with no recorded pass, unless the push changes only docs,
  `android/` or `.claude/`.
- Harness runs on one PC take turns, and `WAIT` means a run is queued. A check that takes over 5 s fails with `SLOW`:
  shorten the timer property in the check instead of waiting it out.
- Native probes (`docs/probes.md`) open windows. Pick them by the area a change touches and run them once per batch,
  never in a loop. Server, protocol, storage and helper changes run no probes.
- Keep libraries at upstream's latest version, vendored copies and pseudo-version pins included, and say why when one
  can't be. Every project commits `packages.lock.json`, and publishing uses locked restore. NuGet audit findings fail
  the build.
- `docs/release.md` describes releasing.

## Live-account safety

Message Link talks to real accounts with real people on the other end.

- Look at UI on an isolated dev copy (`tools\Run-DevBuild.ps1`, `-Preview` for sample data). Never start a build
  without `MESSAGELINK_DATA_ROOT`, because a plain build opens the real data. The command guard
  (`tools/hooks/guard-command.js`) refuses that, and any adb command that names no device, but only where it runs as
  a hook; elsewhere nothing stops it.
- Opening the app can reopen the last conversation and mark it read, as can a conversation scrolled to the bottom.
- Never send, reply, react, edit, unsend, delete, type into or mark read a real contact's conversation as a test; test
  sends go only to conversations set aside for testing. Typing in an Instagram composer shows the other person you are
  typing. What a test conversation can't exercise is reported as untested.
- `mlink` sends for real; use the sample server. Never pair, register a device, sign into Tailscale or replace a saved
  session as a test. Instagram's New chat sends a first message, and a new group appears to every member at once, so
  neither is ever used as a test or retried.
- Rate limits protect the accounts and are not tuning knobs (`RemoteContactSearch.cs`, `InstagramReadBudget`, the
  helpers' resume schedules). Add no faster retry loop and no new Instagram read without the maintainer's approval.
  Diagnostics use the Instagram helper's `--read-only` mode.
- The outcome of an interrupted send is unknown. Report it, and never resend it automatically.
- Hermes test sends go only to a throwaway profile. Backup restore runs only against a scratch `MESSAGELINK_DATA_ROOT`.

## Privacy

- The repository is public. Anyone can read its files, history, issues, pull requests and comments, and forks and
  caches keep a pushed secret after it is deleted. A maintainer's own names, email, machines, hostnames, addresses,
  paths, accounts, test-thread names and other people's installs go only in `AGENTS.local.md` or a gitignored folder.
  A commit that carries any word listed in the gitignored `private/blocked-words.txt` is refused
  (`.githooks/private-words`), and so are `gh` commands and issue tools run through the command guard
  (`tools/hooks/guard-command.js`).
- Never read, print or log credentials, cookies, session files, message bodies, contact details or phone numbers.
  Diagnostics carry counts, states, one-way tags and allowlisted names.
- `%LOCALAPPDATA%\Message Link` is never committed. Messenger's device databases and `<data root>\Tailnet` are
  identities, so never copy them or put them in backups.

## Product and wording

- The interface is native and polished. WebView2 is used only for sign-in and the PC's server page. A capability the
  app can't confirm counts as unavailable.
- Every string a person sees reads like Windows' own setup pages: a title saying what the person does, then one or two
  sentences of fact in their terms. No slogans, reassurance or filler. Links say "Learn more". Services appear in the
  order Google Messages, Messenger, Google Voice, Instagram, Hermes. Spelling is American.
- The in-app guide `src/MessageLink.Presentation/Help/guide.md` (F1) changes with anything a user sees.
  `HelpGuideChecks` fails when a shortcut or an mlink command is missing from it.

## Code design

Agents decide code structure (modules, seams, names, layout, internal types, tests, dependencies) and give a
non-obvious reason in the commit or beside the code. The maintainer decides what a person sees or does, what data is
stored, synced or sent, anything touching a live account or a service's limits, a protocol change an older client
can't accept, and scope. Ask the maintainer about these in one round of numbered questions, each with a recommended
answer. When it is unclear which side a decision falls on, it is the maintainer's.

- **Deep modules.** Put a lot of behavior behind a small interface and test it through that interface. Add an
  interface when a second implementation exists, not for a single one.
- **Subtract first.** Remove dead code, one-caller wrappers and stale guards before building on them.
- **One owner per rule.** Name the module that owns each new rule. When the same steps repeat in three places, deepen
  that module first. A second fix to the same rule changes the owning module rather than adding another guard.
- **Leftovers are issues.** Work left for later becomes a GitHub issue, never a note in a commit message.
- **Fix the cause.** A guard is a fix only when the state it handles is legitimate.
- **Model the domain.** Use typed models and state machines. Parse input at the boundaries and trust the types
  inside.
- **Migrate, then delete.** A new interface moves every caller and removes the old one in the same change, with no
  compatibility layer. Saved data gets a migration.

## Working in this repo

- Sessions may share a checkout: stage files by name, check `git branch --show-current` and `git log origin/main..`
  before committing, and leave others' edits alone. Parallel work goes in its own worktree.
- A commit message is a subject of at most 72 characters saying what changed for a person, a blank line, then a body
  of a few sentences: why, and the suites that passed. Leave out how the test went red and the internal names a reader
  doesn't need. `.githooks/commit-msg` refuses a longer subject or a body of 1000 characters or more.
- Before deleting a worktree or folder, unlink its reparse points with `[IO.Directory]::Delete(link, $false)`: removing
  a junction's folder can empty its target.
- Keep each file's line endings. Use UTF-8 for PowerShell text writes.

## Documentation

Write down only what the code can't say: what a service did when observed, measurements, failed approaches, project
decisions and their reasons, safety rules. A fact keeps the version it was seen on, not the day. Every bug, feature and
finding is a GitHub issue, built or closed as not planned with its reason. The repository keeps no `docs/adr/`;
`docs/agents/domain.md` explains where decisions go instead.

## Agent skills

- A feature or refactor starts with `.claude/skills/ship-feature/SKILL.md` and is built with
  `.claude/skills/build-issue/SKILL.md`.
- `docs/agents/issue-tracker.md` describes issues and labels, and `docs/agents/domain.md` the domain docs.
