# Google Messages sign-in lifetime and letter tiles

Measured on one Google account with versions 0.1.284 to 0.1.316. The summary is in `docs/PROVIDERS.md`, and the
measurements the code depends on are also kept beside that code.

## Google ends a sign-in two hours after it was made

The evidence comes from the logs of both Google services. Google Messages and Google Voice both write sanitized logs,
and Voice's log lists the names of the cookies each answer changed.

- In the flows tested, Google refused a sign-in this app made two hours after it was made. That held for a browser
  sign-in in WebView2 and for a refresh from the kept WebView2 profile in which Google issued new cookies. It held over
  many cycles in a row, for Google Messages and Google Voice alike, whether the app was running or closed. The clock
  runs from the latest creation.
- Voice has no libgm, phone, pairing or pings, and its sign-in ends on the same clock. None of those is the cause, and
  neither is re-pairing.
- RotateCookies does not move the clock. Every 200 answer Voice logged (dozens a day) changed only `SIDCC`,
  `__Secure-1PSIDCC` and `__Secure-3PSIDCC` (and `COMPASS` a few times), never `__Secure-1PSIDTS`. It also answered
  200 for sessions Google had already refused. The Messages helper counted a change to any of its five cookies as
  `renewed`, so its `rotate=renewed status=200` every 9 minutes said nothing about the sign-in's lifetime. Voice stayed
  connected only because its browser profile revived it every two hours.
- Only loading the kept profile resets the clock. At two hours, Google refuses even the long-lived cookies alone.
- The sign-in is bound to the browser that made it (evidence in `docs/PROVIDERS.md` and `google-linux-renewal.md`). A
  copy of the cookies used elsewhere is accepted for two hours and never renewed.
- Mid-session, the expiry shows up like this: the first 20-minute ping after two hours is refused (401),
  acknowledgements fail every 5 s, and the long poll reports 401 only when it reopens, 3 to 19 minutes later.

Google Messages stopped calling RotateCookies in 0.1.307, since its answers only ever changed the `SIDCC` cookies.

A renewal from the kept profile (0.1.306) changed only `__Secure-1PSIDTS` and `__Secure-3PSIDTS`. Google keeps the
same session (SID) and lets only its short-lived timestamp cookies run out. The browser can renew those cookies, and
the helper cannot.

Source: `helpers/GoogleMessages/helper/cookie_watch.go`,
`src/MessageLink.Backends/Services/GoogleMessages/GoogleSignInClock.cs`.

## Renewal before the two hours

Loading the kept profile before the two hours are up (the app does it at 110 minutes) gets new `__Secure-1PSIDTS` and
`__Secure-3PSIDTS` cookies with the same SID, and the running helper takes them in place. Its next read and the check
at the old sign-in's two-hour mark were both accepted. The browser is told to keep the new `__Secure-1PSIDTS` for a
year. Even so, the copy the helper holds is accepted for only two hours unless the browser that made the sign-in renews
it with a page load in the kept profile. RotateCookies could not renew it.

Google Voice does the same (0.1.309), and its log showed the same two-hour clock. Voice no longer calls RotateCookies.
It keeps each sign-in's time with the account's saved session and hands over new cookies at 110 minutes. The Voice
helper checks them with an account read for the same number before it uses them in place
(`helpers/GoogleVoice/helper/cookie_replace.go`, `src/MessageLink.Backends/Services/GoogleVoice/GoogleVoiceSignIn.cs`).

## How other clients handle it

- Upstream mautrix-gmessages and its maintainers' hosted app renew nothing automatically. A cookie refusal deletes the
  cookies, keeps the pairing and reports bad credentials. The user sees "Unpaired from Google Messages, please re-link
  the connection", the same text as for a pairing the phone removed, and signs in again. Since bridge v0.6.0, signing
  in again to the same account keeps the pairing. Upstream's docs require a private window and a browser without
  Device Bound Session Credentials, and upstream never calls RotateCookies. None of the hosted app's 541 changelog
  entries mentions renewing a Google sign-in.
  [authentication docs](https://docs.mau.fi/bridges/go/gmessages/authentication.html),
  [handlegmessages.go](https://github.com/mautrix/gmessages/blob/main/pkg/connector/handlegmessages.go).
- Clients that recover silently (OpenMessage, gmessages-omarchy-plugin) read the user's own Chrome cookies again after
  a refusal. On Windows, Chrome's app-bound encryption blocks that (om-tui). These clients report zero to two expiries
  a day, each cleared in minutes. [openmessage#74](https://github.com/MaxGhenis/openmessage/pull/74),
  [om-tui](https://github.com/mwhobrey/om-tui).
- notebooklm-py signs in again headlessly from a kept browser profile after a failure, as Message Link does.
  [notebooklm-py#345](https://github.com/teng-lin/notebooklm-py/issues/345).

Message Link renews the sign-in from the kept profile before connecting and again at 110 minutes, because only the
browser that made a sign-in can renew it. It checks 20 s after the two hours, so a refusal shows within seconds, and
it keeps the pairing. It also tells an expired sign-in from a pairing the phone removed, which upstream reports with
the same text.

## Google's letter tiles

A contact with no photo comes back as Google's own colored initial, as a picture rather than an empty answer. Which
thumbnail request returns contact photos at all (the linked contact's, not the participant's) is recorded in
`docs/PROVIDERS.md` under Google Messages.

- A probe scored 30 answers, about 15 of them tiles by eye. Every tile was a 94x94 PNG of 1 to 3.5 KB, 94 to 100% flat
  color on a saturated background. Every photo was a 96x96 PNG of 6.5 to 22 KB, 40 to 87% flat. The phone makes its
  tiles two pixels smaller than its photos.
- The rule treats a picture as a tile when it is exactly 94 pixels square, at least 90% flat, at most 5% other color,
  and on a saturated background (not white, gray or pale). A photo would have to pass all four tests to be dropped.
  Anything unreadable stays a photo.
- A first rule, tuned on made-up pictures (exact colors, letter shape), recognized 4 of the 16 real tiles. On made-up
  pictures, a low-quality tile and a smooth face on a flat backdrop scored within a few points of each other.
- Sampling on a 32-point grid costs 0.1 ms at 96 pixels and 0.3 ms at 256.

Source: `helpers/GoogleMessages/helper/letter_tile.go`.

## Reasons behind detection and renewal

- **The check 20 s after two hours.** Without it, only the long poll reopening, 3 to 19 minutes after the two hours,
  reported the expiry. Meanwhile acknowledgements failed and a reply was reported "outcome unknown". The helper reports
  the first refused ping, acknowledgement or request, but which comes first depends on traffic. So the app makes one
  read 20 s after the two hours (`sign_in check age_min=120 outcome=refused|accepted`), and another at 130 minutes if
  the first was accepted.
- **Why `cookies.replace`.** Taking a new sign-in by replacing the running helper could cost a send in flight. Handing
  the new cookies to the running helper in place removes that cost, so the renewal before two hours is used in
  practice, not only tested.
- **Voice failures count only in a row.** libgv's realtime channel never ends without an error. Without this rule,
  failures hours apart would add up to a helper restart. A channel that ran five minutes before failing starts a new
  count.
- **Members' faces under their own key.** Google renames group members' avatars every session, so member faces are
  also kept under `member:<participant id>`.

## Conversation renumbering

State kept by Google conversation id goes stale if the phone renumbers its conversations, as it did after one re-pair.
That state includes kept pictures, pins, labels, drafts, snoozes, merges, history snapshots, the search archive and
notification records. A one-way fingerprint of each conversation's people detects the renumbering
(`google renumbered`). It blocks Google sends until Settings > Troubleshooting > Google Messages local data > Reset
clears those rows. Names and photos are keyed by phone number and survive.
