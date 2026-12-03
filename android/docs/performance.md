# Android performance evidence

Every figure here comes from individual debug runs on an Android 17 emulator or on the desktop JVM, never from a real
phone. The figures show where the time went and why the code is shaped the way it is. They are not phone benchmarks,
and runs in different sections are not comparable with each other.

## Startup and photo tiles

Debug APK, a fresh headless Android 17 emulator at 1080 x 2340 and 450 dpi, port 5560. No server was joined and no
account was signed in. Wi-Fi and mobile data were off. Firebase used made-up project settings in the app's no-backup
offer file.

- The `open step=firebase` duration was 104 ms without an offer and 142 ms with the synthetic offer, run synchronously
  in Application.onCreate. With that work deferred, `firebase_dispatch` took 1 ms on the main thread, and restoration
  took 171 ms on its worker. The activity began at 769 ms, before restoration finished at 821 ms. With restoration on
  the activity's path, the activity began at 895 ms and restoration finished at 826 ms. Restoration stays off the
  activity's critical path for that reason. A service started by a push still restores before its superclass starts,
  under the same setup lock as the worker and registration.
- Four tiles in a 675 px photo block are 334 to 335 px wide. Their size steps are 384 px, against 768 px for a single
  photo at that width. Prefetch uses the same tile geometry as layout, and the available bubble width in a narrow pane,
  so it does not first decode every group member at the single-photo step. The JVM checks hold those dimensions.
- A gesture near the top of the inbox could be interrupted when the list followed a new row. The conversation waits
  for the list to be idle before asking it to follow a new row, and the inbox uses the same rule. No deferred follow is
  queued after a gesture.

The emulator and test app were stopped after timing. No baseline or startup profile and no macrobenchmark work was
done here.

## Name matching

On the desktop JVM, the built Android name matcher searched 2,001 synthetic names in a median of 1.046 ms, against
0.042 ms for a plain substring comparison (20 runs after 10 warm-ups). Searching `jose` finds the one accented `José`
row with the matcher, and none with a substring comparison. Lists over 300 names and message matching are kept off
the UI thread.

## Send and the picker

Debug APK on the Android 17 emulator, where the median frame was 30 ms. The app ran against the sample server with
`--send-wait 1500` and `--latency 300`, which delays every round trip by 300 ms. The emulator's own network delay
setting shapes only its emulated radio, not the 10.0.2.2 path, and changed nothing. The timings come from logcat's
`MessageLink` tag:

- `send shown ms=` runs from pressing Send to the row's first frame. It was 160 to 250 ms with the rows drawn on the
  inbox's thread, and 47 to 86 ms with them drawn on the pressing thread (`LiveInbox.Sending`, `InboxStore.drawAhead`).
  The hop to the inbox's thread and back cost 3 to 4 frames. The server's latency and send wait changed neither figure.
- A three-photo Messenger album took 74 ms to one drawn collage, with its uploads and `attachments.sendBatch` after.
- `picked shown ms=` runs from a photo tapped in the picker to its chip by the field. It was 325 to 450 ms with the
  file check (`attachments.filePermission`) first, and 14 to 32 ms with the check made after the chip shows.
- When the picker's Done brought the keyboard back, the keyboard came up, dropped as the picker released the focus, and
  came up again, while frames ran at a fifth of their normal rate. Closing the picker with the keyboard left down moves
  nothing on screen, so the keyboard now stays down.

## Camera and composer

Android 17 debug emulator, sample server with `--latency 300 --send-wait 1500`:

- From opening the camera to its first draw with visible content (`camera shown ms=`) took 6,417 ms cold, then 1,919,
  2,360 and 1,983 ms, a warm median of 1,983 ms. An experiment that created the camera controller after that draw gave
  2,010 ms cold, then 728, 945 and 1,369 ms, a warm median of 945 ms. It was not kept: the close control and the photo
  sheet appeared sooner, but the viewfinder controls appeared later, and viewfinder readiness was not measured. The
  result points to building the camera on the opening frame as the place to look, not to a faster photo.
- This run was slower than the send run above. Graphics statistics reported a 48 ms frame median, 150 ms at P90 and
  78.7% missed deadlines. Two completed Send timings were 441 and 439 ms, while the sample server still waited 1,500 ms
  to accept a send, on top of the 300 ms relay.
- `picked shown ms=` times reading one selected file, before its chip is committed or drawn, and starts after waiting
  for the gallery-read mutex. The full-screen camera also covers the composer until Done, so a chip drawn behind it is
  not yet visible.
