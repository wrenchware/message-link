# Native probes

How to run the native probes. They put windows on your screen and move the pointer. `docs/testing.md` says when they
run and what to do with a flaky failure.

The probes live in `src\MessageLink.App\Probes` and compile into Debug builds only; the app's own hooks for them stay
inside `#if DEBUG`. Every Store package build runs `tools\Test-NoProbes.ps1`, which fails a Release build that compiles
a file there or defines a probe's type.

Each probe covers one area:

- history: the conversation view, bubbles, photo and video tiles, the media viewer, the composer and scrolling.
- merged: the conversation list, merged conversations, labels, search and filters, bubble colours and a streaming Hermes reply.
- message: the message window.
- navigation: moving around the app and Settings.

The layout probes run on synthetic services and never reach a
server. The shell, tray and session-end probes run their copy as a client of the solution-built
`MessageLinkServer.exe` on a scratch root, and end that server afterwards. The tray probe runs that root as its own
server, as an installed copy does, so the server's own icon shows after Close Message Link. The probe checks that
icon's menu, and its Quit ends the server.

- Launch a probe exe from PowerShell with `Start-Process ... -PassThru -Wait`, because bash returns at once. Point
  `MESSAGELINK_DATA_ROOT` at a scratch folder so its `app.log` can be read. Results go to `*probe*result*.txt` beside
  the exe. `--photo-transition-probe` never exits on its own: it shows PASS and waits for its window to close.
- Run a new probe part with `-Repeat 3` before relying on it. When a timed check fails, read that step's `PACE` line
  first. Leaked views starving the run are a known cause.

- `tools\Run-Probes.ps1` runs the history, merged and message probes on the solution-built exe, each in a fresh scratch
  data root, and refuses a build older than the source. Frame timing fails while the displays are asleep, so the script
  wakes them with a one-pixel mouse nudge and keeps them on for the run. A probe launched any other way needs the
  screens awake first. The script takes these parameters:
  - `-From` runs one part of the history probe alone. The parts are quote, cold, tall, photo, stale, leak, restore,
    lock, window, history-window, gif, details, private, incoming, pixel, scheduled, short, drag and switch. Only
    `quote` continues past its own part, through every extra case after it.
  - `-From window` covers both kept history around a search result and reopened conversation windows. `restore` runs
    only the reopened windows, and `history-window` only the search-result history.
  - `-From drag` drags the scroll bar thumb with the real mouse, then flicks and taps with injected touch. It moves the
    pointer for about 20 s, and stops if the probe's window is not in front or another window covers it. Every full
    run includes it.
  - `-From switch` is the switch benchmark: 24 switches between merged conversations and single conversations of 50
    rows, each read answered after 150 ms. Each merge has five members, Google Voice twice (texts and calls), with
    reactions, read receipts, replies, photo sets and link previews; one holds 88 rows and takes in 220 of its person's
    Voice call records (225 members), and two hold 1,000 messages per text member. 3,000 other conversations are known. Its `SWITCH` lines give the median and worst reveal time, renders, settling passes, `history_ms`,
    stalls and processor time per open, and the slowest render's `history render` line. Every full run includes it.
  - `-CpuShare` holds the launched probe to that percent of one processor core with a job object's CPU rate cap, as a
    slower PC's processor; the GPU is not slowed. `-CpuShare 10` puts the switch benchmark near a slow laptop's numbers.
  - Startup recovery, reading changes, the composer's switch, collages, badges and the date pill run only in a full
    run. A full run stops at its first failure.
  - `-Only` runs named parts of the merged probe, which the script lists.
  - `-Repeat` runs each probe several times, and `-KeepData` keeps each run's scratch data root.
- The history probe's `PACE` lines give each step's UI heartbeat and garbage collections. A failed timed check beside
  a long gap means the run was starved, not that the list is wrong. `MESSAGELINK_PROBE_COLLECT=1` adds a forced
  collection and a count of live views to each step.
- `tools\Probe-Shell.ps1`, `Probe-Tray.ps1` and `Probe-SessionEnd.ps1` launch the app. They refuse anything but this
  repository's Debug exe, and they use a scratch data root. Run them from Windows PowerShell. They find windows and
  post messages to them only through `tools\ProbeWindow.cs`, which matches by window class and by the launched
  process, and checks again right before each message. The installed app and server register the same tray classes,
  and a click posted to their windows would open the real app.
