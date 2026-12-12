# Glossary

Words this repository uses with one meaning. Add a word when it has been used two ways. Entries are in alphabetical
order.

## The product's names

- **Message Link** is the product's name everywhere a person looks. Its earlier name was **Messages** (`Messages.exe`,
  `Messages for Windows`). The app no longer reads the data folder of that name. Projects, namespaces, Go modules and
  environment variables use `MessageLink.*`, `messagelink.local/*` and `MESSAGELINK_*`. The "Names" section of
  `AGENTS.md` lists the names nobody sees that still say Messages.
- **natv labs** makes Message Link. Its earlier name was **Wrenchware**: the GitHub account `wrenchware`, the
  `ghcr.io/wrenchware` image and `wrenchware.github.io/message-link`. The Microsoft Store package identity
  `Wrenchware.Switchboard-MessagesforWindows` keeps it, because the Store fixed it when the app was reserved.

## Terms

- **Account availability** (`HelperAvailability` in Backends) is whether a helper account can be used now: connected,
  not set up, waiting (something will connect it without the person), needing the person (with the reason and the
  service's refusal code), or gave up. The account's `HelperSlot` decides it from the facts its backend gives: whether
  a session is saved, whether a sign-in is under way, and the refusal code the service gave. The account's health, a
  send's answer, a read's failure and a Restart's refusal all come from it. Google Messages' health is the exception:
  it shows the link to the phone (`GoogleLinks`).
- **Account kind** (`AccountKind` in Backends) is one kind of helper account: Google Messages, Messenger, Instagram or
  Google Voice. Each kind owns how its accounts restore at the server's start, sign in, take a helper restart and stop,
  how their feed is held, whether the restore ledger counts them, and what is different about its first account. The
  server's composition, its restore and both hosts go through the kinds rather than naming a service. Google Voice has
  no first account and adds its numbers itself; Hermes is not a helper account and has no kind.
- **Catch-up** is what happens when the server's copy of a shared row arrives and replaces what this device had. Each
  unconfirmed change is applied again to the server's row. A change that no longer applies is either dropped or kept
  for later, as the row's rules say. Labels and merges drop it and tell the user. Read-here marks keep it. The
  replica's side of a catch-up is `ISharedRowFollower`. "Follower" is a word for the code only.
- **Client composition** is what every client of a server is built from: the replica of the server's shared rows, the
  stores over it, the conversation list (its reader and its state), the private-reading gate, search, the realtime feed,
  and the followers of changes made on other devices. The stores cover chat preferences, names, snoozes, merges, labels,
  read-here marks, saved messages, drafts, the outbox, and scheduled and repeating sends. The window, mlink and the checks build it the same way (`ClientComposition` in
  Client). A read that clears Mark unread or a snooze clears the shared row there, for every host. A host adds only what
  differs: how it reaches the server, its dispatcher, notifications, read-ahead, the read-here role and the
  private-reading choice. The sample conversations build it over this PC's `state.db`, with no followers. "Composed
  client" is a word for the code only.
- **Conversation actions** are the changes to a conversation that go to its service, or that Message Link makes in the
  service's place: archive, delete, block and report spam, and not spam. `ConversationActions` in Presentation holds
  their rules for both the Windows menu and the console. Pin, mute, unread and snooze are conversation preferences
  instead. Labels belong to Message Link too, and are neither.
- **Conversation preferences** are the changes to a conversation that stay in Message Link: pin, mute, marked unread,
  and remind me later. Nothing is sent to the service. `ConversationPreferences` in Presentation holds their rules for
  both the Windows app and the console.
- **Device file** is a Messenger account's `e2ee.db`. It is the encrypted-messaging device that Facebook knows this
  copy of the app as: its keys and its sessions with other people's devices, kept by the whatsmeow library inside
  mautrix-meta. The file is an identity. If it is lost, the account's encrypted chats break, and if it is copied, a
  second device appears. It is also called the device database, the encrypted-device database or the device store.
  The only change Message Link makes to it is removing the messages it moved into the kept store (the helper's
  `absorb` step).
- **Handed out** describes a message that a service's helper has given Message Link during the helper's current
  session: in a page read, as a live arrival, or in a conversation the helper read while catching up (`MediaNews`). The
  Google Messages, Messenger and Instagram helpers can fetch a picture only after its message has been handed out, and
  they forget what they handed out each time they reconnect.
- **Helper** is a Go program that the app or the server runs as a separate process. There is one for each messaging
  service except Hermes, plus the server's tailnet door and the PC's `tailnet-helper.exe`. Their source and build
  scripts are in `helpers/`.
- **Hermes thread commit** (`HermesThreadCommit` in Backends) is the only way a Hermes thread changes. A change is
  saved first, then applied in memory, then sent to clients as what it changed, so a failed save changes nothing
  anywhere. The commit owns the threads in memory and the lock under which they change. The Hermes backend's settings
  and report access change under that same lock. The one change kept in memory without being saved is a reply that is
  still arriving; it is saved with the thread's next commit. The commit also owns the Hermes files that Message Link
  keeps. Each file belongs to exactly one saved message, or is pending until that message is saved. The commit that
  saves the message adds the file to the list, and the commit that removes the message, or marks the file deleted,
  removes the file.
- **Inbox cache** (`InboxCache`) is what the phone saves between runs: the conversation list, the shared rows, and a
  cached copy of each conversation. A cached copy holds at most the newest 1,000 messages and the server revision they
  reach. Opening a conversation shows its cached copy at once and asks the server only for what changed since that
  revision. `KeptConversation` keeps the earlier name, "kept copy", because the shape of the saved copies is derived
  from that class.
- **Inbox state** (`InboxState` in Presentation) is a PC client's conversation list and its rules: the rows loaded and
  followed from the server, the merged rows, the mute and snooze clocks, reads in flight, the unread count and the
  tray's list, and the pinned list with its saved order. Services and mlink change it through its methods. It
  publishes one snapshot per change, and the window's conversation list only filters and draws that snapshot.
- **Instagram read marker** (`InstagramReadMarker` in Backends) is one Instagram account's rule for marking a
  conversation read: whether a read is sent at all (inbox only, not held back after a failure), at which Instagram item
  and time, and whether Instagram kept a read it took. It turns a list row's preview id and the app's message ids into
  Instagram's. The backend only sends what it plans and reports how that went; read drift asks it, never Instagram,
  whether a read held.
- **Kept store** is a Messenger account's `messages.db`: the Messenger helper's own store of the messages it has
  received and their conversations, with each message body sealed. It belongs to Message Link, not to the library, so
  it can hold markers of its own, such as `vacuum_owed`. It is also called retained or kept history. Unlike the device
  file, it is not an identity.
- **Label book** (`LabelBook` in Presentation) is the user's labels in the order they were made, and which labels
  each conversation has. It is one shared row per profile (`labels:`). It owns the rules for a label's name (cleaned,
  at most 32 characters, and two names that differ only in case are the same label) and for a new label's color. The
  window's and mlink's labels (`LabelStore`) and the server's Marketplace label all change it through those rules.
  `LabelBook` also reads and writes its own saved form, which nothing else reads, and whose JSON never changes.
- **Merged conversation** is one row that shows up to eight one-to-one conversations with the same person, on any
  services, as one timeline. Its members are the conversations it names, plus every Google Voice conversation of the
  same account and person, which it folds in. A member the device holds no row of is drawn from the copy the merge
  saved when it was last seen. The merge is a shared row; its unread count, settings and reads are worked out on each
  client. `MergedConversations` in Presentation owns it on the PC, and `MergedConversation` on Android, held to the same
  tables of cases (`merged-row-cases.json`, `merge-read-cases.json`). Product rules are in
  `research/merged-conversations.md`.
- **Network door** is the server's HTTPS listener (`NetworkServer` in Server.Network). Devices, the server page,
  pairing, requests to join and Hermes reports all arrive there, and `DoorAdmission` decides where each request goes.
- **Not yet and gone** describe a picture its service said was unavailable. The picture is *not yet* when the service
  said so before its message was handed out, and *gone* when it said so after. Google Voice's answer is final either
  way. A not-yet picture waits without showing anything and is requested again. A gone picture shows a faint
  struck-through glyph, or its link card shrinks to its text, and it returns only when its message is handed out
  again. `MediaTile` in Presentation decides which state applies, and the tile only displays it.
- **Outbox** is a client's sends that are still on their way. Each stays there until the server sends back its own
  copy of the message. On Android, `Outbox` (`android/.../live/Outbox.kt`) only matches each copy to its send, and
  `LiveInbox` keeps the sends. Since protocol 35 the server files its record of a refused send under `refused:`. Only
  the wire format for older clients and the method `outbox.dismiss` still say outbox.
- **Password again** (`PasswordAgain` in Server.Network) is the server page's rule for when a signed-in browser must
  type the server password again before a step, and for how long that entry counts. The steps are a phone code, a
  removal, an account sign-in and the backup's password.
- **Phone link status** (`PhoneLinkStatus` in Presentation) is the small amber status under a Google Messages
  conversation's title. It appears once the phone has been out of reach for 2 s, and never in the first 5 s after
  launch. Its texts are "Reconnecting to phone…", "Phone unavailable", "Renewing Google sign-in…", "Google sign-in
  needs renewing" and "Not paired".
- **Port set** (`ClientPorts` in Client) is every port the window needs from a server, as one record. The server's
  proxies and the sample conversations each fill the whole record, so a build fails if either leaves a port out.
- **Replica** (`ReplicatedStateStore` in Client) is a client's copy of its server's shared rows. The client reads from
  it at once, and it keeps the client's writes while the client is offline.
- **Restart** on its own means a helper restart: Connection health's Restart, which replaces one service account's
  helper with a new one started from the saved session (`HelperRecovery.RestartAsync`). It never signs in, pairs or
  renews. A Hermes conversation restart is a different thing: a conversation Hermes can't continue moves to a new Hermes
  session by itself and shows "Conversation restarted" (`HermesBackend.Restart.cs`). It is always called a
  conversation restart.
- **Revision** is the server's number for a conversation's history (protocol 24). A copy at a revision holds every
  change up to it.
- **Server composition** is what every server is built from: its stores and their locations, the backends, the
  protocol server and its backup, each account's restore step, and the run both servers share (the paced restore, the
  backup schedule, Google's sign-in keepers and the stop). A platform adds only what differs: protection, imaging, the
  browser, where the keepers run and administration.
- **Server engine** (`src/MessageLink.Server`) is the library both servers run: the protocol over the backends, the
  history, the schedule and backups. `MessageLink.Server.Network` adds the network door and the server page. The
  programs are `MessageLink.Server.Windows` (`MessageLinkServer.exe`) and `MessageLink.Server.Linux`
  (`messages-server`).
- **Server standing** (`ServerStanding` in the Windows app) is this PC's relationship with its Message Link Server:
  which server it uses or runs, whether it can reach it and by which route, the state of Tailscale, and what the
  Server screen offers as a result. The window only displays it.
- **Server view** (`ServerView` in Client) is what the replica knows about its server: the protocol version and
  whether the current connection has finished its first sync. It comes from memory, or from the replica's file once
  the last version heard has been read there. Whether the server keeps a particular row is read from the server view,
  and the shared private-reading choice waits for the first sync.
- **Setup progress** (`SetupProgress` in Server.Network) is how far setting up a server has come. The server page's
  walkthrough, the checklist on its front page and its Server card all read it. It says which steps apply, which are
  done, what is left, and where Continue setup returns to. Tailscale's walkthrough step is done once the server is
  signed in, and its checklist line is done once nothing is left to do there.
- **Shared row** (`SharedRow<T, TNote>` in Presentation) is one row under the profile that the server's other clients
  also write, and that a client keeps in memory and changes there. The label book, the merges and the read-here marks
  are shared rows. Drafts, saved messages and avatars are shared too, but they are not shared rows: each is many rows,
  and the last writer wins.
- **Shared-space view** (`SharedSpaceView<T>` in Server, from `SharedStateStore.View`) is one category of the server's
  shared space as the server engine's own features use it: rows named by id under the profile the store currently
  files them under, their JSON, and one write path. That path is the store's own batch write, made conditional on a
  revision where a feature needs it. Scheduled sends, repeats, the records of sends that may not have gone
  (`ServerUnsettledSends`), snoozes, merges and the Marketplace label use it, and none of them builds a key.
- **Stale** describes a thread copy that hasn't been read from the server since the connection began, or since it was
  filled from its cached copy. It is read again the next time the conversation is opened.
- **Stand-in** is a scheduled send shown under the id the server would have given it, when the answer to its create
  was lost and the server's journal could not say whether the create happened. The device keeps its text in
  `standin:` rows of its replica, which are never shared, until the server's row appears or the person cancels or
  edits it. Cancelling or editing asks the server to discard that id, never to create it. Don't call it
  "placeholder", which is the code's word for a message that is still being scheduled.
- **Tailnet door** (`messages-tailnet`) is the server's own Tailscale node, a helper that puts the server on the
  server owner's tailnet. It passes each device's connection unchanged to the network door, so devices see the same
  certificate and tokens either way.
- **Thread copy** is the messages of one conversation that a client has while the conversation is on screen: from its
  newest message back as far as the client has read, with the server revision they reach. On Android, `ThreadCopy`
  (`android/.../live/ThreadCopy.kt`) keeps it in memory. It also decides what the open thread shows, and whether the copy
  is loaded, fresh (read from the server since it was opened) and has older pages. On Windows and in mlink,
  `ThreadCopies` (Protocol, `IThreadCopies` in Core) keeps it, takes each change by `ThreadRevision.Take`, and saves it
  with its revision as the PC's cached copy (64 conversations at most); the conversation view draws what it holds, and a
  merged conversation from its members' copies. The Windows app reads the copies of the top 10 rows of the list ahead
  of their opening, from what the server already holds (`KeepAhead`, a held `history.sync`). It does this after launch,
  after each reconnect and when a conversation moves into the top 10, so their first opening draws a fresh copy.
- **Unconfirmed change** is a change this device made to a shared row that the server hasn't saved yet. It is kept as
  an operation so it can be applied again to the server's newer row.
