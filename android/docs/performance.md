# Android performance evidence

## Startup and photo tiles

Debug APK, a fresh headless Android 17 emulator at 1080 × 2340 / 450 dpi, port 5560. No joined server or accounts;
Wi-Fi and mobile data disabled. Firebase used made-up project settings in the app's no-backup offer file.

- The `open step=firebase` duration was 104 ms without an offer and 142 ms with the synthetic offer, synchronously in
  Application.onCreate. Deferred, `firebase_dispatch` took 1 ms on the main thread; restoration took 171 ms on its
  worker. The activity began at 769 ms, before restoration finished at 821 ms (with restoration on the activity's path:
  activity 895 ms, restoration finished at 826 ms). These are individual debug runs, not phone startup benchmarks. They
  justify keeping restoration off the activity's critical path; they do not measure real Firebase delivery. A
  push-started service still restores before its superclass starts, under the same setup lock as the worker and
  registration.
- Four tiles in a 675 px photo block are 334–335 px wide; their size steps are 384 px, versus 768 px for a single photo
  at that width. Prefetch uses the same tile geometry as layout, and the available bubble width in a narrow pane, so it
  does not first decode every group member at the single-photo step. The JVM checks hold those dimensions.
- A gesture near the inbox's top could be interrupted by the list following a new row. The conversation requires an
  idle list before asking it to follow a new row, and the inbox uses the same requirement. No deferred follow is queued
  after a gesture.

The emulator and test app were stopped after timing. No baseline/startup profile or macrobenchmark work was done here.

## Name matching

Desktop JVM only: the built Android name matcher searched 2,001 synthetic names in a median 1.046 ms versus 0.042 ms for
a plain substring comparison (20 runs after 10 warm-ups). Searching `jose` finds the one accented `José` row with the
matcher, versus zero with a substring comparison. This measures matching work, not drawing, phone latency or server
search. Lists over 300 names and message matching are kept off the UI thread; actual phone search remains unmeasured.

## Send and the picker

Debug APK on the Android 17 emulator (median frame 30 ms there, so these are a slow ceiling, not a phone's), against
the sample server with `--send-wait 1500` and `--latency 300` (every round trip 300 ms late). The emulator's own network
delay setting shapes only its emulated radio, not the 10.0.2.2 path, and changed nothing. Logcat `MessageLink`:

- `send shown ms=` (Send pressed to the row's first frame): 160-250 ms with the rows drawn on the inbox's thread, 47-86
  ms with them drawn on the pressing thread (LiveInbox.Sending, InboxStore.drawAhead). The hop to the inbox's thread and
  back cost 3-4 frames. Unchanged by the server's latency or send wait either way.
- A three-photo Messenger album: 74 ms to one drawn collage, its uploads and attachments.sendBatch after.
- `picked shown ms=` (a photo tapped in the picker to its chip by the field): 325-450 ms with the file check
  (attachments.filePermission) first, 14-32 ms with it asked after the chip shows.
- The picker's Done with the keyboard called back: the keyboard came up, dropped as the picker let go of the focus and
  came up again (frames at a fifth of the speed); closing without it moves nothing.

## Camera and composer

Android 17 debug emulator, sample server `--latency 300 --send-wait 1500`:

- Camera open to its first draw with visible content (`camera shown ms=`): 6,417 ms cold, then 1,919, 2,360 and
  1,983 ms (warm median 1,983). An experiment that created the camera controller after that draw gave 2,010 ms cold,
  then 728, 945 and 1,369 ms (warm median 945). It was not kept: the close control and photo sheet appeared sooner, but
  the viewfinder controls appeared later, and viewfinder readiness was not measured. This supports investigating camera
  construction on the opening frame, not a claim that taking a photo became faster.
- This run was slower than the send run above: graphics statistics reported a 48 ms frame median, 150 ms
  at P90 and 78.7% missed deadlines. Two completed Send timings were 441 and 439 ms, while the sample still waited
  1,500 ms to accept a send, in addition to the 300 ms relay. These are validation under this emulator's load, not a
  comparable before/after measurement of the Send timing above or timings for a real phone.
- `picked shown ms=` times reading one selected file, before its chip is committed or drawn, and starts after waiting
  for the gallery-read mutex. It is not a tap-to-pixel measurement. The full-screen camera also covers the composer
  until Done; a chip drawn behind it is not yet visible. No picker, reaction, read-state or long-thread scrolling
  latency improvement is claimed from this run.
