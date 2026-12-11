# Providers

This file records what the code cannot say about the services: how the servers and the pinned libraries behave, live
measurements, failed approaches, project decisions and open questions. The limits a user sees are in the in-app guide's
"What each service can do" section (`src/MessageLink.Presentation/Help/guide.md`). The rules for live accounts are in
`AGENTS.md`, and longer protocol evidence is in `docs/research/`.

## Shared

- Before adding a service, document here what it allows for reading, sending, media and sign-in.
- Each service runs in its own helper process, so one failure can't take down another. A helper's kept state follows the
  chosen data root and is split by verified account identity. Its message-bearing fields are protected for the Windows
  user.
- The Google Messages, Messenger and Instagram helpers resolve a picture only after they have handed out its message in
  the current helper session. Otherwise they answer `media_unavailable`; at one launch, 66 older Google pictures were
  answered that way in 1-2 ms each. So `media_unavailable` means the picture is gone only for a message named before the
  read began (`MediaAnswers`). Messenger's answer can also mean an expired address that is being fetched again. Google
  Voice's answer is final.
- Google Messages carries no link preview, and Messenger's encrypted shares often carry none. Both helpers build preview
  cards from the linked page, fetched anonymously (`linkpreview_fetch.go`, one copy in each helper).

## Google Messages

The helper pins `mautrix-gmessages` and its libgm library (`helpers/GoogleMessages/helper/go.mod`). libgm is a community
library, not a Google API.

### Protocol facts and limits

- Google's spam filter can file a stranger's first text a few seconds after it arrives. In one case, Google's `chat`
  event hid the conversation 2.6 s after it arrived, and the conversation was in Google's own Spam & blocked folder. By
  then the arrival's notification has already been shown.
- libgm names `BLOCK`, `BLOCK_AND_REPORT` and `UNBLOCK`, and no action for spam alone. A block sent with only the
  identity fields that archive uses was rejected. With the website's source field and two choice fields added, it was
  accepted and the conversation moved to spam (`docs/research/google-messages-archive-wire.md`). The log lines are
  `spam change chat= to= outcome=`, then `event=chat ... spam=`.
- There is no edit request. Delete has no scope that removes a message for the recipients. Delete for me removes the
  account's copy everywhere, as checked against Messages for Web. No pin action was found. Upstream commit `4f24c49`
  names mute (5), unmute (6) and mark unread (14) as `UPDATE_CONVERSATION` actions; they are untried here.
- The phone owns routing (RCS, SMS, MMS and carrier conversion), and `ForceRCS` stays false. Replies exist only on RCS.
  An incoming `ReplyMessage` carries only the original message's id, never its content.
- Only `FAILURE_2`, `FAILURE_3` and `FAILURE_4` reject a send. `FAILURE_4` means Google Messages is not the phone's
  default SMS app. Any other status leaves the send pending, as upstream does, and so does a phone that never answers.
- libgm waits up to 60 s for the phone, and the helper allows 120 s, so the app's deadlines are 135 s.
- `SetTyping` sends only a start, and upstream never sends a stop. So the app refreshes starts and does not invent a
  stop. Typing starts wait in the helper's mutation queue, so a start can't reach the phone after the message it led
  to. A send drops the starts not yet posted and gives a posted one 0.5 s to be answered. A relay that accepted a start
  and then stalled could still deliver it after the message; this has not been observed.
- A group's readers come only from Google's "Read by" status text, which is how upstream reads them. A group's
  delivered status carries no count. The phone says Delivered for it, so the app counts it as one delivery; upstream
  skips it in groups. Read is never inferred. Google says only that a conversation is unread, not where the unread part
  starts.
- A direct conversation's participants include rows the phone never shows. These are hidden RCS identities, and they
  are not always marked `IsSelf`. The list can also repeat a person under a second identity. Only rows in
  `otherParticipants` count, or, when that is missing, rows with `isVisible`.
- Contact photos come from `GET_CONTACTS_THUMBNAIL`, which answered for 10 of 10 direct conversations.
  `GET_PARTICIPANTS_THUMBNAIL` had no entry for 4 of 4. For a contact with no photo, Google returns its letter tile
  rendered as a picture (`letter_tile.go`; measurements are in `docs/research/GOOGLE_MESSAGES_SESSION_AND_AVATARS.md`).
- Encryption is marked per message, with status `thirdCode=1` plus undeclared field 8 set to 1 or 2. The mark was on 94
  of 94 RCS messages in two encrypted 1:1 chats, and never on SMS or MMS
  (`docs/research/google-messages-encryption-mark.md`).
- Archive uses action values that the pinned schema does not name (`docs/research/google-messages-archive-wire.md`).
- The conversation list is read per folder by count prefixes, at most 2000 conversations. The request's cursor field
  was never tried. There is no remote full-text search. Upstream's connector never calls `ListTopContacts`, the source
  of New chat's Frequent list.
- libgm calls `ListContacts` with the hardcoded values 1, 350 and 50. It answered exactly 50 contacts on a phone with
  hundreds of contacts. What the three numbers mean is unknown upstream. Whether the phone honors bigger pages, or page
  numbers in the first field, is untested live; the server logs a `contacts returned= tries=` line when it tries. Google
  Voice's own contact read answered hundreds of people for the same Google account.
- A contact the phone saves reaches the web slowly. On 0.1.527 the phone answered `saved`, a list read 29 s later
  still gave the bare number, and the conversation's `event=chat state=changed` with the new name came 4 min 18 s after
  the save. Reading again sooner shows nothing new, so the server shows the saved name itself for up to an hour
  (`SavedContactNames`).
- A typed number loses its display punctuation and nothing else. The app never guesses a country code or reinterprets
  an extension.
- `UploadMedia` fills no `Dimensions`. A preview's media id changes at full size. Google shows each photo of a set as
  its own message.
- Sending a photo and its caption in one `SendMessageRequest`, as upstream does, twice left the text pending and sent no
  photo. So captions go as a separate message (`docs/research/GOOGLE_MESSAGES_MEDIA.md`).
- Google RCS sometimes delivers a separate, completed 112-byte 1x1 PNG record about 12 s before the real photo. The
  record doesn't appear on the phone or on the web. Its purpose is unknown, and the pinned `MediaContent` has no hidden
  flag (`GoogleModels.cs`).
- The logout marker is also pushed when the phone's registration rotates (mautrix/gmessages#73), so on its own it means
  reconnect. Any 401 is an expired sign-in, as upstream treats it.
- Three relay 403s in a row, or twenty pushes in a row from this pairing that fail their HMAC check, mean a lost
  pairing, as upstream treats them. The phone keeps refusing the pairing, so a reconnect only loops.
- Some QR-paired phones answer every request with only an account change (mautrix/gmessages#159 and #193). libgm names
  that answer `ErrResponseWasAccountChange` since upstream `2ab2378`, pinned here at `1b5df46`; it has not been seen here
  yet. Upstream asks for a re-link. The helper counts three such answers in a row as a lost pairing
  (`reason=account_change`); a real answer resets the count. The list read asks again on such an answer, because the
  connect's check is one list read in a new helper each time.
- Refusals 32, 33 and 35 are client attestation (mautrix/gmessages#91), which libgm cannot pass.
- The phone takes one web client and two tablets. This app pairs as a tablet and the server's Chrome as the second
  tablet, so a PC and the server can both be paired. The phone's pairing challenge lasts 5 minutes, so `pair.finish`
  gets 6.
- Leaving the Google Messages beta renumbered the phone's conversations, which made all state keyed by their ids stale.
- The phone can answer a conversation lookup with no conversation in it. On 0.1.519, two conversations got that answer
  on every catch-up while every other one read normally. The helper reports it as `unknown_chat`, which the server
  counts toward forgetting the conversation, as it does for Messenger's. libgm returns a response only once the reply
  to that request has arrived over the long poll, so an offline or slow phone gives an error, never this answer.
- Google refused every sign-in this app made through WebView2 two hours after it was made. That held for a browser
  sign-in and for a renewal from the kept WebView2 profile, for Messages and Voice alike, and whether the app was
  running or closed. RotateCookies never moves that two-hour clock; loading the kept WebView2 profile does. A refused
  20-minute ping shows the refusal first. The long poll says 401 only on reopening, minutes later
  (`docs/research/GOOGLE_MESSAGES_SESSION_AND_AVATARS.md`).
- Google binds a sign-in to the browser that made it, even though the renewed `__Secure-1PSIDTS` cookie is given a
  year. So the server signs in with its own Chrome.
- On the server, Google Messages runs in official Chrome. A person signs it in by hand through the remote window; the
  sign-in is never automated. Google issued that Chrome no `__Secure-1PSIDTS` and still accepted its sign-in past two
  hours and at seven days (`docs/research/google-linux-renewal.md`).
- A file's name never reaches the other person. The phone renames each file sent from here to its date and time
  (`<yyyyMMdd>_<HHmmss>.txt`), although `MediaName` carries the real name, and the echo comes back under the new name.
- The extension comes from the type alone. A .zip sent as Windows' `application/x-zip-compressed`, which is absent from
  libgm's format list, arrived as `<yyyyMMdd>_<HHmmss>.` with no extension. Whether a type outside that list (7z, rar,
  csv) still gets its extension from `MimeType` rather than `Format` is untested.
- A voice message is an `audio/mp4` file. MMS carriers may refuse files over about 1 MB, roughly 80 s of audio.
- Sending a reaction moves the conversation's summary. After `operation=react`, the summary's newest line was the
  account's own and newer than every message. So a summary newer than the newest message the app has need not be a
  message.

### Measurements

- Sending a photo set takes about 2 s per photo. Each copy arrives 250-450 ms after its receipt and carries the
  receipt's id as `TmpId`. An incoming photo gains its dimensions about 1 s after it arrives, and its full size, under
  new ids, about 2.5 s after.
- When reading older history in a merged conversation, each 50-row Google page took 320-520 ms (once 1134 ms). An older
  merged page took 875-1136 ms and rendered in 8-22 ms. The other services answered from memory. The page size stays
  50, with at most two pages read ahead, until a measurement on a phone comparing 50 and 100 rows shows that a larger
  page is worth it.

### Decisions and failed approaches

- Sign-in shows Google's real page in WebView2, because authentication belongs on Google's own page. The first version
  drove Firefox over WebDriver BiDi, and Google rejected the real login as insecure. Do not repeat that approach. Never
  inject scripts, spoof the user agent or hide automation.
- A first pairing starts on the phone. Device pairing is open on the phone before the browser opens, because Google
  requires that order.

### Open questions

- A first pairing on a profile that has never been paired may meet `pair_attestation_<n>`.
- Whether a reaction outside Google's six arrives the way the phone's own smile+ picker sends it. The app offers any
  emoji, and this is untried live. The `operation=react` log line and the bubble on the phone will show it.
- Which event the phone sends when someone really removes this computer from its paired devices. The log line
  `connection state=pairing_lost reason=` will name it.
- A conversation read on the phone does not reliably clear here. How events and snapshots converge is untraced.
- Whether group readers' names resolve. The log line `history ... readersNamed=N readersMatched=N` counts them.
- Upstream's RCS route value is not certain, so route labels are expectations; the phone decides the route.
- Google numbers SIMs by Android's subscription id, not by tray slot. No dual-SIM phone has been seen.

## Messenger

The helper pins a locally patched `mautrix-meta` and holds two connections. Lightspeed carries ordinary conversations
and limited metadata for encrypted ones. The encrypted channel, derived from WhatsApp, carries encrypted conversations
and needs a registered device.

### Protocol facts and limits

- The encrypted device is `accounts/<key>/e2ee.db`, whatsmeow's store of the device identity and Signal keys. It is
  not sealed. The helper finds the device by the account's id. When there is no `e2ee.db`, or it holds no device of
  this account, a connect registers a new device.
- `ui.encrypted {restore: true}` is the helper's promise never to register a device; it answers `device_missing`
  instead. A reconnect always asks that way.
- `messages.db` cells are sealed per machine, with DPAPI or the Linux helper's key file. So history moves as
  `backup.export` and `backup.import` pages, never as a file. `backup.export` leaves out `e2ee.db` on purpose.
- The store refuses to upgrade unless `PRAGMA foreign_keys` is on.
- In the pinned `whatsmeow` (c9d56b97bb4c), the encrypted socket recovers on its own. It reconnects, waiting 2 s longer
  after each failure, with no upper bound. It forces a reconnect once keepalives, sent every 20-30 s, have failed for
  three minutes. A first connect that fails on the network, in the handshake, or with HTTP 408 or 500-504 is retried
  the same way. A stream replaced by a second process on the same keys is not reconnected. Of Facebook's refusals, only
  500, 503 and a token to renew are tried again.
- The same source shows three more behaviors. An encrypted media download answered with 403, 404 or 410, or failing its
  hash or MAC check, is not tried on another host. On Messenger, a message that can't be decrypted is never requested
  again from the phone. Our delivery receipts go as `inactive` until the helper has said it is available.
- Every operation picks its connection by thread kind (`encryptedThread`). Lightspeed answers a history fetch for an
  encrypted conversation with an empty table, every time. Asking cost about 1.6 s on each first open.
- Mailbox tasks address encrypted threads in sync group 95 and ordinary ones in group 1. These tasks include
  `ThreadMarkReadTask` and `DeleteThreadTask`, whose remove type 0 deletes and remove type 1 archives. A task for an
  encrypted thread sent in group 1 answers success and does nothing (`docs/research/MESSENGER_READ_RECEIPTS.md`).
- Archive and unarchive are sent the way Messenger's web client sends them, in its `LSOptimisticRemoveThread` and
  `LSOptimisticUnarchiveThread` procedures. Texts' `platform-meta` sent the same.
  - Archive is `DeleteThreadTask` with remove type 1.
  - Unarchive is its own task: label 242 on queue `unarchive_thread`, with the payload `thread_id` (a string) and
    `sync_group`.
  - Remove type 2 does not mean "inbox", because that client files types 1 and 2 alike under the archive. An unarchive
    sent as type 2 was acknowledged and left the chat archived in Messenger.
  - Archive works. It was seen twice on an encrypted 1:1 chat in group 95. Messenger filed the chat under Archived
    chats and answered with an empty table. It sent this device no folder row, then or later.
  - Label 242 has not been seen live.
- An archived conversation reads as folder `archived` or `e2ee_cutover_archived` (upstream's names), or as an empty
  folder under parent thread key -10. The last form is Messenger web's own archive move; Texts read archived from the
  parent alone. Messenger does not echo a move to the device that made it. Whether it reports an unarchive at all is
  unverified, so the app applies an acknowledged unarchive (`outcome=acknowledged`). Every arrival in a conversation
  carries a `moveThreadToInboxAndUpdateParent` row (`toInbox=1` in `helper.log`).
- A delete could return no failure and no `LSDeleteThread` while the phone kept the chat. So nothing is removed here
  until a matching `LSDeleteThread` arrives, and without one the outcome is unknown. A folder move's acknowledgment
  proves no more than a delete's.
- Encrypted messages and their transport records are delivered once, which is why the helper keeps `messages.db`.
  History from before the device was registered needs the account's encrypted-backup recovery material.
- Messenger on the web does not show encrypted captions, which a recipient confirmed; the phone apps do. Upstream sets
  every end-to-end caption to `CapLevelDropped`. So encrypted sends put the words in a separate message.
- The replies to a direct-conversation create carry no pairing. The pairing comes about 0.2 s later on the socket and
  may name another thread.
- `CreateGroupTask` carries no name, so a `RenameThreadTask` follows it. It answers through
  `LSReplaceOptimisticThread`. There is no encrypted create-group task, so groups made here are ordinary. Rename, add
  and remove work only in ordinary groups.
- messagix never retries a socket closed as unauthorized. The encrypted socket can refuse to open while Lightspeed
  works.
- The helper exposes no contact presence. Mute arrives (`updateThreadMuteSetting`), but the helper never sends one.
- Receipts come as a per-contact delivered watermark (`LSAddParticipantIdToGroupThread` index 4,
  `LSUpdateDeliveryReceipt`) and a group member count (`LSDeleteThenInsertThread` index 77). `SendStatusV2` values are
  undocumented.
- Our own reads can leave a thread unread on Facebook's side.
  - Facebook keeps a thread unread on the web, and returns it unread after a restart, while the read watermark it
    accepted is short of the thread's activity time. That time runs 0.5-0.75 s after the newest message's time.
    Clearing the web needed the watermark lifted to it (`watermark lifted ms=552`).
  - An encrypted arrival brings no thread row, so the helper did not know the activity time when the thread was read.
    All 3 threads whose last read went out unlifted came back unread the morning after a restart and were read again
    with a lift of 464-809 ms. Neither of the 2 lifted threads came back. The 16 gaps seen ran 291-809 ms.
  - So a read goes 2 s past the newest message, never past now (`readMargin`). An activity time far past the newest
    message also happens (13.7 days once, `ms=1187097672`, cause not seen), and no margin covers it. An encrypted send
    carries no read, so a reply from here left the thread unread on the web until a watermark followed it.
  - `ReadDrift` holds accepted reads in memory, so it forgets them at a restart. At a later restart, Facebook's mark
    sat at each thread's activity time in four threads of four, and none came back unread. So the margin is the fix,
    and no persisted safety net is built.
  - If threads come back unread after a restart, a persisted safety net is the next step. It would mark things read on
    its own, so it needs safeguards for the account and for newer messages.
- Message age cannot tell an old reaction from a new one. `table.WrapMessages` can: `LSUpsertMessage` carries history
  with its reactions, and `LSInsertMessage` carries an arrival. The helper passes that origin on.
- An ordinary Meta AI answer is a known-bot row with no body, plus an XMA `TitleText` with the same id. An encrypted
  answer is Armadillo `aiBotResponse.messageText`. No streaming or completion signal is defined, so updates are ordered
  by envelope timestamp. `MentionTypeAI` is not wired up, and the origin of encrypted `Command_AI`'s `validationToken`
  is unknown. Never guess the tokens that summon Meta AI.
- A Lightspeed `LSInsertAttachmentItem` belongs to its message by `ThreadKey` and `MessageId`. Encrypted shares are
  Armadillo `ExtendedContentMessage` with ImageTransport v1 previews (`docs/research/MESSENGER_SHARED_LINKS.md`).
- A Marketplace listing shared to a group (Lightspeed) has a picture and a title, no CTA ids and no action of its own.
  It has two CTAs with different actions, both `xma_open_native`. One is titled and has a `facebook.com/marketplace/`
  address. The other is untitled, on another Facebook address. The titled CTA's `Title` is the button, and it opens the
  listing (checked in both Messenger apps).
  - The helper ranks a card's CTAs by web address, then title, then `xma_web_url`. The log line `share cta chosen` names
    the kind it took. Ordinary link shares' CTAs had no title.
  - Facebook re-sends these rows only for recent messages, so a listing stored before the helper read them stays a bare
    photo.
- A Marketplace chat (Lightspeed) is thread kind 5 with two people. It is named "<buyer> · <listing>" and pictured by
  the listing.
  - Facebook's own lines in it, such as "<buyer> started this chat.", are messages from the buyer with
    `IsAdminMessage`. Messenger shows them as lines across the conversation, and nothing else marks them.
  - Under the buyer's first question comes a card from the buyer with only a title ("Message sent"). It has no picture
    and three `marketplace_xma_call_function` CTAs with no action address. Messenger on the web shows it as a bold
    bubble, and the Messenger phone app doesn't show it at all. Message Link hides it, as the phone app does.
  - The listing banner has no table in the pinned messagix.
- Marketplace Assistant is Facebook's listing check-in (Lightspeed, thread kind 5). It sends two messages with no text:
  a listing (picture, title and price) and a question with buttons.
  - The message Facebook sent again was an XMA container whose known columns were all empty except `XmaDataclass`.
    That column holds a Bloks layout under `content.custom_template_data.payload`, which upstream reads in
    `xmaBloksTemplateToMatrix`. The container's three unknown columns (26, 28 and 68: a number, an empty string and a
    number) are on every ordinary link share too, and they carry nothing.
  - A button is a Text under `bk.action.xs.SendTextMessageCTA`, and its call carries more than the words. Every button
    seen carried `GetArg`, the label, a string of several hundred characters and a `bk.action.tree.Make`. So a plain
    reply with the same words is not a press.
  - A press in Messenger sends the words with `PlatformXmdEncoded` filled, while a typed reply leaves it empty. Only a
    press makes the bot act. That value is not the button's string, does not contain it and is not contained in it.
    The strings are JSON without fbchat's `quick_replies` key. So Messenger's own script makes the value, and
    messagix's send task has no field for it.
  - Message Link therefore shows "Answer in Messenger", which opens the conversation's Facebook page, under the
    question instead of its answers. Facebook's chat snippet for these messages is "text".
- A business page's promotion, the page's first message (Lightspeed), arrived as four `LSInsertMessage` rows in one
  live socket batch, and nothing else came.
  - No thread row, contact, `VerifyContactRowExists` or participant row came, then or in the hours after, list syncs
    and history requests included. So the helper stored it as thread kind 0 with no people, which `IsOneToOne` calls a
    group.
  - The only sign of who is on the other end is an `LSUpdateReadReceipt` whose `ContactId` is the thread key, as in any
    one-to-one conversation.
  - Two of the rows are `IsAdminMessage` with text, no CTA id and no CTA title. One has `AdminMsgCtaType` "fallback"
    and the other "admin_msg_web_url". The third row is an ordinary row with no attachment rows.
  - The fourth row is the card. It is one XMA container with every known column empty: no title, picture column, CTA
    id or action. It has the same three unknown columns as a link share. Its `XmaDataclass` is a Bloks layout with an
    `Image` and an `OpenUrlV2` address, but with no Text component holding literal words. There are no item or CTA rows.
  - Where the title, body and button are is not yet known. On the next one, the log line `share template parts` will
    show the component kinds, the literal Text count and the Text attribute names.
- After a socket reconnect, history requests can be acknowledged and never answered; a fresh helper reads them. Whether
  a stale cursor, a closed stream or the server causes this is open.
- Reopening media in an ordinary group returned HTTP 403 repeatedly from the saved download addresses, while the same
  week-old MP4 still opened in Facebook Messenger. So a rejected download address does not show that the attachment was
  removed.
- A history fetch in direction 0 excludes its reference message. Anchored at that expired video, it returned 20 text
  messages and no blob rows. Anchored at the video's closest newer neighbor, it renewed the video's address, and the
  whole file downloaded.

### Measurements

- SQLite's default journal costs about 5.3 ms per statement, which was once most of a cold start. In 0.1.203, the
  baseline was 1561 ms for the first apply and 2280 ms for a restore (`kept store protect` and `kept restore
  sealedEmpty=` in helper.log).

### Decisions

- Encrypted conversations turn on automatically once after a new sign-in, and are never retried.
- Meta AI tagging is not built. Encrypted invocation needs tokens whose origin is unknown, and it isn't worth the
  protocol risk.
- Only a reconnect from a saved session may claim a database from before account directories existed, so no account
  inherits another's history.
- A refused encrypted device is released and shown as removed. Nothing registers a new device or deletes keys until the
  person turns encrypted conversations on again, and that clears only the refused device. The pinned whatsmeow reports
  401, 403, 406 and a `device_removed` stream error only as `LoggedOut`, never as `ConnectFailure`. It also deletes its
  own device row before our handler runs, so those keys are gone either way.
- New rows still seal empty optional cells. Unsealed empty cells would show, in a copied `messages.db`, which messages
  have a reply, card or preview. Whether to stop sealing them is a privacy decision that waits on what
  `kept restore sealedEmpty=` reports.

### Open questions

- Whether Facebook sends delivery watermarks on an account. The log lines `delivery receipts rows=N moved=N` and
  `e2ee receipt` will show it.
- How often Facebook reports a read watermark below the helper's, in a thread row as new as any the helper has. That
  happens when the thread was marked unread elsewhere, or when Facebook lost a read. The log line is
  `read drift chat= facebook lower ms=`.
- An encrypted thread read while the encrypted connection is away sends the thread watermark alone
  (`mark read chat= encrypted offline thread only`). Whether that clears the web is unseen.
- What `SendStatusV2` values mean. The log line is `send status seen value=N outgoing=`.
- How participants are addressed for quotes and reactions in encrypted groups.
- Whether Facebook accepts a reaction outside its six, in ordinary and encrypted threads. The app offers any emoji, and
  this is untried live. A refusal logs `react refused:`.
- Which form shared Facebook reels arrive in. The `link card form` line in app.log will show it.
- Whether incoming encrypted shares carry thumbnails. The one share seen from the web's Share button had no previews
  and one CTA. Most shares carry none: at one launch, over four in five kept shares had none. A Facebook post
  (`facebook.com/share/p/`) came that way, and Messenger still showed a card of words (author, opening line,
  "Facebook"). The helper makes one too; the anonymous fetch of that address found no picture. The
  `e2ee share ... carded= title= subtitle= header=` line in helper.log shows which fields carry which words.

#### Messages that fail the MAC check as `no valid sessions`

Some messages failed at the MAC check as `no valid sessions` (`signal error at=SessionCipher.go:319`), first as a
normal message and then on every prekey resend. libsignal through v0.2.2 checked a message's MAC against its own
re-encoding of the fields it knew, so a message carrying one more field could never pass. v0.2.3 (upstream) checks the
bytes that arrived, and `signalmac_test.go` holds the pin.

The failures came from phones on the Messenger app, each time on the first message after that device had received one
from this one. A browser sign-in new to the account was read at once. That Messenger's phone app sends the extra field
is inferred from this timing. With v0.2.3, the same sequence from the account's own phone was read. Another account's
phone has not yet been seen with it.

These causes were ruled out on the way:

- Facebook's copy of this device's keys. The device fetched its own keys as a sender would, and every one matched the
  device file; Facebook answers a device that asks for itself.
- A second copy of the device.
- The sender's session. A retry receipt carries keys only from the second retry on, and the resend built before that
  failed the same way.

A key this device does not hold fails differently (`no prekey`). Failed decrypts persist nothing and consume no
prekey. The fifth failure in a 1:1 conversation drops the session with that sender device
(`e2ee session forgotten chat= held=`), as Signal's clients do, so the next message sent to that person opens a new
session. libsignal's default logger prints to stdout. Any helper that uses libsignal must call `logger.Setup` first
(`signallog.go`), or one failed decrypt ends its pipe.

#### Why some conversations' messages arrive only at a reconnect

In one day's logs, a group message reached the app about 20 minutes late, in the catch-up after
`dgw: ... failed to read frame header: EOF` (`insertMsg=11`). Other chats' messages arrived live in the meantime. The
gateway dropped roughly hourly that day.

Upstream subscribes live only to sync databases 1, 2, 95 and 104 (`messagix/socket.go`). It fetches threads only on the
first connect and has no periodic resync.

The `arrival age chat= source=live|resync group= max_age_s= over60=` line in helper.log (0.1.399 and later) shows which
chats and databases lag. Read it before choosing a fix, such as a periodic catch-up or subscribing to more databases.

On 0.1.529 one account was in Meta's open write experiment (upstream mautrix/meta#764). For about two days no ordinary
chat received a message live, a group included, and none arrived at any of a dozen reconnects either. Twenty messages
in one group arrived only at the next helper start, the oldest nine hours late, and a reel shared from Facebook's own
app arrived only when a send from Message Link read the newest page. Meanwhile the socket kept
receiving tables with no rows the helper counts: database 1 sequence bumps. Upstream answers a bump by reading the
mailbox again and passing on the conversations whose activity moved; the helper then reads each one's newest page and
announces what it brings as arrivals (`activity catchup chat= behind_ms=` and `read rows= answered=` lines).

## Google Voice

The helper pins libgv from `mautrix-gvoice` and runs one helper process per Voice account. Every id carries its account
(`gvoice:<key>:<id>`).

### Protocol facts and limits

- Voice has no replies, reactions, edits, unsends, receipts or read position. How a group thread is created is not
  understood.
- libgv's `ReqSendSMS.Media.Type` names only JPEG, PNG, TIFF, GIF, BMP and WebP, and upstream declares images only. A
  received attachment is only ever PHOTO, with `NOT_SUPPORTED` for everything else. Photos go inline, 2 MB at most.
- Upstream also names AUDIO (1) and VIDEO (2) attachments (`928ac73`), read from `/a/au/<id>` and
  `/a/vi/<id>?m=content`, and VCARD (4), read from `/a/vc/<id>`. Audio and video durations are in attachment fields 6
  and 7 (`36127ba`). The helper still reads photos only.
- Voice lists a folder 20 conversations at a time. The page token comes back in answer field 2 and goes out in request
  field 4. libgv carries it since upstream `4f5ca46`; before that, `pages.go` read it from unknown fields.
- A recorded call is message type 4 with call type 4 (upstream `95becfa`). The helper shows it as unsupported.
- Each call and voicemail is a thread of its own, with an id that doesn't start with `t.` and can't be texted. Such
  threads can be a large share of an account's one-to-one conversations. Voicemail audio is the site's player address,
  `voice.google.com/u/<n>/a/v/<id>`, served in HTTP 206 parts.
- Read state and Not spam are thread-attributes requests, made the way the website makes them. Not spam masks only
  `isSpammer`.
- Delete is libgv's `DeleteThread` by thread id, as upstream does it (`delete.go`). Upstream also deletes single
  messages for the account (`DeleteMessages`, `/threaditem/batchdelete`, `dfeae58`); the helper does not.
- A conversation with someone the account has never texted has no thread, and reading `t.<number>` answers 404. A
  first message sent to that id was refused with 400. It was a New chat send to a new contact, and upstream never
  starts a conversation.
- `ReqSendSMS` also has `recipients` (field 7), which upstream never fills. The helper sends a first message there, by
  number and with no thread id. On a 400 to a `t.` id, it tries once that way, since the refusal means nothing was
  sent. Seen live, the resend was accepted (`send=accepted shape=recipients status=200`), Voice announced a new thread
  3 s later, and the phone received it.
- libgv retries a send on its own; the helper turns that off. libgv's realtime channel never ends without an error, so
  the helper counts failures only when they come in a row.
- Phone approval at sign-in hands off through `accounts.youtube.com/accounts/SetSID`.
- Google's two-hour limit on WebView2 sign-ins applies here too (see Google Messages). Voice refused a session two
  hours after its last recovery.
- RotateCookies answered 200 dozens of times a day. It changed only `SIDCC`, `__Secure-1PSIDCC` and
  `__Secure-3PSIDCC`, even for refused sessions.

### Decisions

- Sends match upstream mautrix-gvoice, which does not compute Google's Waa request signature.

### Open questions

- Whether Voice returns a photo's caption as the message text. A test send to your own number will show it.
- An account with no Voice number is inferred from an empty login number (`login no_number`). This has never been seen.
- A phone's recording sent to a Voice number is probably an audio MMS that Voice marks unsupported. It was seen once,
  and the logs are gone.

## Instagram

The helper pins `pkg/instameow` from `mautrix-meta`, which speaks Instagram's Android protocol. It does not use
messagix, which has no Instagram endpoint map.

### Protocol facts and limits

- There is one connection. `igconnector` imports no `whatsmeow`, so the pinned source has no second, encrypted
  transport. Whether Instagram encrypts is unknown. Every thread of one mailbox reported input mode zero, which is not
  a verdict.
- Sign-in is a set of cookies: `sessionid`, `csrftoken`, `ds_user_id`, `mid` and `ig_did`. `instameow` dumps only
  `Configs` and `Timestamp`. The sequence id is kept separately, and cached state lives at most 24 hours.
- `ThreadInfo.ID`, `ThreadKey` and the long `ThreadID` are three distinct ids. A direct thread's `ThreadKey` is the
  other person's messaging FBID. Participants and senders carry the messaging FBID, and `ViewerID` carries the
  Instagram user id. The viewer is not reliably among a thread's participants, but the login answer carries the
  viewer's handle and name.
- No call creates an empty conversation. A first message goes with `recipient_igids` and no thread id, and the send
  answer names no thread. Group create names recipients by messaging FBID (`recipient_eimu_fbids`) and answers with the
  thread id. Naming the group is a second call.
- A file carries no caption. Some accounts cannot upload video through the web API. Upstream falls back to the Android
  API for those, which is not built here.
- Replying to a message request accepts it. The helper has no accept call.
- No realtime delta shape has been verified, because stage 3's observation windows were quiet. So the list poll is the
  source of new messages, and deltas are counted, never applied. Nothing that arrived while the app was closed is
  announced, because a connection treats everything it sees as seen. The list carries no pictures.
- Each thread carries everyone's read watermark (`slide_read_receipts`), with no delivery data and no read time.
- The watermark Instagram records for our own read can fall short of the thread's activity time, and while it does the
  thread stays unread. Instagram's answer to the read carries the watermark it recorded
  (`xig_direct_item_seen_mutation_with_slide_messaging_response`), logged as `instagram markread ... short_ms=N`. On
  0.1.513 a read at the newest message shown was recorded 456 s short (`short_ms=456154`), most likely because of the
  other person's reaction to an older message. Its notice is a message node, the newest one the list compares the
  watermark with (`threadUnread`), and the app hides it. The thread stayed unread through 34 reads in a day, until the
  phone app read it with `short_ms=0`.
- So a read goes on to the item the list names newest when everything after its message is hidden and the
  conversation's held page holds all of it (`lifted_ms=N`). A shown message after it, even at the same millisecond,
  or one the page doesn't hold, keeps the read where it was asked for, so no unloaded newer message is marked read. It
  is still one read request per read.
- Typing goes over websockets only. Incoming typing names the conversation by the long `thread_id` and the sender by
  Instagram user id, while `SetTyping` takes `ThreadInfo.ID` (`docs/research/INSTAGRAM_PROTOCOL_BOUNDARY.md`).

### Measurements

- In stage 3, on a real mailbox with inbox, requests and spam folders, every participant mapped consistently. History
  paging reached `HasNextPage=false` in most of the threads it read.

### Decisions

- This account's own message sent from the Instagram app or the web is found by the same list poll and put in its
  conversation as history, with no notification. On 0.1.530 a share sent from the phone was missing from an open
  conversation until a message was sent from the app. A text costs no request; a share, photo or video is read whole
  from the hourly budget below. One sent from Message Link is held already and is not read again.
- Background reads are limited to 5 per connect and 30 an hour, for catch-up, arrivals and own messages sent
  elsewhere together. These limits are the app's own policy, not a threshold Meta has confirmed safe. Raising them
  needs the maintainer's approval; it is not a tuning change.
- The poll, search and resume limits (`AGENTS.md`, `InstagramPollSchedule.cs`) are the app's own policy too. They are
  set low because throttling risks a checkpoint, and Meta publishes no safe rate.
- The PC keeps no archive. Instagram serves its whole history on request, so keeping message bodies on the PC added
  risk without making anything more durable. The server's whole history does keep them, sealed on the server, so every
  client can show them at once. The server's background reads come out of the hourly budget only while half of the
  budget is left for arrivals.
- Spam and requests are never marked read, so no sender learns they were seen. Requests are not read at all, because
  paging them was most of the first list's cost.
- Voice recording is not offered. Nothing has been sent that way, there is no approved test target, and unknown
  capability means unavailable.
- A thread counts as inbox only when the list read it from the inbox or Instagram names its folder `INBOX`. A thread in
  any other folder, or with no folder named, refuses replies and read marks. So nothing replies to a request or marks
  it read by default.
- After a first message, the thread is filed as inbox only when Instagram returned a message id and the thread holds
  this account's own message. Whether a detail read names the folder of an inbox thread is unseen. If it doesn't, an
  older inbox thread opened from New chat can't be answered until the list reaches it.

### Open questions

- Whether Instagram accepts a reaction outside its six; the app offers any emoji. Instagram has no test conversation,
  so the first such reaction will be a real one that a person makes, not a test.
- Which id `recipient_igids` wants. It is named for Instagram ids, but this app, like upstream, fills it with the
  messaging FBID; upstream raises the question in a note (`pkg/msgconv/igconv/from-matrix.go`). The first real first
  message will answer it, with either a refused send or a thread with the right person. instagram.log records
  `instagram first message outcome=` with sent, sent_unshown, unconfirmed, or refused and the helper's code. Whether
  the message reached the right person has to be checked by hand.
- Whether the list carries other people's watermarks. The log lines are
  `instagram history ... positions=N withReaders=N` and `instagram receipts moved=N`.
- The realtime delta shape. Compare its counts in `instagram requests ...` with `arrivals=`.
- Reel playback. `chats.go` carries only a still image and a Play mark. Upstream's `igconv/xma.go` has `FetchReel` and
  `FetchMedia`, so playback looks possible with the target kept, an on-demand helper call, expiry handling and a native
  player.
- What Instagram does when a session dies is unseen. After a crash in 0.1.274, a restore failed and later succeeded.

## Hermes

The server reaches Hermes Agent (Nous Research) over Hermes's API server, in plain HTTP with no helper. Each turn is a
run (`/v1/runs`). Each Hermes profile has one thread. `/personality` overlays are not modeled, because the API cannot
select them. Hermes's documentation is at https://hermes-agent.nousresearch.com/docs/user-guide/features/api-server,
with the `profiles`, `sessions`, `developer-guide/context-compression-and-caching` and `features/cron` pages beside it.

### Protocol facts

These facts come from Hermes's docs and source and were seen live on a test profile (Hermes v0.23.x), unless a section
names its own source.

#### API server and profiles

- The API server listens on 127.0.0.1:8642 by default, so a container must bind it to the LAN (`API_SERVER_HOST`). The
  docs turn it on with `API_SERVER_ENABLED=true` and `API_SERVER_KEY`, though v0.23.1 needs only the key (see the next
  section).
- Profiles share one port. A named profile is at `/p/<profile>/v1/...` and the default profile at `/v1/...`. Each
  profile needs its own key, sent as `Authorization: Bearer`. The default profile's key is refused on a named
  profile's prefix; it was seen not to work at `/p/<profile>`. Clones do not inherit `API_SERVER_KEY`.
- `GET /v1/models` answers `{"object":"list","data":[{"id":"<profile>",...}]}`. The default profile's id is
  `hermes-agent`, so its thread is titled "Hermes".
- A wrong key gets 401 with this body:
  `{"error":{"message":"Invalid gateway API key (API_SERVER_KEY)","type":"gateway_auth_error","code":"gateway_auth_failed"}}`.
  An unknown profile gets 404 `{"error":"Unknown or unconfigured profile"}`, where the error is a string, not an
  object.

#### Keys and serving

Read in v0.23.1's source.

- A named profile's key is `API_SERVER_KEY` from the profile's own `.env` or its secret sources, never from the process
  environment. Hermes reads it again on every request (`_expected_api_key`, `gateway/platforms/api_server.py`), so a
  key written there works at once, with no restart.
- The default profile's key is read once, when the gateway starts, from `$HERMES_HOME/.env` over the environment, so a
  new key needs a restart. Without a usable default key the API server doesn't start at all, and no `/p/` route exists.
  Hermes's Docker image writes a 64-hex default key into `/opt/data/.env` at boot when neither source has one.
- A usable key has at least 16 characters and isn't a placeholder (`has_usable_secret`). A named profile's unusable or
  missing key gets the same 401 as a wrong one.
- The gateway does not read `API_SERVER_ENABLED`; a usable default key turns the server on. `API_SERVER_HOST` (default
  `127.0.0.1`) and `API_SERVER_PORT` (default 8642) apply to all of Hermes, never to one profile.
- Every profile folder under `profiles/` is served, with a key or without, including one made after the gateway
  started. `hermes profile create` makes a new profile available at once; otherwise it is picked up within 30 s. A
  gateway that started with only the default profile switches in place to serving several once a second one exists.
  `gateway.standalone: true` opts a profile out, and its routes answer 404.

#### Sessions

- `POST /v1/chat/completions` with `X-Hermes-Session-Id` takes its history from Hermes's session, so only the new user
  turn is sent. An unknown id is created on first use, and the response echoes it in the `X-Hermes-Session-Id`
  header. Seen live, the second turn remembered a word from the first with only the new message sent, and after a
  switch to a fresh id the word was gone.
- Our session ids use Hermes's own shape, `YYYYMMDD_HHMMSS_<8 hex>`. A session owned by another Hermes client answers
  409 `permission_denied`. The `/api/sessions/{id}/chat` routes exist, but their shapes are undocumented.
- Compaction happens in place by default (`compression.in_place: true`, at 50% of the context). The session id does
  not change, and there is no idle or daily reset, so a fixed id per thread keeps working. Our own scrollback is the
  server's.
- The docs' sessions page says instead that a compaction continues in a new session, which is the `in_place: false`
  behavior. So a reply echoed under another id moves the thread to that id (`hermes session_moved`). This has not been
  seen live.
- One turn runs in a session at a time. Hermes holds a turn lease, and later turns queue behind it. Past
  `max_concurrent_runs` (10), requests get 429.

#### Runs

Read in v0.23.1, v0.23.2, v0.23.5 and a later `main`. Every real gateway runs session authority. Each API turn, whether
a chat completion or a run, is a durable admission in the profile's state, and each session has one first-in,
first-out queue. A session started with chat completions can be continued with runs.

- `POST /v1/runs` takes `{input, session_id, instructions}`.
  - `input` is a string, or one user message whose content holds `text` and `image_url` parts.
  - `instructions` is a system prompt for this run only.
  - There is no `model`. Any name but `hermes-agent` asks Hermes to switch models.
  - The answer is 202 `{"run_id":"run_<32 hex>","status":"started"}`.
- `Idempotency-Key` takes 1-255 visible ASCII characters and applies per profile and key. Hermes keeps it 24 hours in
  `runs_idempotency.db` when `/v1/capabilities` reports `features.runs_idempotency.durable`. The same body sent again
  answers the same run with `Idempotency-Replayed: true`, and a different body gets 409 `idempotency_key_conflict`. A
  refused admission frees the key.
- A start can be refused with these answers:
  - 400 `invalid_params`.
  - 503 `runtime_draining`, `storage_unavailable` or `chain_moved`.
  - 409 `permission_denied`, `queue_full`, `unknown_execution` or `admission_conflict`.
  - 429 past `max_concurrent_runs` (10).
- A session id that Hermes moved, by compaction into a new session, is followed to its successor.
- `GET /v1/runs/{id}/events` streams `: open`, then frames of `id: <seq>` and `data: <json>`, numbered from 0. The
  event's name is the JSON's `event` field, and there is no `event:` line. A `: keepalive` comment comes every 10
  quiet seconds, and `: stream closed` comes after the end.
- A reader resumes after `Last-Event-ID` or `?last_seq=`. Hermes keeps 1000 events. Past that, an unnumbered
  `replay.truncated {oldest_retained_seq}` event marks the gap.
- Hermes drops the event buffer 300 s after the run's creation if no reader is attached when its 60-second sweep runs.
  It also drops the buffer when Hermes restarts. After that, the events answer 404 `run_not_found`. A slow reader is
  dropped.
- The events are these:
  - `message.delta {delta}`. The words a model writes before a tool call ("Let me check") stream as deltas too, but
    `run.completed`'s `output` leaves them out (seen with Message Link 0.1.522). The server drops them when
    `tool.started` arrives, and the answer after the tool streams as a message of its own.
  - `tool.started {tool, preview}`, with the label that chat completions' progress carried, and `tool.completed`.
  - `approval.request` (the prompt; see Approvals below) and `approval.settled {prompt_id}`.
  - `clarify.request` and `clarify.settled`, which Message Link does not answer.
  - `run.completed {output}`, carrying the whole reply.
  - `run.failed`. Its `error` is the same one-line summary as in chat completions (`HTTP 400: …`), and it has no
    output. With no error, the run ended early (`partial`) and carries its output. A length limit can't be told apart
    from the iteration budget.
  - `run.cancelled`, and `run.interrupted` when the gateway shut down.
  - `run.queued`, while draining only.
- Runs carry no `hermes.status` line.
- `GET /v1/runs/{id}` answers `{status, session_id, admission_id, execution_generation, output, usage,
  pending_controls}`, and Hermes keeps it for the session's life.
  - The statuses are `queued`, `running`, `waiting_for_approval`, `unknown`, `completed`, `failed` and `cancelled`. An
    interruption by shutdown reads as cancelled.
  - `output` is empty until the end. After a hard failure it holds Hermes's failure text.
- After a Hermes crash, a started run is `unknown`. It holds back every later turn in the session; they queue and never
  run. `POST /v1/runs/{id}/resolve-unknown` with exactly `{admission_id, execution_generation}` releases them. It
  reruns nothing, ends the turn as interrupted and adds Hermes's own "This turn did not complete…" row. Repeating it is
  harmless, and its answer echoes the turn's input.
- `POST /v1/runs/{id}/stop` ignores its body.
  - A started run answers `{"status":"stopping"}` and reads `running` until it ends as `cancelled`. Its partial text
    stays in the session.
  - A queued run is cancelled at once.
  - A run that already ended answers its status.
  - An `unknown` run answers 409 `unknown_execution`.
  - A stop during an approval wait ends the run.

#### Chat-completions streaming

- The stream is SSE. It carries `data:` chunks with `choices[0].delta.content` and `delta.reasoning_content` (ignored
  here), then a finish chunk with `finish_reason` and `usage`, then `data: [DONE]`. A `: keepalive` comment comes after
  10 quiet seconds. Replies start with blank lines, which the app trims.
- Tool progress is a named event, `event: hermes.tool.progress`, with
  `{"tool":"terminal","emoji":"…","label":"date -u","toolCallId":"…","status":"running"}`. The same call follows with
  `"status":"completed"` and no label. The app shows the event as the typing line ("Using terminal: date -u") and
  clears it on completion.
- A refused admission arrives inside the stream as a last chunk with `finish_reason:"error"` and
  `error.message:"admission_conflict"`.
- A reply ending with `finish_reason: "length"` hit the model's output limit. The app keeps it, with a note that it was
  cut off.
- A failed turn ends this way (v0.23.2, `api_server_openai_routes.py`):
  1. HTTP 200.
  2. A `hermes.status` event whose `text` starts with ❌, the terminal failure line.
  3. Once the turn has ended, Hermes's failure text as one content chunk, only when nothing streamed before.
  4. `finish_reason:"error"` with `error:{message:<summary>, type:"agent_error"}` and
     `hermes:{completed:false, failed:true, error, error_code:"agent_error"}`.
- The summary starts with `HTTP <status>: ` when the provider gave a status. Nothing says whether the session can go
  on. The failure's class and whether it can be retried stay inside Hermes.

#### Formatting

Read in v0.23.2. Every API-server turn carries Hermes's platform hint "assume plain text. No markdown formatting"
(`PLATFORM_HINTS["api_server"]`, `agent/prompt_builder.py`). So models answered in plain text even though both apps
render Markdown, and a note in a profile's SOUL.md only contradicts the hint. The server therefore sends a fixed
`system` message with each turn that names what the apps render. Hermes layers request system messages over its prompt
for that call only; they are not saved to the session and not cached.

A profile can also drop the hint with `platform_hints: {api_server: {replace: <text>}}` in its `config.yaml`, and
`append` adds to the hint instead. The replaced hint also held the `MEDIA:` file guidance, so a replacement should keep
that guidance.

#### Pictures and files

`image_url` parts accept `data:` URLs; a 1x1 PNG went through live. Files and non-image data URLs are refused with 400
`unsupported_content_type` (read in a later `main`'s `gateway/platforms/api_server.py`). Nothing in the API server
receives a file, so every other file goes by link (see Files to Hermes below).

#### No way in from Hermes

Read in a later Hermes `main` and its docs. The API server is stateless request and response: `send()` is a stub, and
`supports_async_delivery = False`.

- Cron "cannot receive a delivery" into an API session, so jobs made from one fall back to a home channel.
- A finished background job starts a new turn only in Hermes's CLI, TUI, desktop app and messaging gateway, never over
  the API.
- The webhook adapter is inbound only.
- `send_message` is not a tool the agent can call.

The ways out of Hermes are a cron job's `deliver=`, `hermes send --to <target>` and no-agent cron scripts. So our server
fires repeats (`ServerRepeats`), and Hermes posts to us through reports (see Reports below).

#### Secrets in commands

- Child processes lose secrets (docs, v0.23.x). Terminal commands, `execute_code` and no-agent cron scripts get a
  variable only through `terminal.env_passthrough` or a loaded skill's `required_environment_variables`.
  `terminal.env_passthrough` is a list of names in the profile's `config.yaml`. `required_environment_variables` is a
  list of `{name, prompt, help, required_for}` in the frontmatter of the skill's SKILL.md.
- A platform plugin's password never reaches commands (read in v0.23.1's source). Hermes scans each profile's
  `plugins/*/plugin.yaml`. A `kind: platform` entry with `password: true`, or with a name ending in `_TOKEN`, `_KEY`,
  `_SECRET`, `_PASSWORD` or `_JSON`, becomes a platform secret for that profile (`_home_adapter_secret_env`,
  `tools/environments/local_env_policy.py`). Both `env_passthrough` and skill registration drop such a name
  (`get_all_passthrough`, `is_env_passthrough`).
- Our plugin declares `MESSAGELINK_CODE` that way, so commands get the same code as `MESSAGE_LINK_REPORTS` instead.
  Hermes logs a refusal for `MESSAGELINK_CODE` if it is left in `env_passthrough`.
- When profiles share a port, a profile's `.env` never enters the process environment. Each turn binds that profile's
  secrets (`_profile_runtime_scope`, `gateway/run.py`), and a command gets the declared names from them
  (`scoped_passthrough_additions`). So a changed value arrives on the next message.
- The list of names is read once per profile and process (`_load_config_passthrough`, `tools/env_passthrough.py`), and
  nothing clears it. `/reload` doesn't, because it is CLI-only and reloads only `.env`. Neither does `/reload-skills`,
  nor restarting one profile that the multiplexer serves, since that profile runs in the same process. A new
  `env_passthrough` name needs a gateway restart.
- A skill's `required_environment_variables` registers its names at once, but only after the agent loads the skill,
  and a new session clears them.

#### Restarting

`hermes -p default gateway restart --all --detach` restarts the host gateway that serves every profile. In Docker,
s6-overlay is PID 1 and the CLI hands the restart to `s6-svc`, so the container stays up. `docker exec` as root drops
to the `hermes` user. Without `--yes`, Hermes refuses while a session has live work, exiting 1 and naming the session.
Without `--detach` and with no service manager, it would run the new gateway in the caller's process.

#### Approvals

Read in v0.22.7's source and v0.23.1's `api_server_openai_routes.py`.

- A streaming chat completion sends a command waiting for approval as `event: approval.request` with these fields:
  - `run_id`, the completion's id, and `request_id`.
  - `command` and `description`. Hermes redacts secrets in both first.
  - `pattern_key` or `pattern_keys`.
  - `timeout_s`. Under session authority it is left out for an API turn, so the wait is then unknown.
  - `choices`, which are `once`, `session`, `always` and `deny`, or only `once` and `deny` when `smart_denied`.
  - `execution_generation`, under session authority.
- The answer goes to `POST /v1/runs/{run_id}/approval` with the turn's key, as `{"request_id", "choice"}`, plus
  `execution_generation` when the request had one. Session authority refuses any other set of fields.
- A 200 answer is `{"resolved": n}` without session authority and `{"status": "resolved" | "already_resolved"}` with
  it. A 409 (`approval_not_pending`, `approval_not_active` or `stale_generation`) means the command no longer waits.
- Hermes waits `approvals.timeout` (300 s by default) with the stream open, then refuses the command, because silence is
  not consent. So a client that drops the event sees the command refused.
- The docs' api-server and security pages name only the endpoint and the MCP consent event. Answering an approval has
  not been checked live with v0.23.x.

#### Environment

Hermes's Docker image (v0.23.1) has `python3` 3.14.9 on the PATH, which `ml-report` needs.

#### Refused sessions

- A session the provider refuses stays refused. This was seen live once with a hosted model provider, then read in
  v0.23.2's source. The provider answered HTTP 400 `{"detail":"Bad Request"}` mid-turn, to a request that fit every
  known shape limit, so it likely refused the content or URL of a page a tool had fetched.
- Hermes classifies an opaque 400 as `format_error`, so no repair runs (`agent/error_classifier.py`, `_classify_400`).
  It keeps the failed turn's tool rows, saves its own failure text as assistant rows and replays them. Every later turn
  got the same 400 within a second. A new session on the same profile worked.
- The API server has no undo or compress, because slash commands reach the model as text. `/api/sessions` can't cut
  messages, and a fork copies them. The only repair is `hermes chat --resume <id>` with `/undo` on the host.
- When Hermes's provider refuses a request with a 4xx status, Hermes leaves a dump with the full body at
  `<profile home>/sessions/request_dump_<session>_*.json`.

### How Message Link uses it

#### Keys, checks and failures

- The server seals Hermes keys and threads in `<data root>\Hermes`.
- The server checks a profile at `/v1/models` when it is set. It checks again every 15 minutes while the profile
  answers, and at 1, 2, 5, 10 and 30 minutes while it doesn't. After a refused key or a missing profile, the server
  doesn't ask again until the profile's settings change.
- When Hermes is unreachable, refuses the key or cuts off a reply, the thread shows a plain line. A refused turn is
  never resent.

#### Setup

Hermes is set up on the server's page, on Windows and Linux servers alike; protocol 28 and later manage accounts there.
The page offers "Add an assistant" (see Adding an assistant below), or setting Hermes up by hand under "Change
assistants". "Connect Hermes" (`/hermes/connect`) walks through both. The Store listing and the website leave Hermes to
the in-app guide. The apps show Hermes only once a profile exists.

#### Reports

Reports let Hermes post to its thread outside a turn.

- Hermes sends `POST /v1/reports` to the server's network door, with
  `Authorization: Bearer mlr1_<43 base64url characters>`. The body is `text/plain; charset=utf-8` or JSON
  `{"text", "id"}`, with an optional `Idempotency-Key`.
- The server answers with these statuses:
  - 202 when the report is delivered.
  - 200 for a duplicate, with the same key and text within 24 hours.
  - 409 when the key was reused.
  - 413 for a report over 16 KiB.
  - 429 with `Retry-After` past 6 a minute, 30 an hour or 200 a day per profile.
  - 400, 415 and 503 in other failures.
  - 404 with no body for every failure of address or token.
- `GET /v1/reports/check` answers 204 or 404.
- Reports are accepted from the home network only, except from a token set up in one command through the tailnet door.
  That token is tied to that tailnet device and accepted only from it, through the door. From another device or from
  the home network it gets the 404, logged as `reason=device`.
- A peer behind Docker's published port shows up as the bridge gateway and is refused. So Hermes reaches the server on
  a shared Docker network, for example a network both containers join, with the server at `messages-server:8787`.
- The Windows server listens only on its own PC. A Hermes on another computer comes in through the Windows server's
  tailnet door, and the server reaches that Hermes through the door's outbound connection (`dial.go`).
- Reports are turned on per profile on the server's page, which shows the connection code once. The code is `mlrc1.`
  followed by base64url JSON `{v:1, url, sha256, token}`. Clients pin `sha256`, the certificate's SHA-256, before
  sending a byte.
- A report is an ordinary incoming message, unread and notified. It never starts a turn. It goes with the person's next
  message in a fixed wrapper, at most 5 reports and 4 KB of their words, until a turn that Hermes accepted has carried
  it. Seen live on a test profile, Hermes answered about a report carried this way.

#### Files from Hermes

- Hermes sends a file with `POST /v1/reports/files`, under the same address and token rules as reports. The body is
  `multipart/form-data` with a `Content-Length`, and a request without one gets 411.
- The body holds an optional `caption` part, which follows a report's text rules, then one `file` part. The file part
  is named by `filename*` or `filename`. The server keeps the last path segment, cleaned, at most 200 characters. The
  part's `Content-Type` gives the file's type.
- A file is 1 byte to 100 MB. A larger file gets 413 `file_too_large`, decided from the declared length alone when the
  request declares one. Other bad files get 400 `empty_file` or `invalid_file`.
- A file counts as one report against the rate limits, and so does a file refused for lack of space. 507 `space_full`
  means the 2 GB kept for all Hermes files, in both directions, can't hold it, and the thread gets a note naming the
  file. Nothing old is removed to make room. The limit is saved with Hermes's settings.
- The server reads the file into memory, one file at a time, and never writes it to disk unencrypted. It keeps the file
  sealed in `<data root>\Hermes\media` with an index beside it (`files.protected`), and the message names the file by
  id. The next turn's wrapper gives each file's name and size, never its bytes.
- `ml-report --file <path> ["caption"]` sends one file.
- The plugin's adapter implements Hermes's `send_document`, `send_image_file`, `send_video` and `send_voice`, and its
  out-of-process `send(..., media_files=...)`. In v0.23.1, `send_message`'s `_send_live_adapter_media` and cron's
  `_send_media_via_adapter` choose among those methods by file extension. They take a result with
  `raw_response["ambiguous"]` as sent and never resend it.
- The server page lists every Hermes file with Download and Delete. Download serves the file as an
  `application/octet-stream` attachment with a `sandbox` CSP. After Delete, the message stays, and its attachment
  becomes `type "file"` with `availability "deleted"` and no id. An older client shows that as a file card it can't
  open, so no protocol change was needed.

#### Files to Hermes

- Every file goes to Hermes as a link, text files too. Nothing is pasted into the turn.
- The composer takes any file up to 100 MB except a voice message. It refuses a voice message up front, because Android
  loses a recording that is refused.
- A picture Hermes accepts (JPEG, PNG, GIF or WebP, 20 MB at most) goes as an `image_url` part.
- Any other file needs reports turned on, and the composer refuses it otherwise. The server keeps it like a file from
  Hermes. After the person's words, the turn carries a fixed lead and one JSON line with `name`, `type`, `bytes` and
  `command`.
- The command is `ml-report --get <id>`. `--get` is an option, so an older ml-report refuses it with exit 2 rather than
  posting `get <id>` as a report. For a retry in a new session, the line is rebuilt from the saved message.
- `GET /v1/reports/files/<32 hex>`, under the same address and token rules, answers with the file. The answer carries
  `application/octet-stream`, `Content-Length` and the file's name in `Content-Disposition`. It answers only the
  profile's own token, and only for a file sent to that profile. Anything else gets the bare 404.
- The server holds one file's bytes in memory at a time, uploads included, and answers 503 `busy` when another file is
  in memory.
- A file in either direction must move at least 16 KB a second, measured over each 10 seconds, and finish within 10
  minutes. Otherwise the server stops and frees its place: an upload is answered 400 `too_slow`, and a download's
  connection is closed. Kestrel's own minimum rate averages over the whole transfer, so a fast start could cover a
  long trickle.
- `ml-report --get` saves into `$HERMES_HOME/downloads/message-link` and prints the path. It writes a temporary file
  and renames it once the file is whole, never over another file. `SKILL.md` tells Hermes to run the command before
  answering about the file.
- A conversation restarted in a new session hands over words only, so earlier files aren't named again. A handoff item
  is cut at 1 KB, which could cut a command short. To ask about an earlier file in the new session, the person sends it
  again.

#### Setup in one command

- The page's "Set up…" shows a command carrying a setup code, `mls1_` followed by 43 base64url characters. A code works
  once, for 10 minutes, for one profile. The server keeps the code's hash in memory until it is used, then on the
  token's row.
- The command fetches `GET /v1/reports/setup/install.sh`, or `install.py` on a Windows server, with curl pinned to the
  server key's SPKI hash. It checks the SHA-256 that the command names before running the installer. The installer's
  source is public, and the server serves it anywhere the door answers.
- Inside Hermes, the installer calls two endpoints. Both accept calls from the home network or through the tailnet
  door, and both answer failures with a bare 404.
  - `GET /v1/reports/setup/probe` answers 204 and never uses the code. It is limited to 10 a minute and 30 per code.
  - `POST /v1/reports/setup/redeem` with `{"token_sha256","address"}` answers 200 `{"status":"on"}`. The same hash
    sent again gets 200, and another hash gets 409 `already_used`.
- The token is made in the profile, and only its hash travels. The installer writes the code to `.env` under two
  names, `MESSAGELINK_CODE` for the plugin and `MESSAGE_LINK_REPORTS` for commands (see Secrets in commands above).
  Then it restarts Hermes.

#### Where Hermes runs

- Both servers' forms ask where Hermes runs. The choices are Windows (PowerShell, `install.py`), or Linux, macOS or WSL
  (sh, `install.sh`).
- These were measured on a Windows 11 PC with Docker Desktop (engine 29.9.3) and WSL 2 in its default NAT mode:
  - A Docker Desktop container reaches a listener on the PC's `127.0.0.1` at `host.docker.internal`, and its requests
    arrive from `127.0.0.1`, so the Windows server counts it as home. The container's own `127.0.0.1` doesn't reach
    the PC.
  - From a WSL distro in NAT mode, neither the PC's `127.0.0.1` nor `host.docker.internal` answers. So the sh command
    for This PC can't even download its installer there.
  - A Docker Desktop container sees WSL's kernel (`microsoft` in `osrelease`) and has `/.dockerenv`.
    `wslinfo --networking-mode` in a distro prints `nat`.
- WSL needs mirrored networking, which has not been tried. The project doesn't use `netsh portproxy`, and the Windows
  server never listens beyond `127.0.0.1`.

#### Adding an assistant

- "Add an assistant" on the page issues a setup code that names no profile, and the same installer runs with `--add`.
  The page never asks for a profile's name: the command sees the real ones. A newer add code replaces an earlier one
  that hasn't started adding.
- The probe answers 200 `{added, room}` for an add code: the profiles already added and how many more fit. The
  installer lists Hermes's home (the profile `default`) and each valid folder under `profiles/`, inside the container
  when Hermes runs in Docker, and leaves out those already added. One left is added without asking. Several are listed
  by number, and the person enters numbers or `all`. In sh and in Docker the installer's standard input is the script,
  so it exits 3 after listing them, and install.sh asks on `/dev/tty` and runs it again with `--choice` and the list it
  showed (`--offered`, from an `ML_OFFER` line on standard error). A number naming a profile no longer left changes
  nothing. None left changes nothing.
- On the computer where Hermes runs, the installer reads each chosen profile's key. For the default profile, it uses
  the environment's key when `.env` has none. It keeps the key when Hermes can use it, so the profile's other clients
  keep working. Otherwise it writes a new 64-hex key to the profile's `.env`. Nothing is written until every key is one
  Message Link can send. It checks the keys at Hermes's API server on that computer.
- When Hermes's API server listens on loopback only and the server isn't on the same computer, the installer sets
  `API_SERVER_HOST=0.0.0.0` in Hermes's own `.env` and says so, outside containers only. In a container it stops and
  names the container's settings. That change, or a new key for the default profile, restarts Hermes once before the
  keys are checked.
- The installer never creates a profile.
- The redemption carries `profiles`, a list of `{name, api_key, token_sha256}`, one per chosen profile, plus `hermes`
  and `peer_port`. `hermes` lists up to four `host:port` addresses;
  install.sh fills it with Hermes's container name on a network shared with Message Link's container. `peer_port` is
  the port Docker publishes, or Hermes's own port when Hermes is installed directly. The server tries it at the address
  the request came from.
- The server tries the key at the saved address. While any assistant uses that address, the server tries nothing else,
  because a slow Hermes must not move every assistant, and their keys, to whatever answers elsewhere. Moving Hermes is
  done under "Change assistants". When there is no assistant yet, the server tries the other addresses for 5 s each
  and keeps the first that accepts the key. Any answer at the saved address decides the outcome, an error included.
- A code is spent after 10 uses that added nothing.
- The server finds Hermes with the first profile's key, then checks every other key at that address.
- A failure answers 422. Nothing changes, and the code stays valid. A profile already added, by another code or under
  Change assistants, answers `already_added` with its `profile`; more profiles than fit answer `too_many`. Hermes's
  failures carry `tried` and the `profile` concerned:
  - `hermes_key_rejected`: the key was refused.
  - `hermes_no_profile`: Hermes doesn't serve the profile.
  - `hermes_error`: Hermes answered with an error.
  - `hermes_saved_unreachable`: nothing answered at the address the other assistants use.
  - `hermes_unreachable`: nothing answered anywhere.
- On success, the profiles are added together, with no name of their own (renaming is under Change assistants), and
  their reports are turned on, as in Setup in one command. The 200 answer carries `hermes`, the address used. The
  profiles are saved under the settings' lock, built on the settings as they are at that moment. A 422 clears
  the installer's pending tokens, so its next run asks again. Any other failure keeps them, a 503 after the profiles
  were saved included, and the next run finishes the same profiles. The code then stays valid until reports are on, even past its 10 minutes.

#### Approval cards

Approval cards need protocol 32.

- A command waiting for approval is a message of type `approval` in the thread, unread and notified. It shows the
  command, Hermes's reason, its deadline and its state.
- Any device answers it with `accounts.hermes.answerApproval`, choosing `once` or `deny`, never `session` or `always`.
- What it takes to answer is saved with the message, so a pending approval stays answerable across a server restart.
- The approval closes when its run ends, when Hermes sends `approval.settled`, or when Hermes no longer lists it in
  `pending_controls`. At load, it closes when its run has ended.
- An answer whose outcome is unknown is never resent automatically. The card stays answerable while Hermes waits.

#### A session Hermes can't continue

- People never manage Hermes sessions, so the server does. A turn that ends in error with a provider status of 400, 413
  or 422 moves the thread to a new session, with a "Conversation restarted" line.
- The next turn carries a handoff of up to 12 recent messages: the person's, Hermes's and the reports Hermes saw, 1 KB
  each and 4 KB in all. The handoff goes in a fixed wrapper ahead of any reports and never reaches back past New
  conversation.
- The turn is sent once more in the new session only when it certainly ran no tool. The stream must show no tool
  progress and no approval, and Hermes's own record must show no tool call after the turn's prompt.
- The server reads that record at `GET /p/<profile>/api/sessions/<id>/messages?order=latest`, whose rows have `id`,
  `role`, `tool_calls` and `tool_call_id`. Hermes saves a tool call's row before running the tool. The record check is
  needed because a Hermes can turn tool progress off (`platforms.api_server.tool_progress_events: false`) while
  `/v1/capabilities` still says it's on.
- When the server can't be certain no tool ran, the thread asks the person to send the message again. A retry refused
  the same way is marked not sent. A retry that ran a tool stays sent, and the thread asks. Either way, the thread
  leaves that session too.
- Nothing moves when the settings changed while the turn ran, or the thread left the session (New conversation).
- Runs carry no failure text in their events, so none is shown.
- 401, 403, 429 and 5xx leave the session as it is.

#### Replies that outlive a restart

- Every turn, repeats included, is a run. The run's id, its events' cursor and the reply's id are saved with the
  person's message before anything else happens.
- When the server starts, it follows each run that is still open, and it sends nothing.
- A cut connection resumes from the cursor. Once Hermes no longer keeps the events, the server asks for the run's status
  at 1, 2, 5, 10 and 30 s, then every minute, for up to a day. The whole `output` then replaces what was shown.
- A reply followed again after a restart stops filling in, and the typing line says Hermes is working until the run
  ends.
- The server resolves a run left `unknown` on its own, with the line "Hermes restarted before it finished this reply."
- A run Hermes no longer has, or one older than a day, shows "Message Link couldn't get Hermes's answer.", and the
  message is marked uncertain.
- When a start's answer was lost, the server asks once more with the same idempotency key, but only when Hermes keeps
  keys durably. Otherwise, and when the server stopped before Hermes answered, the message is marked uncertain.
- A reply that isn't whole ends with one of these lines:
  - "Hermes stopped before finishing its reply." for `partial`.
  - "Hermes stopped this reply." when it was cancelled in Hermes.
  - "Hermes couldn't finish its reply." when it failed.
- Seen live on a test profile, a reply whose server restarted mid-stream arrived whole, and nothing was sent again.

#### Stop

Only the server's Hermes page offers Stop; the apps and mlink don't. While a run is open, the assistant's box says
"Working on a reply" with a "Stop" button. Stop posts the run shown to `POST /v1/runs/{id}/stop`, so a stale page
stops nothing. The box shows "Stopping…" until Hermes ends the run, then "You stopped this reply." This was seen live.

#### Privacy

Hermes only ever gets what is typed or sent in its own thread. It is never a forward target or part of a merge, and it
has no way to send through the other services. For privacy, Hermes is not a gateway to the other accounts.

#### Repeats

Repeats exist in Hermes threads only. They follow the server's local time zone and keep wall-clock time across
daylight saving. After downtime, the latest missed time is sent if it is under 15 minutes late and skipped otherwise,
so there is never a backlog.

Repeats are built beside the one-shot schedule, not in it. That engine retires an id once it is sent, holds a missed
message for the person and records uncertain sends for every client. All of that is right for a contact and wrong for
a repeat to an agent.

#### Live checks

Live checks run with `tests/MessageLink.ContractTests -- --hermes-live`, with `MESSAGES_HERMES_LIVE_ADDRESS`,
`MESSAGES_HERMES_LIVE_PROFILE` and `MESSAGES_HERMES_LIVE_KEY_FILE` set. They run against a throwaway test profile
only, never a profile in real use.
