# Google Messages sign-in lifetime and letter tiles

Measured on one Google account with 0.1.284–0.1.316. The summary is in `docs/PROVIDERS.md`; the measurements the code
depends on are also kept beside that code.

## Google ends a sign-in two hours after it was made

From the logs of both Google services (Google Messages and Google Voice write sanitized logs; Voice's lists the names
of the cookies each answer changed):

- In the flows tested, a sign-in this app made was refused two hours after it was **made**: a browser sign-in in
  WebView2, or a refresh from the kept WebView2 profile in which Google issued new cookies. It held over many cycles in
  a row, for Google Messages and Google Voice alike, running or closed. The clock runs from the latest creation.
- Voice has no libgm, phone, pairing or pings and dies on the same clock, so none of those is the cause, and neither is
  re-pairing.
- RotateCookies does not move it. Every 200 answer Voice logged (dozens a day) changed only `SIDCC`,
  `__Secure-1PSIDCC` and `__Secure-3PSIDCC` (and `COMPASS` a few times), never `__Secure-1PSIDTS`; it also answered 200
  for sessions Google had already refused. The Messages helper counted any of its five cookies changing as `renewed`,
  so its `rotate=renewed status=200` every 9 minutes said nothing about the sign-in's lifetime. Voice stayed connected
  only because its browser profile revived it every two hours.
- Only loading the kept profile resets the clock. At two hours even the long-lived cookies alone are refused.
- The sign-in is bound to the browser that made it (evidence in `docs/PROVIDERS.md` and `google-linux-renewal.md`): a
  copy of the cookies elsewhere is accepted for two hours and never renewed.
- How it shows mid-session: the first 20-minute ping after two hours is refused (401), acknowledgements fail every 5 s,
  and the long poll only says 401 when it reopens, 3–19 minutes later.

Google Messages stopped calling RotateCookies in 0.1.307, since its answers only ever changed the `SIDCC` cookies.

A renewal from the kept profile (0.1.306) changed only `__Secure-1PSIDTS` and `__Secure-3PSIDTS`: Google keeps the same
session (SID) and lets only its short-lived timestamp cookies run out, which the browser can renew and the helper
cannot.

Source: `helpers/GoogleMessages/helper/cookie_watch.go`,
`src/MessageLink.Backends/Services/GoogleMessages/GoogleSignInClock.cs`.

## Renewal before the two hours

Loading the kept profile before the two hours (the app does it at 110 minutes) gets new
`__Secure-1PSIDTS`/`__Secure-3PSIDTS` (SID kept), and the running helper takes them in place: its next read and the
check at the old sign-in's two-hour mark were accepted. The browser is told to keep the new `__Secure-1PSIDTS` for a
year. Even so, the copy the helper holds is accepted only for two hours unless the browser that made the sign-in (a page
load in the kept profile) renews it, which RotateCookies could not.

Google Voice does the same (0.1.309); its log showed the same two-hour clock. Voice no longer calls RotateCookies, keeps
each sign-in's time with the account's saved session, and hands over new cookies at 110 minutes, which the Voice helper
checks with an account read for the same number before using them in place
(`helpers/GoogleVoice/helper/cookie_replace.go`, `src/MessageLink.Backends/Services/GoogleVoice/GoogleVoiceSignIn.cs`).

## How other clients handle it

- **Beeper and upstream mautrix-gmessages** (same maintainers): nothing automatic. A cookie refusal deletes the cookies,
  keeps the pairing and reports bad credentials; the user sees "Unpaired from Google Messages, please re-link the
  connection", the same text as for a pairing the phone removed, and signs in again (same-account re-login keeps the
  pairing since bridge v0.6.0). Upstream's docs require a private window and a browser without Device Bound Session
  Credentials, and never call RotateCookies. None of Beeper's 541 changelog entries mentions renewing a Google sign-in.
  [authentication docs](https://docs.mau.fi/bridges/go/gmessages/authentication.html),
  [handlegmessages.go](https://github.com/mautrix/gmessages/blob/main/pkg/connector/handlegmessages.go),
  [Beeper help](https://help.beeper.com/en_US/chat-networks/how-to-fix-google-messages-disconnections-in-beeper).
- **Clients that recover silently** (OpenMessage, gmessages-omarchy-plugin) re-read the user's own Chrome cookies after a
  refusal; on Windows Chrome's app-bound encryption blocks that (om-tui). They report 0–2 expiries a day, each cleared
  in minutes. [openmessage#74](https://github.com/MaxGhenis/openmessage/pull/74),
  [om-tui](https://github.com/mwhobrey/om-tui).
- **Clients that avoid binding at sign-in** (gmcli: a throwaway Chromium with DBSC off; yaodub; Gemini-API: cookies from
  Firefox) report sessions of days to weeks, asserted rather than measured.
  [gmcli](https://github.com/fdsouvenir/gmcli/blob/main/README.md),
  [Gemini-API#275](https://github.com/HanaokaYuzu/Gemini-API/issues/275) (the same "no new PSIDTS" symptom).
- **notebooklm-py** re-authenticates headlessly from a kept browser profile after a failure, as Message Link does.
  [notebooklm-py#345](https://github.com/teng-lin/notebooklm-py/issues/345).
- Of these, Message Link is the only client found that renews before connecting, catches the refusal within seconds,
  keeps the pairing and tells an expired sign-in from a removed pairing. Its sign-ins last two hours between renewals,
  against days for unbound sign-ins.

## Google's letter tiles

A contact with no photo comes back as Google's own colored initial, drawn as a picture, not as an empty answer.
Which thumbnail request returns contact photos at all (the linked contact's, not the participant's) is recorded in
`docs/PROVIDERS.md` under Google Messages.

- A probe scored 30 answers (about 15 tiles by eye). Every tile was a 94x94 PNG of 1–3.5 KB, 94–100% flat color on a
  saturated ground. Every photo was a 96x96 PNG of 6.5–22 KB, 40–87% flat. The phone draws its tiles two pixels smaller
  than its photos.
- The rule: exactly 94 pixels square, at least 90% flat, at most 5% other color, and a saturated (not white, gray or
  pale) ground. A photo would have to match all four to be dropped. Anything unreadable stays a photo.
- A first rule, tuned on made-up pictures (exact colors, letter shape), recognized 4 of the 16 real tiles. On made-up
  pictures a low-quality tile and a smooth face on a flat backdrop scored within a few points of each other.
- Sampling on a 32-point grid costs 0.1 ms at 96 pixels and 0.3 ms at 256.

Source: `helpers/GoogleMessages/helper/letter_tile.go`.

## Reasons behind detection and renewal

- **The check 20 s after two hours.** Without it, only the long poll reopening, 3–19 minutes after the two hours,
  reported the expiry, while acknowledgements failed and a reply was reported "outcome unknown". The helper reports the
  first refused ping, acknowledgement or request, but which comes first depends on traffic, so the app makes one read
  20 s after the two hours (`sign_in check age_min=120 outcome=refused|accepted`, again at 130 minutes if accepted).
- **Why `cookies.replace`.** Taking a new sign-in by replacing the running helper could cost a send in flight. Handing
  the new cookies to the running helper in place removes that cost, so the renewal before two hours is used, not only
  tested.
- **Voice failures count only in a row.** libgv's realtime channel never ends without an error, so without that rule
  failures hours apart would add up to a helper restart. A channel that ran five minutes before failing starts a new
  count.
- **Members' faces under their own key.** Google renames group members' avatars every session, so member faces are kept
  under `member:<participant id>` too.

## Conversation renumbering

State kept by Google conversation id (kept pictures, pins, labels, drafts, snoozes, merges, history snapshots, the
search archive, notification records) goes stale if the phone renumbers its conversations, as it did after one
re-pair. A one-way fingerprint of each conversation's people detects it (`google renumbered`) and blocks Google sends
until Settings > Troubleshooting > Google Messages local data > Reset clears those rows. Names and photos are keyed by
phone number and survive.
