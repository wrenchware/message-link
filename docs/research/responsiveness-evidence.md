# Responsiveness evidence and optimization boundaries

## Typing lag was the frame not coming (0.1.180)

A keystroke changes the composer's text and the interface thread handles it in well under a millisecond, but what a
person sees is the frame carrying that change, and the frame was not reliably coming. Characters then arrive at
whatever rate frames happen to be produced, which reads as latency and, on key repeat, as text moving in steps.

The proof was a repeated A/B test with the diagnostic switch that measures typing frame timing (now "Record typing
smoothness" in the log viewer): on, typing was smooth; off, it lagged. That switch subscribes to
`CompositionTarget.Rendering` while the composer has focus, which keeps the compositor producing frames. It was built
to measure, and turning it on was what removed the lag. The only earlier measurement of fast typing (3 ms to screen at
144 fps) had been taken with it on.

Across every session recorded, every stall line had `keys=0`, and every window containing typing had
`stalls=0 composer_ms=0 draft_ms=0`. That was evidence that the thread was the wrong place to look, not that typing
was fine. The responsiveness log measures whether the interface thread is blocked, which is a different question from
whether a keystroke reaches the screen. From 0.1.172 to 0.1.179 the log answered the first question while the problem
was the second.

`TypingFrames` and `ConversationView.TypingFrames` request frames from the first keystroke until 400 ms after the
last. This treats the symptom. Why a composer text change does not reliably produce a frame on its own is a WinUI
question that remains unanswered. The fix was confirmed live with the diagnostic switch off.

### Changes already investigated as the origin

Work that keeps the window rendering masks the fault, and several such pieces of work were removed shortly before the
fault was reported. No single change was established as the origin, and the search was stopped. These were examined:

- **Hover toolbars unsubscribing from `LayoutUpdated`.** The mechanism was verified: while the toolbars were
  subscribed, every keystroke forced a layout pass in every row, and so a frame, and that had been true since the
  project began. The timing does not fit. The subscription was removed only shortly before the report, when typing lag
  was already being reported.
- **Emoji warming gated to an open picker.** The mechanism has the same shape, but the warming was introduced just
  before the problem is thought to have started, so at that point it added masking rather than removing it.
- **The composer stopping its enabled-state flash on a conversation switch.** This fits the timing best but has no
  mechanism. A visual-state transition produces frames once per switch, not per keystroke.
- **The transparent composition host.** Ruled out, because `MediaWindow` and `CompositionPhotoTransition` exist only
  while a photo is open.

The lag reported at the time also had real causes that were fixed (draft saves at about 920 ms, the emoji picker
freezing the window for 3.6 s, the history indexer). The frame fault may have become dominant only once the work that
masked it was removed; that was never confirmed.

### Conclusions shown wrong

- **"Smoothness is a function of the allocation rate on the interface thread."** A window allocating 37 MB with two
  full collections and 66 ms of GC pause produced no stall, while two windows allocating nothing produced 74 ms and
  61 ms stalls.
- **The all-gen2 collections.** Fifteen of sixteen samples had equal gen0, gen1 and gen2 counts, 20-68 ms each, and a
  `gc-verbose` trace showed repeated gen-2 `InducedNotForced` background collections while typing. The likeliest
  explanation is the WinUI reference tracker, but it was never the typing fault. Confirming it needs an ETW capture of
  the `GCStart` reason, which has not been done.
- **The Google crawl as the cause of typing hitches (0.1.174).** Typing after the crawl completed still showed
  GC-associated frame losses (worst callback delay 91 ms).

## Measurement notes

- Focused stalls (`ui window ... stalls=` with `focus=True`): 333 in 82 windows and 212 in 34 at 80-240 ms in one audit,
  25 in 60 on 0.1.431, and 31 in 57 over about 14 h on 0.1.492. Nothing was changed for it and the cause was never
  found. If the count climbs or the window feels sticky, the next step is a system (ETW) trace of the stalls.
- Memory over a day: 0.1.404 rose from 343 to 579 MB private as the Google message cache grew; a client of the server
  on 0.1.492 stayed at 307-369 MB with 1,700-2,400 handles over 11.7 h.
- Attributing memory: `dotnet-gcdump` (types and counts only) for the managed heap, and `VirtualQueryEx` over the
  process for private allocations by size. On 0.1.349 at 700 MB private, the managed heap was 72.6 MB; most of the rest
  was native blocks of 4-33 MB with varied, non-screen sizes, the pattern of decoded frames or decoder pools. The cause
  then was one looping `MediaPlayer` per animated attachment, each keeping its decoder's frame pool and a hidden
  `MediaPlayer SMTC window` until a finalizer ran; animated clips' frames are now copied into a plain image instead.
  An isolated development copy with no accounts measured 195 MB working set, 126 MB private and 4 MB managed.
- `paint_*` (`MESSAGELINK_MEASURE_PAINT=1`) measures a bound text change to `CompositionTarget.Rendering`, not OS
  input delivery or presentation. `frames=0` on a normal launch is not starvation.
- The hover toolbar's two anchors are direct children of `MessageBodyContent`, itself a direct child of
  `MessageContent`; their parent-relative `ActualOffset` replaced `TransformToVisual`, which allocated a native
  transform and WinRT wrappers in every loaded row (2.36 MB per 2,000 calculations against 0). Keep that untransformed
  hierarchy if the XAML changes.
- The history probe's `PACE` lines (UI heartbeat, longest gap, collections and their pause, heap) come before any
  layout conclusion. A probe that kept 28 closed views alive paused up to 3.6 s per full collection (the real app's
  worst logged pause was 56 ms) and failed its timed layout checks; holding only the current scene's services, 7 of 7
  full runs passed with a worst UI gap of 149 ms.
- During Google archive warm-up at startup (0.1.175 to 0.1.176), bulk `MessageArchive.ReadAllAsync` plus
  tokenization in `TextSearchIndex.Set` allocated 305 MB in one two-second window with 200 ms of GC suspension.
  Rowid-keyset batches that pause for foreground activity cut the largest two-second bucket to 42 MB. The sampled
  total stayed about the same (433 vs 422 MB): batching spread the allocations over time without reducing them.
- An unrelated conversation event at 800 messages allocated about 2,423 KiB before 0.1.219 and 103 KiB after.
  Rendering a changed conversation still allocates about 3 KiB per message at 0-2 ms; a row dependency rewrite waits
  until an actual GC impact is measured.
- The history list's CacheLength (the development copy with sample data at scale 1, invented 80-message conversations
  with a photo in every fourth, 23-24 opens each): 4.0 opened first in 476-645 ms and then a median of 198-235,
  1.0 in 188-393 and 157-176, with about half the UI stalls; 4.0 also refined the extent three to four times as
  often while hidden. The list ships at 1.0, as the chat list does.
- Messenger's cold start measured about 6.6 s in 0.1.203, down from about 40 s: login 2,520 ms, protected restoration
  of 3,786 messages 2,280 ms, first 2,468-row apply 1,561 ms. Further storage-format changes need a new reason.
- A synthetic SQLite 3.53.1 in-memory benchmark of the old media eviction query (4 KiB blobs, below capacity, no rows
  deleted) took median 0.081 / 0.826 / 3.325 ms for 200 / 2,000 / 8,000 rows over 25 runs. It omitted disk,
  protection, insertion, vacuum and contention; it proves scaling, not user-visible lag.

## Launch

- The window is not shown until it has drawn with the cached inbox (at most 1.2 s), at its saved size, so it never
  appears black at the default size and then gray at the saved one.
- Avatars: one limit of four reads for both saved pictures and service fetches let rows waiting on a provider that had
  not connected hold every slot (31 reads spent 15.7 s of combined time in the first 2 s), so saved and fetched
  pictures have separate limits. A media-cache UPDATE per read cost 6.5 ms against 0.5 ms batched (a 31-read burst went
  from 204 ms to 20 ms on a 370 MB synthetic cache).
- ReadyToRun (0.1.268): install size 172 to 191 MB; development-copy window construction 315-335 to 231-269 ms; process
  start to window 1658-1681 to 1539-1566 ms. Only 125-160 ms precedes the first log line.
- Filling the empty list with one reset instead of 246 inserts, decoding kept pictures only once the window is on
  screen, fading all avatars in together (gate limit 700 ms) and registering Windows notifications 400 ms after the
  window appears moved the reveal to 843 ms after process start (from 932). What remained was about 151 ms runtime,
  210 ms window construction, 173 ms first layout and 103 ms first rows, mostly WinUI.
- WinUI skips list realization while a window has never been shown, and never paints the window's own surface, so a
  window's first ~100 ms after its first show were black. `WindowBackground` paints that surface in the shell color;
  frame capture with a 400 ms test pause showed #000000 before and #292929 after.
- Helper starts on the interface thread took about 200-430 ms each (`Process.Start` plus job assignment), so the
  cached list queued behind 1.1-1.3 s of process starts and the 1.2 s reveal limit fired (`reveal` 1438-1445 ms
  `reason=limit`). Starting them on the thread pool gave `loaded` 76 ms, `list` 159 ms and `reveal` 307 ms
  `reason=rows`. The starts still run one after another (`spawn_ms` 210, 409, 751, 1010).
