# Development

Procedures for working on the Windows app, the server, the helpers and `mlink` on your own Windows PC. The Android app
is in `docs/android.md`, the native probes in `docs/probes.md`, and every test layer and the rules for running them in
`docs/testing.md`.

## Development copies

- `tools\Run-DevBuild.ps1` runs an isolated copy of the solution-built app: its own data root, sessions, caches and
  identity. Without `-Preview` it is a client of a server like every copy: its own solution-built `MessageLinkServer.exe`,
  started for its data root and left running when the window closes (`tools\Stop-MessageLink.ps1` stops both), so real
  accounts on a dev copy connect on that server's page. `-Protocol remote` uses a server on the network instead. It has
  no taskbar jump list: Explorer starts a row without its data root, which would open a plain copy on the default folder.
  `-Preview` has no server at all: sample conversations on four made-up accounts and the server's dialogs, with nothing
  that can reach a service; `-ServerState connected|lost` draws it as a client of a server; `-Theme light|dark` starts it
  in that theme, since a preview needs an empty data folder and its theme restart never relaunches. With no accounts it
  opens on Settings, and every service reads "Not connected": anything that needs a real connection is checked on a
  copy with real accounts.
- When another running copy holds `bin\Debug` locked (the solution build fails only on MSB3021 copies), build the app to
  a folder of its own (`dotnet build src\MessageLink.App -p:Platform=x64 -p:OutDir=<folder>\`) and pass
  `-Exe <folder>\MessageLink.exe`. The script fails if the copy exits within 8 seconds, with the log's crash line.
  Two previews share no instance; a second one that seems to vanish has crashed.
- Build through the solution (`dotnet build MessageLink.slnx -p:Platform=x64`) before a dev copy or a probe. That writes
  `src\MessageLink.App\bin\Debug\net10.0-windows10.0.22621.0\win-x64\`; building only the app project writes a
  separate `bin\x64\Debug` copy and leaves the one the scripts run stale. A change to a library alone (Presentation,
  Core) leaves `MessageLink.dll` untouched even in a solution build; `--no-incremental` rewrites it.
- Stop a dev copy before rebuilding: it locks the outputs (MSB3021).
- A `--shell-preview` copy throws on a non-empty data root, so it can't be pre-seeded with `app-preferences.json`, and it
  ignores `--quit` (stop its PID). To test a real close: a fresh data root with `{"KeepRunningInTray":false}`, then
  `CloseMainWindow()`; the log ends `shutdown done reason=close` and the next launch reads `previous_exit=clean`.

### Looking at the dev copy

- UI Automation (`System.Windows.Automation`) invokes controls by name without focus and reads dialog text, enabled
  state and `BoundingRectangle` sizes. A ContentDialog's close button is AutomationId `CloseButton`.
- `PrintWindow` is blank for WinUI. Capture with `CopyFromScreen` on the DWM frame bounds only after checking
  `GetForegroundWindow` belongs to the dev copy (the installed app may be running); `SetForegroundWindow` is refused.
  The DEBUG probes' RenderTargetBitmap images are the other route. Analyze pixels only and delete the frames.
- A launch-window change: check the reveal line's `first_show=True foreground=True` (Windows zooms only on a first show).
- Screen recordings (MP4) without ffmpeg: a scratch .NET app (`net10.0-windows10.0.22621.0`) calling
  `MediaComposition.GetThumbnailAsync(time, w, h, NearestFrame)` once per frame; scan at low resolution, dump 10 to 15
  fps around changes, tile frames into one PNG, and pin t0 to `app.log` by one known event.
- A detail that looks slightly off in a screenshot: a luminance scan (System.Drawing, ink bounds per element) names the
  offset; fix it, measure again on the dev copy, and report both numbers. Segoe Fluent glyphs blur off their 16 px grid.

### The server page

`tools\Start-SampleServer.ps1 -Page` serves it. Embedded previews and headless Edge refuse its certificate: put a scratch
node proxy on plain HTTP in front that signs in once, adds the cookie to every request, rewrites Origin and strips the
CSP and frame headers. `msedge --headless=new --screenshot=<png> --window-size=1000,1000 <url>` takes pictures; for phone
width (headless stops near 500 px) load it in a 390 px iframe. Rarer states: `$env:MESSAGELINK_PAGE_DUMP = <folder>`
and `--only ServerPage,ServerFirstRun` save their HTML.

## Editing files

- Line endings vary per file (`core.autocrlf` false). Count with `tr -cd '\r' < f | wc -c` against `wc -l` (in Git Bash
  `grep -c $'\r'` reports 0 for CRLF). `sed -i` and plain awk rewrite every line as LF even when nothing matches;
  `unix2dos -q` restores. The test is `git diff --stat` showing only the intended lines.
- Scan for stray private-use characters and byte-order marks with
  `LC_ALL=en_US.UTF-8 grep -P '[\x{E000}-\x{F8FF}\x{FEFF}]'`. In C# write such a character as `(char)0xFEFF`.
- `perl -pi` with a code point above 0xFF double-encodes every existing em dash; perl `s|…|…|` breaks on C#'s `||`. Use
  `s{…}{…}`, and check `head -c 60` and `git diff --stat` after any perl edit.
- Git Bash rewrites `rev:path` arguments: `MSYS_NO_PATHCONV=1 git show origin/main:FILE`.
- Never `cmd < f > tmp; cp tmp f`: a failed cmd empties f. Gate the copy on `&& [ -s tmp ]`.

## Worktrees

- Judge whether a branch is merged against `origin/main`, never local `main`.
- Before deleting a worktree, list its reparse points and unlink each one: removing a worktree that held a junction can
  empty the folder the junction pointed to. A worktree with Android outputs fails `git worktree remove` with "Filename
  too long": scan for reparse points, then `rm -rf` it from Git Bash. Run from inside itself, a worktree removal leaves
  the folder, because the shell holds it.

## Diagnosis

An installed Store package keeps its data in `%LOCALAPPDATA%\Packages\<its package family name>\LocalState`; a
development copy keeps it in its `MESSAGELINK_DATA_ROOT`. There: `app.log` (capped at 1 MB, local time),
`Instagram\app.log`, `GoogleVoice\app.log`, `GoogleMessages\sign-in-history.log`, each with a `.previous` copy, and
`move.log`. `ServerLogs` holds the server's Messenger, Instagram and Voice helper logs (UTC), copied each minute only
while the app runs. Crash dumps of `MessageLink.exe` are in `%LOCALAPPDATA%\CrashDumps`. Every feature writes
fixed-format lines (counts, states, one-way tags): grep the code for a line's text to find what writes it. First look
per symptom:

- **A row stuck unread:** mlink's `/thread raw <name>`, then `merged read targets=` and `tray menu opened unread=` in
  `app.log`. A Messenger chat id's helper log tag: `printf 'messenger-helper:<id>' | sha256sum | cut -c1-6`.
- **No notifications:** Windows' `Microsoft-Windows-PushNotification-Platform/Operational` log for the app (2416/3153
  mean delivered); none means the app never posted: `notifications register failed` in `app.log`.
- **Google sign-in dropping:** `GoogleMessages\sign-in-history.log`; healthy is `browser early=adopt outcome=adopted`
  about every 110 minutes (Google refuses these sign-ins after 2 hours).
- **Messenger slow to load:** `messenger-helper.log` and `messenger.log` timestamp the path (`login applied first page
  in`, `connected in`, `history chat=... stale=`); `stale=true` shows the "Updating conversation" pill.
- **Memory:** the `memory` line in `app.log`, then `dotnet-gcdump` (`docs/research/responsiveness-evidence.md`).
- **No read receipts:** `private-reading source=` in the app section, `private_reading=` on the server's client-state
  lines. A fresh server space has no rows and reads as private for every service.
- **`LayoutCycleException`:** something changes layout inside a layout pass (`LayoutUpdated`/`SizeChanged` handlers, a
  measure feeding itself). Debug builds trace the looping elements to debug output (App.xaml.cs).
- **Phone:** its diary (Settings, About, Share diagnostic log), lined up with ServerLogs by UTC before guessing.

## Sample server

`tools\MessageLink.SampleServer` (`messages-sample-server`) is the real network door over made-up people on four
made-up accounts. `tools\Start-SampleServer.ps1` runs it on 127.0.0.1:8790 (the emulator's 10.0.2.2:8790).

- `-Page` draws the server page as the server's owner sees it (password `sample-server`, scratch folder
  `%TEMP%\messages-sample-page`).
- `-Latency <ms>` and `-SendWait <ms>` put a relay in front that delays every round trip, and make each send wait as a
  Messenger upload does.
- Its pushes go to `pushes/` in its folder instead of Firebase. A debug Android build takes one with
  `adb -s emulator-5554 shell am broadcast -a com.natvlabs.messagelink.DEBUG_PUSH -n com.natvlabs.messagelink.dev/com.natvlabs.messagelink.push.DebugPushReceiver --es p <the file's text>`.
- It runs from the project's `bin\Debug`, which a solution build writes, so a running copy blocks later builds. Copy
  `tools\MessageLink.SampleServer\bin\Debug\net10.0` to a scratch folder and run that exe with
  `--port 8790 --data <scratch>` instead.

## mlink

Run a development copy only with `MLINK_HOME` and `MESSAGELINK_DATA_ROOT` set to scratch folders, against the sample
server: `mlink join "127.0.0.1:<port> <fingerprint> <code>"` with the fingerprint and pairing code the sample server
prints. With no arguments mlink reaches this machine's own server; a development `MessageLinkServer.exe` under a
scratch `MESSAGELINK_DATA_ROOT` gives it one (`via=pipe outcome=attached` in `mlink.log`; stop it with `--quit` under
the same root).

To drive mlink's full screen with no window, a scratch C# program over ConPTY (`CreatePseudoConsole`, returning an
HRESULT; the child needs `STARTF_USESTDHANDLES` with null handles) feeds keys one at a time about 60 ms apart (a
multi-key write is a paste, where Enter never submits) and records the VT output. Copy mlink and the sample server to a
scratch folder first, or they lock the build. Redirected stdin runs mlink in plain line mode.

## Helpers

- Each `helpers\<Service>\Build.ps1` uses `.local\toolchains\go\bin\go.exe` when present, otherwise Go from `PATH`,
  and writes the stamp the publish checks (`installer\Publish-App.ps1`).
- Every Go build script gets Go and its caches from `tools\GoToolchain.ps1`, which finds the main checkout's `.local`
  through git's common directory. A worktree builds with the same toolchain and caches as the main checkout, with no
  junction to `.local`.
- Adding a Go module: a plain `go get` pulls whatever its latest version requires and can upgrade `x/sys` or `x/text`.
  Read each candidate version's `go.mod` and pick the newest that needs nothing newer than the helper has. Never run
  `go mod tidy` on the Messenger helper (its module file is untidy on purpose; tidy moves a dozen modules): add the
  require line by hand, or `go get .`. Then `go mod verify`, `go test`, and the helper's `Build.ps1`. The server image
  builds the helpers with `GOOS=linux CGO_ENABLED=0 GOFLAGS=-mod=readonly`, so cross-build that way too.
- Moving an upstream pin: clone upstream with `core.autocrlf false`, `diff -r --strip-trailing-cr` the vendored copy
  against the old pin to recover our patch, replace the copy from `git archive <new>` and reapply it with `patch`, bump
  the go.mod require and its `imroc/req => beeper/req` replace to upstream's. Then the Linux cross-build, `go vet ./...`,
  the hello `library` strings and `THIRD_PARTY_NOTICES.md`.
- `go mod verify` "dir has been modified": restore only the missing file from the module's zip in
  `pkg\mod\cache\download\...\@v\<v>.zip`.
- Bumping Tailscale in `android/tailnet` (`Build-Tailnet.ps1` builds offline): for "missing module", run the same
  `gomobile bind` once with `GOPROXY` unset and the same `GOPATH`/`GOCACHE`. Never `go mod download all` (it rewrites go.sum).
- Instagram's helper is offline unless started with `--read-only` (reads only, cannot mutate) or `--app` (what the
  application runs).
- A helper that stops after it had connected is resumed from its saved session: Instagram up to 3 times per 2 minutes
  of uptime and never after an account check, Messenger on a socket that failed for good, each Voice account on a
  paced schedule. These are the connections a launch already makes.
- `helpers\Tailnet\Build.ps1` builds the server's tailnet door (`messages-tailnet`, shipped beside
  `MessageLinkServer.exe`, run in the images with `MESSAGES_TAILNET=1`) and the PC's `tailnet-helper.exe`, a thin
  program over `android/tailnet`. `Build-Linux.ps1` tests the Linux door. The PC's tailnet state is a device identity:
  never copy it or put it in a backup.

## Read-only Messenger tools

Both reuse the saved session, refuse mutations and encrypted-device APIs, and never replace the session file. Close
Message Link, Message Link Server and its Messenger helper first.

- `dotnet run --project helpers\Messenger\MessageLink.Messenger.Diagnostics -- --history <helper exe> [seconds]`:
  history counts and sanitized diagnostics, without sending or marking read.
- `... -- --media-check <helper exe> <six-character media tag>`: downloads one ordinary attachment and reports byte
  counts only.

## Troubleshooting

Each entry is titled by the text the tool prints.

### `Refusing to run the development copy on the installed app's data`

`tools\Run-DevBuild.ps1` was given a data folder inside `%LOCALAPPDATA%\Message Link` or `%LOCALAPPDATA%\Packages`,
where the installed app keeps its data. Leave out `-DataRoot`, or give it a folder outside both.

### `Start this development build with tools\Run-DevBuild.ps1.`

A Debug `MessageLink.exe` was started with `MESSAGELINK_DATA_ROOT` unset or empty, so it would open the default data
folder. Windows starts it that way from its taskbar button (the program's name in the jump list, a middle click,
Shift+click), Explorer and shortcuts. It starts nothing and changes nothing. Start it with `tools\Run-DevBuild.ps1`, or
set `MESSAGELINK_DATA_ROOT` to a scratch folder. A native probe picks a scratch folder of its own.

### `Sample previews require a fresh empty data folder.`

`tools\Run-DevBuild.ps1 -Preview` was given a `-DataRoot` that already holds files. Leave out `-DataRoot` and the
script makes a new folder under `%TEMP%`, or give it an empty one.

### `Build the solution first; ... was not found.`

`tools\Run-DevBuild.ps1` or `tools\Run-Probes.ps1` found no Debug `MessageLink.exe` or `MessageLinkServer.exe`. Run
`dotnet build MessageLink.slnx -p:Platform=x64`.

### `The Debug build is older than ...; run dotnet build MessageLink.slnx -p:Platform=x64 first.`

`tools\Run-Probes.ps1` found a source file newer than the built `MessageLink.dll`. Probes on an old build pass while
skipping newer checks. Rebuild, with `--no-incremental` if the message comes back.

### `error MSB3027`

The build could not copy into a `bin` folder that a running harness or a development copy holds open. Don't stop the
harness. Build to a scratch folder with `-p:OutDir=<folder>\` and run `--only` from there, or start a copy built there
with `tools\Run-DevBuild.ps1 -Exe`.

### `SLOW <seconds> s up to: <check>`

A harness check took over 5 seconds, which fails the run. Shorten the timer property the check waits on instead of
waiting it out.
