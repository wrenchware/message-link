# Pinned Google Messages library source

This is `pkg/libgm` of `go.mau.fi/mautrix-gmessages v0.2611.1-0.20261209161319-1b5df4687762` (upstream `main` at
`1b5df46`, 2026-12-09, 44 commits after the `v0.2611.0` tag), with that module's `go.mod`, `go.sum`, `LICENSE` and
`LICENSE.exceptions`, exported from the upstream repository at that commit. It remains AGPL-3.0. The bridge's
`pkg/connector` is left out because the helper does not import it. The helper's `go.mod` requires that version and
replaces the module with this directory so fresh clones build the same patched source.

Synced 2026-12-10 (before that 2026-12-08 at `b5d7fea`, 2026-12-04 at `fd59202`, 2026-12-02 at `c213afe`, 2026-12-01
at `5c40ab9`, 2026-11-29 at `5dee805`, 2026-11-26 at `6d8ba56`, and 2026-11-22 at `ed5dc19`). The 2026-12-10 sync took
three commits in `pkg/libgm`, none touching a file with a local change, and none changes a request libgm sends.
`FinishGaiaPairing` now answers Google's codes 10 (`NOT_LATEST_ATTEMPT`) and 23
(`NEW_REQUEST_WHILE_WAITING_FOR_VERIFICATION`) with `ErrPairingSuperseded`, "(code: type/NAME)" (`1b5df46`), where they
used to arrive as "unknown error pairing"; the helper reads the name from either and still reports
`pair_failed_code_10` and `pair_failed_code_23`. `Conversation` field 28 is renamed `markedUnreadTimestamp`
(`6cf063c`); the wire is unchanged and the helper reads neither name. After a gap in data, `requestUpdatesAfterGap`
now raises `NoDataReceived` before returning and posts its one `GET_UPDATES` in the background (`7a30191`), so the
event comes before newer live ones; the helper does not handle that event, and the request and its count are as
before. Upstream's `go.mod` moved `go.mau.fi/util` to 21e4fb4, `golang.org/x/crypto` to v0.60.0 and `x/exp` to
32bfc67, which the helper now requires; no advisory names x/crypto v0.59.0.
The 2026-12-08 sync took five commits, three in
`pkg/libgm`; none changes a request libgm sends. A phone answering a request with only an account change (field 11;
some QR-paired phones answer every request so) now gets `ErrResponseWasAccountChange` (`2ab2378`) instead of an empty
answer of the expected type. In the helper that answer used to read as an empty list, an `unknown_chat` lookup, no
photo, or a send with status 0 left pending; each is now a failure: `history_failed`, a failed photo the app backs off
from, a send reported `unknown`. Three such answers in a row now say the pairing is lost (the helper's
`connection_state.go`), where it used to stay connected with an empty list. `GET_FULL_SIZE_IMAGE`'s answer now carries the message (`c1e8f69`); the
helper still discards it and waits for the message update. Google-account pairing's newer-phone fallback now takes only
a phone registered after the current pairing (`452e224`), from `DestPairedAt`, which `FinishGaiaPairing` sets and the
saved session keeps as `dest_paired_at`. The helper pairs from a fresh `AuthData`, where it is zero, so its choice of
phone is unchanged. Upstream's `go.mod` made `golang.org/x/sync` direct for the connector; `pkg/libgm` does not import
it. `session_handler.go` (a local change) took upstream's new check above our `postMessage` change unaltered.
The 2026-12-04 sync took five commits; none touches a file with a local
change, and upstream's `go.mod` and `go.sum` did not move. The long poll (`9df4e49`) now tries a failed listen request
or token refresh once more after 2 seconds before it reports `ListenTemporaryError`; a second failure reports it and
backs off as before (15 s, then 20 s and up), and a background poll still gives up after two failures. A single failed
poll therefore no longer shows as `listen_interrupted`. The long poll is the connection itself, not a phone action,
and the extra try is one more poll, or one more token refresh (itself posted up to three times while Google answers
5xx), per run of failures. A 429 skips that try (local change below). Each `Client` now carries its own `BrowserDetails` (`fd59202`),
set at `NewClient` to the shared `util.BrowserDetailsMessage`; the helper still names itself by setting that value's
`OS` once at startup, before any client exists, so pairing keeps sending "Message Link". `ListContacts` now takes a
page token (`89db461`) and still sends 1, 350, 50; the helper keeps `ListContactsPage`. Three RCS group actions were
added (`LEAVE_RCS_GROUP`, `ADD_PARTICIPANT_TO_RCS_GROUP`, `REMOVE_PARTICIPANT_FROM_RCS_GROUP`, `3d849ae`); they are not
on the repeat list, so each is posted once, and the helper does not call them. Sticker packs (`471c345`) come from a
separate Google endpoint the helper does not call. The 2026-12-02 sync took one commit, `c213afe`: a bugle-default check the phone doesn't
answer on connect is logged as a warning rather than an error (`client.go`); nothing else changed. The 2026-12-01 sync touched only Google-account pairing (`pair_google.go`, `authentication.proto`): the phone is now picked
from the device list's Android entries first (`35e8ebc`), a finished pairing may name the phone by its device id, and
`CancelGaiaPairing` (exported, `6efd9a9`) sends its cancel, once, on a context of its own with a 5 s limit. In the
helper it runs when `pair.start`'s first exchange with the phone times out or answers something unreadable, as it did
before on the request's context; the cancel after a cancelled wait, which used to go out on the already cancelled
context, never runs here, because `pair.finish` is a lifecycle request the app cannot cancel: it ends at the phone's
answer or its 6-minute budget (a deadline, which libgm does not answer with a cancel), after Google's 5-minute
challenge has lapsed on the phone anyway. The helper discards `FinishGaiaPairing`'s phone id. In the new device
selection a phone listed in the Android list (`UnknownItems3`) is judged there alone: an entry there without the
pairing fields is skipped and not taken again from the older list (`UnknownItems2`). That is upstream's rule; if a
Google-account pairing that worked before answers `pair_no_devices`, look there first. Upstream's
`go.mod` moved only `maunium.net/go/mautrix`. Upstream's `MarkRead` no longer waits for the phone's answer (`5dee805`): it returns once the relay has taken the request, so the helper's `read_failed` now means only that the post failed. Before 2026-11-22 the copy took upstream's `pkg/libgm`
changes without moving the pin (from `186284e` up to `d49e4d7`, then `b580a1a` and `ec50396`), because upstream's
`go.mod` also moves `maunium.net/go/mautrix` and `go.mau.fi/util`. That reason no longer holds: `pkg/libgm` imports
nothing from `maunium.net/go/mautrix`, so the pin follows upstream and the helper takes `go.mau.fi/util` from it (now a
pseudo-version after 0.11.1 whose three commits touch only `l10n`, which nothing here imports). Upstream's `SetTyping` now takes whether typing started or stopped; the helper
passes true, as it always sent. `PairedPhoneRegistered` (upstream's check that the paired phone is still on the Google
account) is in the copy, but the helper does not call it. The helper pairs from a fresh `AuthData` every time, so the
re-pair filter (`DestPhoneID`, `HasOtherGaiaPhone`, `CopyForRepair`) never applies to it.

When moving the pin, `diff -r` this `pkg/libgm` against upstream's at the pinned commit (clone with
`core.autocrlf false`): only the local changes below should differ.

Local changes:

- The added `pkg/libgm/contacts_page.go`: `ListContactsPage`, which sends `LIST_CONTACTS` with the request's three
  numbers chosen by the caller. Upstream's `ListContacts` always sends 1, 350, 50, and my phone answered exactly
  50 contacts of about 410 (2026-10-05). Go refuses `-overlay` for files in the module cache, so an added file needs this
  copy.
- A request to the phone is posted again after a 5xx only when its action is on a list of actions that change nothing
  (the added `pkg/libgm/relay_retry.go`; `http.go` takes the number of attempts and `session_handler.go`'s
  `postMessage`, upstream's one post for both kinds of request since `cdbe4a4`, passes it by action). Upstream posts
  every request up to three times while Google answers 5xx, with the same body. Every action, read or write, goes through the same relay endpoint, and a 5xx does not say whether the relay had already passed the
  request to the phone, so a repeated send could arrive twice, and so could a reaction, a delete, a read marker or a
  group made by `GET_OR_CREATE_CONVERSATION`. The app never resends an uncertain mutation, and the library must not
  either. It is a list of what may repeat, not of what may not, so an action missed or added upstream later is posted
  once:
  - reads, which ask the phone for something and change nothing: `LIST_CONVERSATIONS`, `LIST_MESSAGES`,
    `LIST_CONTACTS`, `LIST_TOP_CONTACTS`, `GET_CONVERSATION`, `GET_CONVERSATION_TYPE`, `GET_CONTACTS_THUMBNAIL`,
    `GET_PARTICIPANTS_THUMBNAIL`, `IS_BUGLE_DEFAULT`, and `GET_FULL_SIZE_IMAGE` (a full-size copy of a picture the phone
    already holds; asking twice makes the same copy);
  - connection upkeep, repeated as the identical request and reaching no conversation: `GET_UPDATES` (makes this
    session the one receiving updates; its request id is the session id), `NOTIFY_DITTO_ACTIVITY` (the ping) and
    `ACK_BROWSER_PRESENCE`. Keeping their repeats keeps upstream's tolerance of a passing 5xx at connect and in the
    pinger.

  Everything else is posted once: sends, replies, reactions, deletes, read markers, typing, settings, conversation
  updates, `GET_OR_CREATE_CONVERSATION`, group changes and the Google-account pairing actions. Requests that are not
  phone actions (acknowledgements, token refresh, the QR pairing and sign-in endpoints, the long poll) keep upstream's
  behaviour: acknowledgements and the token refresh are idempotent, pairing is started by the user, and the long poll
  never repeated. `pkg/libgm/relay_retry_test.go` posts each kind against a relay answering 503 and counts the attempts.
  Upstream's group rename (`RENAME_GROUP`, 2026-11-09) travels as `UPDATE_CONVERSATION` and is posted once.
- The long poll waits out a 429 (the added `pkg/libgm/longpoll_retry.go` and its test; `longpoll.go`'s `retryIn` asks
  `longPollRetryIn` for the wait). Upstream tries a failed listen request or token refresh again after 2 seconds
  (`9df4e49`) and reads no `Retry-After`. A 429 from either skips that quick try, is reported as
  `ListenTemporaryError`, and waits the backoff (10 s on the first failure, then 15 s, 20 s and up) or as long as
  `Retry-After` asks (seconds or a date), whichever is longer; a background poll gives up on it at once. The Google
  long poll has not been seen answering 429; this keeps the 2-second try from answering Google's request for fewer
  requests with a faster one.
- The added `pkg/libgm/nested_ids_test.go`, a test of upstream `b580a1a`: a conversation's and a message's empty
  top-level IDs are filled from `someKindOfGroupID` and `anotherMessageID`, which some phones now send alone (a
  cousin's phone paired through a Google account: every list answer came back with no conversation and every pushed
  message with no chat ID, while Messages for web worked, 2026-11-22).

The helper build script runs the `libgm` package tests through the helper's dependency graph. When moving the upstream
pin, copy the new version's `pkg/libgm` and module files here and keep `contacts_page.go`, `relay_retry.go` and its
test, `longpoll_retry.go` and its test with `retryIn`'s call to it in `longpoll.go`, `nested_ids_test.go`, and the attempts argument in `http.go` and in `session_handler.go`'s `postMessage`, or remove the replacement if
upstream gains equivalents. Check any action upstream added against the list above before adding it. Then move the
helper's `go.mod` require line, its hello `library` string (`main.go`, `main_test.go`) and the mautrix-gmessages
paragraph in `THIRD_PARTY_NOTICES.md`.

Source: https://github.com/mautrix/gmessages/tree/b5d7feafff6c
