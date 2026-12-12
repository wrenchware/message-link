# Architecture

This is a map of Message Link's code for someone about to change it. It names files and types without linking them,
so search for a name to find it. `AGENTS.md` holds the working rules, and `docs/GLOSSARY.md` defines the words used
here.

Each project below ends with an **Invariant:** line, mostly about what the project deliberately doesn't do, followed by
how the rule is enforced. "Not enforced" means no type, check or hook stops a change that breaks it, so take care.
A new invariant comes with what enforces it: a type, a project reference or a check. One that can't be enforced yet
is written as not enforced and gets an open `architecture` issue.

## Bird's-eye view

Message Link puts five messaging services in one native Windows app. The services are Google Messages, Messenger,
Google Voice, Instagram and Hermes Agent. The app never talks to a service. A server does, and every device is a client
of that server.

```
 Windows app    mlink    Android app
      |           |           |
 client replica   |      inbox cache
      \___________|___________/
                  |   protocol: JSON frames over a named pipe or a WebSocket
          network door (Server.Network)
                  |
          server engine (Server): dispatcher, event log, journal, shared state
                  |
          backends (Backends)
           |            |             |             |           |
    Google Messages  Messenger   Google Voice   Instagram    Hermes
     helper (Go)     helper (Go)  helper (Go)   helper (Go)   plain HTTP
```

- The **server** is `MessageLinkServer.exe` on a Windows PC or the `messages-server` image on Linux. Both run the same
  library, the server engine in `src/MessageLink.Server`, and differ only in platform pieces.
- Each **backend** in `MessageLink.Backends` turns one service into the ports that `MessageLink.Core` defines. Four of
  them drive a Go helper process each. Hermes is an HTTP API, so its backend calls it directly.
- The **protocol** in `MessageLink.Protocol` is the only way into a server. It is JSON frames with string enums, carried
  over a named pipe on the same PC or a WebSocket through the network door.
- The **Windows app** is a WinUI 3 window over a client composition. **mlink** is a terminal client over the same
  composition. The **Android app** is a Kotlin client of the same protocol.

State has two homes. The server owns shared state: merges, labels, read state, drafts, snoozes, saved messages, the
outbox's unsettled sends and scheduled sends. It keeps them in `shared.db` and sends each change to every client. Each
client keeps a replica of those rows. Per-device state stays on the device: windows, layout, notifications, tray,
hotkeys and the local cache. Servers never replicate to each other.

## Entry points

- **A client request** enters through one of two transports. Over the network it is `NetworkServer`, whose only
  protocol route is `GET /v1/socket`, admitted by `DoorAdmission` and carried by `WebSocketFrameChannel`. On the same
  Windows PC it is `ServerPipe` over `PipeServer`. Both hand each connection to its own `ProtocolDispatcher`, which
  answers `hello` with a negotiated version and runs each `req` against the `ProtocolServices` that `ProtocolServer`
  builds. Method names and their minimum versions are in `ProtocolMethods`.
- **Helper transport** starts in `HelperSlot`, which owns one service's current helper and starts it through
  `IHelperLauncher`. The real launcher in `HelperProcesses` calls `HelperConnection.StartAsync`. From there each frame
  is one JSON line on the helper's standard input or output, and standard error keeps only the closing lines.
- **The WebSocket event stream** is produced by `EventLog`. It runs the providers' composite feed once, numbers every
  event and keeps the last 4096 in a ring. `StatePublisher` appends each changed `ServerState` into the same sequence.
  A client asks for the stream with `events.subscribe` and receives `event` frames on its connection. A client that
  falls behind or reconnects into another epoch is handed a resync first.

## Code map

### MessageLink.Core

Models and ports: `IChatBackend`, the account interfaces, `ChatModels`, the send answer types. Every other project
builds on it. Its `Protocol` folder holds `ProtocolVersion` and the shared categories (`SharedCategories`), so the
stores the Protocol project can't reach (the window's in Presentation, the backup in Backends) file a shared row's key
by the same entry the server does.

**Invariant:** Core references no other project and no package. Enforced by its project file, which builds for plain
`net10.0` with no references.

### MessageLink.Presentation

View models and mlink's console logic, plus the in-app guide `Help/guide.md`. It has no WinUI types, so mlink and the
contract harness use the same view models as the window. The conversation list's rows and rules live in `InboxState`,
which services and mlink change; the window's `ChatListViewModel` only filters and draws the snapshots it publishes. What a
shown row stands for (a merged row's members, its filters and its draft line) is `InboxState`'s too, so the list holds no
merge rule. Merging, adding, removing and unmerging go through `MergeMembership`, which makes every effect of the change
(labels, the held copy, the inbox, the open conversation); the window keeps only its dialogs and words. How labels
follow membership is `LabelStore.Follow`, for those and for a Google reset, a restore and another device's change.

**Invariant:** every shortcut and mlink command appears in the in-app guide. Enforced by `HelpGuideChecks`.

### MessageLink.Storage

SQLite state, the media cache, the server's `history.db`, and file writes that survive a crash (`DurableFile`).

**Invariant:** Storage knows no service and no protocol. Enforced by its project file, which references Core alone.

### MessageLink.Protocol

The wire contract: frames, method names, `ProtocolJson`, the dispatcher, the event log and the
operation journal. This is an API boundary. Any language can speak it, and every change to it is versioned.

**Invariant:** Protocol references Core alone, so it can't reach a backend, a store or a server. Enforced by its
project file.

**Invariant:** an exception's message never reaches the wire. An error or a refusal carries a `Sentence` (Core), which
only an interpolated string of numbers, services, contacts and other sentences, or a constant, can make, so the build
refuses one made from a string held in a variable (CA1857). CA1857 checks calls as written, so code must not call
`AppendLiteral` itself or pass `Sentence.Of` as a method group. An `account_failed` error carries a `CodeWord` instead,
whose shape leaves no room for a path or a phone number. `ProtocolPrivateTextChecks` holds the rule over every
transport.

**Invariant:** enums travel as strings. Enforced by `ProtocolJson`, whose enum converter refuses integer values.

**Invariant:** a mutation runs at most once per client operation id, across reconnects and server restarts. Enforced
by `OperationJournal` and `ProtocolJournalChecks`.

### MessageLink.Client

The client composition: the replica of the server's shared rows (`ReplicatedStateStore`), the port set
(`ClientPorts`), the server view and the outbox followers, up to the inbox, the private-reading gate, search and the
realtime feed (`ComposedClient`). The Windows app and mlink are both built from it.

**Invariant:** a client never composes the providers' feed. Only servers do, and a client reads a proxy over the
server's event log. Enforced by `ProtocolEventChecks`.

**Invariant:** the replica keeps nothing that leads to a send. A replica write that is sent again after a reconnect is
a `state.put`, never a provider mutation. Enforced by its constructor, which takes only the connection's view
(`ProtocolClient.View`, an object of its own that asks the server nothing and can't be cast back to the client) and
`ISharedState`, and by `ProtocolSharedStateChecks`, which finds no field of the replica holding the protocol client or
anything made over it.

### MessageLink.Backends

One backend per service, behind Core's ports, and the helper transport (`HelperSlot`, `HelperConnection`,
`HelperRequests`). The helper transport is an API boundary: one JSON line per frame over the helper's inherited
standard input and output, with no listener, no shell and no secrets in arguments. `ProviderAccounts` holds every
account of each account kind (`AccountKind`, one beside each service's backend), and the server reaches an account's
restore, sign-in, restart, feed and stop only through its kind.

**Invariant:** Instagram's and Messenger's conversation lists live in a `ChatListHolder`, which alone decides when the
list saved last time stands in: never once a helper has read one or the account signed out. Enforced by
`ChatListHolderChecks` and each service's saved-list check in `InstagramRestoreChecks` and `MessengerFixChecks`.

**Invariant:** Backends builds for plain `net10.0` and runs on Linux. Its few `kernel32` calls, the helper job and the
package paths, sit behind `OperatingSystem.IsWindows()`. The target framework and the Linux image build enforce the
first part. The guard is not enforced: take care.

**Invariant:** on Windows a helper never outlives its host. Each helper joins a kill-on-close job. Enforced by
`HelperLifecycleChecks`.

**Invariant:** helpers start only through `HelperConnection`, with the transport rules above. Not enforced: take care.

**Invariant:** the transport alone decides what a failed helper call did (`HelperOutcome`): never begun, refused, or
unknown. `HelperRequests` knows whether the frame was written, and `HelperErrorCodes` lists which codes are definite
refusals, read from each helper's Go source. `HelperFailure` turns that outcome into a not-sent, refused or unknown
`SendException` and gives every service the one log-safe word for a failure (`Reason`); a backend supplies only its
sentences. Enforced by `HelperOutcomeChecks`.

**Invariant:** what happens when a helper stops by itself belongs to its `HelperSlot` (`HelperRecovery`): taking only
the current helper's stop, the budget and its return, the pause before each attempt, standing aside for a helper put
in place since, and when a recovery ends. Each service supplies its resume, the facts of its account, and its log
words; its budget and pacing are a `HelperRecoveryPolicy` value, all four side by side. Those values protect the
accounts and are never tuned. Enforced by `HelperRecoveryChecks`.

**Invariant:** a helper account's availability (`HelperAvailability`) is decided only by its `HelperSlot`, from the
facts its backend gives: whether a session is saved, whether a sign-in is under way, and the service's refusal code.
Health, a send's answer, a read's failure, a Restart's refusal and the Disconnected and Restarted announcements all
come from it; a backend supplies only its facts and its own sentences. Google Messages' health shows the phone link
instead. Enforced by `HelperSlotChecks` and `RestartCaseChecks`.

**Invariant:** each service reads its helper's refusal codes in one place, the `HelperRefusals` its slot holds: whether
another attempt can help, the health reason when only the person can, and the sentence the account shows. Recovery's
final attempt, health and a restart's wording (`HelperRestarts.Describe`) all read it, and nothing outside the service
branches on its codes. Enforced by `HelperRestartChecks`, `InstagramRestoreChecks` and `MessengerFixChecks`.

**Invariant:** chunked media crosses to and from a helper only through `HelperMediaTransfer`: the chunk checks (a
download whose size changes partway is refused), one upload at a time per service through the send, and a failure
before the send, a cancellation included, reported as never begun. Each service supplies its chunk size, limits and
meaning of an empty file (`HelperMediaRules`). Enforced by `HelperMediaTransferChecks`; that no backend stages around
it is not enforced: take care.

**Invariant:** directory searches are paced in the backend for every caller, not only the window. Enforced by
`PacedDirectorySearch` and its checks in `NewChatDirectoryChecks` and `InstagramGuardChecks`.

### MessageLink.Server

The server engine: `ProtocolServer` composes the stores, backends, journal, event log and uploads.
`ProtocolServer.Compose` is the one assembly step, shared by both servers and the sample server. `SharedStateStore` is
the one authoritative copy of the shared state. `ServerScheduledSends`, `ServerUnsettledSends`, history, backups and
multiple accounts live here. `SavedContactNames`, applied as the history builds its list rows, shows a name the
phone just saved on that number's one-to-one Google Messages and Google Voice rows until the service shows its own or
an hour passes. Its names are kept in memory; a row built with one sits in the list copy until built again.
`ComposedServer` (`Composition`) runs a server: the start's restore paced by the `RestoreLedger`, the daily backup,
Google's sign-in keepers, an account's sign-in under its lifecycle lock, and the stop's order once the doors have
closed.

**Invariant:** one host per data root, so two processes never run the same accounts. Enforced at run time by
`ServerLease`, an operating-system lock on `host.lock`. `ProtocolLocalChecks` checks that the window takes no lease.

**Invariant:** an interrupted send is never resent. Its outcome is unknown, so the server records it in
`ServerUnsettledSends` and only the service's own copy or the journal settles it. Enforced by `OutboxLifecycleChecks`
and `ProtocolJournalChecks`.

**Invariant:** servers never replicate to each other. Changing servers is a backup restore and then signing in. Not
enforced: take care.

### MessageLink.Server.Network

The network door (`NetworkServer`), the server page (`ServerPage`), pairing, joins, device tokens and push.

**Invariant:** nothing behind the door is reachable without a device token or the open pairing code, and Kestrel gets
no log provider, so nothing a peer sends reaches a log. Enforced by `DoorAdmissionChecks`.

### MessageLink.Server.Windows and MessageLink.Server.Linux

The two hosts. Windows adds the named pipe, the tray, sign-in windows and package watching. Linux adds Chrome for
Google sign-in, the tailnet door and SkiaSharp photo work. Both compose `MessageLink.Server` and
`MessageLink.Server.Network`. Each run supplies only its doors, its log, the thread its Google keepers run on
(`IServerKeepers`) and how long its stop waits for a backup.

**Invariant:** behavior that both servers serve lives in `MessageLink.Server`, and a host adds only platform pieces.
Not enforced: take care. `WindowsServerChecks` and `LinuxServerChecks` cover each host's own part.

### MessageLink.Windows

Windows-only platform code: WebView2 Google sign-in, protected state, photo and video helpers, the Windows helper
starts.

**Invariant:** Core, Client and Backends never reference it. Enforced by their project files.

### MessageLink.App

The WinUI 3 window. It is always a client: `HostingMode` has only `Sample` (invented data for the welcome, previews and
probes) and `Local` (a client of a server).

**Invariant:** the window starts no helper and takes no host lease. Enforced by `HostingMode` and
`ProtocolLocalChecks`.

**Invariant:** WebView2 is used only for sign-in and the PC's server page. Not enforced: take care.

### MessageLink.Terminal

`mlink`, a terminal client built from the client composition. It joins a server like a phone does.

**Invariant:** mlink reaches services only through a server's protocol, and its sends are real. Not enforced: take
care, and test against the sample server.

### Go helpers

`helpers/GoogleMessages`, `helpers/Messenger`, `helpers/GoogleVoice` and `helpers/Instagram` each hold a pinned Go
helper built on the mautrix bridges (mautrix-gmessages, mautrix-meta, mautrix-gvoice). `helpers/Tailnet` is the
tailnet door. `third_party` holds vendored library copies. `docs/development.md` covers building them.

**Invariant:** the Instagram helper's `--read-only` mode can't change anything on the account. Enforced by
`readonly_test.go`.

### Hermes

`MessageLink.Backends/Services/Hermes`: `HermesClient` over `HttpClient`, with no helper. `HermesThreadCommit` is the
only way a Hermes thread changes.

**Invariant:** the contract harness never calls a real Hermes server unless asked. Enforced by its `Program.cs`, which
runs `HermesLiveChecks` only under `--hermes-live`.

### android

The Android client in Kotlin and Compose, package `com.natvlabs.messagelink`. It speaks the same protocol through the
network door or the tailnet door, and keeps an inbox cache between runs. `docs/android.md` is its guide.

**Invariant:** its protocol checks run against the sample server only. Enforced by `android/Test-Protocol.ps1`.

### tests and tools

- `tests/MessageLink.ContractTests` is the contract harness. One suite proves both servers answer the same.
- `tools/MessageLink.SampleServer` is a server over made-up people, for development only. It assembles through
  `ProtocolServer.Compose`, as the real servers do.
- `tools/MessageLink.WindowsChecks` holds checks that need Windows' own APIs.
- `website` is the plain HTML website, published by `.github/workflows/website.yml`.

**Invariant:** a check that takes over 5 s fails with `SLOW`. Enforced by `HarnessIsolation.Budget`.

## Cross-cutting concerns

### Protocol version negotiation

Each side's first frame is `hello`. The client names its highest and lowest versions, and
`ProtocolVersion.Negotiate` picks the highest both speak or refuses with `protocol_unsupported`. A server answers no
client below `ProtocolVersion.Minimum` (25), and a client accepts no server below `ProtocolVersion.OldestServer` (25),
so code for an older peer never runs. A version below 25 is read only by the catalogue (`ProtocolVersion`,
`SharedCategories`, `ProtocolMethods`, `Frames`), which `ProtocolChecks` holds. A feature newer than 25 checks its own minimum, such as
`ProtocolVersion.ServerBackup`, so an older peer isn't given it. `ProtocolSupportWindowChecks` serves every client
from `ProtocolVersion.Supported` (27) to `ProtocolVersion.Current` as it was, with one approved exception: a client
below 38 reads no scheduled row, because the server, the PC and the phone update together. The app's version number is
separate.

### Adding a protocol method

1. A constant and an `Entry` with its `Since` version in `ProtocolMethods`.
2. A route in the matching `Add...Routes` of `ProtocolDispatcher`. `ProtocolDispatcher.Mismatches` checks routes
   against the catalogue.
3. The port in `ProtocolServices`, filled by `ProtocolServer.Compose` from a positional field of `ServerCoreOptions`,
   so a server that leaves it out fails the build, or by `ServerComposition.Compose` for the real servers alone. What
   differs between the PC and the image is a positional part of `ServerPlatform`. An optional init property is only
   for a capability one host lacks. `ServerCompositionChecks` holds every host to the same parts.
4. The client's proxy in `Proxies.cs` and its member in `ClientPorts`. A proxy or sample left out fails the build.
5. The Android client, if the phone uses it.
6. `docs/protocol.md`, which `ProtocolDocChecks` holds to the catalogue, and the wire fixture when the version
   changes (`ProtocolWire`).

### Adding a shared category

1. An entry in `SharedCategories` (Core) with its name, its fixed row if it has one, its policy and the new
   `ProtocolVersion` that brings it. The entry also says whether only the server writes the rows, whether a store
   follows them in memory, whether a server's backup carries them, and which row an older version kept under the same
   prefix. Add it to `SharedCategories.All`.
2. A `SharedRowCodec` beside the row's type when the server reads or writes the rows (`store.View(codec)`) or a
   client reads them from its replica (`ReplicaCategory.Shared(codec)`). A store over `PrivateState` names the rows
   through the entry.
3. A row sample in `ProtocolSharedCatalogChecks`, then `MESSAGES_CATEGORY_FIXTURE_WRITE=1` to write
   `shared-categories.json`.
4. The same entry in the phone's `SharedKeys`, where `SharedCategoriesTest` holds the list and reads the sample with
   the phone's reader. A row the phone writes goes into `android-shared-rows.json` too (`AndroidSharedRowsChecks`).
5. `docs/protocol.md`: the category table and the row's shape under "Row shapes", which `ProtocolDocChecks` holds to
   the catalogue.

### Rules more than one client shows

Windows, mlink and Android draw the same server state. A rule that decides what more than one of them shows has one
owner, chosen in this order:

1. The server, when the rule decides shared state or must hold while every client is closed. The clients draw its
   result.
2. A JSON case table in the contract harness's `Fixtures`, read by a Windows check and an Android test, when each
   client must work the rule out itself: `account-health.json`, `thread-copy-cases.json`, `send-answers.json`,
   `shown-unread-cases.json`, `inbox-order-cases.json`, `inbox-view-cases.json`, `row-summary-cases.json`,
   `merge-suggestion-cases.json`, `settlement-cases.json`, `conversation-preferences-cases.json`,
   `merged-row-cases.json`, `merge-read-cases.json`, `receipt-cases.json`, `conversation-offers-cases.json`.
3. One client, when only that client shows it.

A comment saying a rule works "as the PC does" is not an owner.

### Rate limits

Limits protect the accounts and aren't tuning knobs. Directory search is paced in `PacedDirectorySearch` and in
Presentation's `RemoteContactSearch`. Instagram's background reads draw from `InstagramReadBudget`. Each helper has its
own resume schedule. Evidence is in `docs/PROVIDERS.md`, Instagram's Decisions section.

### Diagnostics privacy

Logs and diagnostics carry counts, states, one-way tags and allowlisted names. `HelperConnection` logs fixed words,
file names, counts and exit codes, never a helper's output line. `ProtocolDiagnosticsChecks` checks that a helper's
diagnostics carry nothing the helper wrote. `docs/development.md`'s Diagnosis section shows how to read them.

### The outbox

A send gets a client operation id and goes through `OperationJournal`, so asking again is answered rather than done
twice. A send whose answer was lost stays in the outbox until the service's copy of the message or `ops.status`
settles it. One the journal can't settle becomes a `refused:` row in `ServerUnsettledSends`, which every device shows.
See "Outbox" in `docs/GLOSSARY.md`.

### Cancellation

A `cancel` frame signals the request's token and nothing more. A request that hadn't finished answers `cancelled`, and
one that had answers its result. A request that changes something at a service, such as a send, a reaction or a read
mark, outlives its connection for a grace period, so a dropped connection doesn't leave a half-done change.
