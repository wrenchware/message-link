# Glossary

Words this repository uses with one meaning. Add a word when it has been used two ways.

- **Message Link**: the product's name everywhere a person looks. Its earlier name was **Messages** (`Messages.exe`,
  `Messages for Windows`); the app no longer reads that name's data folder. Projects, namespaces, Go modules and
  environment variables are `MessageLink.*`, `messagelink.local/*` and `MESSAGELINK_*`. `AGENTS.md`, "Names", lists the
  hidden names that still say Messages.
- **Server engine**: `src/MessageLink.Server`, the library both servers run: the protocol over the backends, history,
  schedule and backups. `MessageLink.Server.Network` adds its network door and page; the programs are
  `MessageLink.Server.Windows` (`MessageLinkServer.exe`) and `MessageLink.Server.Linux` (`messages-server`).

- **Helper**: a Go program that the app or the server runs as a process of its own: one per messaging service (Hermes has
  none), the server's tailnet door and the PC's `tailnet-helper.exe`. Source and build scripts are in `helpers/`.
- **Device file**: a Messenger account's `e2ee.db`, the encrypted-messaging device that Facebook knows this copy as: its keys and its
  sessions with other people's devices, kept by the whatsmeow library inside mautrix-meta. It is an identity: lost or copied, the account's
  encrypted chats break or a second device appears. Also called the device database, encrypted-device database or device store. Message
  Link changes it only by removing what it moved out (absorb).
- **Kept store**: a Messenger account's `messages.db`, the Messenger helper's own store of the messages it has received and their
  conversations, each message body sealed. Message Link's, not the library's, so it can hold marks of its own (its `vacuum_owed`).
  Also called retained or kept history. Unlike the device file, it is not an identity.
- **Thread copy**: what a client holds of one conversation's messages while it is drawn, from its newest message down to as far back as it has
  read. On Android it is held in memory by `ThreadCopy` (`android/.../live/ThreadCopy.kt`), which also decides what the open thread draws and
  whether it is loaded, fresh (read from the server since it was opened) and has older pages.
- **Inbox cache**: what the phone saves between runs (`InboxCache`): the list, the shared rows and each conversation's cached copy, at most
  its newest 1,000 messages with the server revision it reached. Opening a conversation draws its cached copy at once and asks the server
  only for what changed since that revision. `KeptConversation` keeps the earlier name, the kept copy, because the saved copies' shape is
  worked out from it.
- **Outbox**: a client's sends still on their way, each until its own copy arrives from the server. On Android, `Outbox`
  (`android/.../live/Outbox.kt`) only says which copy is which send's; `LiveInbox` keeps the sends. The server files its record
  of a refused send as `refused:` (protocol 35 and later); only the wire to an older client and the method `outbox.dismiss` still
  say outbox.
- **Custody**: which schedule may fire a scheduled send: the server's (protocol 9 and later) or a PC's own engine (a
  server below 9). Only one holds it at a time; a PC that cannot tell yet (no server heard, or an answer on its way)
  fires nothing and schedules nothing new. Read once per command by `ScheduledSends`, which the engine's custody port
  follows. Not "mode" or "firer".
- **Moved send**: a scheduled send a PC kept for a server below protocol 9, once its server holds custody. It is drawn
  as not sent (moved) and fired by nobody: Send now makes it on the server, Edit and Cancel stay on the PC. Not
  "leftover".
- **Stand-in**: a scheduled send drawn under the id the server would have given it, for a create whose answer was lost
  and which the server's journal could not settle. The device keeps its words (`standin:` rows of its replica, never
  shared) until the server's row shows or the person cancels or edits it; cancelling or editing asks the server to
  discard that id, never to make it. Not "placeholder", which is the code's word for a message still being scheduled.
- **Revision**: the server's number for a conversation's history (protocol 24). A copy at a revision holds every change up to it.
- **Stale**: a thread copy not read from the server since the connection began, or since it was drawn from its cached copy. It is read again when
  next opened.
- **Conversation actions**: the changes to a conversation that go to its service or stand in for it there (archive, delete, block and report
  spam, not spam), as one set of rules for the Windows menu and the console: `ConversationActions` in Presentation. Pin, mute, unread and
  snooze are conversation preferences; labels are Message Link's own too and are not among them.
- **Conversation preferences**: the changes to a conversation that stay in Message Link (pin, mute, marked unread, remind me later), as one
  set of rules for the Windows app and the console: `ConversationPreferences` in Presentation. Nothing is sent to the service.
- **Server composition**: what every server is built from: its stores and where they live, the backends, the protocol server and its backup, and each
  account's restore step. A platform adds only what differs (protection, imaging, browser, admin).
- **Client composition**: what every client of a server is built from: the replica of the server's shared rows, the stores over it (chat
  preferences, names, snoozes, merges, labels, read-here marks, saved messages, drafts, the outbox, scheduled sends and repeats), the
  conversation list's reader, and the followers of another device's changes. The window, mlink and the checks compose it the same way; a host
  adds only what differs (how it reaches the server, its dispatcher, notifications, the private-reading choice). `ClientComposition` in
  Client. The sample conversations compose it over this PC's `state.db`, with no followers. "Composed client" is a code word only.
- **Port set**: every port the window asks of a server, as one record that a server's proxies and the sample conversations each fill whole,
  so a port either one leaves out fails to build: `ClientPorts` in Client.
- **Server view**: what the replica knows of its server: the protocol version it holds for it, whether it is still settling with the
  connection, and whether the server keeps shared state at all, read from memory or once the last version heard is loaded. Whether the
  server keeps a row is read from it. Each store keeps its own rule over it: the preference rows use the last version heard while settling,
  and the shared private-reading choice waits until it is settled. `ServerView` in Client.
- **Password again**: the server page's rule for when a signed-in browser must type the server password again before a step (a phone code,
  a removal, an account sign-in, the backup's password), and for how long typing it counts: `PasswordAgain` in Server.Network.
- **Label book**: the user's labels in the order they were made and which of them each conversation wears, one shared row per profile
  (`labels:`), with the rules for a label's name (cleaned, at most 32 characters, two names that read the same ignoring case are one) and a
  new label's color: `LabelBook` in Presentation. The window's and mlink's labels (`LabelStore`) and the server's Marketplace label all change it through
  those rules. `LabelBook` also reads and writes its own saved form, private to it, whose JSON never changes.
- **Shared-space view**: one category of the server's shared space as the server engine's own features use it (`SharedSpaceView<T>` in Server, from
  `SharedStateStore.View`): rows named by id under the profile the store files them under now, their JSON, and one write path (the store's
  own batch write, held to a rev where needed). The scheduled sends, repeats, unsettled sends, snoozes, merges and the Marketplace label
  use it and never build a key.
- **Server standing**: how this PC stands with its Message Link Server: the server it uses or runs, whether it reaches it and over which
  route, where Tailscale stands, and what the Server screen offers from that. `ServerStanding` in the Windows app; the window only draws it.
- **Setup progress**: how far setting up a server has come, for its page's walkthrough, its front-page checklist and its Server card: which
  steps apply, which are done (Tailscale's walkthrough step is done once signed in; its checklist line once nothing is left there), what is
  left and where Continue setup goes back in: `SetupProgress` in Server.Network.
- **Handed out**: a message its service's helper has given Message Link in the helper's current session: a page read, a message that came
  live, or a conversation a catch-up read (`MediaNews`). Google Messages', Messenger's and Instagram's helpers find a picture only once its
  message has been handed out, and forget what they handed out when they connect again.
- **Not yet and gone** (a picture): a picture is *not yet* when its service said it was unavailable before its message was handed out, and
  *gone* when it said so after (Google Voice's answer is final either way). A not-yet picture waits quietly and asks again. A gone one shows
  its faint struck-through glyph, or a link card folds to its words, and comes back only when its message is handed out again. `MediaTile`
  in Presentation decides which; the tile only draws it.
- **Phone link status**: the small amber status under a Google Messages conversation's title, shown once the phone has been out of reach for
  2 s and never in the launch's first 5 s: "Reconnecting to phone…", "Phone unavailable", "Renewing Google sign-in…", "Google sign-in needs
  renewing" or "Not paired". `PhoneLinkStatus` in Presentation.
- **Replica**: a client's copy of its server's shared rows (`ReplicatedStateStore` in Client), drawn from at once and holding the
  client's writes while it is offline.
- **Shared row**: one row under the profile that the server's other clients write too, and that a client holds in memory and changes there:
  the label book, the merges and the read-here marks (`SharedRow<T, TNote>` in Presentation). The drafts, saved messages and avatars are
  shared too but are not shared rows: each is many rows, the last writer winning.
- **Unconfirmed change**: a change of this device's to a shared row that the server has not taken a write of yet, kept as the transform it
  was so it can be made again over the server's row.
- **Catch-up**: the server's row of a shared row arriving in place of what this device held: each unconfirmed change is made again over it,
  and one that no longer holds there is dropped (labels, merges, said to the user) or held (read-here marks), as the row's rules say.
  The replica's side of this is `ISharedRowFollower`; "follower" is a code word only.
- **Hermes thread commit**: the one way a Hermes thread changes (`HermesThreadCommit` in Backends): the change is saved, then held in
  memory, then told to clients from what it changed, so a failed save changes nothing anywhere. It owns the threads in memory and the gate
  the Hermes backend's settings and report access are changed under too. A reply filling in is the one change held unsaved until the next commit.
  It also owns the kept Hermes files: a file is named by exactly one saved message, or is pending until that message saves, and the
  commit that saves, takes out or marks the message lists or removes the file.
