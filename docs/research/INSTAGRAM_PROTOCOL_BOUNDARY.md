# Instagram Direct: which parts of Messenger carry over

Read against pinned `third_party/mautrix-meta` (`go.mau.fi/mautrix-meta v0.2608.1`). Everything here is what the
pinned source does or what read-only scans of one account returned, not a claim about Instagram's product. A capability
this note does not show stays unavailable until it is verified.

## Read-only protocol evidence

A headless read-only diagnostic, since removed, added only `GetMailbox`, `PaginateMailbox`, `GetThread` and
`PaginateMessages`, using the named queries in `instameow/graphql.go`. Read markers and accepting requests are separate
mutation methods and were not exposed. It used the saved session internally and never wrote the saved session or
history to disk.

Live mailbox pagination of one account exhausted all three queried folders (inbox, pending requests and spam). The
extended pass inspected every thread-detail response, and all matched their list identities. Every thread had
`ThreadFBID == ID` and a long `ThreadID`; every group had `ThreadKey == numeric ID`, and every direct thread had
`ThreadKey == the other participant's InteropMessagingUserFBID`. The viewer object and `ViewerID` matched the
authenticated Instagram user ID in every thread; `ViewerID` was not the viewer's messaging FBID. Across the retrieved
threads, every unique messaging FBID mapped consistently to an Instagram participant ID. None of the three folders held
a thread with only the viewer in it, of the kind the source models.

The identity projection tested offline is `instagram:<account hash>:chat:<base64url ThreadInfo.ID>`, with the verified
Instagram account partition as `AccountId` and `Instagram` as `Network`. Participant IDs use a separate `user`
namespace and messaging FBIDs, matching `SenderFBID`; their Instagram IDs remain available internally for profile
mapping. The long `ThreadID`, the `ID` of the mailbox and detail responses, and `ThreadKey` are distinct, and the code
must not collapse them into one guessed ID. No real identifier is written to diagnostics.

The initial 200-message-per-thread cap cut the sample short, so a second pass raised the cap to 1,000. The extended
history sample covered five threads and reached back years. Message IDs and thread IDs matched throughout, and all
senders matched inspected participant metadata. There were no duplicate rows, missing IDs, ordering violations, cursor
stalls or empty continuing pages. Four threads reached `HasNextPage=false`. One reached the probe's 1,000-message cap
with more history advertised; that cap is the probe's, not the provider's. The sampled history showed no
encrypted-history cutoff like Messenger's.

Both 45-second passive observations received no deltas and no sequence advance. Each authoritative rescan matched every
initial first-page thread snapshot. That covers a quiet rescan only. Applying realtime deltas, and a fresh snapshot the
server asks for, still need natural events to test. Offline tests cover duplicate replay, distinct deltas sharing a
sequence, out-of-order updates and event/snapshot comparison. The diagnostic retained only in-memory identifiers,
metadata and hashes for comparison, not message bodies or raw events.

PENDING and SPAM are readable mailbox folders in the sampled account. No request was accepted or modified. No separate
encrypted transport was used. Every detail response had input mode zero, which says nothing about encryption either
way.

## Pinned-source facts: saved state and typing

The pinned `instameow/client.go` dumps only `Configs` and `Timestamp`; sequence ID and timestamp are separate
(`SetSeqID`). Its maximum cached-state age is 24 hours. `igconnector/client.go` restores both pieces before connecting;
`handlemeta.go` persists `SeqIDUpdate` and `ReconnectionStateUpdate` separately.

`instameow/socket.go` retries disconnected sockets without the helper's help. With typing on, the stream-controller
socket opens at connect (`IGDTypingIndicatorClientSubscription`) and the mqttbypass socket on the first `SetTyping`. IDs
follow `igconnector`. An incoming `TypingNotification` names the conversation by the long `thread_id` in its path and
the sender by Instagram user ID, which the thread's own users map to the messaging FBID. `SetTyping` takes
`ThreadInfo.ID`, the short ID.

## Protocol boundary

Read from the pinned source before any Instagram code was written. No live Instagram account was contacted and no
endpoint was guessed: every claim below cites a file in the pinned source.

### Instagram is not the Messenger client with a different flag

`helpers/Messenger/helper` is built on `messagix.Client` and receives the account's state as `table.LSTable` values:
the Lightspeed tables the web client consumes. The helper's `login` already accepts a `platform` string (`main.go`
`platformFrom`; `MessengerBackend.cs` sends `"facebook"`), so it reads as though passing `"instagram"` would be most of
the work.

It would not connect at all. `pkg/messagix/client.go` `configurePlatformClient` switches over the platform and has
cases for `Facebook`, `FacebookTor`, `Messenger`, `MessengerLiteIOS` and `MessengerLiteAndroid` only. There is no
`types.Instagram` case, so an Instagram client is constructed with a nil endpoint map.
`pkg/messagix/endpoints/instagram.go` still defines `InstagramEndpoints`, but the only reader of it is
`pkg/instameow/client.go`, not messagix.

Upstream has moved Instagram to its own stack. `pkg/igconnector` (16 files, about 3,800 lines) drives
`pkg/instameow`, which is a different client: Instagram's Android protocol over `pkg/instameow/dgw` sockets, with
thrift encoding (`pkg/instameow/thrift`), a stream controller and an MQTT bypass path (`streamcontroller.go`,
`mqttbypass.go`). Its events are `slidetypes.ClientEvent`, not `*table.LSTable`.

So the roughly 15,300 lines then in `helpers/Messenger/helper` are written against a client Instagram no longer uses.
The conversation store, cursor and thread-range synchronization, history anchoring, realtime apply path and every
`table.LS*` mapping are Messenger-shaped and do not transfer. An Instagram helper is a new helper.

### What does carry over

**Sign-in is the same family.** Instagram login is still cookie-based: `pkg/igconnector/login.go` offers one flow,
`FlowIDInstagramCookies`, "Login using cookies from instagram.com", building `&cookies.Cookies{Platform:
types.Instagram}`. The required set is modeled in `pkg/messagix/cookies/cookies.go` as `IGRequiredCookies`
(`sessionid`, `csrftoken`, `ds_user_id`, `mid`, `ig_did`), and `GetMissingCookieNames` and `IsLoggedIn` branch to it
for any non-Messenger platform.

**Shared library components remain shared.** `pkg/messagix/httpclient`, `pkg/messagix/cookies`,
`pkg/messagix/endpoints`, `pkg/msgconv/igconv` and the Instagram tables in `pkg/metadb` are all still in the pinned
tree and are what `instameow` and `igconnector` themselves use.

### Instagram has no second encrypted transport

Messenger needs two connections. `pkg/connector` imports `whatsmeow` across eight files, including
`handlewhatsapp.go`, and the helper mirrors that with `e2ee.go`, `e2eemedia.go`, `e2eeshares.go`, `e2eestore.go`,
`e2eethumbnail.go` and their tests: device registration, a device the account may stop recognizing, encrypted history
that cannot be recovered from before the device was registered, and a local archive that exists because Facebook stops
serving the history of a conversation once it encrypts it.

`pkg/igconnector` does not import `whatsmeow` anywhere. Instagram's transport is `instameow` alone. On the pinned
source there is no separate encrypted connection to register, no device to lose, and no encrypted-history boundary of
the kind Messenger has (`docs/PROVIDERS.md`).

`pkg/instameow/slidetypes/responses.go` also defines `DeleteThreadResponse`, `MuteThreadResponse`, `PinThreadResponse`
and `AcceptMessageRequestResponse`, none of which the helper uses.
