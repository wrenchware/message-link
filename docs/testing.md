# How Message Link is tested

Every layer that checks Message Link, what each one catches and leaves out, and the rules for running them. The
figures were measured on 0.1.514.

- **Contract harness** (`tests/MessageLink.ContractTests`): 3837 checks in 367 suites, about 95 s in parallel shards
  and about 7 min with `--serial`. It holds the server engine both servers run, the protocol over three transports,
  the Windows app's logic and `mlink`.
- **`--only` runs**: the suites and checks whose names hold a word, for working on one area. They never count as a
  full run.
- **Windows checks** (`tools/MessageLink.WindowsChecks`): checks of app code that needs Windows' own APIs.
- **Native probes** (`src/MessageLink.App/Probes`, Debug builds only): history, merged, message and navigation on
  synthetic services, plus the shell, tray and session-end scripts. They open windows.
- **Android** (`android\Build.ps1`, `android\Test-Protocol.ps1`): 764 JVM tests in 102 files, run against the sample
  server and the harness's shared fixtures.
- **Sample server** (`tools/MessageLink.SampleServer`): the real network door over made-up people on four made-up
  accounts. A fixture for the Android tests, `mlink` and the server page, not a suite of its own.
- **Go helper tests**: 766 test functions (Messenger 423, Google Messages 150, Instagram 105, Google Voice 59,
  the tailnet door and PC node 29), run by each helper's `Build.ps1`.
- **Hooks** (`.githooks`): pre-commit and commit-msg refuse dashes, private words and malformed messages; pre-push
  refuses a push to `main` without a harness pass for its tree.
- **Continuous integration** (`.github/workflows`): a word check, locked restore, read-only Go module builds and the SDK
  pin on every push and pull request; the server image workflow runs the install and Hermes self-tests.

## Contract harness

**What it catches.** Both servers run `MessageLink.Server`, so the harness checks one engine for both. The protocol
suites run three times: in process, over a real named pipe and over TCP+TLS, each its own catalogue entry, so a
transport difference fails a named suite. A suite that needs a server builds it with `HarnessServer`, which assembles
it through `ProtocolServer.Compose` as both servers do; a suite that checks the dispatcher alone keeps a bare one and
says why beside it. `LinuxServerChecks` links the Linux server's composition, keys and refusals
and runs them on Windows. The `protocol-wire-<n>.json` fixtures hold the wire as a peer outside .NET sees it, one per
protocol version, so a change to a method, event or row shape fails against the version it breaks. Shared fixtures in
`Fixtures/` (account health, the phone's shared rows, a sealed push) are read by the phone's tests too, so the PC and
the phone are held to the same cases.

**How to run it.** The commands are in AGENTS.md, "Build and test".

- A run splits `SuiteCatalogue.cs` into shard processes, about a third of the cores (`--shards <n>` sets it), each
  with its own `%TEMP%` and data root, by the times in the catalogue. A new suite goes in that catalogue, never inside another
  suite: a run fails on a `*Checks` type that is neither listed nor marked `NotASuite`.
- `--serial` runs everything in one process, for an ordering or load problem. Both modes count the same checks and
  print a `SUITE` line per suite. Refresh the catalogue's times from a `--serial --times` run when the shares drift
  apart.
- A full run ends `ALL <n> checks passed` and records a pass for its tree, which the pre-push hook reads.
- A run holds the PC's harness lock and locks the harness's bin. `dotnet build` then fails MSB3027 and `--no-build`
  runs the old binaries. Leave the run going, build to a scratch `-p:OutDir=` and run `--only` there. Suites that
  look for the repository root fail there.
- Trust a log as a gate only when the test dll is newer than the last commit. The run's first line says when the
  harness was built.
- `Select-String` ignores case, and PASS lines contain "failed", so gate with `-CaseSensitive`.
- Run it alone. Timed waits fail beside a publish or another harness run.

**What it leaves out.** No check reaches a real service or account. Real people are on the other end, and a test send
can't be taken back. Helpers are fakes (`FakeHelper.cs`, `FakeChromium.cs`). The Linux server program itself isn't
started, because the harness runs on Windows; it is smoke-tested under WSL. Windows-only APIs are left to the Windows
checks and the windows themselves to the probes. A few modes run by hand only, never in a run: `--chromium-smoke` and
`--chromium-signin-smoke` against a real Chromium and local pages, `--smb-fixture`, and `--hermes-live` against a
throwaway Hermes test profile named in `MESSAGES_HERMES_LIVE_*`.

## `--only` runs

**What it catches.** The suites and top-level checks whose name holds one of the words, case ignored
(`--only Instagram,Receipt`). `StandaloneChecks` always runs, and its checks match by their own names.

**How to run it.** `dotnet run --project tests/MessageLink.ContractTests --no-build -- --only <words>`. It ends
`ONLY <n> checks passed in <matched>` and fails when nothing matched. `tools\Release.ps1 -Suites` runs the same for a
release that changes only the Windows app's look.

**What it leaves out.** Everything else. It records no pass for the pre-push hook, except through `Release.ps1 -Suites`.

## Windows checks

**What it catches.** App code the harness can't compile because it needs Windows' own APIs: user-bound state
protection, the pasted-photo encoder, the protected notification records, and the count of helpers left running from
the install folder.

**How to run it.** `dotnet run --project tools\MessageLink.WindowsChecks`, after changing one of those. It leaves its
scratch records under `.local\notification-store-check` in the folder it is run from.

**What it leaves out.** Real data. It uses synthetic data and never reads the clipboard or the app's data folder.

## Native probes

**What it catches.** What only a running window shows: layout, scrolling, frame timing, focus, the tray and the
session's end. `docs/probes.md` lists each probe's area and how to run it.

**How to run it.** `tools\Run-Probes.ps1` for history, merged and message; `tools\Probe-Shell.ps1`, `Probe-Tray.ps1`
and `Probe-SessionEnd.ps1` for the rest.

- Probes on a stale build pass quietly and skip newer sections, so check `MessageLink.dll`'s time, not the exe's.
  `Run-Probes.ps1` and `Release.ps1` refuse an old build. Rebuild with `--no-incremental`.
- Failures that move between runs usually mean someone is using the PC (`app.log` shows activity).
- The merged probe registers its own synthetic avatar and attachment services. Light-theme oddities where code reads
  `Application.Current.Resources` are probe artifacts.

**What it leaves out.** Servers and accounts. The layout probes run on synthetic services, and the shell, tray and
session-end probes on a scratch server. Release builds compile no probe (`tools\Test-NoProbes.ps1`).

## Android

**What it catches.** The phone's protocol client against a real sample server on the PC's JVM, and the phone's own
reading of the harness's fixtures (account health, shared rows, saved messages, a sealed push).

**How to run it.** `android\Build.ps1`, then `android\Test-Protocol.ps1`. `-WriteFixture` rewrites the shared-rows
fixture after a deliberate change. `docs/android.md` covers the tools and the emulator.

**What it leaves out.** The Tailscale node's native half, which a JVM can't load, and loopback. Loopback is `::1` on
Android and 127.0.0.1 on the JVM, so a JVM pass proves nothing about it. Screens are reviewed on the emulator by hand.

## Sample server

**What it catches.** Nothing by itself. It gives the Android tests, `mlink`, the server page and a development copy a
real server to talk to with nothing real behind it. `docs/development.md`, "Sample server", covers running it.

**What it leaves out.** Every service. Its accounts and people are made up, and its pushes go to a folder instead of
Firebase.

## Go helper tests

**What it catches.** Each helper's own logic and the patches on the upstream libraries. Messenger's and Google
Messages' builds also test the upstream package they patch.

**How to run it.** `helpers\<Name>\Build.ps1` runs `go test` before it builds and stops when a test fails.
`Build-Linux.ps1` compiles the Linux tests without running them. Run `go test ./...` under WSL for those.

**What it leaves out.** The services themselves. Instagram diagnostics use the helper's `--read-only` mode.

## Hooks and continuous integration

**What it catches.** `commit-msg` refuses a subject over 72 characters, a body of 1000 characters or more, an em or en
dash, and a word from the maintainer's private list. `pre-commit` refuses those words in staged files and dashes in
added Markdown lines. `pre-push` refuses a push to `main` whose tree has no recorded harness pass. A push that
changes only Markdown outside `src/` and `tests/`, files under `android/`, the coding agent's settings, the hooks
themselves, or GitHub metadata no build reads (issue forms, `FUNDING.yml`, `CODEOWNERS`) needs none. Workflows and
`website/` stay gated.
Turn the hooks on once per clone with `git config core.hooksPath .githooks`.

**What it leaves out.** Merges on GitHub run no local hook, and `--no-verify` skips them. The harness needs Windows,
so continuous integration doesn't run it.

## Policy

- **Which change runs what.** A docs-only change runs nothing. A change only under `android/` runs `android\Build.ps1`
  and `android\Test-Protocol.ps1`. A helper change runs that helper's `Build.ps1`. Everything else runs the `--only`
  suites it touches while working. A window change also runs the probes for its area, once per batch; server,
  protocol, storage and helper changes run no probes.
- **When the full harness runs.** Before merging code changes into `main` and before a Windows release. A change to the
  Windows app's look alone needs only its own suites (`Release.ps1 -Suites`).
- **A bug fix starts with a failing test.** Write the check that goes red on the bug, then fix it.
- **Checks drive a module through its interface.** A check asserts what a caller or a person sees, never the text of
  the source. Repository-wide rules (names, private words, dashes, provenance) are the one exception. A change that
  keeps behavior and still fails a check shows the check is wrong: rewrite it through the interface in the same change.
  The harness's fakes (`FakeHelper`, `IHelperLauncher`, the sample providers) are the seams to drive. A window's
  behavior is checked by its view model or a native probe.
- **One fake per port.** A port's plain fakes (a token store, the protectors, in-memory state, an idle or queued feed,
  the dispatchers, a listed reader, a refusing sender) are defined once, in the harness's `Fakes/`, and every suite
  uses those. A fake that records or scripts behavior for one suite stays in that suite. The repository's root is
  `RepositoryRoot()`.
- **SLOW at 5 s.** A check that takes over 5 s fails the run with `SLOW`. Set the timer the check waits on short
  (`Quick.cs`, or the timer's property in the check) instead of raising the budget.
- **Flaky checks.** Timed harness checks can fail under heavy load, which is why a run stays alone. Probes fail with
  the displays asleep, the mouse moving, over Remote Desktop, or behind other windows. Continue past a known probe
  flake with `-KnownProbeFailure`, which matches the FAIL line's text or the part's name, and report it. Run a probe
  once per batch, and keep a failed run's output instead of rerunning it.
- **No live-account tests.** AGENTS.md, "Live-account safety", is the rule. A case only a real account shows is
  reported as untested.
