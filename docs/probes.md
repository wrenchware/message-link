# Native probes

How to run the native probes. They put windows on your screen and move the pointer, so run them once for a batch of
changes, picked by the area the changes touch, and never in a loop to chase a flaky failure.

The probes live in `src\MessageLink.App\Probes` and compile into Debug builds only; the app's own hooks for them stay
inside `#if DEBUG`. Every Store package build runs `tools\Test-NoProbes.ps1`, which fails a Release build that compiles
a file there or defines a probe's type.

Areas: **history** (the conversation view, bubbles, photos and video tiles, the media viewer, the composer,
scrolling); **merged** (the conversation list, merged conversations, labels, search, filters); **message**
(the message window); **navigation** (moving around the app and Settings). A change touching none of these runs none:
the layout probes run on synthetic services and never reach a server, and the shell, tray and session-end probes run
their copy as a client of the solution-built `MessageLinkServer.exe` on a scratch root, which they end afterwards. The
tray probe runs that root as its own server, as an installed copy does, so after Close Message Link the server's own
icon shows; its menu is checked and its Quit ends the server.

- Launch a probe exe from PowerShell with `Start-Process ... -PassThru -Wait` (bash returns at once), with
  `MESSAGELINK_DATA_ROOT` on a scratch folder so its `app.log` can be read. Results go to `*probe*result*.txt` beside
  the exe. `--photo-transition-probe` never exits on its own: it shows PASS and waits for its window to close.
- Run a new probe part with `-Repeat 3` before relying on it. A timed failure: read that step's `PACE` line first
  (leaked views starving the run are a known cause).

- `tools\Run-Probes.ps1` runs the history, merged and message probes on the solution-built exe, each in a fresh scratch
  data root, and refuses a build older than the source. It wakes the displays (a one-pixel mouse nudge) and holds them
  on for the run, since frame timing fails with them asleep; a probe launched any other way needs the screens awake first. It takes:
  - `-From`: one part of the history probe alone, despite its name: quote (with every extra case after it), cold, tall,
    photo, stale, leak, restore, lock, window, history-window, gif, details, private, incoming, pixel, scheduled, short, drag.
    `-From window` includes both search-result history and restored conversation windows; `restore` isolates the
    latter, `history-window` the former. `drag` (also in every full run) drags the scroll bar thumb with the real mouse
    and flicks and taps with injected touch, so it moves the pointer for about 20 s and stops if the probe's window is not
    in front or another window covers it. Startup recovery, reading changes and the composer's switch, collages, badges
    and the date pill run only in a full run, which stops at its first failure.
  - `-Only`: named parts of the merged probe, listed in the script.
  - `-Repeat` and `-KeepData`.
- The history probe's `PACE` lines give each step's UI heartbeat and collections: a failed timed check beside a long gap
  is the run starving, not the list. `MESSAGELINK_PROBE_COLLECT=1` adds a forced collection and a count of live views
  per step.
- `tools\Probe-Shell.ps1`, `Probe-Tray.ps1` and `Probe-SessionEnd.ps1` launch the app; they refuse anything but this
  repo's Debug exe and use a scratch data root. Run them from Windows PowerShell. They find and message windows only through
  `tools\ProbeWindow.cs`: by class and by the launched process, checked again right before each message. The installed
  app and server register the same tray classes, and a click posted to their windows would open the real app.
