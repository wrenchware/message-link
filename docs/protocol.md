# The Message Link protocol

This is the wire contract between a Message Link server and its clients: the Windows app, the Android app and the
terminal client `mlink`. It describes protocol version 39. A client in any language that follows it can talk to either
server (`MessageLinkServer.exe` or the `messages-server` Linux image), because both run the same
[server engine](GLOSSARY.md#terms).

The code is the source of truth. The frames, methods and records live in `src/MessageLink.Protocol`, the network door
in `src/MessageLink.Server.Network`, and the Kotlin client in `android/app/src/main/kotlin/com/wrenchware/messages/protocol`.
Where this document and the code disagree, the code wins and this document is wrong. The contract harness checks that
every method, event kind, account signal, error code and enum value in the Protocol project is named here
([Conformance](#conformance)).

## Contents

1. [Conventions](#conventions)
2. [Transport](#transport)
3. [Admission and joining](#admission-and-joining)
4. [Frames](#frames)
5. [Errors](#errors)
6. [Connection states](#connection-states)
7. [Requests and mutations](#requests-and-mutations)
8. [The event stream](#the-event-stream)
9. [Example exchange](#example-exchange)
10. [Methods](#methods)
11. [Shared records](#shared-records)
12. [String enums](#string-enums)
13. [Limits and timeouts](#limits-and-timeouts)
14. [Versioning](#versioning)
15. [Conformance](#conformance)

## Conventions

The key words MUST, MUST NOT, REQUIRED, SHOULD, SHOULD NOT and MAY are to be read as described in
[RFC 2119](https://www.rfc-editor.org/rfc/rfc2119).

Words with a meaning of their own in this project, such as [replica](GLOSSARY.md#terms),
[revision](GLOSSARY.md#terms), [outbox](GLOSSARY.md#terms), [stand-in](GLOSSARY.md#terms),
[helper](GLOSSARY.md#terms), [network door](GLOSSARY.md#terms) and [tailnet door](GLOSSARY.md#terms), are used as
`docs/GLOSSARY.md` defines them. This document adds:

- **Connection**: one WebSocket between one client and one server, from the upgrade to the close.
- **Scope**: the prefix of conversation ids that one account's connection to its service owns: `google-direct:`,
  `messenger:`, `instagram:`, `hermes:`, or `gvoice:<key>:` for each Google Voice account.
- **Epoch**: a string that names one run of a server's event log, or one life of its shared-state store. A number
  counted under one epoch means nothing under another.
- **Client operation id** (`clientOpId`): a string a client makes for one action a person took, used by the server to
  carry out that action at most once.

### JSON

Every frame is one JSON object in one WebSocket text message, UTF-8.

- Property names are camelCase. A shared row's value is the exception: its property names are PascalCase, as in
  `Fixtures/android-shared-rows.json`.
- Enums are camelCase strings. A number in place of an enum is refused. Scheduled rows name their state and reason
  from protocol 38; before that they were numbers.
- Dates are ISO-8601 strings with an offset, such as `2026-12-04T15:20:00+00:00`.
- A property whose value is null is left out. A reader MUST treat a missing optional property as its default (null,
  false, 0 or an empty list).
- A reader MUST ignore properties it does not know.
- The `t` member that names a frame's kind MAY appear anywhere in the object.

The field tables below use these types: `string`, `integer`, `number`, `boolean`, `date`, `any` (any JSON value),
`T[]` (an array of T), `map<string,T>` (an object whose values are T), and record names, which link to their tables. A
field is **required** when the record declares it with no default and does not allow null. A sender MUST include every
required field. A server answers a request whose params lack a required field with `invalid_request`.

## Transport

### The network door

A server on the network listens for HTTPS on one TCP port, 8787 by default. There is no plain HTTP listener. A client
connects to:

```
wss://<host>[:<port>]/v1/socket
```

- The request MUST be a `GET` of exactly `/v1/socket`, compared case-sensitively, with no query string.
- The request MUST be a WebSocket upgrade, and MUST NOT carry an `Origin` header. A request with `Origin` is answered
  `400`: the door does not serve browsers.
- Each WebSocket text message carries exactly one frame. Binary messages are not used.
- A message MUST NOT be larger than 4 MiB. Either end closes a connection that sends a larger one.
- WebSocket compression is off.
- Both ends ping every 20 seconds and drop a peer that does not answer within 20 seconds.

The server's certificate is self-signed. A client MUST trust it by its SHA-256 fingerprint alone: a certificate whose
fingerprint matches the one the client pinned is accepted whatever its names or chain say, and every other certificate
is refused. The client learns the fingerprint when it joins ([Admission and joining](#admission-and-joining)). A client
MUST finish the TLS handshake and check the pin before it writes the upgrade request, so a token only ever reaches the
pinned server.

The server also answers its own page and a few report paths on the same port, to its home network only. Those are not
part of this protocol. Every other path is `404`.

A server on the owner's Tailscale network is reached the same way through its [tailnet door](GLOSSARY.md#terms), with
the same TLS, the same door and the same frames.

### The local pipe

On Windows, the app reaches the server on the same PC through a named pipe instead. The pipe carries one WebSocket,
upgraded with the same request (`GET /v1/socket` with `Authorization: Bearer`), and then the same frames. Its name is
`MessageLink.Server.` followed by a short hash of the user's identity, so only that user's processes find it. The rest
of this document applies to both transports.

## Admission and joining

The door decides what a connection is before it upgrades it. It reads three headers.

| Header | Value | What the connection is |
| --- | --- | --- |
| `Authorization` | `Bearer <token>` | A paired device. The token is the one the server gave the device when it joined. |
| `X-Messages-Pair` | the pairing code | A new device claiming a token with a one-time code. |
| `X-Messages-Join` | `1` | A new device asking the server's owner to let it join. |

A request with `Authorization` is judged by its token alone, even if it also carries a code. A refused upgrade gets a
status and an empty body, and the connection closes.

| Status | Meaning |
| --- | --- |
| `400` | Not a WebSocket upgrade, or the request carries `Origin`. |
| `401` | No token, a token the server does not know, or a wrong pairing code. The response carries `WWW-Authenticate: Bearer`. |
| `403` | A request to join from outside the server's home network. |
| `404` | Any path other than `/v1/socket`, or a query string. |
| `409` | A request to join while the server has no page ready to answer it. |
| `429` | A pairing code or a request to join tried too soon after another. The code is still good; try later. |
| `503` | The server is stopping. |

A `401` MAY carry the header `X-Messages-Refusal` with the value `restored`: the server was restored from a backup
made before this device joined, so the device has to ask to join again. A client that does not know the header reads it as a plain refusal.

A client MUST treat a `401` for its token, and a certificate that does not match its pin, as final: it stops
reconnecting and tells the person. Every other failure is temporary.

### Pairing with a code

A device with the server's address, fingerprint and pairing code (from the server's log or its page) opens the socket
with `X-Messages-Pair: <code>`, says hello, and makes one call, `pair.claim`. The server answers with the device's id
and token and closes the connection. No other method is served on such a connection.

| `pair.claim` params | Type | Required | Meaning |
| --- | --- | --- | --- |
| `code` | string | yes | The pairing code as the person typed it. Case and dashes don't matter. |
| `deviceName` | string | yes | The name the server lists the device by. The server trims it and cuts it to 64 characters. |

| `pair.claim` result | Type | Required | Meaning |
| --- | --- | --- | --- |
| `deviceId` | string | yes | The device's id on this server. |
| `token` | string | yes | The device's token, in text form. This is the only time it crosses the wire; the server keeps only a hash. |

A wrong, used or expired code is refused, either as a `401` at the door or as `forbidden` from `pair.claim`. The
client MUST keep the token where only it can read it, and MUST NOT log it.

### Asking to join

A device that knows only the server's address may ask the server's owner to let it in (protocol 21, with a finish code
from 22). It opens the socket with `X-Messages-Join: 1` and nothing pinned, records the certificate it sees, says hello,
and makes these calls in this order. Nothing else is served on such a connection.

| Method | Params | Result | What happens |
| --- | --- | --- | --- |
| `pair.join` | `deviceName` (string) | `requestId` (string), `commitment` (string) | The request is open. The server commits to a random value before it sees the device's. |
| `pair.joinNonce` | `requestId`, `clientNonce` (string) | `serverNonce` (string), `expiresSeconds` (integer) | Both ends now work out the same short code from the certificate and both values. The device shows it; the owner's page shows it beside the request. |
| `pair.joinWait` | `requestId` | `proof` (string), `finishSeconds` (integer) | Waits for the owner. On approval the owner's page shows a finish code, and the result carries a proof of it. |
| `pair.joinFinish` | `requestId` | `deviceId`, `token` | Sent once the person typed the finish code on the device and it matched the proof. Only now is the device added. |
| `pair.joinAck` | `requestId` | `{}` | The device kept its token. A device that never says so is removed again. |

The device MUST check that the server's value matches its commitment, and MUST check the typed finish code against the
proof before it asks for its token; it allows three tries. If either check fails it keeps nothing. The owner turning the
request away, the request running out, or the server failing to add the device ends `pair.joinWait` with
`account_failed` and one of the words `join_declined`, `join_expired` or `join_failed`. Once joined, the device pins the
certificate it recorded.

The way the short code and the proof are computed is in `JoinMatch` (`src/MessageLink.Protocol/NetworkEndpoint.cs`). A
second implementation MUST compute them exactly as it does; Android's `Join.kt` does.

### The join link

The server's page hands a new device everything it needs as a link, shown as a QR code for a phone or as a pasted line
for a PC. The link is `https://wrenchware.github.io/message-link/join#v=1&n=…&a=…&f=…&c=…&u=…`: the server's Tailscale
name, its home address, its fingerprint, a pairing code and the Tailscale account. The values are in the fragment, so
the code never reaches a web server. A PC accepts the shorter line of address, fingerprint and code separated by spaces.
`JoinLink` in `src/MessageLink.Protocol/JoinLink.cs` reads and writes both.

## Frames

Every frame has a `t` member naming its kind.

| `t` | Sent by | What it is |
| --- | --- | --- |
| `hello` | both | The first frame each way: versions and names. |
| `req` | client | A call. |
| `res` | server | The answer to one call. |
| `cancel` | client | Asks the server to stop working on a call. |
| `event` | server | One item of the connection's event stream. |

### `hello`

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `protocol` | integer | yes | Client: the highest version it speaks. Server: the version it chose. |
| `app` | string | yes | The sender's application version, for logs and update notices. |
| `minProtocol` | integer | no | Client: the lowest version it can fall back to; absent means only `protocol`. Server: sent with a refusal, the lowest it serves. |
| `client` | string | no | The client's kind: `windows`, `android`, or `terminal` for `mlink`. |
| `server` | string | no | Server only: `messages-server`. |
| `error` | [ProtocolError](#protocolerror) | no | Server only: why it refused the hello (`protocol_unsupported`). |
| `os` | string | no | Client: its operating system in plain words, for the server page's device list. Never acted on. |
| `osVersion` | string | no | Client: the operating system's version, likewise. |
| `model` | string | no | Client: the device's model, likewise. |

### `req`

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `id` | string | yes | The client's name for this call, unique among its open calls on this connection. |
| `method` | string | yes | The method's name, from [Methods](#methods). |
| `params` | object | no | The method's params record. A method with no params, or whose params are all optional, MAY leave it out. |

### `res`

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `id` | string | yes | The `id` of the call it answers. |
| `result` | any | no | The result. A literal `null` is a result. |
| `error` | [ProtocolError](#protocolerror) | no | Why the call failed. |

A `res` carries exactly one of `result` and `error`. A method whose port returns nothing answers `{}`.

### `cancel`

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `id` | string | yes | The call to stop. |

A cancel only signals the call. The call still gets exactly one `res`: `cancelled` if it stopped, or its result if it
had finished.

### `event`

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `seq` | integer | yes | The event's place in the server's sequence, counted from 1 within the epoch. 0 for `progress` and `typing`, which are outside the sequence. |
| `epoch` | string | yes | The run of the server's event log the number belongs to. A new one each time the server starts. |
| `kind` | string | yes | One of the [event kinds](#event-kinds). |
| `payload` | any | no | The kind's record. `resync` has none. |

## Errors

### ProtocolError

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `code` | string | yes | One of the codes below. A client MUST treat a code it does not know as a failure of unknown outcome. |
| `message` | string | yes | A sentence safe to show a person. It never names an account, a path or a service's response. |
| `transient` | boolean | no | The service is putting this right by itself; wait and ask again rather than report it. |
| `outcomeUnknown` | boolean | no | A mutation may or may not have happened. It MUST be reported, never sent again. |
| `done` | boolean | no | The action went through and only what followed it failed. It MUST NOT be offered again. |

### Error codes

| Code | Meaning |
| --- | --- |
| `unavailable` | The service or the server can't do it now: not connected, closing, or too many calls at once from this connection (then `transient`). A call refused this way never ran. |
| `authentication_required` | The service needs the account signed in again. |
| `forbidden` | Not allowed: a page-only method from a device, or a refused pairing code. |
| `unsupported` | The service doesn't offer this for this conversation or account. |
| `rate_limited` | The service is limiting requests. |
| `invalid_response` | The service's answer could not be read. |
| `server_error` | The service reported its own failure. |
| `not_ready` | The service is still connecting, or (a held-only read) the server doesn't hold what was asked yet. Ask again later. |
| `send_failed` | A send was refused and did not go. |
| `outcome_unknown` | A send may or may not have gone. Report it; never resend it. |
| `first_message_required` | The service starts this conversation only with a first message (`contacts.startWithMessage`). |
| `not_supported` | This server or this connection's version doesn't offer the method. |
| `cancelled` | The call was cancelled before it finished. |
| `account_failed` | A connect, sign-in, removal or join was refused with a fixed code word, which `message` carries instead of a sentence. Words the server itself uses: `not_on_this_host`, `account_moved_away`, `remove_unknown`, `remove_not_offered`, `join_declined`, `join_expired`, `join_failed`. |
| `invalid_request` | The frame or its params are malformed, a required field is missing, the request came before `hello`, or its `id` is already in use. |
| `unknown_method` | The server knows no method by that name. |
| `protocol_unsupported` | The hello offered no version the server serves. Sent in a `hello`, not a `res`. |
| `internal` | Something failed on the server. The message is a fixed sentence. |

## Connection states

A client moves through these states in order. The server's side of each is the same on both transports.

1. **Connect.** Open TCP, then TLS, and check the server's certificate against the pin. A client SHOULD give up an
   attempt that has not finished the upgrade within 5 seconds.
2. **Authenticate.** Send the upgrade request with `Authorization: Bearer <token>` (or a pairing or join header,
   [Admission and joining](#admission-and-joining)). The door answers with an error status, or upgrades.
3. **Negotiate.** The client MUST send `hello` first, with the highest version it speaks in `protocol` and the lowest it
   accepts in `minProtocol`. The server chooses the highest version both speak and answers with its own `hello` naming
   it. The server serves 25 through 39. If there is no common version, or the server holds an account that needs a newer
   client (an added account beside a service's first needs 30), it answers a `hello` with `error`
   `protocol_unsupported` and no common version, and serves nothing more. A client MUST then stop and ask the person to
   update; it MUST NOT reconnect in a loop. A client MUST likewise refuse a server whose chosen version is below the
   oldest it accepts (Windows, Android and `mlink` refuse servers below 25). A `req` sent before `hello` is answered
   `invalid_request`. A client SHOULD give up a connection whose hello is not answered within 10 seconds.
4. **Subscribe.** Call `events.subscribe`, with the last `epoch` and `seq` the client handled when it has them. The
   answer says whether the stream resumes or starts with a `resync`. Subscribing before reading means no change can fall
   between the read and the stream.
5. **Sync.** Bring the client's copies up to date. A client that keeps a [replica](GLOSSARY.md#terms) of the shared
   state calls `state.sync` from its position until `more` is false. A client that keeps the conversation list and
   messages calls `history.feed` from its revision until `more` is false. A client that was handed a `resync`, or holds
   nothing, does both from the start. It also sends `client.state` once.
6. **Live.** Apply `event` frames as they arrive ([The event stream](#the-event-stream)) and make calls as the person
   acts. A `shared` event advances the replica, a `history` event patches a copy whose revision matches, and a `row`
   event replaces a conversation's list row.
7. **Reconnect.** When the connection drops, reconnect after a pause that starts at 250 ms and doubles to at most 10
   seconds. Resume from step 1 with the last `epoch` and `seq`. A read whose answer never came MAY be asked again on
   the new connection; a mutation MUST NOT be. Ask `ops.status` about each mutation whose answer never came
   ([Requests and mutations](#requests-and-mutations)). A final refusal (a refused token, a pin mismatch, a version
   refusal) ends this loop.

## Requests and mutations

- A client MAY have many calls open at once. The server runs each on its own and answers in whatever order they finish.
- The server accepts at most 256 unanswered calls per connection. One more is answered `unavailable` with `transient`,
  before anything runs.
- A method newer than the connection's version is answered `not_supported`, before its params are read.
- Some methods are the server page's alone: account sign-in and removal, backups, new pairing codes and
  join links. On a server with paired devices, a device that calls one is answered `forbidden`. The tables below mark
  them **page**.

### Mutations

A **mutation** is a method marked as such in the catalogue: one that asks a service to do something a person would
notice, such as a send, a reaction or a sign-in. Its params carry `clientOpId`.

- A client MUST make a new `clientOpId` for each action a person takes, and MUST reuse it when it asks again about that
  same action. It MUST NOT reuse one for a different action.
- The server carries out a `clientOpId` at most once. A repeat while it runs waits for it; a repeat after it ends gets
  the first answer.
- A provider change that has started keeps running for up to 2 minutes after its connection closes, so the journal can
  record what happened.
- When a connection drops before a mutation's answer, the client MUST NOT send the mutation again. It asks
  `ops.status` with the same `clientOpId` on its next connection. `running` means ask again later; `done` carries the
  stored result; `failed` carries the stored error; `unknown` means the server has no record (never seen, or older than
  24 hours). A send that was interrupted after it started is `failed` with `outcome_unknown`: report it as possibly sent.
- Read a `failed` error as a mutation's own answer, with one difference. Marked `done`, whatever its code, the mutation
  happened. With `outcome_unknown` as its code or its flag, with `internal`, or with a code the client doesn't know, it
  may have happened. Any other code means it did not. That includes `cancelled`, which the server records when it
  stopped before it asked the service. A `failed` with no error may have happened. `tests/MessageLink.ContractTests/Fixtures/settlement-cases.json` lists every
  case, and both clients are held to it.
- A client SHOULD stop asking about an operation still `running` after 3 minutes and report it as unknown.

Methods marked **read** in the tables are not journaled. Many of them still change something (`state.put`,
`chats.markRead`, `push.register`), but each is safe to repeat: a read marker is a watermark, a shared write carries its
own id, a registration replaces the last.

## The event stream

`events.subscribe` starts the connection's event stream. One stream runs per connection; subscribing again replaces it.
The answer comes first, then `event` frames.

The server numbers its events from 1 within an epoch and keeps the newest 4096. On subscribe:

- With no `since` and `epoch`, the stream starts with a `resync`.
- With the epoch of the server's current run and a `since` it still holds, the server replays every event after `since`,
  then carries on live. `resync` in the answer is false.
- With another epoch, or a `since` the server no longer holds, the stream starts with a `resync`.

A `resync` means: anything may have changed, read it all again. Its `seq` is the number after which live events
continue, so the client sets its cursor to it. Every `resync` is followed by a `state` event carrying the server's
current state. The opening of every stream, a replay or a `resync`, ends with that `state` event, numbered with the
answer's `head`. A client that falls 1024 events behind is given a `resync` in place of what it missed.

A client SHOULD remember the last `epoch` and `seq` it handled, across runs, and resume from them. It MUST skip a kind it
does not know: a newer server may add kinds, and a server never sends a connection a kind or a signal newer than its
version.

### Event kinds

| Kind | Since | In the sequence | Payload | Meaning |
| --- | --- | --- | --- | --- |
| `realtime` | 1 | yes | [RealtimeEvent](#realtimeevent) | A service connected or disconnected, or a conversation or message changed. |
| `resync` | 1 | yes | none | Everything may have changed: read it all again. |
| `state` | 1 | yes | [ServerState](#serverstate) | The server's current state, whenever it changes and after every `resync`. |
| `account` | 1 | yes | [AccountSignal](#accountsignal) | A fact about an account or the server that no state shows. |
| `progress` | 1 | no | [ProgressPayload](#progresspayload) | A running mutation's progress, to the connection that made it, before its answer. |
| `typing` | 1 | no | [TypingUpdate](#typingupdate) | Who is typing in one conversation. Only to a connection that subscribed with `typing`. |
| `caughtUp` | 1 | yes | [CaughtUpNotice](#caughtupnotice) | A service caught up on messages after connecting. |
| `shared` | 2 | yes | [SharedChange](#sharedchange) | One commit to the shared state. |
| `history` | 24 | yes | [HistoryChange](#historychange) | One change to the server's copy of a conversation, with the changed messages. |
| `row` | 25 | yes | [HistoryRowChange](#historyrowchange) | One conversation's list row as the server keeps it now. |

`progress` and `typing` have `seq` 0, are never replayed, and a slow connection sees only the newest `typing` snapshot of
each conversation. A kind held back from an older connection still uses up its place in the sequence.

A `history` event follows the `realtime` event that caused it. A client whose copy of the conversation is at the
event's `from` applies its messages and removals and is then at `to`. Any other client, or any client when `truncated`
is true, calls `history.sync` from what it holds. A client applies a `shared` event to its replica as it reads the frame.

### Account signals

The `account` event's `name` is one of these.

| Name | Since | Meaning |
| --- | --- | --- |
| `sims` | 1 | The phone's SIMs changed (Google Messages). |
| `defaultSmsApp` | 1 | Whether Google Messages is the phone's default SMS app changed; `value` is the new answer. |
| `renumbered` | 1 | The service renumbered its conversations (Google Messages); `value` says whether they are now renumbered. |
| `reconnectAbandoned` | 1 | Instagram stopped trying to reconnect. |
| `backup` | 26 | The server's backup changed how it stands; read `server.backup.status` again. `value` says whether a good backup was made in the last two days, or backups are off. |
| `push` | 27 | The server's pushes were turned on or their settings replaced; an open phone asks `push.offer` again. |
| `phoneContacts` | 29 | Contacts saved through the phone changed: a phone turned the setting on or off, or a request was submitted or answered. |

## Example exchange

A phone that has connected before reconnects, catches up, receives a new message and marks it read. Frames from the
client are marked `>`, from the server `<`. Ids, revisions and the row are shortened.

1. The phone opens TLS to `wss://192.168.1.20:8787/v1/socket`, checks the pin, and sends the upgrade with
   `Authorization: Bearer <token>`. The door answers `101 Switching Protocols`.
2. The phone says hello; the server chooses 38.

   ```json
   > {"t":"hello","protocol":38,"minProtocol":25,"app":"0.1.3809","client":"android","os":"Android 17"}
   < {"t":"hello","protocol":38,"app":"0.1.514","server":"messages-server"}
   ```

3. The phone subscribes from where it stopped. The server restarted since, so the epoch differs and the stream starts
   over.

   ```json
   > {"t":"req","id":"1","method":"events.subscribe","params":{"since":5120,"epoch":"9f2c","typing":true}}
   < {"t":"res","id":"1","result":{"epoch":"b71e","head":88,"resync":true}}
   < {"t":"event","seq":88,"epoch":"b71e","kind":"resync"}
   < {"t":"event","seq":88,"epoch":"b71e","kind":"state","payload":{"scopes":[{"scope":"google-direct:","connected":true,"configured":true,"health":"connected"}],"...":"..."}}
   ```

4. The phone reads the shared rows and the list again. Its shared position is in the same store epoch, so `state.sync`
   resumes; its history revision is from an earlier store, so `history.feed` starts over.

   ```json
   > {"t":"req","id":"2","method":"state.sync","params":{"since":{"epoch":"s1","rev":4410}}}
   > {"t":"req","id":"3","method":"history.feed","params":{"since":"h3.20511"}}
   < {"t":"res","id":"2","result":{"epoch":"s1","rev":4412,"reset":false,"rows":[{"key":"draft:3F1A","rev":4412,"deleted":true}],"more":false}}
   < {"t":"res","id":"3","result":{"revision":"h4.310","reset":true,"rows":[{"id":"google-direct:17","unreadCount":0,"...":"..."}],"removedRows":[],"changes":[],"more":false}}
   > {"t":"req","id":"4","method":"client.state","params":{"presence":true,"busy":false,"privateReading":[],"linkPreviews":true}}
   < {"t":"res","id":"4","result":{}}
   ```

5. A message arrives. The server sends what happened, then the change to its copy, then the conversation's new row.

   ```json
   < {"t":"event","seq":90,"epoch":"b71e","kind":"realtime","payload":{"kind":"messageChanged","chatId":"google-direct:17","ids":["m981"],"isNewMessage":true}}
   < {"t":"event","seq":91,"epoch":"b71e","kind":"history","payload":{"chatId":"google-direct:17","from":"h4.310","to":"h4.311","messages":[{"id":"m981","chatId":"google-direct:17","text":"On my way","isOutgoing":false,"...":"..."}],"removed":[]}}
   < {"t":"event","seq":92,"epoch":"b71e","kind":"row","payload":{"chatId":"google-direct:17","row":{"id":"google-direct:17","unreadCount":1,"...":"..."}}}
   ```

   The phone's copy is at `h4.310`, so it applies the message and is at `h4.311` with no call.

6. The person opens the conversation. The phone marks the newest message read. `admitted` says the phone's own
   private-reading gate let the read through.

   ```json
   > {"t":"req","id":"5","method":"chats.markRead","params":{"chatId":"google-direct:17","messageId":"m981","admitted":true}}
   < {"t":"res","id":"5","result":{}}
   ```

7. When the service reports the conversation read, the server sends its row again, now with `unreadCount` 0. Every
   other connected client of the server receives the same events.

   ```json
   < {"t":"event","seq":93,"epoch":"b71e","kind":"realtime","payload":{"kind":"chatChanged","ids":["google-direct:17"]}}
   < {"t":"event","seq":94,"epoch":"b71e","kind":"row","payload":{"chatId":"google-direct:17","row":{"id":"google-direct:17","unreadCount":0,"...":"..."}}}
   ```

## Methods

Each area below lists its methods, then the fields of their params and results. In the method tables, **Since** is the
protocol version that brought the method, **read** and **mutation** say whether it is journaled
([Requests and mutations](#requests-and-mutations)), and **page** marks a method a device is refused on a server with
paired devices. A params or result record used by more than one area is in [Shared records](#shared-records).

These small params records are used throughout.

| Record | Field | Type | Required | Meaning |
| --- | --- | --- | --- | --- |
| ChatIdParams | `chatId` | string | yes | A conversation's id. |
| MessageIdParams | `chatId` | string | yes | The conversation. |
| | `messageId` | string | yes | A message in it. |
| AccountIdParams | `accountId` | string | yes | An account's id, as `accounts.list` gives it. |
| AccountOpParams | `clientOpId` | string | yes | The action's [client operation id](#mutations). |

Every mutation's params carry `clientOpId` (string, required) beside the fields listed for it.

### Connection and event stream

| Method | Since | Kind | Params | Result |
| --- | --- | --- | --- | --- |
| `events.subscribe` | 1 | read | EventsSubscribeParams | EventsSubscribed |
| `events.unsubscribe` | 1 | read | none | `{}` |
| `ops.status` | 1 | read | OpStatusParams | OpStatus |
| `client.state` | 1 | read | ClientStateParams | `{}` |
| `backend.discover` | 1 | read | none | BackendInfo |

`events.unsubscribe` ends the connection's stream and is safe when there is none.

| EventsSubscribeParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `since` | integer | no | The last `seq` the client handled. Absent with `epoch` for a first subscription. |
| `epoch` | string | no | The epoch that `since` belongs to. |
| `typing` | boolean | no | Send `typing` frames for the people in the user's conversations. |

| EventsSubscribed | Type | Required | Meaning |
| --- | --- | --- | --- |
| `epoch` | string | yes | The server's current epoch. |
| `head` | integer | yes | The server's newest `seq` now. |
| `resync` | boolean | yes | The stream starts with a `resync` instead of replaying what the client missed. |

| OpStatusParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `clientOpId` | string | yes | The mutation to ask about. |

| OpStatus | Type | Required | Meaning |
| --- | --- | --- | --- |
| `state` | [OpState](#string-enums) | yes | `running`, `done`, `failed`, or `unknown` when the server has no record. |
| `result` | any | no | The stored result of a `done` operation. |
| `error` | [ProtocolError](#protocolerror) | no | The stored error of a `failed` one. |

`client.state` tells the server what only the client knows. A client MUST send it once after each connect and again
whenever a value changes. The server keeps the newest per connection, and combines its connections: present and busy if
any is, a service read privately if any connection says so, link previews only if every connection allows them. A
request that leaves out one of the four required fields is refused, and the connection's previous state stands.

| ClientStateParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `presence` | boolean | yes | A Message Link window is shown, not minimized, and the session is not locked. |
| `busy` | boolean | yes | A dialog is open in the main window. The server puts off a Google sign-in renewal while true. |
| `privateReading` | string[] | yes | The services read here without telling the service, by the words `google-messages`, `messenger`, `instagram` and `google-voice`. |
| `linkPreviews` | boolean | yes | The person's "load link previews" setting. |
| `active` | boolean | no | A PC only: someone is at it and would see a new message as a banner, so a phone's push arrives silently. |

| BackendInfo | Type | Required | Meaning |
| --- | --- | --- | --- |
| `name` | string | yes | The backend's name. |
| `version` | string | yes | Its version. |
| `hasEventEndpoint` | boolean | yes | It has an event feed. |

### Conversations

| Method | Since | Kind | Params | Result |
| --- | --- | --- | --- | --- |
| `accounts.list` | 1 | read | none | [ChatAccount](#chataccount)[] |
| `chats.list` | 1 | read | ChatsListParams | [Page](#page) of [ChatSummary](#chatsummary) |
| `chats.sync` | 23 | read | ChatsSyncParams | ChatsSyncResult |
| `chats.get` | 1 | read | ChatIdParams | [ChatSummary](#chatsummary) |
| `chats.settings` | 1 | read | ChatIdParams | ChatSettings |
| `chats.sendPermission` | 1 | read | ChatIdParams | [SendPermission](#sendpermission) |
| `chats.attachmentPermission` | 1 | read | ChatIdParams | [SendPermission](#sendpermission) |
| `chats.canMarkRead` | 1 | read | ChatIdParams | boolean |
| `chats.markRead` | 1 | read | MarkReadParams | `{}` |
| `chats.set` | 1 | mutation | ChatSetParams | [ChatSummary](#chatsummary) |
| `chats.delete` | 1 | mutation | ChatIdParams | `{}` |

`chats.list` pages the conversation list from newest; `chats.sync` reads what changed after a list revision.
`history.feed` (protocol 25) replaces both for a client that keeps the server's list and messages together.

| ChatsListParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `olderThan` | string | no | A page's `oldestCursor`, to read the page after it. Absent for the first page. |

| ChatsSyncParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `since` | string | no | The list revision the client holds. Absent reads the whole list. |
| `page` | string | no | The `nextPage` of an answer that did not fit in one. |
| `recheck` | string[] | no | Conversation ids to read again whatever their revision. |

| ChatsSyncResult | Type | Required | Meaning |
| --- | --- | --- | --- |
| `items` | [ChatSummary](#chatsummary)[] | yes | Rows that are new or changed. |
| `removed` | string[] | yes | Ids of rows that left the list. |
| `reset` | boolean | yes | `items` is the whole list and replaces what the client holds. |
| `revision` | string | no | The revision to commit once applied. |
| `nextPage` | string | no | Ask again with this `page` for the rest. |
| `restart` | boolean | no | The read could not carry on; start it again from the beginning. |
| `unavailableScopes` | string[] | no | Scopes that did not answer; keep their rows as they were. |

| ChatSettings | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chat` | [ChatSummary](#chatsummary) | yes | The conversation as it stands. |
| `canArchive` | boolean | yes | The service lets it be archived. |

`chats.markRead` is a watermark and is not journaled. `admitted` and `explicit` carry the client's private-reading
choice. For a conversation the person reads privately, the server tells the service only about a read that has both;
for every other read it decides by its own view of the choice.

| MarkReadParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `messageId` | string | yes | The newest message read. |
| `admitted` | boolean | no | The client's private-reading gate let this read through. Absent means no. |
| `explicit` | boolean | no | The person asked for this read by name. Absent means the read is automatic. |

| ChatSetParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `setting` | [ChatSetting](#string-enums) | yes | Which setting. |
| `value` | boolean | yes | On or off. |

### Messages

| Method | Since | Kind | Params | Result |
| --- | --- | --- | --- | --- |
| `messages.page` | 1 | read | MessagesPageParams | [Page](#page) of [ChatMessage](#chatmessage) |
| `messages.resolve` | 1 | read | MessageIdParams | [ChatMessage](#chatmessage) |
| `messages.peek` | 1 | read | MessageIdParams | [ChatMessage](#chatmessage) |
| `messages.peekWhole` | 1 | read | MessageIdParams | [ChatMessage](#chatmessage) |
| `messages.actionOptions` | 1 | read | MessageIdParams | MessageActionOptions |
| `messages.loadLinkPreviews` | 1 | read | LinkPreviewsParams | `{}` |
| `messages.send` | 1 | mutation | SendTextParams | [SendReceipt](#sendreceipt) |
| `messages.reply` | 1 | mutation | ReplyParams | [SendReceipt](#sendreceipt) |
| `messages.react` | 1 | mutation | ReactParams | `{}` |
| `messages.edit` | 1 | mutation | EditParams | `{}` |
| `messages.delete` | 1 | mutation | DeleteParams | `{}` |

`messages.resolve` finds the service's copy of a message the client sent, by the id its receipt named.
`messages.peek` reads one message as a notification shows it; `messages.peekWhole` reads it whole.

| MessagesPageParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `olderThan` | string | no | A page's `oldestCursor`. Absent for the newest page. |

| MessageActionOptions | Type | Required | Meaning |
| --- | --- | --- | --- |
| `canReply` | boolean | yes | A reply to this message is possible. |
| `addReactions` | string[] | yes | The reactions that can be added. |
| `removeReactions` | string[] | yes | The user's reactions that can be removed. |
| `canEdit` | boolean | no | The message can be edited. |
| `canDeleteForMe` | boolean | no | It can be removed for the user only. |
| `canDeleteForEveryone` | boolean | no | It can be unsent for everyone. |
| `maxEditLength` | integer | no | The longest edit the service takes. |
| `anyReaction` | boolean | no | Any emoji may be used as a reaction, not only `addReactions`. |

| LinkPreviewsParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `messageIds` | string[] | yes | The messages whose link cards to load. |

| Mutation params | Field | Type | Required | Meaning |
| --- | --- | --- | --- | --- |
| SendTextParams | `chatId` | string | yes | The conversation. |
| | `text` | string | yes | The message. |
| ReplyParams | `chatId` | string | yes | The conversation. |
| | `messageId` | string | yes | The message answered. |
| | `text` | string | yes | The reply. |
| ReactParams | `chatId` | string | yes | The conversation. |
| | `messageId` | string | yes | The message reacted to. |
| | `reaction` | string | yes | The reaction's key, usually an emoji. |
| | `remove` | boolean | yes | Take the reaction away instead of adding it. |
| EditParams | `chatId` | string | yes | The conversation. |
| | `messageId` | string | yes | The message edited. |
| | `originalText` | string | no | The text the edit was made from, when known. |
| | `text` | string | yes | The new text. |
| DeleteParams | `chatId` | string | yes | The conversation. |
| | `messageId` | string | yes | The message. |
| | `forEveryone` | boolean | yes | Unsend for everyone rather than remove for the user. |

### History

The server keeps a whole copy of every conversation from its newest message back to as far as anyone has read
(protocol 24). A [revision](GLOSSARY.md#terms) is `<epoch>.<number>`; the server numbers every change it makes to a
copy. A revision of another epoch, or older than the conversation's last reset, is answered with a reset: replace the
copy, don't patch it.

| Method | Since | Kind | Params | Result |
| --- | --- | --- | --- | --- |
| `history.feed` | 25 | read | HistoryFeedParams | HistoryFeedResult |
| `history.sync` | 24 | read | HistorySyncParams | HistorySyncResult |
| `history.older` | 24 | read | HistoryOlderParams | HistoryOlderResult |
| `history.changes` | 24 | read | HistoryChangesParams | HistoryChangesResult |
| `history.verify` | 25 | read | HistoryVerifyParams | HistoryVerifyResult |
| `history.mirror` | 25 | read | HistoryMirrorParams | HistoryMirrorResult |
| `history.held` | 1 | read | HistoryHeldParams | HeldHistory |
| `history.window` | 1 | read | HistoryWindowParams | HistoryWindowReply |
| `history.windowRefresh` | 1 | read | WindowRefreshParams | WindowRefreshed |
| `history.canReadWindow` | 1 | read | ChatIdParams | boolean |

`history.feed` is how a client catches up: the list rows and the messages together, in one order, with no read per
conversation.

| HistoryFeedParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `since` | string | no | The revision the client's list and copies reached. Absent, or of another epoch, starts over. |
| `page` | string | no | The `next` of a start-over that did not fit in one answer. |
| `limit` | integer | no | The most rows and messages to carry. 500 when absent, at most 2000. |

| HistoryFeedResult | Type | Required | Meaning |
| --- | --- | --- | --- |
| `revision` | string | yes | Commit it once everything in the answer is applied. |
| `reset` | boolean | yes | A start-over: the rows that follow, through every `next`, replace the client's list, and each copy it holds is read again with `history.sync` when next opened. |
| `rows` | [ChatSummary](#chatsummary)[] | yes | List rows that replace the client's. |
| `removedRows` | string[] | yes | Conversations that left the list; their copies go too. |
| `changes` | [HistoryChange](#historychange)[] | yes | Changes to copies, each applied to a copy whose revision has reached the change's `from`. |
| `more` | boolean | no | Ask again from `revision` at once. |
| `next` | string | no | Pass as `page` to read the rest of a start-over. |

| HistorySyncParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `since` | string | no | The revision of the client's copy. Absent asks for the newest messages. |
| `limit` | integer | no | How many newest messages for a copy with no revision. 50 when absent, at most 200. |
| `heldOnly` | boolean | no | Protocol 34: answer only from what the server holds, `not_ready` when it holds nothing. Never reads the service. |

| HistorySyncResult | Type | Required | Meaning |
| --- | --- | --- | --- |
| `revision` | string | yes | Commit it with what was applied. |
| `reset` | boolean | yes | `messages` are the newest, oldest first, and replace the copy. |
| `messages` | [ChatMessage](#chatmessage)[] | yes | On a reset, the newest messages; otherwise the messages changed after `since`, oldest change first. A changed message older than the copy's oldest is one the client hasn't read yet: leave it. |
| `removed` | string[] | yes | Ids of messages that went. |
| `moreOlder` | boolean | yes | Something lies before the oldest message of a reset. |
| `complete` | boolean | yes | The service has nothing older at all. |

| HistoryOlderParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `beforeTimestamp` | date | yes | The client's oldest message's time. |
| `beforeSortKey` | string | yes | Its sort key. |
| `beforeId` | string | yes | Its id. |
| `limit` | integer | no | How many. 50 when absent, at most 200. |
| `heldOnly` | boolean | no | Protocol 33: only what the server holds, never read further from the service. |

| HistoryOlderResult | Type | Required | Meaning |
| --- | --- | --- | --- |
| `messages` | [ChatMessage](#chatmessage)[] | yes | Oldest first, directly before the message named. |
| `more` | boolean | yes | Something is still before them. |
| `complete` | boolean | yes | The service has nothing older. |

Every copy sorts its messages by time, then sort key, then id.

| HistoryChangesParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `since` | string | no | The revision the client reached. |

| HistoryChangesResult | Type | Required | Meaning |
| --- | --- | --- | --- |
| `revision` | string | yes | The server's revision now. |
| `reset` | boolean | yes | The server can't tell what changed (another epoch, or more than 5000 conversations): read every copy again with `history.sync`. |
| `chats` | HistoryChatRevision[] | yes | Each changed conversation: `chatId` and its `revision` now, both required strings. |

`history.verify` compares a client's copies with the server's by their fingerprints, and reads nothing from a service.
The fingerprint is `HistoryDigest.Of` in `src/MessageLink.Protocol/HistoryDigest.cs`.

| HistoryVerifyParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chats` | HistoryCopyDigest[] | yes | Up to 64 copies. |

| HistoryCopyDigest | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `revision` | string | yes | The revision the copy reached. |
| `oldestTimestamp` | date | yes | The copy's oldest message's time. |
| `oldestSortKey` | string | yes | Its sort key. |
| `oldestId` | string | yes | Its id. |
| `count` | integer | yes | How many messages the copy holds. |
| `digest` | string | yes | The copy's fingerprint. |

| HistoryVerifyResult | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chats` | HistoryCopyCheck[] | yes | One per copy asked about. |

| HistoryCopyCheck | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `outcome` | string | yes | `same`; `differ` (read the copy again); `behind` (it changed after the copy's revision, so they can't be compared yet); `unknown` (the server doesn't hold it whole). |
| `count` | integer | yes | How many messages the server holds over the same span. |

`history.mirror` reports the server's own check of its copies against the services.

| HistoryMirrorParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `start` | boolean | no | Start a check now. |

| HistoryMirrorResult | Type | Required | Meaning |
| --- | --- | --- | --- |
| `running` | boolean | yes | A check is under way. |
| `reports` | HistoryMirrorReport[] | yes | The newest finished check of each service. |

| HistoryMirrorReport | Type | Required | Meaning |
| --- | --- | --- | --- |
| `service` | string | yes | The service checked. |
| `at` | date | yes | When the check finished. |
| `checked` | integer | yes | Conversations compared. |
| `differed` | integer | yes | Conversations that differed from the service. |
| `missing` | integer | yes | Messages the copy lacked. |
| `extra` | integer | yes | Messages held that the service doesn't have. |
| `changed` | integer | yes | Messages that changed. |
| `skipped` | integer | yes | Conversations it could not read. |

`history.held`, `history.window`, `history.windowRefresh` and `history.canReadWindow` serve a client that reads around a
moment, such as a search hit or a saved message, rather than from the newest message.

| HistoryHeldParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `after` | date | yes | Read the held messages after this moment. |
| `limit` | integer | yes | The most to return. |

| HeldHistory | Type | Required | Meaning |
| --- | --- | --- | --- |
| `messages` | [ChatMessage](#chatmessage)[] | yes | The messages held after the moment. |
| `complete` | boolean | yes | That is all the server holds there. |

| HistoryWindowParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `at` | date | yes | The moment to read around. |
| `older` | integer | yes | How many messages before it. |
| `newer` | integer | yes | How many after it. |

| HistoryWindowReply | Type | Required | Meaning |
| --- | --- | --- | --- |
| `messages` | [ChatMessage](#chatmessage)[] | yes | The window. |
| `moreOlder` | boolean | yes | There is more before it. |
| `moreNewer` | boolean | yes | There is more after it. |
| `refresh` | string | no | Fresher copies of some rows are on their way: pass this to `history.windowRefresh`. |

| WindowRefreshParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `refresh` | string | yes | The token from a window. The call spends it. |

| WindowRefreshed | Type | Required | Meaning |
| --- | --- | --- | --- |
| `messages` | [ChatMessage](#chatmessage)[] | yes | The fresher copies. |

### Typing

| Method | Since | Kind | Params | Result |
| --- | --- | --- | --- | --- |
| `typing.set` | 1 | read | TypingSetParams | `{}` |
| `typing.noteActivity` | 1 | read | ChatIdParams | `{}` |

Others' typing arrives as `typing` frames ([The event stream](#the-event-stream)). `typing.noteActivity` says the
composer was edited; a client SHOULD send it at most once a second per conversation.

| TypingSetParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `isTyping` | boolean | yes | Started or stopped typing. |
| `admitted` | boolean | no | The client's private-reading gate let this through. Absent means no. |

### Contacts and groups

| Method | Since | Kind | Params | Result |
| --- | --- | --- | --- | --- |
| `contacts.options` | 1 | read | AccountIdParams | ContactOptions |
| `contacts.find` | 1 | read | ContactsFindParams | [ContactPerson](#contactperson)[] |
| `contacts.frequent` | 1 | read | AccountIdParams | [ContactPerson](#contactperson)[] |
| `contacts.findDirect` | 1 | read | FindDirectParams | FindDirectResult |
| `contacts.startDirect` | 1 | mutation | StartDirectParams | [ChatSummary](#chatsummary) |
| `contacts.startWithMessage` | 1 | mutation | StartWithMessageParams | [ChatSummary](#chatsummary) |
| `groups.options` | 1 | read | AccountIdParams | GroupOptions |
| `groups.create` | 1 | mutation | GroupCreateParams | [ChatSummary](#chatsummary) |
| `groups.rename` | 1 | mutation | GroupRenameParams | [ChatSummary](#chatsummary) |
| `groups.addMembers` | 1 | mutation | GroupMembersParams | [ChatSummary](#chatsummary) |
| `groups.removeMember` | 1 | mutation | GroupMemberParams | [ChatSummary](#chatsummary) |

`contacts.startDirect` answers `first_message_required` for a service that starts a conversation only with a message;
the client then uses `contacts.startWithMessage`. A new conversation or group is seen by the people in it at once.

| ContactOptions | Type | Required | Meaning |
| --- | --- | --- | --- |
| `canSearch` | boolean | yes | The account can search for people. |
| `canStart` | boolean | yes | It can start a conversation. |
| `description` | string | yes | What a search covers, in words for the person. |
| `remoteSearch` | boolean | no | A search asks the service, not only what the server holds. |

| ContactsFindParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `accountId` | string | yes | The account to search. |
| `query` | string | yes | What the person typed. |

| FindDirectParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `contacts` | [ContactPerson](#contactperson)[] | yes | People to look up existing one-to-one conversations for. |

| FindDirectResult | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chats` | [ChatSummary](#chatsummary)[] | yes | One per person asked about, in the same order; null where there is none. |

| GroupOptions | Type | Required | Meaning |
| --- | --- | --- | --- |
| `allowed` | boolean | yes | The account can create groups. |
| `reason` | string | yes | Why not, when it can't. |
| `minimum` | integer | no | The fewest people a group takes. |
| `maximum` | integer | no | The most. |
| `nameAllowed` | boolean | no | A group can be named. |
| `nameRequired` | boolean | no | A group must be named. |
| `nameMinimum` | integer | no | The shortest name. |
| `nameMaximum` | integer | no | The longest name. |

| Mutation params | Field | Type | Required | Meaning |
| --- | --- | --- | --- | --- |
| StartDirectParams | `contact` | [ContactPerson](#contactperson) | yes | The person. |
| | `allowInvite` | boolean | yes | The service may invite someone who isn't on it. |
| StartWithMessageParams | `contact` | [ContactPerson](#contactperson) | yes | The person. |
| | `text` | string | yes | The first message. |
| GroupCreateParams | `accountId` | string | yes | The account. |
| | `people` | [ContactPerson](#contactperson)[] | yes | The members. |
| | `title` | string | yes | The group's name. |
| GroupRenameParams | `chatId` | string | yes | The group. |
| | `title` | string | yes | Its new name. |
| GroupMembersParams | `chatId` | string | yes | The group. |
| | `people` | [ContactPerson](#contactperson)[] | yes | The people to add. |
| GroupMemberParams | `chatId` | string | yes | The group. |
| | `personId` | string | yes | The member to remove. |

### Search and snoozes

| Method | Since | Kind | Params | Result |
| --- | --- | --- | --- | --- |
| `search.query` | 1 | read | SearchQueryParams | [Page](#page) of SearchHit |
| `search.scopeDescription` | 1 | read | none | string |
| `search.warmKept` | 1 | read | none | `{}` |
| `snoozes.get` | 1 | read | SnoozeGetParams | date, or null |
| `snoozes.list` | 1 | read | none | ChatSnooze[] |
| `snoozes.set` | 1 | mutation | SnoozeSetParams | `{}` |

`search.query` with `source` `kept` searches the history a helper keeps on the server's disk; its answer is every match,
newest first, with no cursor. `search.warmKept` starts reading that history in the background. Snoozes are also shared
rows from protocol 3, which a client of 3 or later reads from its replica.

| SearchQueryParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `request` | SearchRequest | yes | What to search for. |
| `cursor` | string | no | A page's cursor, to read on. |
| `source` | string | no | Absent: the services' archives. `kept`: the server's kept history. |

| SearchRequest | Type | Required | Meaning |
| --- | --- | --- | --- |
| `query` | string | yes | The words. |
| `kind` | [SearchKind](#string-enums) | yes | What to find. |
| `chatId` | string | no | Search one conversation only. |
| `filters` | SearchFilters | no | Narrow the search. |

| SearchFilters | Type | Required | Meaning |
| --- | --- | --- | --- |
| `person` | string | no | From or with this person. |
| `service` | string | no | One service only. |
| `from` | string | no | On or after this day (`YYYY-MM-DD`). |
| `through` | string | no | On or before this day. |
| `content` | [SearchContent](#string-enums) | no | One kind of content. |
| `linkedChatIds` | string[] | no | Conversations searched together as one. |

| SearchHit | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chat` | [ChatSummary](#chatsummary) | yes | The conversation. |
| `message` | [ChatMessage](#chatmessage) | no | The message that matched, for a message search. |

| Snooze records | Field | Type | Required | Meaning |
| --- | --- | --- | --- | --- |
| SnoozeGetParams | `profile` | string | yes | The local profile the snooze is filed under. |
| | `chatId` | string | yes | The conversation. |
| ChatSnooze | `profile` | string | yes | The profile. |
| | `chatId` | string | yes | The conversation. |
| | `until` | date | yes | When its reminder is raised. |
| SnoozeSetParams | `profile` | string | yes | The profile. |
| | `chatId` | string | yes | The conversation. |
| | `until` | date | no | When the reminder is raised. Absent ends the snooze. |

### Files and media

A file to send goes up first, in chunks, under an upload id; the send names the id. A file a message carries comes down
in chunks with `media.read`. Uploads and reads are not mutations: an upload sends nothing by itself.

| Method | Since | Kind | Params | Result |
| --- | --- | --- | --- | --- |
| `media.uploadBegin` | 1 | read | UploadBeginParams | UploadBegun |
| `media.uploadChunk` | 1 | read | UploadChunkParams | UploadReceived |
| `media.uploadEnd` | 1 | read | UploadIdParams | UploadEnded |
| `media.uploadAbort` | 1 | read | UploadIdParams | `{}` |
| `media.read` | 1 | read | MediaReadParams | MediaChunk |
| `media.prepare` | 1 | read | MediaPrepareParams | MediaPrepared |
| `media.requestCard` | 1 | read | RequestCardParams | `{}` |
| `attachments.filePermission` | 1 | read | AttachmentFileParams | [SendPermission](#sendpermission) |
| `attachments.captionSupport` | 1 | read | AttachmentFileParams | AttachmentCaptionSupport |
| `attachments.canSendBatch` | 1 | read | CanSendBatchParams | boolean |
| `attachments.send` | 1 | mutation | AttachmentSendParams | [SendReceipt](#sendreceipt) |
| `attachments.sendBatch` | 1 | mutation | AttachmentBatchParams | [SendReceipt](#sendreceipt) |

Each chunk's `offset` MUST follow the last; a repeated or skipped chunk is refused by its offset. `media.uploadEnd`
checks that what arrived is the declared length. An upload no send claims expires after an hour idle.
`media.uploadAbort` is best effort. A send that names an upload the server doesn't hold finished is answered
`invalid_request` before any service is asked.

| UploadBeginParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `mimeType` | string | yes | The file's type. |
| `length` | integer | yes | Its length in bytes. |
| `fileName` | string | yes | Its name. Private: never logged. |

| Upload records | Field | Type | Required | Meaning |
| --- | --- | --- | --- | --- |
| UploadBegun | `uploadId` | string | yes | The upload's id. |
| UploadChunkParams | `uploadId` | string | yes | The upload. |
| | `offset` | integer | yes | Where this chunk starts. |
| | `data` | string | yes | The bytes, base64, at most 1 MiB before encoding. |
| UploadReceived | `received` | integer | yes | How many bytes the server holds now. |
| UploadIdParams | `uploadId` | string | yes | The upload. |
| UploadEnded | `uploadId` | string | yes | The upload. |
| | `length` | integer | yes | Its length. |

| UploadRef | Type | Required | Meaning |
| --- | --- | --- | --- |
| `uploadId` | string | yes | A finished upload. The server checks length and type against what it holds. |
| `fileName` | string | yes | The file's name. |
| `mimeType` | string | yes | Its type. |
| `length` | integer | yes | Its length. |
| `isVoiceNote` | boolean | no | It is a voice recording. |
| `durationSeconds` | number | no | How long it plays. |

AttachmentMeta has the same fields as UploadRef without `uploadId`: it describes a file without its bytes.

| Attachment params | Field | Type | Required | Meaning |
| --- | --- | --- | --- | --- |
| AttachmentFileParams | `chatId` | string | yes | The conversation. |
| | `file` | AttachmentMeta | yes | The file. |
| CanSendBatchParams | `chatId` | string | yes | The conversation. |
| | `files` | AttachmentMeta[] | yes | The files to send together. |
| AttachmentSendParams | `chatId` | string | yes | The conversation. |
| | `upload` | UploadRef | yes | The file. |
| | `caption` | string | no | Words sent with it. |
| AttachmentBatchParams | `chatId` | string | yes | The conversation. |
| | `uploads` | UploadRef[] | yes | The files, at most 32. |

| AttachmentCaptionSupport | Type | Required | Meaning |
| --- | --- | --- | --- |
| `supported` | boolean | yes | A caption can go with this file. |
| `maxLength` | integer | no | The longest caption. |

| MediaReadParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `attachment` | [MessageAttachment](#messageattachment) | yes | The attachment, as the message carries it. |
| `offset` | integer | yes | Where to read from. |
| `count` | integer | yes | How many bytes. |
| `inline` | boolean | no | The smaller copy a conversation draws. |
| `save` | boolean | no | The file as it would be saved; for a video, the clip rather than its still. |

| MediaChunk | Type | Required | Meaning |
| --- | --- | --- | --- |
| `data` | string | yes | Up to `count` bytes, base64. |
| `total` | integer | yes | The whole item's size in bytes. |

`media.prepare` warms the server's cache with a picture or a GIF clip before the conversation opens. Nothing it fetches
comes back; a client reads the picture with `media.read`.

| MediaPrepareParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `attachment` | [MessageAttachment](#messageattachment) | yes | The attachment. |
| `limit` | integer | no | Absent: a picture. Present: a GIF clip of at most this many bytes. |

| MediaPrepared | Type | Required | Meaning |
| --- | --- | --- | --- |
| `fetched` | boolean | yes | Something was downloaded. |
| `bytes` | integer | no | A picture's size; 0 when it was already held. Absent for a clip. |

| RequestCardParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `messageId` | string | yes | The message whose link card to ask the service for. |
| `linkPreviews` | boolean | yes | The person's "load link previews" setting. |
| `spam` | boolean | no | How the client's list shows the conversation; absent when it isn't shown. |

### Shared state

The shared state is one key and value store per server, for the choices that must look the same on every device
(protocol 2). The server keeps the one authoritative copy; each client keeps a [replica](GLOSSARY.md#terms) and sends
its writes behind it.

| Method | Since | Kind | Params | Result |
| --- | --- | --- | --- | --- |
| `state.sync` | 2 | read | StateSyncParams | StateSyncResult |
| `state.get` | 2 | read | StateGetParams | StateGetResult |
| `state.put` | 2 | read | StatePutParams | StatePutResult |
| `state.import` | 11 | mutation | StateImportParams | StateImportResult |

`state.put` is not a catalogue mutation, but the server answers a repeated `clientOpId` with its first answer and writes
nothing again. The same id with other writes is refused.

| SharedPosition | Type | Required | Meaning |
| --- | --- | --- | --- |
| `epoch` | string | yes | The store's epoch, new only when the server's store was made anew. |
| `rev` | integer | yes | The last commit the replica holds whole. |

| StateSyncParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `since` | SharedPosition | no | Where the replica stands. Absent asks for a snapshot. |
| `limit` | integer | no | The most rows in a page. |
| `snapshot` | boolean | no | The client is still reading a snapshot it began, so the pages go on from `since`. |

| StateSyncResult | Type | Required | Meaning |
| --- | --- | --- | --- |
| `epoch` | string | yes | The store's epoch. |
| `rev` | integer | yes | The position the client holds once it applies the page. A page never splits a commit. |
| `reset` | boolean | yes | The rows are a snapshot: replace everything held from this server with them. |
| `rows` | [SharedRow](#sharedrow)[] | yes | The rows. |
| `more` | boolean | yes | Ask again from `rev`. |

| StateGetParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `keys` | string[] | yes | Keys whose values came as a size only. At most 256. |

| StateGetResult | Type | Required | Meaning |
| --- | --- | --- | --- |
| `rows` | [SharedRow](#sharedrow)[] | yes | The rows the server holds, deleted ones included. |

| StatePutParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `clientOpId` | string | yes | Names this batch of writes. |
| `writes` | SharedWrite[] | yes | At most 64 writes, made in one commit. |
| `epoch` | string | no | The store epoch the `ifRev` values were read in. When it is not the store's own, every write with an `ifRev` above 0 answers `conflict`. A create-only write (`ifRev` 0) is judged in the store it reaches, whatever epoch it names. |

| SharedWrite | Type | Required | Meaning |
| --- | --- | --- | --- |
| `key` | string | yes | The row's key. |
| `value` | any | no | The row's new JSON. Absent or null deletes the row. |
| `ifRev` | integer | no | Write only while the row's rev is this; 0 means only while there is no live row. Absent: the last writer wins. |
| `if` | [SharedWriteCondition](#string-enums) | no | Narrows `ifRev` 0; with no `ifRev` or another one, the put is refused. `neverHeld`: write only while the server keeps no row for the key, not even a deleted one (a delete is kept 90 days), so a value carried from before the rows loses to a delete made since. Protocol 39; an older server ignores it and judges `ifRev` 0 alone. |

| StatePutResult | Type | Required | Meaning |
| --- | --- | --- | --- |
| `rev` | integer | yes | The commit's rev when anything was written, otherwise the server's latest. |
| `results` | SharedWriteResult[] | yes | One per write. |

| SharedWriteResult | Type | Required | Meaning |
| --- | --- | --- | --- |
| `key` | string | yes | The row. |
| `status` | [SharedWriteStatus](#string-enums) | yes | What became of the write. Sending a refused write again changes nothing. |
| `rev` | integer | yes | The row's rev after the call; 0 when there is none. |
| `current` | [SharedRow](#sharedrow) | no | On a conflict, the row as it is now. |

Only keys in a shared category are stored. A key is `<category>:<digest>`, where the digest is the SHA-256 of the local
profile and the row's id (`SharedCategories.KeyOf`). Each category came with a protocol version, and a server gives a
connection only the rows of the categories its version knows. A row the server alone writes is refused to `state.put`
and changes only through its own methods.

| Category | Since | Written by | Holds |
| --- | --- | --- | --- |
| `preferences` | 2 | clients | Rows fixed by id: the quick replies (`quick-replies`), the pinned order (`pinned-order`, 3), the read-here marks (`read-here`, 7) and each service's private reading choice (`private-reading.<service>`, 7). |
| `chatpref` | 3 | clients | One setting of one conversation. |
| `name` | 3 | clients | A name kept for a person or a group. |
| `snooze` | 3 | clients | One conversation's snooze. |
| `merges` | 5 | clients, with `ifRev` | The merged conversations, one row (`groups`). |
| `labels` | 5 | clients, with `ifRev` | The labels and their assignments, one row (`book`). |
| `draft` | 6 | clients | One conversation's draft. |
| `draft-owner` | 6 | clients | Who owns which drafts. |
| `saved` | 8 | clients | One saved message and its reminder. |
| `avatar-v2` | 8 | clients | A custom picture for a conversation or a person. |
| `scheduled` | 9 | server | One [scheduled send](#scheduled-sends-and-repeats). An older version's app kept its own `all` row, which is not shared. |
| `repeat` | 31 | server | One repeating send in a Hermes thread. |
| `refused` | 9 | server | A send that failed or whose outcome is unknown, until a client dismisses it. Named `outbox` on a connection below 35. An older version's app kept an `unsettled` row, which is not shared. |

#### Row shapes

A row's value is the JSON its category's own type writes, not the protocol's: member names are PascalCase, and a
moment is an ISO 8601 string with its offset. A reader passes over a row it can't read and leaves it in place, since
another device may read it. The tables below give each category's row as it is written today. A nested conversation or
message is the `ChatSummary` or `ChatMessage` the protocol describes, spelled in PascalCase like the rest of the row.

| Fixed row | Value |
| --- | --- |
| `preferences:<H(profile, "quick-replies")>` | An array of `{Id, Name, Text}`, at most 50. |
| `preferences:<H(profile, "pinned-order")>` | An array of chat ids, the pinned conversations in the order the person put them. |
| `merges:<H(profile, "groups")>` | An array of merged conversations: `Id`, `Title`, `Members` (the member conversations as `ChatSummary` snapshots), `Archived`, `Pinned`, `Muted`, `MarkedUnread`, `SnoozedUntil`, `SendingRoute` (`{ChatId, ChosenAt}`), `MutedUntil`, `PinnedRoute` (`{ChatId, PinnedAt}`) and `PinEnded` (`{Service, Reason}`). |
| `labels:<H(profile, "book")>` | `{Labels, Assignments}`: the labels as `{Id, Name, Color}` in the order they were made, and the label ids each chat id wears. |
| `preferences:<H(profile, "read-here")>` | An object from chat id to the moment it was read here through, at most 2,000 entries. |
| `preferences:<H(profile, "private-reading.<word>")>` | A JSON boolean, `true` for private. The words are `google-messages`, `messenger`, `instagram` and `google-voice`. |

A `chatpref` key ends in a dot and the setting it holds: `Pinned`, `Muted`, `MarkedUnread` or `Archived`.

| `chatpref` row | Type | Meaning |
| --- | --- | --- |
| `Version` | integer | Always 1. |
| `Value` | boolean | Whether the setting is on. |
| `At` | integer | Archived here: when, in Unix milliseconds. Left out otherwise. |
| `Until` | integer | Muted: when a timed mute ends, in Unix milliseconds. Off: the end of the service's own mute set aside, in Unix milliseconds, or -1 for one that lasts until turned off. Left out otherwise. |

A `name` row is a JSON string, the name itself, trimmed and at most 128 characters.

| `snooze` row | Type | Meaning |
| --- | --- | --- |
| `Version` | integer | Always 1; a row of another version isn't read. |
| `Profile` | string | The profile the row is filed under. |
| `ChatId` | string | The conversation, which the key's digest can't give back. |
| `Until` | string | When the reminder fires. A moment already past still counts until a client ends it. |

| `draft` row | Type | Meaning |
| --- | --- | --- |
| `Text` | string | The words in the box. |
| `ReplyId` | string or null | The message the draft replies to. |
| `ReplyPreview` | string or null | That message's words as the composer showed them. |

A Messenger conversation's draft is filed under the profile and the account that wrote it. The `draft-owner` rows say
who owns which draft: `marker` holds `{Owner}`, `taken:<chat id>` holds `true` for a conversation whose draft from before
accounts owned them was taken over, and `scopes` holds the accounts seen as an array of strings.

| `saved` row | Type | Meaning |
| --- | --- | --- |
| `Version` | integer | Always 1; a row of another version isn't read. |
| `Value` | object | The saved message: `Scope` (the account), `Chat`, `Message`, `SavedAt`, `RemindAt`, `RemindedAt`, and `RaisedAt`, which is left out when null. |

A `saved` key is `saved:<sha(scope)>:<sha(["chat id","message id"])>`, filed by the account rather than the profile.
An `avatar-v2` row is `{Bytes}`: the picture, a 256 px image in base64, or null to show the service's picture again. Its
id is `chat:<chat id>` or `contact:<network>:<person>`.

The server alone writes the `scheduled`, `refused` and `repeat` rows. A row without an id or a conversation isn't one of
them. The row an older version kept as a whole list under the same prefix, `scheduled:<H(profile, "all")>` or
`refused:<H(profile, "unsettled")>`, is no part of its category.

| `scheduled` row | Type | Meaning |
| --- | --- | --- |
| `Id` | string | The row's id, which its key is the digest of. |
| `ChatId` | string | The conversation. |
| `Text` | string | The words. |
| `Due` | string | When it is sent. |
| `CreatedAt` | string | When it was made. |
| `ReplyToId` | string or null | The message it replies to. |
| `ReplyPreview` | string or null | That message's words as the composer showed them. |
| `State` | string | `waiting`, `sending` or `notSent`. A server before protocol 38 wrote an integer in that order; a server of 38 writes its saved rows again as names. |
| `Reason` | string | Why it was not sent: `none`, `closed`, `offline`, `refused`, `late`, `account`, `scheduling`, `moved` or `unconfirmed`. A server before protocol 38 wrote an integer in that order. |
| `SendingAt` | string or null | When the server began sending it. |
| `Scope` | string or null | The account it was scheduled from. |
| `Attempt` | integer | Which hand-over this is, in the operation id `sched:<id>:<n>`. Left out when 0. |
| `Files` | array or null | The photos and files it carries (protocol 37): `Name`, `MimeType`, `Length`, `IsVoiceNote`, `DurationSeconds`, `Width`, `Height`. Left out when none. |
| `SentFiles` | integer | How many of `Files` went. Left out when 0. |
| `TextSent` | boolean | Whether the words went. Left out when false. |
| `Asking` | object or null | The piece asked of its service now: `Number`, `Files`, `Words`, `At`. Left out when none. |

| `refused` row | Type | Meaning |
| --- | --- | --- |
| `OperationId` | string | The send's operation id, which the key is the digest of. |
| `ChatId` | string | The conversation. A client draws no row without one. |
| `Text` | string or null | The words of a scheduled message whose send's outcome is unknown; null for any other send, whose words the server never writes. |
| `State` | string | `unknown` or `failed`. |
| `CreatedAt` | string | When the send began. |
| `ScheduledId` | string or null | The scheduled message it was sent for. |
| `RecordedAt` | string or null | When the server wrote the row, which its week is counted from. |

| `repeat` row | Type | Meaning |
| --- | --- | --- |
| `Id` | string | The row's id, which the key is the digest of. |
| `ChatId` | string | The Hermes conversation. |
| `Text` | string | What is asked each time. |
| `Days` | integer | The days it runs, bit 0 Sunday. |
| `Minute` | integer | The minute of the day in the server's time zone. |
| `CreatedAt` | string | When it was made. |
| `NextDue` | string | When it next runs. |
| `LastAt` | string or null | When it last ran. |
| `LastOutcome` | string or null | `sent`, `skipped` or `failed`. |
| `Rule` | object | `Days` and `Minute` again, with `Valid`. No reader reads it. |

`state.import` moves a PC's choices onto a server (protocol 11). The PC uploads a move bundle like a file, then names it.
The import adds rows where the store holds nothing for a key, and never replaces one.

| StateImportParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `bundle` | UploadRef | yes | The finished upload of the bundle. |
| `resume` | boolean | no | A retry of a move this client began and did not see finish. |

| StateImportResult | Type | Required | Meaning |
| --- | --- | --- | --- |
| `status` | string | yes | `done`; `space_mismatch` (the store is filed under another key); `invalid` (not a bundle this server reads); `space_in_use` (the store already holds rows and this is not a retry). Nothing is kept unless `done`. |
| `added` | integer | no | Rows new to the store. |
| `skipped` | integer | no | Rows it already held. |
| `refused` | integer | no | Rows the server doesn't keep. |
| `perKind` | map<string,integer> | no | How many of the bundle's keys the store holds live now, by kind. |
| `digest` | string | no | A digest of those keys, to compare with the bundle's. |
| `epoch` | string | no | The store's epoch after the import. |
| `rev` | integer | no | Its rev after the import. |
| `values` | string | no | A digest of those keys with their stored values. |

### Scheduled sends and repeats

The server holds the schedule and sends each message at its time, with every client closed (protocol 9). Clients draw
the rows from their replica (`scheduled:` and `refused:`) and change them only through these methods, which a client
never queues while it is not connected.

| Method | Since | Kind | Params | Result |
| --- | --- | --- | --- | --- |
| `scheduled.create` | 9 | mutation | ScheduledCreateParams | ScheduledAnswer |
| `scheduled.edit` | 9 | mutation | ScheduledCommandParams | ScheduledAnswer |
| `scheduled.cancel` | 9 | mutation | ScheduledCommandParams | ScheduledAnswer |
| `scheduled.sendNow` | 9 | mutation | ScheduledCommandParams | ScheduledAnswer |
| `outbox.dismiss` | 9 | mutation | RefusedDismissParams | `{}` |
| `repeats.create` | 31 | mutation | RepeatCreateParams | RepeatAnswer |
| `repeats.cancel` | 31 | mutation | RepeatCancelParams | RepeatAnswer |

A created row's id is `host:scheduled:` followed by the create's `clientOpId`, so a client that lost the answer knows
which row to look for. `scheduled.edit` takes a row back for the composer, and its words come back in the answer.
`outbox.dismiss` keeps the name protocol 9 gave it: it removes a `refused:` row for every client and sends nothing.

| ScheduledCreateParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `text` | string | yes | The message. |
| `due` | date | yes | When to send it. |
| `replyToId` | string | no | The message it answers. |
| `replyPreview` | string | no | The quoted message's preview. |
| `files` | ScheduledUpload[] | no | Protocol 37: finished uploads the message carries. Each is an `upload` (UploadRef, required) with the photo's `width` and `height` (integers, optional). |

| ScheduledCommandParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `id` | string | yes | The row. |
| `ifRev` | integer | yes | The row's rev as the client drew it. 0 on an edit or cancel is for a [stand-in](GLOSSARY.md#terms): the server takes the message away if it made it, and otherwise closes the id for good. |

| RefusedDismissParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `operationId` | string | yes | The server's name for the attempt, `sched:<id>:<n>`. |

| ScheduledAnswer | Type | Required | Meaning |
| --- | --- | --- | --- |
| `status` | string | yes | `done`; `conflict` (the row isn't at `ifRev`: redraw from the replica); `already_sending` (it can't be taken back); `refused` (see `message`); `retired` (the id belonged to a message that has gone, and nothing was made). |
| `id` | string | no | The row, after a `done`. |
| `rev` | integer | no | The row's rev after a `done` that leaves a row. |
| `message` | string | no | With `refused`: a sentence to show. |
| `text` | ScheduledText | no | With a `done` edit: what was taken back. |
| `textLost` | boolean | no | With a `done` edit answered from the journal after a restart: the words can't be told. |

| ScheduledText | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `text` | string | yes | The words still to go. |
| `due` | date | yes | When it was due. |
| `replyToId` | string | no | The message it answers. |
| `replyPreview` | string | no | The quoted preview. |
| `files` | ScheduledPlacedFile[] | no | Protocol 37: the files still to go, each a `place` (integer, its place in the row's files) and a `file` (ScheduledFile). |

| ScheduledFile | Type | Required | Meaning |
| --- | --- | --- | --- |
| `name` | string | yes | The file's name. |
| `mimeType` | string | yes | Its type. |
| `length` | integer | yes | Its length. |
| `isVoiceNote` | boolean | no | A voice recording. |
| `durationSeconds` | number | no | How long it plays. |
| `width` | integer | no | A photo's width. |
| `height` | integer | no | A photo's height. |

Repeats are for Hermes threads only.

| Repeat records | Field | Type | Required | Meaning |
| --- | --- | --- | --- | --- |
| RepeatCreateParams | `chatId` | string | yes | The Hermes thread. |
| | `text` | string | yes | The prompt. |
| | `days` | integer | yes | The weekdays as bits; bit 0 is Sunday. |
| | `minute` | integer | yes | Minutes after local midnight, in the server's time zone. |
| RepeatCancelParams | `id` | string | yes | The repeat. |
| RepeatAnswer | `status` | string | yes | `done`, or `refused` with a sentence in `message`. |
| | `id` | string | no | The repeat. |
| | `message` | string | no | Why it was refused. |
| | `nextDue` | date | no | When it next sends. |

### Accounts

Account methods are named `accounts.<service>.<verb>`. A mutation changes an account or its session, and the server
answers it only after sending the [state](#serverstate) it caused, so the caller's next look at the state is current.
Credentials, such as a sign-in's cookies, cross only as the params of the mutation that uses them. They never appear in
a result, an event, the state or a log, and the journal keeps only a hash. On a server every sign-in is made on the
server's page, so the sign-in methods are **page**.

| Method | Since | Kind | Params | Result |
| --- | --- | --- | --- | --- |
| `accounts.messenger.hasSavedSession` | 1 | read | none | boolean |
| `accounts.messenger.describe` | 1 | read | none | string |
| `accounts.messenger.refreshEncrypted` | 1 | read | none | boolean |
| `accounts.messenger.connect` | 1 | mutation, page | MessengerConnectParams | integer |
| `accounts.messenger.restore` | 1 | mutation | AccountOpParams | AccountRestore |
| `accounts.messenger.enableEncrypted` | 1 | mutation, page | AccountOpParams | FailureCode |
| `accounts.messenger.enableEncryptedAfterSignIn` | 1 | mutation, page | AccountOpParams | FailureCode |
| `accounts.messenger.signOut` | 1 | mutation, page | AccountOpParams | `{}` |
| `accounts.instagram.answersFromMemory` | 1 | read | MessageIdParams | boolean |
| `accounts.instagram.resume` | 1 | mutation | AccountOpParams | integer |
| `accounts.instagram.connect` | 1 | mutation, page | InstagramConnectParams | integer |
| `accounts.instagram.restore` | 1 | mutation | AccountOpParams | AccountRestore |
| `accounts.instagram.signOut` | 1 | mutation, page | AccountOpParams | `{}` |
| `accounts.google.signIn` | 1 | mutation, page | GoogleSignInParams | `{}` |
| `accounts.google.setHistoryIndexing` | 1 | mutation | GoogleIndexingParams | `{}` |
| `accounts.google.reset` | 1 | mutation | GoogleResetParams | `{}` |
| `accounts.google.forgetAvatars` | 1 | mutation | AccountOpParams | `{}` |
| `accounts.google.simFor` | 1 | read | SimForParams | GoogleSimChip |
| `accounts.google.loadRenumbered` | 1 | read | none | `{}` |
| `accounts.google.warmArchive` | 1 | read | none | `{}` |
| `accounts.google.knownConversations` | 1 | read | none | [ChatSummary](#chatsummary)[] |
| `accounts.google.knownChats` | 1 | read | none | GoogleKnownChat[] |
| `accounts.google.avatarKeys` | 1 | read | AvatarKeysParams | string[] |
| `accounts.voice.restore` | 1 | mutation | AccountOpParams | string[] |
| `accounts.voice.add` | 1 | mutation, page | VoiceAddParams | GoogleVoiceAccountState |
| `accounts.voice.signOut` | 1 | mutation, page | VoiceSignOutParams | `{}` |
| `accounts.hermes.newConversation` | 31 | mutation | HermesChatParams | `{}` |
| `accounts.hermes.answerApproval` | 32 | mutation | HermesApprovalParams | HermesApprovalAnswer |

A connect or resume answers how many conversations joined. A refusal with a fixed code word comes as `account_failed`.

| Account params | Field | Type | Required | Meaning |
| --- | --- | --- | --- | --- |
| MessengerConnectParams | `cookies` | map<string,string> | no | A new sign-in's cookies. Absent: connect with the saved session, which never leaves the server. |
| InstagramConnectParams | `cookies` | map<string,string> | yes | The sign-in's cookies. |
| GoogleSignInParams | `cookies` | map<string,string> | yes | The cookies the helper reads. |
| | `asNewDevice` | boolean | yes | Pair as a new device rather than renew. |
| | `profileCookies` | GoogleProfileCookie[] | no | Every Google cookie the sign-in browser held, for a server that keeps its own browser profile. |
| GoogleIndexingParams | `enabled` | boolean | yes | Index the phone's archive for search. |
| GoogleResetParams | `profile` | string | yes | The local profile to reset. |
| SimForParams | `chatId` | string | no | The conversation; absent for the default line. |
| AvatarKeysParams | `nativeIds` | string[] | yes | The service's ids of the people. |
| VoiceAddParams | `cookies` | map<string,string> | yes | The sign-in's cookies. |
| | `profileId` | string | yes | The sign-in browser's profile. |
| VoiceSignOutParams | `key` | string | yes | The Voice account's key. |
| HermesChatParams | `chatId` | string | yes | The Hermes thread to start over on a fresh session. |
| HermesApprovalParams | `chatId` | string | yes | The Hermes thread. |
| | `messageId` | string | yes | The approval request. |
| | `approve` | boolean | yes | Run the command once (true), or deny it. |

GoogleProfileCookie has `name`, `value`, `domain` and `path` (strings) and `hostOnly`, `secure` and `httpOnly`
(booleans), all required, and optional `sameSite` (string) and `expires` (integer).

| Account results | Field | Type | Required | Meaning |
| --- | --- | --- | --- | --- |
| AccountRestore | `conversations` | integer | no | Conversations that joined. |
| | `refusal` | string | no | A fixed word for why it was refused. |
| | `skipped` | boolean | no | Nothing was restored. |
| | `explanation` | string | no | A sentence for the person. |
| FailureCode | `code` | string | no | Why turning on encrypted conversations failed; absent when it worked. |
| GoogleSimChip | `label` | string | yes | The SIM's label. |
| | `color` | string | no | Its color. |
| GoogleKnownChat | `id` | string | yes | A conversation the phone knows. |
| | `group` | boolean | yes | It is a group. |
| | `participants` | GoogleKnownPerson[] | yes | Each with `id`, `nativeId` (strings) and `self` (boolean), all required. |
| GoogleVoiceAccountState | `key` | string | yes | The account's key. |
| | `number` | string | no | Its number. |
| | `state` | string | yes | How it stands. |
| | `conversationCount` | integer | no | Conversations it holds. |
| | `connected` | boolean | yes | It is connected. |
| HermesApprovalAnswer | `state` | string | yes | How the request stands: `pending`, `unknown`, `approved`, `denied`, `expired` or `closed`. |

### Devices

A server on the network serves these; every other server answers `not_supported`. None is journaled. A device MAY revoke
or rename itself. Acting on another device, and making a code for a new one, are the server page's.

| Method | Since | Kind | Params | Result |
| --- | --- | --- | --- | --- |
| `devices.list` | 1 | read | none | PairedDevice[] |
| `devices.revoke` | 1 | read | DeviceIdParams | DeviceRevoked |
| `devices.rename` | 20 | read | DeviceRenameParams | DeviceRenamed |
| `devices.pairNew` | 1 | read, page | none | PairingCodeIssued |
| `devices.joinRequests` | 21 | read, page | none | JoinRequest[] |
| `devices.approveJoin` | 21 | read, page | JoinIdParams | JoinApproved |
| `devices.denyJoin` | 21 | read, page | JoinIdParams | JoinDenied |
| `devices.joinLink` | 27 | read, page | JoinLinkParams | JoinLinkIssued |

A revoked device's token stops working at once and its connections close, the asker's own included once answered.

| PairedDevice | Type | Required | Meaning |
| --- | --- | --- | --- |
| `id` | string | yes | The device's id. |
| `name` | string | yes | What the device is called. |
| `created` | date | yes | When it joined. |
| `lastSeen` | date | no | When it last connected. |
| `current` | boolean | no | It is the device asking. |
| `owner` | boolean | no | Always false from protocol 28; kept for older clients. |

| Device records | Field | Type | Required | Meaning |
| --- | --- | --- | --- | --- |
| DeviceIdParams | `id` | string | yes | The device. |
| DeviceRevoked | `revoked` | boolean | yes | False when no device had that id. |
| DeviceRenameParams | `id` | string | yes | The device. |
| | `name` | string | yes | Its new name, trimmed and cut to 64 characters. |
| DeviceRenamed | `renamed` | boolean | yes | False when no device had that id. |
| | `name` | string | yes | The name it has now. |
| PairingCodeIssued | `code` | string | yes | A new one-time pairing code, replacing any open one. |
| | `expiresSeconds` | integer | yes | How long it is good. |
| JoinRequest | `id` | string | yes | The request. |
| | `deviceName` | string | yes | The name the device gave. |
| | `source` | string | yes | The address it asked from. |
| | `asked` | date | yes | When it asked. |
| | `expires` | date | yes | When the request runs out. |
| | `code` | string | yes | The short code the device also shows. Approve only when they match. |
| JoinIdParams | `id` | string | yes | The request. |
| JoinApproved | `approved` | boolean | yes | False when the request was gone. |
| | `deviceId` | string | no | The new device, for a device below protocol 22. |
| | `finishCode` | string | no | The code the person types on the device, from protocol 22. |
| JoinDenied | `denied` | boolean | yes | False when the request was gone. |
| JoinLinkParams | `address` | string | no | The home address the asking device knows the server by. |
| JoinLinkIssued | `link` | string | yes | The [join link](#the-join-link). |
| | `line` | string | no | The line for a PC; absent when the server knows no home address. |
| | `code` | string | yes | The pairing code. |
| | `expiresSeconds` | integer | yes | How long it is good. |
| | `fingerprint` | string | yes | The server's certificate fingerprint, 64 hex characters. |
| | `address` | string | no | The home address in the link. |
| | `tailnetName` | string | no | The server's Tailscale name. |

### Server administration

| Method | Since | Kind | Params | Result |
| --- | --- | --- | --- | --- |
| `host.status` | 20 | read | none | ServerStatus |
| `host.accounts` | 20 | read | none | ServerAccount[] |
| `host.removeAccount` | 20 | mutation, page | AccountRemoveParams | AccountRemoved |
| `host.logs` | 18 | read | ServerLogReadParams | ServerLogChunk |
| `host.diagnostics` | 1 | read | none | ServerDiagnostics |
| `host.restartHelper` | 1 | read | HelperRestartParams | HelperRestartResult |
| `host.shutdown` | 1 | read | none | ServerShutdownResult |
| `server.backup.status` | 26 | read | none | ServerBackupStatus |
| `server.backup.run` | 26 | read, page | none | ServerBackupStarted |
| `server.backup.password` | 26 | read, page | ServerBackupPasswordParams | `{}` |

| ServerStatus | Type | Required | Meaning |
| --- | --- | --- | --- |
| `app` | string | yes | The server's application version. |
| `protocol` | integer | yes | The newest protocol it speaks. |
| `supported` | integer | yes | The oldest it keeps serving in full. |
| `started` | date | yes | When it started. |
| `chromeSandbox` | string | no | Its Chrome's sandbox: `active`, `inactive`, `unknown` or `off`. Absent when it runs no Chrome. |
| `channel` | string | no | Where its image came from. |
| `revision` | string | no | The source commit. |
| `built` | date | no | When its image was built. |

| ServerAccount | Type | Required | Meaning |
| --- | --- | --- | --- |
| `provider` | string | yes | `google-messages`, `messenger`, `instagram` or `google-voice`. |
| `state` | string | yes | `connected`, `saved` (signed in, not connected now) or `paired` (Google Messages paired, or pairing). |
| `removable` | boolean | yes | `host.removeAccount` takes it. |
| `key` | string | no | Which account among several of one service. |
| `name` | string | no | What the person knows the account by. |
| `reason` | string | no | An [account health reason](#string-enums). |
| `health` | string | no | An [account health word](#string-enums). |

| Admin records | Field | Type | Required | Meaning |
| --- | --- | --- | --- | --- |
| AccountRemoveParams | `provider` | string | yes | The service. |
| | `key` | string | no | The Google Voice account's key. |
| AccountRemoved | `removed` | boolean | yes | False when the server held no such account. |
| ServerLogReadParams | `name` | string | yes | Which log: `server`, `server.previous`, `google-messages`, `google-messages.previous`, `google-messages.sign-in-history`, `google-voice`, `google-voice.previous`, `instagram`, `instagram.previous`, `messenger`, `messenger-helper` or `messenger-helper.previous`. |
| | `offset` | integer | no | The byte offset to read from; 0 for the start. |
| ServerLogChunk | `exists` | boolean | yes | False when there is no such log here. |
| | `length` | integer | yes | The file's length now. |
| | `next` | integer | yes | The offset to ask from next. |
| | `text` | string | yes | The bytes between, as UTF-8, cut after the last whole line. At most 256 KiB. |
| | `head` | string | no | A digest of the file's first 64 bytes, so a client can tell a new file from the one it copied. |
| ServerShutdownResult | `outcome` | string | yes | `stopping` (wait for the connection to end), `busy` (ask again shortly) or `refused` (this server isn't stopped this way). |

| HelperRestartParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `scope` | string | yes | The helper's scope. |
| `signingIn` | boolean | yes | The caller is signing in to that service itself, which refuses the restart. |
| `force` | boolean | no | The person's yes to restarting with sends in flight, after an `asking` answer. |
| `token` | string | no | The `asking` answer's token; `force` counts only with it. |
| `settle` | boolean | no | Only wait for sends in flight; stop nothing. |

| HelperRestartResult | Type | Required | Meaning |
| --- | --- | --- | --- |
| `outcome` | string | yes | How it went, as a fixed word; `asking` when sends are still in flight. |
| `code` | string | no | A fixed word for a refusal or failure. |
| `waitedMs` | integer | yes | How long the server waited for sends. |
| `forced` | boolean | no | It restarted with sends in flight. |
| `token` | string | no | With `asking`: pass it back with `force`. |

| ServerDiagnostics | Type | Required | Meaning |
| --- | --- | --- | --- |
| `helpers` | ServerHelper[] | yes | Each helper: `scope` (string), `startedAt` (date), `starts` (integer), `running` (boolean), `lastExit` (its `how`, `code` and `at`, or null), and optional `processId`, `workingSetBytes` and `cpuMilliseconds` (integers). |
| `holdings` | ServerHolding[] | yes | What the backends hold: `name` (string), `count` (integer) and optional `bytes` (integer). |

| ServerBackupStatus | Type | Required | Meaning |
| --- | --- | --- | --- |
| `state` | string | yes | `no_folder`, `off`, `no_password`, `on`, `failing`, `running` or `restoring`. |
| `enabled` | boolean | no | Backups are on. |
| `hasFolder` | boolean | no | A folder is mapped. |
| `hasPassword` | boolean | no | A password is set. |
| `lastGood` | date | no | When the newest backup was written. |
| `next` | date | no | When the next is due. |
| `bytes` | integer | no | The newest's size. |
| `failure` | string | no | Why the last attempt failed: `folder`, `space`, `password`, `messenger`, `local`, `write`, `busy`, `no_folder`, `no_password`, or a network share's own word. |
| `failedAt` | date | no | When it failed. |
| `check` | string | no | What reading the newest back found, such as `ok` or `unreadable`. |
| `checkedAt` | date | no | When it was read back. |
| `stale` | boolean | no | No good backup in the last two days although backups are on. |
| `kept` | integer | no | How many backups are kept. |

| Backup records | Field | Type | Required | Meaning |
| --- | --- | --- | --- | --- |
| ServerBackupStarted | `started` | boolean | yes | A backup started; the `backup` signal tells its end. |
| | `refusal` | string | no | Why not, as a `failure` word. |
| ServerBackupPasswordParams | `password` | string | yes | 12 to 256 characters. Never logged. |

### Push

A server set up with its owner's Firebase project sends a phone that is not connected a push for each new message,
sealed to the phone's key so Firebase carries only ciphertext (Web Push encryption,
[RFC 8291](https://www.rfc-editor.org/rfc/rfc8291)). `push.register` belongs to a device, so only a network connection
is answered.

| Method | Since | Kind | Params | Result |
| --- | --- | --- | --- | --- |
| `push.offer` | 22 | read | none | PushOffer |
| `push.register` | 22 | read | PushRegisterParams | `{}` |
| `push.testShown` | 27 | read | PushTestShownParams | `{}` |
| `push.status` | 27 | read | none | PushStatus |

| PushOffer | Type | Required | Meaning |
| --- | --- | --- | --- |
| `available` | boolean | yes | The server sends pushes. False leaves the rest empty. |
| `projectId` | string | no | The Firebase project. |
| `senderId` | string | no | Its sender id. |
| `apiKey` | string | no | Its app key, as in an app's own `google-services.json`. Not a secret. |
| `apps` | PushApp[] | no | Each Android `package` with its Firebase `appId`. A phone whose package is missing asks for nothing. |

| PushRegisterParams | Type | Required | Meaning |
| --- | --- | --- | --- |
| `token` | string | yes | Firebase's token for the phone. Empty, with a package the offer lacks, reports the missing app. |
| `package` | string | yes | The phone's package. |
| `publicKey` | string | yes | The P-256 public key pushes are sealed to, base64. |
| `auth` | string | yes | The 16-byte secret, base64. |
| `backgroundSync` | boolean | no | The phone handles a push with no notification that only asks it to sync. |
| `heartbeat` | boolean | no | Protocol 36: send an hourly heartbeat push, so the phone can tell a quiet server from one that is gone. |

| Push records | Field | Type | Required | Meaning |
| --- | --- | --- | --- | --- |
| PushTestShownParams | `id` | string | yes | The test push's message id, at most 64 characters. |
| PushStatus | `available` | boolean | yes | Pushes are on. |
| | `lastSent` | date | no | When one last went. |
| | `phones` | PushPhone[] | no | Each phone that matters to them. |
| PushPhone | `name` | string | yes | The device's name. |
| | `state` | string | yes | `on`, `failing`, `missingApp` or `notSignedUp`. |
| | `failures` | integer | no | Pushes failed since the last that went. |
| | `reason` | string | no | The newest failure: `refused`, `unreachable` or `gone`. |
| | `status` | integer | no | Google's HTTP status; 0 when none came back. |
| | `package` | string | no | With `missingApp`: the package the project lacks. |

### Phone contacts

A PC never talks to Google about contacts. It hands a request to the server, which keeps it until a phone with "Save
contacts from your PC" on takes it, and keeps the phone's answer for the PC (protocol 29). No call reaches a service and
none is journaled; `phonebook.submit` is idempotent by the request's id instead.

| Method | Since | Kind | Params | Result |
| --- | --- | --- | --- | --- |
| `phonebook.offer` | 29 | read | PhoneContactsOfferParams | `{}` |
| `phonebook.status` | 29 | read | none | PhoneContactsStatus |
| `phonebook.submit` | 29 | read | PhoneContactRequest | PhoneContactState |
| `phonebook.results` | 29 | read | PhoneContactResultsParams | PhoneContactResults |
| `phonebook.search` | 29 | read | PhoneContactSearchParams | PhoneContactSearch |
| `phonebook.take` | 29 | read | none | PhoneContactTake |
| `phonebook.done` | 29 | read | PhoneContactDoneParams | `{}` |

| PhoneContactRequest | Type | Required | Meaning |
| --- | --- | --- | --- |
| `id` | string | yes | Made by the PC, one per action. The same id again is the same request. |
| `kind` | string | yes | `new`, `addNumber`, `photo`, or `search` (in a phone's take only). |
| `givenName` | string | no | `new`: the first name. |
| `familyName` | string | no | `new`: the last name. |
| `phone` | string | no | The number. |
| `phoneType` | string | no | `mobile`, `home`, `work`, `main` or `other`. |
| `company` | string | no | `new`: the company. |
| `contact` | string | no | `addNumber`: the phone's key for the contact, from a search. |
| `photo` | string | no | `photo`: a PNG or JPEG, base64, at most 1 MiB. Absent removes the photo. |
| `query` | string | no | `search`: the name searched for. |

| Phone contact records | Field | Type | Required | Meaning |
| --- | --- | --- | --- | --- |
| PhoneContactsOfferParams | `on` | boolean | yes | The calling phone saves contacts from PCs. |
| | `account` | string | no | The Google account it saves into. |
| PhoneContactsStatus | `phones` | ContactsPhone[] | yes | Each phone that saves contacts: `name` and `account` (strings) and `connected` (boolean). |
| PhoneContactState | `id` | string | yes | The request. |
| | `state` | string | yes | `waiting`, `saved`, `already`, `notFound`, `several`, `refused`, `failed`, `unknown` or `full`. |
| | `name` | string | no | The contact's name, where the phone gave one. |
| PhoneContactResultsParams | `ids` | string[] | yes | Up to 50 requests. |
| PhoneContactResults | `results` | PhoneContactState[] | yes | Where each stands. |
| PhoneContactSearchParams | `query` | string | yes | A name. |
| PhoneContactSearch | `state` | string | yes | `answered`, `noPhone`, `noAnswer` or `refused`. |
| | `matches` | PhoneContactMatch[] | no | Each with `contact` (the phone's key), `name` and `numbers` (integer). |
| PhoneContactTake | `requests` | PhoneContactRequest[] | yes | The calling phone's waiting requests. One taken and not answered is offered again. |
| PhoneContactDoneParams | `id` | string | yes | The request. |
| | `outcome` | string | yes | A state other than `waiting`. |
| | `name` | string | no | The contact's name. |
| | `matches` | PhoneContactMatch[] | no | A search's matches. |

## Shared records

Records used by more than one method or event. Many fields come straight from a service and carry its words; a client
MUST accept a word it does not know in such a field and draw what it can. The fields a service fills differ by service.

### Page

A page of a list read from newest to oldest. `chats.list`, `messages.page` and `search.query` answer with one.

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `items` | T[] | yes | The page's items, newest first. |
| `hasMore` | boolean | yes | Older items remain. |
| `oldestCursor` | string | yes | Pass as `olderThan` (or `cursor`) to read the next page; null when there is none. |
| `newestCursor` | string | yes | The cursor at the page's newest end; may be null. |
| `isRefreshing` | boolean | no | The page is usable cached content and the service is still refreshing it. |
| `warning` | string | no | Some sources answered and one needs the read asked again. |
| `unavailableScopes` | string[] | no | Scopes that did not answer; keep the rows held from them. |

### ChatSummary

One conversation as the list draws it.

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `id` | string | yes | The conversation's id. Its prefix is the [scope](#serverstate) of the account that owns it. |
| `accountId` | string | yes | The account. |
| `title` | string | yes | Its name. |
| `network` | string | yes | The service, in the service's own word. |
| `type` | string | yes | `single` or `group`. |
| `lastActivity` | date | yes | The newest activity; may be null. |
| `unreadCount` | integer | yes | Unread messages. |
| `isMuted` | boolean | yes | Notifications are off. |
| `isPinned` | boolean | yes | Pinned to the top. |
| `isArchived` | boolean | yes | Archived. |
| `isReadOnly` | boolean | yes | Nothing can be sent to it. |
| `avatarUrl` | string | yes | Its picture; may be null. |
| `preview` | [ChatMessage](#chatmessage) | yes | The message the list shows under the title; may be null. |
| `memberChatIds` | string[] | yes | For a merged conversation, the conversations in it. |
| `defaultMemberChatId` | string | yes | The member a merged conversation sends through; may be null. |
| `mergedIntoChatId` | string | yes | The merge this conversation is part of; may be null. |
| `capabilities` | ChatCapabilities | yes | What can be done in it. |
| `participants` | [ChatParticipant](#chatparticipant)[] | yes | The people in it, possibly only some of them. |
| `participantCount` | integer | yes | How many people are in it. |
| `expectedTransport` | string | no | How a new message will go, where the service says (SMS or RCS). |
| `avatarColor` | string | no | The color behind its initials. |
| `isEncrypted` | boolean | no | End-to-end encrypted, where the service says outright. Absent is not known, never "no". |
| `isMarkedUnread` | boolean | no | Marked unread by the person. |
| `isSpam` | boolean | no | Filed as spam by the service. |
| `snoozedUntil` | date | no | Its snooze's end. |
| `isCallHistory` | boolean | no | A record of calls or voicemail, not somewhere to send a text. |
| `savedSwitch` | SavedEncryptionSwitch | no | The newest saved encryption switch outside the loaded history: `encrypted` (boolean), `at` (date) and optional `savedThrough` (date). |
| `mutedUntil` | date | no | When a timed mute ends. |
| `readUpTo` | date | no | How far the account has read, where the service keeps a watermark. |
| `serviceMute` | ServiceMute | no | A mute set on the service itself; its `until` (date) is null for a mute until turned off. |
| `isMarketplace` | boolean | no | A Marketplace buyer and seller's conversation. Sent only when true. |

ChatCapabilities holds `reply`, `edit`, `delete` and `reaction` (integers, may be null), `readReceipts` and
`typingNotifications` (booleans, may be null), all required, and optional `maxTextLength` (integer), `renameGroup`,
`addMembers` and `removeMembers` (booleans). A null capability is unknown, and an unknown capability MUST NOT enable an
action.

### ChatParticipant

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `id` | string | yes | The person's id in the conversation. |
| `displayName` | string | yes | Their name. |
| `avatarUrl` | string | no | Their picture. |
| `isSelf` | boolean | no | The account itself. |
| `phone` | string | no | A phone number the service gave. |
| `username` | string | no | A handle the service gave. |
| `isContact` | boolean | no | One of the account's saved contacts. Absent is never "yes". |

### ChatMessage

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `id` | string | yes | The message's id. |
| `chatId` | string | yes | Its conversation. |
| `senderId` | string | yes | Who sent it. |
| `senderName` | string | yes | Their name; may be null. |
| `timestamp` | date | yes | When it was sent. |
| `sortKey` | string | yes | Orders messages with the same time. |
| `text` | string | yes | Its words; may be null. |
| `type` | string | yes | The service's kind, such as `text`, `img`, `video`, `audio`, `file`, `system`, `scheduled` or `approval`; may be null. |
| `isOutgoing` | boolean | yes | The account sent it. |
| `isDeleted` | boolean | yes | It was unsent or deleted. |
| `isHidden` | boolean | yes | It is not drawn. |
| `editedAt` | date | yes | When it was last edited; may be null. |
| `replyToId` | string | yes | The message it answers; may be null. |
| `attachments` | [MessageAttachment](#messageattachment)[] | yes | Its files. |
| `reactions` | MessageReaction[] | yes | Each a `key` (the reaction) and a `participantId`, both required. |
| `delivery` | MessageDelivery | yes | How far it got. |
| `transport` | string | no | How it went, where the service says. |
| `encryptionSwitch` | boolean | no | A system line saying the conversation turned encryption on (true) or off. |
| `callKind` | string | no | The service's kind of call or voicemail. |
| `isEncrypted` | boolean | no | This message went end-to-end encrypted. Absent is not known. |
| `pendingId` | string | no | The id a send's receipt named it by, when that is not its own id. |
| `action` | NoticeAction | no | A button on a service's own line: `title` and the https `url` it opens. |
| `approval` | AgentApproval | no | On an `approval` message: `command` and `description` (strings), `state` (an [approval state](#string-enums)), and optional `expires` (date), `advised` (the agent's own check advised against it) and `cut` (the command was too long to keep whole). |

MessageDelivery holds `sendState` (string, the service's word such as `PENDING` or `SUCCESS`),
`deliveredParticipantCount` (integer), `seen` (boolean), `seenAt` (date) and `seenBy` (map<string,boolean>, by
participant), all required and nullable, and optional `readMark` (string[], those for whom this is the newest message
read).

### MessageAttachment

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `name` | string | yes | The file's name; may be null. |
| `type` | string | yes | The service's kind of file. |
| `mimeType` | string | yes | Its type; may be null. |
| `size` | integer | yes | Its length; may be null. |
| `isVoiceNote` | boolean | yes | A voice recording. |
| `isGif` | boolean | yes | An animated GIF. |
| `isSticker` | boolean | yes | A sticker. |
| `id` | string | no | The service's id for it. |
| `sourceUrl` | string | no | Where the server fetches it from. A client reads it through `media.read`, never directly. |
| `width` | number | no | Its width. |
| `height` | number | no | Its height. |
| `availability` | string | no | `preview`, `downloading`, `manual`, `failed` while the phone hasn't downloaded it, or `deleted` when the server's file store no longer has it. |
| `link` | string | no | Where a shared reel, post or link leads. |
| `play` | boolean | no | The picture stands for something that plays. |
| `description` | string | no | What a linked page says about itself. |
| `caption` | string | no | Words sent with it. |
| `durationSeconds` | number | no | How long a recording runs. |
| `actionTitle` | string | no | What the service's button on a shared card says. |

### ChatAccount

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `id` | string | yes | The account's id. |
| `network` | string | yes | Its service. |
| `displayName` | string | yes | What the person knows it by. |
| `status` | string | yes | How it stands, in the service's words. |
| `bridgeId` | string | yes | The connection it belongs to. |
| `provider` | string | yes | The backend that serves it. |

### SendPermission

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `allowed` | boolean | yes | It can be sent. |
| `reason` | string | yes | Why not, as a sentence. |
| `maxTextLength` | integer | no | The longest text. |
| `pending` | boolean | no | The answer is not known yet; ask again. |
| `caution` | string | no | A sentence to show before sending although it is allowed. |

### SendReceipt

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `pendingMessageId` | string | yes | The id the sent message is known by until the service's copy arrives (see `pendingId`). |
| `pendingMessageIds` | string[] | no | For a batch, one per file. |

### ContactPerson

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `accountId` | string | yes | The account that found them. |
| `id` | string | yes | Their id on the service. |
| `name` | string | yes | Their name. |
| `username` | string | yes | Their handle; may be null. |
| `phone` | string | yes | Their number; may be null. |
| `email` | string | yes | Their email; may be null. |
| `cannotMessage` | boolean | yes | The service won't let the account message them. |
| `isSelf` | boolean | no | The account itself. |
| `avatarUrl` | string | no | Their picture. |

### SharedRow

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `key` | string | yes | The row's key. |
| `rev` | integer | yes | The commit that last wrote it. |
| `value` | any | no | Its JSON, present when it is at most 64 KiB. |
| `deleted` | boolean | no | The row was deleted at `rev`. |
| `size` | integer | no | With no `value` on a live row: the value's length. Read it with `state.get`. |

### Event payloads

#### RealtimeEvent

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `kind` | [RealtimeKind](#string-enums) | yes | What happened. |
| `chatId` | string | no | The conversation. |
| `ids` | string[] | no | The conversations or messages it concerns. |
| `isNewMessage` | boolean | no | A message arrived, rather than one changing. |
| `receivedAt` | date | no | When the server received it. A server sets it on every event it sends; a client judges a replayed message by it. |
| `scope` | string | no | The account's scope, for a connection event. |
| `receiptOnly` | boolean | no | Only read or delivery marks changed. |
| `signInOnly` | boolean | no | Only the sign-in was refused; the pairing stands. |
| `isHistory` | boolean | no | It came from a history fill, not live. |
| `clientLink` | boolean | no | It came from the service's link to its phone or browser client. |

#### ServerState

What a client's synchronous answers come from. It names no conversation, message or credential, and a client MUST NOT
log it.

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `scopes` | ScopeState[] | yes | One per connection scope. |
| `messenger` | object | yes | `connected`, `saved` and `encryptedEnabled` (booleans) and `encrypted` ([MessengerEncryption](#string-enums)). |
| `instagram` | object | yes | `connected` and `saved` (booleans), `accountId` and `accountName` (strings, may be null). |
| `google` | object | yes | `pairingLost`, `signInExpired`, `signInHeld`, `signInSettling` and `historyIndexing` (booleans), `lastSignInFailure` and `defaultSmsLine` (strings, may be null). |
| `voice` | GoogleVoiceAccountState[] | yes | Each Voice account, as in [Accounts](#accounts). |
| `voiceKnownKeys` | string[] | yes | The keys of every Voice account the server knows. |
| `limits` | ServerLimits | yes | The server's fixed limits. |
| `typing` | object | yes | `canReceive` and `canSend` (booleans, optional). |
| `revisions` | object | yes | `messenger`, `instagram`, `google` and `voice` (integers, optional): how often each account changed in this run, so a change the state doesn't show still arrives. |
| `identity` | object | no | `googlePaired` (boolean), `localKey` (string, may be null) and `savedScopes` (each an `accountId` and `scope`). |
| `hermes` | object | no | Protocol 31: `address` (may be null) and `agents`, each with `name`, `title`, `status` and `hasKey`. Never a key. An older server also sends `canConfigure`, always false, which a client ignores. |

The scope prefixes are `google-direct:`, `messenger:`, `instagram:`, `hermes:`, and `gvoice:` followed by the Voice
account's key and a colon.

| ScopeState | Type | Required | Meaning |
| --- | --- | --- | --- |
| `scope` | string | yes | The conversation-id prefix the connection owns. |
| `connected` | boolean | yes | Up and signed in. |
| `configured` | boolean | yes | A session is saved for it. |
| `needsSignInOnly` | boolean | no | Only the sign-in was refused; renewing it brings the account back. |
| `holdsPartialCopies` | boolean | no | Some messages are kept only in part. |
| `windowReads` | [WindowReads](#string-enums) | no | Whether `history.window` works here. |
| `canSave` | boolean | no | Its attachments can be saved now. |
| `drawsPhotosAtOnce` | boolean | no | Several photos can be drawn the moment Send is pressed. |
| `waitsOnSignIn` | boolean | no | It stopped and waits for the person to sign in again. |
| `health` | string | no | An [account health word](#string-enums). A client that knows it reads it instead of the flags above. |
| `reason` | string | no | An [account health reason](#string-enums). |

ServerLimits holds only optional fields, where zero and false are the careful answers: `hasLocalActionOptions`,
`maxFirstMessageLength`, `groupNameMaximum`, `addMaximum`, `batchItemLimit`, `googleAbsent`, `voiceAbsent`,
`instagramAbsent` (the server runs no such service), `unarchivesChats`, `firesScheduled` (the server serves
`scheduled.*`), `chromeOutOfDate` and `repeats` (the server serves `repeats.*`).

#### AccountSignal

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `name` | string | yes | An [account signal](#account-signals). |
| `value` | boolean | no | Its value, for a signal that carries one. |

#### ProgressPayload

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `clientOpId` | string | yes | The mutation it reports on. |
| `text` | string | yes | A sentence for the person, such as a step of a sign-in. |

#### TypingUpdate

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `participants` | TypingParticipant[] | yes | Everyone typing now; empty when no one is. Each has `userId`, `displayName` and `expiresAt` (date), and optional `status`, what they do instead of typing. |

#### CaughtUpNotice

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `ids` | string[] | yes | The messages that arrived while the account was away. |
| `announced` | boolean | no | A notification was already raised for them. |

#### SharedChange

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `epoch` | string | yes | The store's epoch. |
| `rev` | integer | yes | The commit. |
| `rows` | [SharedRow](#sharedrow)[] | yes | The rows it wrote. A client applies it only when it follows the replica's `rev`, and reads with `state.sync` otherwise. |

#### HistoryChange

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `from` | string | yes | The revision the change applies on top of. |
| `to` | string | yes | The revision after it. |
| `messages` | [ChatMessage](#chatmessage)[] | yes | Messages new or changed. |
| `removed` | string[] | yes | Ids of messages that went. |
| `reset` | boolean | no | Replace the copy with `messages`. |
| `truncated` | boolean | no | More changed than an event carries; read the copy with `history.sync`. |

#### HistoryRowChange

| Field | Type | Required | Meaning |
| --- | --- | --- | --- |
| `chatId` | string | yes | The conversation. |
| `row` | [ChatSummary](#chatsummary) | yes | The row now; null when it left the list. |

## String enums

Every enum crosses the wire as a camelCase string. A client MUST accept a value it does not know and treat it as the
careful case (no capability, unknown state), unless this table says otherwise.

| Enum | Values |
| --- | --- |
| ChatSetting | `archived`, `pinned`, `muted`, `markedUnread`, `spam` |
| OpState | `running`, `done`, `failed`, `unknown` |
| RealtimeKind | `connected`, `disconnected`, `authenticationRequired`, `resyncRequired`, `chatChanged`, `chatDeleted`, `messageChanged`, `messageDeleted` |
| SearchKind | `conversations`, `participants`, `messages` |
| SearchContent | `all`, `photos`, `videos`, `links`, `files`, `audio`, `calls`, `voicemail` |
| SharedWriteStatus | `written`, `conflict`, `refused` |
| SharedWriteCondition | `neverHeld` |
| WindowReads | `never`, `always`, `perChat` |
| MessengerEncryption | `unknown`, `off`, `connecting`, `ready`, `down`, `deviceGone`, `deviceMissing` |

These fields are plain strings with a fixed set of words.

| Words | Where | Values |
| --- | --- | --- |
| Account health | ScopeState `health`, ServerAccount `health` | `not_set_up`, `connected`, `reconnecting`, `waits_on_sign_in`, `gave_up` |
| Account health reason | ScopeState `reason`, ServerAccount `reason` | `phone_unavailable`, `renewing`, `sign_in_expired`, `pairing_lost`, `signed_out`, `session_unreadable`, `account_check`, `account_suspended` |
| Approval state | AgentApproval `state`, HermesApprovalAnswer `state` | `pending`, `unknown`, `approved`, `denied`, `expired`, `closed` |
| Account failure | `account_failed` messages | `not_on_this_host`, `account_moved_away`, `remove_unknown`, `remove_not_offered`, `join_declined`, `join_expired`, `join_failed` |
| Scope prefix | conversation ids, ScopeState `scope` | `google-direct:`, `messenger:`, `instagram:`, `hermes:`, `gvoice:` |
| Server account provider | ServerAccount `provider` | `google-messages`, `messenger`, `instagram`, `google-voice` |
| Server account state | ServerAccount `state` | `connected`, `saved`, `paired` |
| Chrome sandbox | ServerStatus `chromeSandbox` | `active`, `inactive`, `unknown`, `off` |
| Backup state | ServerBackupStatus `state` | `no_folder`, `off`, `no_password`, `on`, `failing`, `running`, `restoring` |
| Backup failure | ServerBackupStatus `failure` | `folder`, `space`, `password`, `messenger`, `local`, `write`, `busy`, `no_folder`, `no_password` |
| Server log | ServerLogReadParams `name` | `server`, `server.previous`, `google-messages`, `google-messages.previous`, `google-messages.sign-in-history`, `google-voice`, `google-voice.previous`, `instagram`, `instagram.previous`, `messenger`, `messenger-helper`, `messenger-helper.previous` |
| History copy outcome | HistoryCopyCheck `outcome` | `same`, `differ`, `behind`, `unknown` |
| State import status | StateImportResult `status` | `done`, `space_mismatch`, `invalid`, `space_in_use` |
| Scheduled status | ScheduledAnswer `status` | `done`, `conflict`, `already_sending`, `refused`, `retired` |
| Scheduled id prefix | ScheduledAnswer `id` | `host:scheduled:` |
| Repeat status | RepeatAnswer `status` | `done`, `refused` |
| Shared category | SharedRow `key` | `preferences`, `chatpref`, `name`, `snooze`, `merges`, `labels`, `draft`, `draft-owner`, `saved`, `avatar-v2`, `scheduled`, `repeat`, `refused`, `outbox` (below 35) |
| Shared row id | fixed row ids | `groups` (merges), `book` (labels), `read-here`, `private-reading.` followed by a service (preferences), `all` (an older app's scheduled), `unsettled` (an older app's refused) |
| Push phone state | PushPhone `state` | `on`, `failing`, `missingApp`, `notSignedUp` |
| Push failure | PushPhone `reason` | `refused`, `unreachable`, `gone` |
| Phone contact kind | PhoneContactRequest `kind` | `new`, `addNumber`, `photo`, `search` |
| Phone contact state | PhoneContactState `state` | `waiting`, `saved`, `already`, `notFound`, `several`, `refused`, `failed`, `unknown`, `full` |
| Phone contact search | PhoneContactSearch `state` | `answered`, `noPhone`, `noAnswer`, `refused` |
| Event kind | event `kind` | `realtime`, `resync`, `state`, `account`, `progress`, `typing`, `caughtUp`, `shared`, `history`, `row` |
| Account signal | AccountSignal `name` | `sims`, `defaultSmsApp`, `renumbered`, `reconnectAbandoned`, `backup`, `push`, `phoneContacts` |

## Limits and timeouts

These are the server's and clients' current choices, not rules of the protocol. A client SHOULD NOT depend on them
beyond respecting a refusal; a server MAY change them without a new protocol version.

| Area | Choice |
| --- | --- |
| Door | Port 8787. 4 MiB per WebSocket message. Upgrade handshake 5 s. At most 8 handshakes pending, 2 from one address, 64 upgraded connections, 4 per device. Keep-alive ping every 20 s, closed after 20 s without an answer. |
| Requests | 256 in flight per connection. |
| Pairing | A pairing code is 10 characters and lasts 10 minutes. At most 4 join requests wait at once; each lasts 10 minutes, and its finish code 5 minutes and 3 tries. |
| Event log | The newest 4096 events are kept for replay; a connection's queue holds 1024 before it is sent a resync. |
| Mutations | The journal keeps each `clientOpId` 24 hours. A service call already under way outlives its connection by 2 minutes. |
| Shared state | A value at most 1 MiB, sent inline up to 64 KiB. A page at most 500 rows and 2 MiB. A `shared` event at most 1 MiB. 64 writes per `state.put`, 256 keys per `state.get`, keys at most 256 characters. |
| History | `history.sync` and `history.older` 50 messages by default, 200 at most. `history.feed` 500 by default, 2000 at most, about 1.5 MB. 500 changes and 100 messages per event; `history.changes` resets past 5000 conversations. `history.verify` 64 copies. |
| Files | Upload chunks 1 MiB, 64 uploads open, an idle upload kept 1 hour. Files up to 256 MiB, 32 in a batch, 4 media fetches at once, a prepared clip up to 8 MiB. |
| Reads | `history.window` up to 1000 rows; 512 message ids per `messages.loadLinkPreviews`; 64 lookups per call. |
| Client state | 16 services in `privateReading`, each word at most 64 characters. |
| Devices | A device name at most 64 characters. |
| Logs | `host.logs` 256 KiB per chunk; `head` covers the first 64 bytes. |
| Backups | A password of 12 to 256 characters. |
| Push | A test push id at most 64 characters. |
| Phone contacts | Ids and phone numbers at most 64 characters, names 128, accounts 320, queries 128; a photo at most 1 MiB; 25 matches, 50 ids per `phonebook.results`, 50 waiting requests, answers kept 14 days. |
| Clients | Reconnect after 250 ms, doubling to 10 s, with jitter. Connect timeout 5 s; hello timeout 10 s. A mutation still `running` is checked after 2 s, then every 10 s, and given up as unknown after 3 minutes. Android gives a call 30 s and a list sync 120 s. A client keeps up to 4096 events waiting and remembers 256 operations. |

## Versioning

The protocol version is one integer, separate from the app's version number. Both ends of a connection name the
version they speak in `hello`, and the server picks the highest both speak.

- Adding an optional field to a record, a new method, a new event kind or a new account signal needs no new version
  when an older peer can ignore it. A server MUST NOT send a newer method's events or a newer category's rows to a
  connection whose version predates them.
- Removing or renaming a field, changing what a field means, or adding an enum value an older peer must understand
  REQUIRES a new version. The server gates the change on the negotiated version, and keeps the old behavior for older
  connections while it still serves them.
- A new method is recorded with the version that brought it, and a connection below that version gets `not_supported`.
  A field a method gained later, which an older server would read past (a scheduled send's `files`, a sync's
  `heldOnly`), is recorded beside its method with its own version. A client SHOULD NOT send either to a server whose
  negotiated version is below it.
- Raising the oldest version served (25 now) drops older clients, which are then refused with `protocol_unsupported`.

| Version | Brought |
| --- | --- |
| 1 | The base methods, event kinds, mutations and journal. |
| 2 | Shared state (`state.*`, `shared` events). |
| 3 | Shared preferences, names and snoozes. |
| 5 | Shared merges and labels. |
| 6 | Shared drafts. |
| 7 | Shared read-here marks and private reading. |
| 8 | Saved messages and custom pictures. |
| 9 | Scheduled sends kept by the server. |
| 10 | Discarding a scheduled send. |
| 11 | `state.import`. |
| 12 | Signing in on the server. |
| 13 | QR pairing. |
| 14 | The age of the server's Chrome. |
| 15 | Google Voice sign-in on the server. |
| 16 | Moving accounts between servers. Retired: a server answers `accounts.move.*` as an unknown method. |
| 17 | The account guard. |
| 18 | `host.logs`. |
| 19 | The device schema. |
| 20 | Server administration (`host.status`, `host.accounts`, `devices.rename`). |
| 21 | Join requests. |
| 22 | Push, and finishing a join with a code. |
| 23 | `chats.sync`. |
| 24 | Whole history (`history.sync`, `history.older`, `history.changes`, `history` events). |
| 25 | The feed (`history.feed`, `history.verify`, `history.mirror`, `row` events). The oldest version served. |
| 26 | Server backups. |
| 27 | Join links, signing in through the server page, test pushes. |
| 28 | The move password. |
| 29 | Phone contacts. |
| 30 | More than one account of a service. A server holding one refuses older clients. |
| 31 | Hermes and repeats. Hermes is set up on the server's page alone: `accounts.hermes.configure` is retired and answered as an unknown method, and the state's `canConfigure`, which every server sent as false, is gone. |
| 32 | Hermes approvals. |
| 33 | `heldOnly` on `history.older`. |
| 34 | `heldOnly` on `history.sync`. |
| 35 | Refused sends as `refused` rows. |
| 36 | The heartbeat push. |
| 37 | Files in scheduled sends. |
| 38 | Names in scheduled sends. |
| 39 | `if: neverHeld` on a create-only `state.put` write. |

Both servers and all three clients move to a new version together: the Windows app and the server share one version
number, and Android's `PROTOCOL` and `mlink` follow in the same change.

## Conformance

The contract harness, `tests/MessageLink.ContractTests`, is the conformance test. It runs the server engine both
servers share, the network door, the local pipe and the clients through the same checks, so a server or client that
passes it speaks this protocol. Android's `android\Test-Protocol.ps1` runs the Kotlin client's protocol tests against
the sample server.

The harness's `ProtocolDoc` suite also checks this document. It fails when a method in the catalogue, a pairing method,
an event kind, an account signal, an error code, a value of an enum a method or event carries, or a fixed word the
Protocol project defines is not named here in backticks. A change that adds one MUST describe it here in the same
change.
