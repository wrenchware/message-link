# Providers

What the code cannot say about the services: server and pinned-library behavior, live measurements, failed approaches,
project decisions and open questions. User-facing limits are the in-app guide's "What each service can do"
(`src/MessageLink.Presentation/Help/guide.md`); live-account rules are in `AGENTS.md`; longer protocol evidence is in
`docs/research/`.

## Shared

- Before adding a service, document its read, send, media and sign-in boundaries here. Each service keeps its own
  helper process, so one failure can't take down another. A helper's kept state follows the chosen data root, is
  split by verified account identity, and protects message-bearing fields for the Windows user.
- The Google Messages, Messenger and Instagram helpers resolve a picture only after handing out its message in the
  current helper session, and answer `media_unavailable` otherwise (66 older Google pictures in 1-2 ms each at one
  launch). So it means gone only for a message named before the read began (`MediaAnswers`); Messenger's can also be an
  expired address being refetched, and Google Voice's is final.
- Google Messages carries no link preview, and Messenger's encrypted shares often carry none. Both helpers build cards
  from the page, anonymously (`linkpreview_fetch.go`, one copy in each).

## Google Messages

Pinned `mautrix-gmessages`/libgm (`helpers/GoogleMessages/helper/go.mod`): a community library, not a Google API.

### Protocol facts and limits

- Google's spam filter can file a stranger's first text a few seconds after it arrives. In one case its `chat` event hid
  the conversation 2.6 s after arrival, and the conversation was in Google's own Spam & blocked folder. The arrival's
  notification has already gone by then. libgm names `BLOCK`, `BLOCK_AND_REPORT` and `UNBLOCK` and no action for spam
  alone. A block sent in archive's identity shape alone came back rejected; with the website's source and two choice
  fields it was accepted and the conversation moved to spam (`docs/research/google-messages-archive-wire.md`). The log
  lines are `spam change chat= to= outcome=`, then `event=chat ... spam=`.
- No edit request. Delete has no recipient-removal scope; delete for me removes the account's copy everywhere (checked
  against Messages for Web). No pin was found. Upstream `4f24c49` names mute (5), unmute (6) and mark unread
  (14) as `UPDATE_CONVERSATION` actions; untried here.
- The phone owns routing (RCS, SMS, MMS, carrier conversion); `ForceRCS` stays false. Reply exists on RCS only, and an
  incoming `ReplyMessage` carries only the original's id, never its content.
- Sends: only `FAILURE_2/3/4` reject (`FAILURE_4`: Google Messages is not the phone's default SMS app). Anything else,
  including a phone that never answers, stays pending, as upstream. libgm waits up to 60 s for the phone and the helper
  budgets 120 s, hence the app's 135 s deadlines. `SetTyping` sends a start only and upstream never sends a stop, so
  the app refreshes starts and invents no stop. Starts wait in the helper's mutation queue so one does not reach the
  phone after the message it led to; a send drops those not yet posted and gives a posted one 0.5 s to be answered.
  A relay that accepted a start and stalled could still deliver it after the message (not observed).
- Receipts: a group's readers come only from Google's "Read by" status text, as upstream reads it. A group's
  delivered carries no count; the phone says Delivered for it, so it counts as one (upstream skips it in groups). Read
  is never inferred. Google says only that a conversation is unread, not from where.
- A direct conversation's participants include rows the phone never displays (hidden RCS identities, not always
  `IsSelf`) and can repeat a person under a second identity; only `otherParticipants`, else `isVisible`, rows count.
- Contact photos come from `GET_CONTACTS_THUMBNAIL` (10 of 10 direct conversations), not `GET_PARTICIPANTS_THUMBNAIL`
  (no entry, 4 of 4). No photo comes back as Google's letter tile drawn as a picture (`letter_tile.go`; measurements in
  `docs/research/GOOGLE_MESSAGES_SESSION_AND_AVATARS.md`).
- Encryption is marked per message (status `thirdCode=1` plus undeclared field 8 = 1 or 2), on 94 of 94 RCS messages
  in two encrypted 1:1 chats and never on SMS or MMS (`docs/research/google-messages-encryption-mark.md`). Archive uses
  action values the pinned schema does not name (`docs/research/google-messages-archive-wire.md`).
- The conversation list is read by count prefixes per folder (at most 2000); the request's cursor field was never
  tried. There is no remote full-text search. Upstream's connector never calls `ListTopContacts` (New chat's Frequent).
- `ListContacts` (libgm hardcodes 1/350/50) answered exactly 50 contacts on a phone with several hundred. What the three
  numbers mean is unknown upstream. Whether the phone honors bigger pages or page numbers in the first field is untested
  live: the server logs a `contacts returned= tries=` line when it is tried. Google Voice's own contact read answered
  several hundred people for the same Google account.
- A typed number loses display punctuation and nothing else: never guess a country code or reinterpret an extension.
- `UploadMedia` fills no `Dimensions`; a preview's media id changes at full size; Google draws each photo of a set
  as its own message. Photo and caption in one `SendMessageRequest`, as upstream sends them, left the text pending and
  no photo, twice, so captions go separately (`docs/research/GOOGLE_MESSAGES_MEDIA.md`).
- Google RCS sometimes delivers a separate completed 112-byte 1x1 PNG record about 12 s before the real photo, absent on
  the phone and the web. Its purpose is unknown; the pinned `MediaContent` has no hidden flag (`GoogleModels.cs`).
- Pairing: the logout marker is also pushed when the phone's registration rotates (mautrix/gmessages#73), so alone it
  means reconnect; any 401 is an expired sign-in, as upstream. Three relay 403s in a row, or twenty pushes in a row from
  this pairing failing their HMAC, are a lost pairing, as upstream treats them: the phone keeps refusing it, so a
  reconnect only loops. Refusals 32, 33 and 35 are client attestation (mautrix/gmessages#91), which libgm cannot pass.
  The phone takes one web client and two tablets. This app pairs as a tablet, and the server's Chrome as the second
  one, so a PC and the server can both be paired. The phone's challenge lasts 5 minutes, so `pair.finish` gets 6.
- Leaving the Google Messages beta renumbered the phone's conversations, staling all state keyed by their ids.
- Google refused each sign-in this app made through WebView2 (a browser sign-in, or a renewal from its kept profile) two
  hours after it was made, Messages and Voice alike, running or closed. RotateCookies never moves the clock; loading the
  kept WebView2 profile does. A refused 20-minute ping shows it first; the long poll says 401 only on reopening, minutes
  later (`docs/research/GOOGLE_MESSAGES_SESSION_AND_AVATARS.md`).
- The sign-in is bound to the browser that made it, even though the renewed `__Secure-1PSIDTS` is given a year.
  - With WebView2's seven Device Bound Session Credentials features off, Google issued no `__Secure-1PSIDTS`,
    `__Secure-3PSIDTS` or `__Secure-1PSIDRTS`, and Messages refused the sign-in at once (`connect_config_no_email`).
  - With them on, a copy of the full cookie set in another Chromium, headless or headed, was never renewed and was
    refused at two hours.
  - So only the browser that signed in can keep a sign-in alive.
- On the server, Google Messages runs in official Chrome, signed in by hand through the remote window and never
  automated. Google issued that Chrome no `__Secure-1PSIDTS`, and accepted its sign-in past two hours and at seven days
  (`docs/research/google-linux-renewal.md`).
- A file's name never reaches the other person: the phone renames each file sent from here to its date and time
  (`<yyyyMMdd>_<HHmmss>.txt`), although `MediaName` carries the real one, and the echo comes back under the new name.
  The extension comes from the type alone: a .zip sent as Windows' `application/x-zip-compressed`, absent from libgm's
  format list, arrived as `<yyyyMMdd>_<HHmmss>.`, with no extension. Whether a type outside that list (7z, rar, csv)
  still gets its extension, from `MimeType` rather than `Format`, is untested.
- A voice message is an `audio/mp4` file; MMS carriers may refuse files over about 1 MB (roughly 80 s).
- A reaction sent moves the conversation's summary: after `operation=react` its newest line was the account's own and
  newer than every message, so a summary newer than what is held need not be a message.

### Measurements

- Sending a photo set: about 2 s per photo; each copy arrives 250-450 ms after its receipt, carrying it as `TmpId`. An
  incoming photo gains dimensions about 1 s after arriving and its full size, under new ids, about 2.5 s after.
- Older merged history: each Google 50-row page cost 320-520 ms (one 1134 ms), and an older merged page
  875-1136 ms, drawn in 8-22 ms; the other services answered from memory. The page size stays 50, at most two pages read
  ahead, until a 50-versus-100 measurement on a phone says a larger page is worth it.

### Decisions and failed approaches

- Sign-in shows Google's real page in WebView2, because authentication belongs on Google's own page. Firefox over
  WebDriver BiDi was built first and Google rejected the real login as insecure. Do not repeat it; never inject scripts,
  spoof the user agent or hide automation.
- A first pairing is phone-first (Device pairing open on the phone before the browser), the order Google requires.

### Open questions

- A first pairing on a genuinely unpaired profile may meet `pair_attestation_<n>`.
- Whether a reaction other than the six arrives as the phone's own smile+ sends it (the app offers any emoji; untried
  live): `operation=react` and the bubble on the phone.
- Which event a real removal of this computer sends: `connection state=pairing_lost reason=`.
- A conversation read on the phone does not reliably clear here; event and snapshot convergence are untraced.
- Whether group readers' names resolve: `history ... readersNamed=N readersMatched=N`. Upstream's RCS route value is
  not certain, so route labels are expectations; the phone decides.
- Dual SIM: Google numbers SIMs by Android's subscription id, not the tray slot; never seen on a dual-SIM phone.

## Google Voice

Pinned `mautrix-gvoice` libgv, one helper process per Voice account; every id carries its account (`gvoice:<key>:<id>`).

### Protocol facts and limits

- No replies, reactions, edits, unsends, receipts or read position. How a group thread is created is not understood.
- Media: libgv's `ReqSendSMS.Media.Type` names only JPEG, PNG, TIFF, GIF, BMP and WebP; upstream declares images only;
  a received attachment is only ever PHOTO, with `NOT_SUPPORTED` for the rest. Photos go inline, 2 MB at most.
  Upstream also names AUDIO (1) and VIDEO (2) attachments (`928ac73`), read from `/a/au/<id>` and
  `/a/vi/<id>?m=content`, and VCARD (4) from `/a/vc/<id>`, with audio and video durations in attachment fields 6 and
  7 (`36127ba`); the helper still reads photos only.
- Voice lists a folder 20 conversations at a time; the page token comes back in answer field 2 and goes out in request
  field 4. libgv carries it since upstream `4f5ca46`; before that `pages.go` read it from unknown fields.
- A recorded call is message type 4 with call type 4 (upstream `95becfa`); the helper shows it as unsupported.
- Each call and voicemail is a thread of its own with a non-`t.` id that cannot be texted (about half of one account's
  one-to-one conversations). Voicemail audio is the site's player address, `voice.google.com/u/<n>/a/v/<id>`, in HTTP
  206 parts.
- Read state and Not spam are thread-attributes requests as the website makes them (Not spam masks only `isSpammer`).
  Delete is libgv `DeleteThread` by thread id, as upstream (`delete.go`). Upstream also deletes single
  messages for the account (`DeleteMessages`, `/threaditem/batchdelete`, `dfeae58`); the helper does not.
- A conversation with someone the account has never texted has no thread: reading `t.<number>` answers 404. A first
  message sent to that id was refused with 400 (a New chat send to a new contact; upstream never starts a
  conversation). `ReqSendSMS` also has `recipients` (field 7), which upstream never fills; the helper sends a first
  message there by number with no thread id, and on a 400 to a `t.` id tries once that way (the refusal means nothing
  went). Seen live: the resend was accepted (`send=accepted shape=recipients status=200`), Voice
  announced a new thread 3 s later, and the phone took it.
- libgv retries a send by itself; the helper stops that. Its realtime channel never ends without an error, so failures
  count only in a row. Phone approval at sign-in hands off through `accounts.youtube.com/accounts/SetSID`.
- The Google two-hour clock applies (refused two hours after its last recovery). RotateCookies answered 200 dozens of
  times a day, changing only `SIDCC`, `__Secure-1PSIDCC` and `__Secure-3PSIDCC`, even for refused sessions.

### Decisions

- Sends are unsigned (no Waa anti-abuse signature), as a hosted upstream bridge sends them; revisit if Google delays
  or blocks them.

### Open questions

- Whether Voice returns a photo's caption as the message text; a test send to your own number shows it.
- An account with no Voice number is inferred from an empty login number (`login no_number`), never seen.
- A phone's recording sent to a Voice number is probably an audio MMS Voice marks unsupported (seen once; the logs are
  gone).

## Messenger

Pinned, locally patched `mautrix-meta`. Two connections: Lightspeed (ordinary conversations, and limited metadata for
encrypted ones) and the WhatsApp-derived encrypted channel, which needs a registered device.

### Protocol facts and limits

- The encrypted device is `accounts/<key>/e2ee.db` (whatsmeow's store: the device identity and Signal keys, not sealed).
  The helper finds the device by the account's id, so with no `e2ee.db`, or none with a device of this account in it, a
  connect registers a new device. `ui.encrypted {restore: true}` is the helper's promise never to register
  (`device_missing`); a reconnect always asks that way. `messages.db` cells are sealed per machine (DPAPI, or the Linux
  helper's key file), so history moves as `backup.export` / `backup.import` pages, never as a file; `backup.export`
  omits `e2ee.db` on purpose. The store refuses to upgrade without `PRAGMA foreign_keys` on.
- The encrypted socket's own recovery (read in the pinned `whatsmeow`, 3fe87b230cba): it reconnects by itself, waiting
  2 s longer after each failure with no upper bound, and forces a reconnect once keepalives (every 20-30 s) have failed
  for three minutes. A first connect that fails on the network, in the handshake or with HTTP 408 or 500-504 is retried
  the same way. A stream replaced by a second process on the same keys is not reconnected, and of Facebook's refusals
  only 500, 503 and a token to renew are tried again.
- Also read there: an encrypted media download answered 403, 404 or 410, or failing its hash or MAC check, is not tried
  on another host; on Messenger a message that can't be decrypted is never asked for again from the phone; and our
  delivery receipts go as `inactive` until the helper has said it is available.
- Every operation picks its connection by thread kind (`encryptedThread`). Lightspeed answers a history fetch for an
  encrypted conversation with an empty table, every time (asking cost about 1.6 s on each first open).
- Mailbox tasks (`ThreadMarkReadTask`; `DeleteThreadTask` remove type 0 delete, 1 archive) address encrypted threads in
  sync group 95, ordinary ones in 1. Group 1 for an encrypted thread answers success and does nothing
  (`docs/research/MESSENGER_READ_RECEIPTS.md`).
- Archive and unarchive, as Messenger's web client sends them (its `LSOptimisticRemoveThread` and
  `LSOptimisticUnarchiveThread` procedures; Texts' `platform-meta` sent the same): archive is `DeleteThreadTask` remove
  type 1; bringing one back is its own task, label 242 on queue `unarchive_thread`, payload `thread_id` (a string) and
  `sync_group`. Remove type 2 is not "inbox": that client files 1 and 2 alike under the archive. An unarchive sent as
  type 2 was acknowledged and left the chat archived in Messenger. Archive works (seen twice on an encrypted 1:1 chat,
  group 95): Messenger filed it under Archived chats, answered with an empty table and sent this device no
  folder row at all, then or later. Label 242 has not been seen live.
- An archived conversation reads as folder `archived` or `e2ee_cutover_archived` (upstream's names), or an empty folder
  under parent thread key -10 (Messenger web's own archive move; Texts read archived from the parent alone). Messenger
  does not echo a move to the device that made it; whether it states an unarchive at all is unverified, so an
  acknowledged one is applied here (`outcome=acknowledged`). Every arrival in a conversation carries a
  `moveThreadToInboxAndUpdateParent` row (`toInbox=1` in `helper.log`).
- A delete could return no failure and no `LSDeleteThread` while the phone kept the chat, so nothing is removed here
  until a matching `LSDeleteThread` arrives; without one the outcome is unknown. A folder move's acknowledgement proves
  no more than a delete's.
- Encrypted messages and their transport records are delivered once, which is why the helper keeps `messages.db`.
  History from before that device was registered needs the account's encrypted-backup recovery material.
- Messenger Web does not render encrypted captions (upstream sets every E2E caption to `CapLevelDropped`; the phone apps
  do), confirmed by a recipient. Encrypted sends put the words in a separate message.
- A direct create's replies carry no pairing; it comes about 0.2 s later on the socket, and may name another thread.
- `CreateGroupTask` carries no name (a `RenameThreadTask` follows) and answers through `LSReplaceOptimisticThread`.
  There is no encrypted create-group task, so groups made here are ordinary; rename, add and remove are ordinary-only.
- messagix never retries a socket closed as unauthorized. The encrypted socket can refuse to open while Lightspeed
  works. The helper exposes no contact presence. Mute arrives (`updateThreadMuteSetting`); none is ever sent.
- Receipts: a per-contact delivered watermark (`LSAddParticipantIdToGroupThread` index 4, `LSUpdateDeliveryReceipt`)
  and a group member count (`LSDeleteThenInsertThread` index 77); `SendStatusV2` values are undocumented.
- Our own read: Facebook keeps a thread unread on the web, and hands that back after a restart, while the thread read
  watermark it accepted is short of the thread's activity time, which runs 0.5–0.75 s after the newest message's
  (`watermark lifted ms=552`; clearing the web needed the lift). An encrypted arrival brings no thread row, so the
  helper did not know that time when it was read: all 3 threads whose last read went out unlifted were read again the
  morning after a restart with a lift of 464-809 ms, and neither of the 2 lifted ones was (16 gaps seen ran 291-809 ms).
  A read goes 2 s past the newest message, never past now. An activity time far past the newest message also happens
  (13.7 days once, `ms=1187097672`; the cause was not seen) and no margin covers it. An encrypted send carries no read:
  a reply from here left the thread unread on the web until a watermark followed it. `ReadDrift` holds accepted reads in
  memory, so it forgets them at a restart. At a later restart Facebook's mark sat at each thread's activity time (four
  threads of four) and none came back unread, so the margin is the fix and no persisted net is built. If threads come
  back unread after a restart, a persisted net is next; it would mark things read on its own, so it needs account and
  newer-message safeguards.
- Message age cannot tell an old reaction from a new one; `table.WrapMessages`'s `LSUpsertMessage` (history, with its
  reactions) versus `LSInsertMessage` (arrival) can, and the helper passes that origin on.
- Meta AI: an ordinary answer is a known-bot row with no body plus a same-id XMA `TitleText`; an encrypted one is
  Armadillo `aiBotResponse.messageText`. No streaming or completion is defined, so updates order by envelope timestamp.
  `MentionTypeAI` is unwired; encrypted `Command_AI`'s `validationToken` has unknown origin: never guess summon tokens.
- Shares: a Lightspeed `LSInsertAttachmentItem` belongs to its message by `ThreadKey`/`MessageId`; encrypted shares are
  Armadillo `ExtendedContentMessage` with ImageTransport v1 previews (`docs/research/MESSENGER_SHARED_LINKS.md`). A
  Marketplace listing shared to a group (Lightspeed) has a picture and a title, no CTA ids and no action of its own, and
  two CTAs with different actions, both `xma_open_native`: a titled one with a `facebook.com/marketplace/` address, and
  an untitled one on another Facebook address. The titled one's `Title` is the button; it opens the listing (checked in
  both Messenger apps). The helper ranks a card's CTAs by web address, then title, then `xma_web_url`, and `share cta
  chosen` names the kind it took. Ordinary link shares' CTAs had no title. Facebook re-sends these rows only for recent
  messages, so a listing kept from before the helper read them stays a bare photo.
- A Marketplace chat (Lightspeed) is thread kind 5 with two people, named "<buyer> · <listing>" and pictured by the
  listing. Facebook's own lines in it ("<buyer> started this chat." and the like) are messages from the buyer with
  `IsAdminMessage`; Messenger draws them as lines across the conversation, and nothing else marks them. Under the
  buyer's first question comes a card from the buyer with only a title ("Message sent"), no picture and three
  `marketplace_xma_call_function` CTAs with no action address. Messenger on the web draws it as a bold bubble and the
  Messenger phone app not at all; Message Link hides it, as the phone app does. The listing banner has no table in the
  pinned messagix.
- Marketplace Assistant (Facebook's listing check-in, Lightspeed, thread kind 5) sends two messages with no text: a
  listing (picture, title, price) and a question with buttons. The one Facebook sent again was an XMA container whose
  known columns were all empty but `XmaDataclass`, which holds a Bloks layout under
  `content.custom_template_data.payload` (upstream reads it in `xmaBloksTemplateToMatrix`). Its three unknown columns
  (26, 28, 68: a number, an empty string, a number) are on every ordinary link share too and carry nothing. A button is
  a Text under `bk.action.xs.SendTextMessageCTA`, whose call carries more than the words (every button seen: `GetArg`,
  the label, a string of several hundred characters and a `bk.action.tree.Make`), so a plain reply with the same words
  is not a press. A press in Messenger sends the words with `PlatformXmdEncoded` filled (a typed reply leaves it empty),
  and only then does the bot act. That value is not the button's string, nor holds it nor is held by it; the strings are
  JSON without fbchat's `quick_replies` key. So Messenger's own script makes the value, and messagix's send task has no
  field for it: Message Link draws "Answer in Messenger" (the conversation's Facebook page) under the question instead
  of its answers. Facebook's chat snippet for these is "text".
- A business page's promotion (a page's first message, Lightspeed) arrived as four `LSInsertMessage` rows on one live
  socket batch and nothing else: no thread row, contact, `VerifyContactRowExists` or participant row, then or in the
  hours after (list syncs and history asks included), so the helper held it as thread kind 0 with no people, which
  `IsOneToOne` calls a group. The only sign of who is on the other end: an `LSUpdateReadReceipt` whose `ContactId` is
  the thread key, as in any one-to-one. Two of the rows are `IsAdminMessage` with text, no CTA id and no CTA title, one
  with `AdminMsgCtaType` "fallback" and one "admin_msg_web_url"; the third is an ordinary row with no attachment rows;
  the fourth is the card: one XMA container with every known column empty (no title, no picture column, no CTA id, no
  action) and the same three unknown columns as a link share, its `XmaDataclass` a Bloks layout with an `Image` and an
  `OpenUrlV2` address but no Text component with literal words, and no item or CTA rows. Where the title, body and
  button are is unread: `share template parts` (component kinds, literal Text count, Text attribute names) says on the
  next one.
- After a socket reconnect, history requests can be acknowledged and never answered; a fresh helper reads them.
  Whether a stale cursor, a closed stream or the server is the cause is open.
- Attempts to reopen media in an ordinary group returned HTTP 403 repeatedly from the saved download addresses, while
  the same week-old MP4 still opened in Facebook Messenger. A rejected download address therefore does not establish
  that the attachment has been removed.
- A direction-0 history fetch excludes its reference message. Anchoring at that expired video returned 20 text
  messages and no blob rows; anchoring at its closest newer neighbor renewed its address and downloaded the whole file.

### Measurements

- SQLite's default journal costs about 5.3 ms per statement, once most of a cold start. 0.1.203 baseline: first apply
  1561 ms, restore 2280 ms (`kept store protect`, `kept restore sealedEmpty=` in helper.log).

### Decisions

- Encrypted conversations turn on by themselves once after a new sign-in, and are never retried.
- Meta AI tagging is not built: encrypted invocation has unresolved token needs, not worth the protocol risk.
- Only a saved-session reconnect may claim a pre-account-directory database, so no account inherits another's history.
- A refused encrypted device is released and shown as removed; nothing registers a new one or deletes keys until the
  person turns encrypted conversations on again, which clears only the refused device. The pinned whatsmeow reports
  401, 403, 406 and a `device_removed` stream error only as `LoggedOut`, never as `ConnectFailure`, and deletes its own
  device row before our handler runs, so those keys are gone either way.
- New rows still seal empty optional cells, because unsealed ones would show in a copied `messages.db` which messages
  have a reply, card or preview. Whether to stop sealing them is a privacy decision that waits on what
  `kept restore sealedEmpty=` reports.

### Open questions

- Whether Facebook sends delivery watermarks on an account: `delivery receipts rows=N moved=N`, `e2ee receipt`.
- How often Facebook reports a read watermark below the helper's in a thread row as new as any it holds (marked unread
  elsewhere, or a read it lost): `read drift chat= facebook lower ms=`. An encrypted thread read while the encrypted
  connection is away sends the thread watermark alone (`mark read chat= encrypted offline thread only`); whether that
  clears the web is unseen.
- What `SendStatusV2` values mean: `send status seen value=N outgoing=`.
- Participant addressing for quotes and reactions in encrypted groups.
- Whether Facebook takes a reaction outside its six, in ordinary and encrypted threads (the app offers any emoji;
  untried live): `react refused:` in the log.
- Which form shared Facebook reels arrive in: `link card form` in app.log.
- Whether incoming encrypted shares carry thumbnails; the one web Share-button share seen had zero previews, one CTA.
  Most do not: at one launch, over four in five kept shares had none. A Facebook post (`facebook.com/share/p/`)
  came so, and Messenger still drew a card of words (author, opening line, "Facebook"); the helper makes one too, and
  the anonymous page fetch of that address found no picture. Which fields carry which words: `e2ee share ... carded=
  title= subtitle= header=` in helper.log.
- **Messages that fail as `no valid sessions` at the MAC check** (`signal error at=SessionCipher.go:319`, on a normal
  message and then on every prekey resend). libsignal through v0.2.2 checked a message's MAC against its own re-encoding
  of the fields it knew, so a message carrying one more field could never pass; v0.2.3 (upstream) checks the bytes that
  arrived (`signalmac_test.go` holds the pin). Seen from phones on the Messenger app, each time on the first message
  after that device had received one from this one; a browser sign-in new to the account was read at once. That
  Messenger's phone app is what sends the field is inferred from the timing; with v0.2.3 the same sequence from the
  account's own phone was read; another account's phone is not yet seen with it. Ruled out on the way: Facebook's copy
  of this device's keys (the device fetched its own keys as a sender would and every one matched the device file;
  Facebook answers a device asking for itself), a second copy of the device, and the sender's session (a retry receipt
  carries keys only from the second, and the resend built before it failed the same). A key this device does not hold
  fails differently (`no prekey`). Failed decrypts persist nothing and consume no prekey. The fifth failure in a 1:1
  conversation drops the session with that sender device (`e2ee session forgotten chat= held=`), as Signal's clients do,
  so the next message sent to that person opens a new one. libsignal's default logger prints to stdout: any helper using
  it needs `logger.Setup` first (`signallog.go`), or one failed decrypt ends its pipe.
- **Why some conversations' messages arrive only at a reconnect.**
  - In one day's logs, a group message reached the app about 20 minutes late, in the catch-up after `dgw: ... failed to
    read frame header: EOF` (`insertMsg=11`). Other chats' messages arrived live meanwhile.
  - The gateway dropped roughly hourly that day.
  - Upstream subscribes live to sync databases 1, 2, 95 and 104 only (`messagix/socket.go`), fetches threads only
    on the first connect, and has no periodic resync.
  - `arrival age chat= source=live|resync group= max_age_s= over60=` in helper.log (0.1.399 and later) says which chats
    and databases lag. Read it before choosing a fix (a periodic catch-up, or subscribing more databases).

## Instagram

Pinned `mautrix-meta` `pkg/instameow`: Instagram's Android protocol, not messagix, which has no Instagram endpoint map.

### Protocol facts and limits

- One connection: `igconnector` imports no `whatsmeow`, so the pinned source has no second encrypted transport.
  Encryption is unknown: every thread of one mailbox reported input mode zero, which is not a verdict.
- Sign-in is cookies (`sessionid`, `csrftoken`, `ds_user_id`, `mid`, `ig_did`). `instameow` dumps only `Configs` and
  `Timestamp`; the sequence id is separate, and cached state lives at most 24 hours.
- `ThreadInfo.ID`, `ThreadKey` and the long `ThreadID` are distinct. A direct thread's `ThreadKey` is the other
  person's messaging FBID; participants and senders carry the messaging FBID, `ViewerID` the Instagram user id. The
  viewer is not reliably among a thread's participants; the login answer carries its handle and name.
- No call creates an empty conversation. A first message goes with `recipient_igids` and no thread id, and the send
  answer names no thread. Group create names recipients by messaging FBID (`recipient_eimu_fbids`) and answers with the
  thread id; naming is a second call.
- A file carries no caption. Some accounts cannot upload video through the web API; upstream falls back to the Android
  one, not built here. Replying to a message request accepts it; the helper has no accept call.
- No realtime delta shape is verified (stage-3's observation windows were quiet): the list poll is the source, and
  deltas are counted, never applied. Nothing that arrived while the app was closed is announced (a connection treats
  all it sees as seen), and the list carries no pictures.
- Each thread carries everyone's read watermark (`slide_read_receipts`), with no delivery data and no read time.
  Typing is websockets only; incoming typing names the conversation by long `thread_id` and the sender by Instagram
  user id, while `SetTyping` takes `ThreadInfo.ID` (`docs/research/INSTAGRAM_PROTOCOL_BOUNDARY.md`).

### Measurements

- Stage 3, on a mailbox of under a hundred threads (inbox, requests and spam): every participant mapped consistently; a
  few thousand messages over about a hundred pages in five threads, reaching back years, four reaching
  `HasNextPage=false`.

### Decisions

- Background reads: 5 per connect, 30 an hour (catch-up and arrivals). These are the app's own policy, not a threshold
  Meta has confirmed safe; raising them is a decision for the maintainer, not a tuning change.
- Poll, search and resume limits (`AGENTS.md`, `InstagramPollSchedule.cs`) are the app's own policy too, set low because
  throttling risks a checkpoint; Meta publishes no safe rate.
- No archive on the PC: Instagram serves its history to exhaustion, so keeping bodies there was risk without durability.
  The server's whole history does keep them, sealed on the server, for every client to draw at once; its background
  reads come out of the hourly budget only while half of it is left for arrivals.
- Spam and requests are never marked read, so no sender learns they were seen. Requests are not read at all: paging
  them was most of the first list's cost.
- Voice recording is not offered: never sent, no approved target, and unknown capability means unavailable.
- A thread counts as inbox only when the list read it from the inbox or Instagram names `INBOX`; any other or unnamed
  folder refuses replies and read marks, so nothing answers or marks read a request by default. After a first message,
  the thread is filed as inbox only when Instagram gave a message id and the thread holds this account's own message.
  Whether a detail read names the folder of an inbox thread is unseen: if it doesn't, an older inbox thread opened
  from New chat stays unanswerable until the list reaches it.

### Open questions

- Whether Instagram takes a reaction outside its six (the app offers any emoji). Instagram has no test conversation,
  so the first one is a real reaction a person makes, not a test.
- `recipient_igids` is named for Instagram ids; this app, like upstream (which asks in a note, `pkg/msgconv/igconv/
  from-matrix.go`), fills it with the messaging FBID. The first real first-message settles it: a refused send, or a
  thread with the right person. instagram.log says `instagram first message outcome=` (sent, sent_unshown, unconfirmed,
  or refused with the helper's code); whether it reached the right person has to be checked by hand.
- Whether the watermark Instagram records for a read falls short of the thread's activity time, as Messenger's did: its
  answer to the read carries the watermark it recorded (`xig_direct_item_seen_mutation_with_slide_messaging_response`,
  read from the answer already received), logged as `instagram markread ... short_ms=N` (none seen yet).
- Whether the list carries other people's watermarks: `instagram history ... positions=N withReaders=N`,
  `instagram receipts moved=N`.
- The realtime delta shape: its counts in `instagram requests ...` against `arrivals=`.
- Reel playback: `chats.go` carries only a still and a Play mark; upstream `igconv/xma.go` has `FetchReel`/`FetchMedia`,
  so it looks possible with the target kept, an on-demand helper call, expiry handling and a native player.
- What Instagram does when a session dies is unseen; after a crash (0.1.274) a restore failed, then later succeeded.

## Hermes

Hermes Agent (Nous Research), reached by the server over its API server: plain HTTP, no helper. Each turn is a run
(`/v1/runs`). Each Hermes profile has one thread. `/personality` overlays are not modeled: the API cannot select them.
Docs: https://hermes-agent.nousresearch.com/docs/user-guide/features/api-server (and `profiles`, `sessions`,
`developer-guide/context-compression-and-caching`, `features/cron`).

### Protocol facts

From Hermes's docs and source, and seen live on a test profile (Hermes v0.23.x).

- The API server listens on 127.0.0.1:8642 by default, so a container must bind the LAN (`API_SERVER_HOST`). The
  docs enable it with `API_SERVER_ENABLED=true` and `API_SERVER_KEY`, though v0.23.1 only needs the key (below). An
  Unraid Community Applications template for Hermes carries those two as container variables, alongside
  `/opt/data/.env`.
- Profiles multiplexed on one port: `/p/<profile>/v1/...`, the default profile at `/v1/...`. Each needs its own key as
  `Authorization: Bearer`; the default profile's key is refused on a named prefix (seen: it did not leak into
  `/p/<profile>`). Clones do not inherit `API_SERVER_KEY`.
- Keys and serving (read in v0.23.1's source):
  - A named profile's key is `API_SERVER_KEY` from its own `.env` (or its secret sources), read again on every request
    (`_expected_api_key`, `gateway/platforms/api_server.py`), never the process environment: a key written there works
    at once, with no restart.
  - The default profile's key is read once when the gateway starts, from `$HERMES_HOME/.env` over the environment, so
    a new one needs a restart. Without a usable one the API server doesn't start at all, and no `/p/` route exists.
    Hermes's Docker image writes a 64-hex default key into `/opt/data/.env` at boot when neither has one.
  - A usable key has 16 characters or more and isn't a placeholder (`has_usable_secret`); a named profile's unusable
    or missing key answers the same 401 as a wrong one.
  - `API_SERVER_ENABLED` is not read by the gateway; a usable default key turns the server on.
    `API_SERVER_HOST` (default `127.0.0.1`) and `API_SERVER_PORT` (default 8642) are Hermes-wide, never per profile.
  - Every profile folder under `profiles/` is served, a key or not, including one made after start (picked up at once
    by `hermes profile create`, or within 30 s). A gateway that started with only the default profile switches to
    serving several in place once a second exists. `gateway.standalone: true` opts a profile out (404).
- `GET /v1/models` answers `{"object":"list","data":[{"id":"<profile>",...}]}`: the default profile's id is
  `hermes-agent`, so its thread is titled "Hermes". A wrong key answers 401
  `{"error":{"message":"Invalid gateway API key (API_SERVER_KEY)","type":"gateway_auth_error","code":"gateway_auth_failed"}}`;
  an unknown profile 404 `{"error":"Unknown or unconfigured profile"}` (a string, not an object).
- Continuity: `POST /v1/chat/completions` with `X-Hermes-Session-Id` takes its history from Hermes's session, so only
  the new user turn is sent. An unknown id is created on first use; the response echoes it as a header
  (`X-Hermes-Session-Id`). Seen: the second turn remembered a word from the first with only the new message sent, and
  after a switch to a fresh id the word was gone. Our ids use Hermes's own shape, `YYYYMMDD_HHMMSS_<8 hex>`. A session
  owned by another Hermes client answers 409 `permission_denied`. The `/api/sessions/{id}/chat` routes exist but their
  shapes are undocumented.
- Runs (read in v0.23.1, v0.23.2, v0.23.5 and a later `main`). Every real gateway runs session authority: each API turn,
  chat completion or run, is a durable admission in the profile's state, one FIFO per session, and a chat-completions
  session can be continued by runs.
  - `POST /v1/runs` `{input, session_id, instructions}` (input a string, or one user message whose content holds `text`
    and `image_url` parts; instructions an ephemeral system prompt; no `model`: any name but `hermes-agent` asks to switch
    models). 202 `{"run_id":"run_<32 hex>","status":"started"}`. `Idempotency-Key` (1–255 visible ASCII), per profile and
    key, kept 24 h in `runs_idempotency.db` when `/v1/capabilities` says `features.runs_idempotency.durable`: the same
    body again answers the same run with `Idempotency-Replayed: true`, another body 409 `idempotency_key_conflict`, and a
    refused admission frees the key. Refusals: 400 `invalid_params`; 503 `runtime_draining`, `storage_unavailable` or
    `chain_moved`; 409 `permission_denied`, `queue_full`, `unknown_execution` or `admission_conflict`; 429 past
    `max_concurrent_runs` (10). A session id Hermes moved (compaction into a new session) is followed to its successor.
  - `GET /v1/runs/{id}/events`: `: open`, then `id: <seq>` / `data: <json>` frames numbered from 0 with the name in the
    JSON's `event` (no `event:` line), `: keepalive` every 10 quiet seconds, `: stream closed` after the end. Resumes after
    `Last-Event-ID` (or `?last_seq=`); 1000 events kept, `replay.truncated {oldest_retained_seq}` (unnumbered) past that.
    The buffer goes 300 s after the run's creation when no reader is attached at a 60-second sweep, and when Hermes
    restarts: then 404 `run_not_found`. A slow reader is dropped. Events: `message.delta {delta}`, `tool.started {tool,
    preview}` (the label chat completions' progress carried), `tool.completed`, `approval.request` (the prompt, below),
    `approval.settled {prompt_id}`, `clarify.request` / `clarify.settled` (not answered here), `run.completed {output}`
    (the whole reply), `run.failed` (`error` is the same one-line summary as chat completions, `HTTP 400: …`, and there is
    no output; with no error it ended early, `partial`, with its output: a length limit can't be told from the iteration
    budget), `run.cancelled`, `run.interrupted` (the gateway shut down), `run.queued` (draining only). No `hermes.status`
    line on runs.
  - `GET /v1/runs/{id}`: `{status, session_id, admission_id, execution_generation, output, usage, pending_controls}`, kept
    for the session's life; `queued`, `running`, `waiting_for_approval`, `unknown`, `completed`, `failed`, `cancelled` (a
    shutdown's interruption reads as cancelled); `output` empty until the end, Hermes's failure text for a hard failure.
    After a Hermes crash a started run is `unknown` and holds every later turn in the session (they queue and never run)
    until `POST /v1/runs/{id}/resolve-unknown` with exactly `{admission_id, execution_generation}`: it reruns nothing,
    ends the turn as interrupted and adds Hermes's own "This turn did not complete…" row; repeating it is harmless. Its
    answer echoes the turn's input.
  - `POST /v1/runs/{id}/stop` (body ignored): a started run answers `{"status":"stopping"}` and reads `running` until it
    ends `cancelled`, its partial text kept in the session; a queued one is cancelled at once; one that ended answers
    its status; `unknown` 409 `unknown_execution`. A stop during an approval wait ends the run.
- Formatting (read in v0.23.2): every API-server turn carries Hermes's platform hint "assume plain text. No markdown
  formatting" (`PLATFORM_HINTS["api_server"]`, `agent/prompt_builder.py`), so models answered in plain text even
  though both apps draw Markdown. A note in a profile's SOUL.md only contradicts it. The server sends a fixed `system`
  message with each turn naming what the apps render; Hermes layers request system messages over its prompt for that
  call only (not saved to the session, not cached). A profile can also drop the hint with
  `platform_hints: {api_server: {replace: <text>}}` in its `config.yaml` (`append` adds to it instead). The replaced
  hint also held the `MEDIA:` file guidance, so a replacement should keep it.
- Compaction is in place by default (`compression.in_place: true`, at 50% of context): the session id does not change,
  and there is no idle or daily reset, so a fixed id per thread keeps working. Our own scrollback is the server's.
  The docs' sessions page says instead that a compaction continues in a new session (that is `in_place: false`), so a
  reply echoed under another id moves the thread to it (`hermes session_moved`); not yet seen live.
- A reply ending `finish_reason: "length"` hit the model's output limit: kept, with a note that it was cut off.
- Chat-completions streaming is SSE: `data:` chunks with `choices[0].delta.content`, `delta.reasoning_content`
  (ignored), a finish chunk with `finish_reason` and `usage`, then `data: [DONE]`; `: keepalive` after 10 quiet seconds.
  Replies start with blank lines (trimmed here). Tool progress is a named event: `event: hermes.tool.progress` with
  `{"tool":"terminal","emoji":"…","label":"date -u","toolCallId":"…","status":"running"}`, then the same call with
  `"status":"completed"` and no label. Shown as the typing line ("Using terminal: date -u"), cleared on completion.
  A refused admission arrives inside the stream as a last chunk with `finish_reason:"error"` and
  `error.message:"admission_conflict"`.
- Pictures: `image_url` parts, `data:` URLs accepted (a 1x1 PNG went through live). Files and non-image data URLs are
  refused with 400 `unsupported_content_type` (read in a later `main`'s `gateway/platforms/api_server.py`), and
  nothing in the API server receives a file, so every other file goes by link (below).
- Concurrency: one turn a session at a time (turn leases; followers queue); 429 past `max_concurrent_runs` (10).
- No way in from Hermes (read in a later Hermes `main` and its docs): the API server is stateless
  request/response (`send()` a stub, `supports_async_delivery = False`), so cron "cannot receive a delivery" into an API
  session and jobs made from one fall back to a home channel; a finished background job starts a new turn only in
  Hermes's CLI, TUI, desktop and messaging gateway, never over the API; the webhook adapter is inbound only;
  `send_message` is not an agent-callable tool. The ways out are a cron job's `deliver=`, `hermes send --to <target>`
  and no-agent cron scripts. So repeats are fired by our server (`ServerRepeats`), and Hermes posts to us through
  reports (below).
- Child processes lose secrets (docs, v0.23.x): terminal commands, `execute_code` and no-agent cron scripts get a
  variable only through `terminal.env_passthrough` (a list of names in the profile's `config.yaml`) or a loaded skill's
  `required_environment_variables` (a list of `{name, prompt, help, required_for}` in SKILL.md's frontmatter).
- A platform plugin's password never reaches commands (read in v0.23.1's source, after a profile's `ml-report` said
  `MESSAGELINK_CODE` isn't set even after a container restart). Hermes scans each profile's `plugins/*/plugin.yaml`; a
  `kind: platform` entry with `password: true`, or a name ending `_TOKEN`, `_KEY`, `_SECRET`, `_PASSWORD` or `_JSON`,
  becomes a platform secret for that profile (`_home_adapter_secret_env`, `tools/environments/local_env_policy.py`).
  `env_passthrough` and skill registration both drop such a name (`get_all_passthrough`, `is_env_passthrough`). Our
  plugin declares `MESSAGELINK_CODE` that way, so commands get the same code as `MESSAGE_LINK_REPORTS` instead, and
  Hermes logs a refusal for `MESSAGELINK_CODE` left in `env_passthrough`.
- Under multiplexing a profile's `.env` never enters the process environment: each turn binds that profile's secrets
  (`_profile_runtime_scope`, `gateway/run.py`), and a command gets the declared names from them
  (`scoped_passthrough_additions`), so a changed value arrives on the next message. The name list itself is read once
  per profile and process (`_load_config_passthrough`, `tools/env_passthrough.py`), and nothing clears it: not
  `/reload` (CLI-only, `.env` only), `/reload-skills`, or restarting one profile served by the multiplexer (same
  process). A new `env_passthrough` name needs a gateway restart. A skill's `required_environment_variables` registers
  its name at once, but only after the agent loads the skill, and a new session clears it.
- Restarting: `hermes -p default gateway restart --all --detach` restarts the host gateway that serves every profile.
  In Docker, s6-overlay is PID 1 and the CLI hands the restart to `s6-svc`, so the container stays up, and
  `docker exec` as root drops to the `hermes` user. Without `--yes`, Hermes refuses while a session has live work
  (exit 1, naming it). Without `--detach` and no service manager, it would run the new gateway in the caller's process.
- Approvals (read in v0.22.7's source and v0.23.1's `api_server_openai_routes.py`): a streaming chat completion sends a
  held command as `event: approval.request` with `run_id` (the completion's id), `request_id`, `command` and
  `description` (Hermes redacts secrets in both first), `pattern_key(s)`, `timeout_s` (left out under session authority
  for an API turn, so its wait is then unknown), `choices` (`once`, `session`, `always`, `deny`; only `once`, `deny`
  when `smart_denied`), and `execution_generation` under session authority. Answered at `POST
  /v1/runs/{run_id}/approval` with the turn's key: `{"request_id", "choice"}`, plus `execution_generation` when the
  request had one (session authority refuses any other set of fields). 200 is `{"resolved": n}` without session
  authority, `{"status": "resolved" | "already_resolved"}` with it; 409 (`approval_not_pending`, `approval_not_active`,
  `stale_generation`) when it no longer waits. Hermes waits `approvals.timeout` (300 s by default) with the stream open,
  then refuses the command (silence is not consent), so a client that drops the event sees the command refused. The docs
  (api-server, security pages) name only the endpoint and the MCP consent event. Answering it was not checked live with
  v0.23.x.
- Python: Hermes's Docker image (v0.23.1) has `python3` 3.14.9 on the PATH, which `ml-report` needs.
- A session the provider refuses stays refused (seen live with a hosted model provider, then read in v0.23.2's source).
  Mid-turn, the provider answered HTTP 400 `{"detail":"Bad Request"}`. The last request it took already held a
  web_search result; the refused one added only a web_extract call and its result of about 10,000 characters. Request
  dumps and `state.db` were measured for shape only. Every call had its output, ids were 37–54 characters (that
  provider refuses over 64), the input was 67 KB and about 26K tokens, and the result had no `<|…|>` tokens and no
  invalid or unusual Unicode. So no known shape limit explains it; the provider likely refused that page's content or
  URL. Hermes classifies an opaque 400 as `format_error`, so no repair runs (`agent/error_classifier.py`,
  `_classify_400`). It keeps the failed turn's tool rows, saves its own failure text as assistant rows and replays them,
  and every later turn got the same 400 within a second. A new session on the same profile worked. The API server has no
  undo or compress (slash commands reach the model as text), `/api/sessions` can't cut messages, and a fork copies them.
  The host's `hermes chat --resume <id>` with `/undo` is the only repair. A request Hermes's provider refuses as 4xx
  leaves a dump with the full body at `<profile home>/sessions/request_dump_<session>_*.json`.
- How a failed turn ends on the stream (v0.23.2, `api_server_openai_routes.py`): HTTP 200, then a `hermes.status`
  event whose `text` starts with ❌ (the terminal failure line), then Hermes's failure text as one content chunk once
  the turn has ended (only when nothing streamed before), then `finish_reason:"error"` with
  `error:{message:<summary>, type:"agent_error"}` and `hermes:{completed:false, failed:true, error, error_code:"agent_error"}`.
  The summary starts `HTTP <status>: ` when the provider gave one. Nothing says whether the session can go on; the
  failure's class and retryability stay inside Hermes.

### How Message Link uses it

- Keys and threads are sealed on the server (`<data root>\Hermes`). Profiles are checked at `/v1/models` when set, then
  every 15 minutes while they answer and at 1, 2, 5, 10, 30 minutes while they don't; a refused key or missing profile
  is not asked again until its settings change. Unreachable, a refused key or a cut-off reply is a plain line in the
  thread; a refused turn is never resent.
- Set up on the server's page (protocol 28 and later manage accounts there), on Windows and Linux servers alike, with
  **Add an assistant** (below) or manually under **Change assistants**, with **Connect Hermes** (`/hermes/connect`)
  walking through both. The Store listing and the website leave Hermes to the guide. Only a development build's
  in-process host takes it from Settings. The apps show Hermes only once a profile exists.
- Reports: `POST /v1/reports` on the server's network door, `Authorization: Bearer mlr1_<43 base64url>`,
  `text/plain; charset=utf-8` or JSON `{"text", "id"}`, optional `Idempotency-Key`; 202 delivered, 200 duplicate (same
  key and text within 24 hours), 409 key reused, 400, 413 (over 16 KiB), 415, 429 with `Retry-After` (6 a minute, 30
  an hour, 200 a day per profile), 503; every failure of address or token is a 404 with no body.
  `GET /v1/reports/check` answers 204 or 404. Home network only, except a token set up in one command through the
  tailnet door: it is tied to that tailnet device and taken from it alone, through the door (another device or the
  home network: 404, `reason=device`). A peer behind Docker's published port shows as the bridge gateway and is
  refused, so Hermes reaches the server on a shared Docker network (for example, a network both containers join,
  with the server at `messages-server:8787`). The Windows server listens on its PC only, so a Hermes on another
  computer comes through its tailnet door, and the server reaches that Hermes through the door's dial door.
  Turned on per profile on the server's page, which shows the connection code once: `mlrc1.` and base64url JSON
  `{v:1, url, sha256, token}`; clients pin `sha256` (the certificate's SHA-256) before sending a byte. A report is an
  ordinary unread, notified incoming message, never starts a turn, and goes with the person's next message in a fixed
  wrapper (at most 5, 4 KB) until a turn Hermes took carried it. Seen live on a test profile: Hermes answered about a
  report carried that way.
- Files from Hermes: `POST /v1/reports/files` behind the same place and token rules, `multipart/form-data` with a
  `Content-Length` (411 without): an optional `caption` part (a report's text rules), then one `file` part named by
  `filename*` (or `filename`; the last path part kept, cleaned, 200 characters at most) and typed by its
  `Content-Type`. A file is 1 byte to 100 MB (413 `file_too_large`, from the length alone when it says so; 400
  `empty_file`, `invalid_file`). It is one report against the limits, and so is one refused for want of space: 507
  `space_full` when the 2 GB kept for every Hermes file (both ways) can't hold it, with a note in the thread naming it;
  nothing old is removed. The file is read into memory (one at a time), never onto the disk in the clear, and kept
  sealed in `<data root>\Hermes\media` with an index beside it (`files.protected`); the message names it by id. The
  next turn's wrapper gives each file's name and size, never its bytes. `ml-report --file <path> ["caption"]` sends
  one; the plugin's adapter implements Hermes's `send_document`, `send_image_file`, `send_video` and `send_voice` (read
  in v0.23.1: `send_message`'s `_send_live_adapter_media` and cron's `_send_media_via_adapter` call them by extension,
  and a result with `raw_response["ambiguous"]` is taken as sent and never resent) and its out-of-process
  `send(..., media_files=...)`. The server page lists every Hermes file with Download (`application/octet-stream`,
  attachment, a `sandbox` CSP) and Delete: the message stays, its attachment becomes `type "file"` with
  `availability "deleted"` and no id, which an older client draws as a file card it can't open (no protocol change).
  The limit is saved with Hermes's settings.
- Files to Hermes: every file goes as a link, text files too; nothing is pasted into the turn. The composer takes any
  file up to 100 MB but a voice message (refused: Android loses a refused recording). A picture Hermes takes (JPEG,
  PNG, GIF, WebP, 20 MB at most) goes as an `image_url` part; any other file needs reports on (refused in the composer
  otherwise), is kept like a file from Hermes, and the turn carries, after the person's words, a fixed lead and one
  JSON line of `name`, `type`, `bytes` and `command` (`ml-report --get <id>`: an option, which an older ml-report
  refuses with exit 2 rather than posting `get <id>` as a report), rebuilt from the saved message for a retry in a new
  session. `GET /v1/reports/files/<32 hex>` behind the same place and token rules answers it
  (`application/octet-stream`, `Content-Length`, the name in `Content-Disposition`) to that profile's own token, and
  only for a file sent to that profile; anything else is the bare 404. One file's bytes in memory at a time, uploads
  included (503 `busy`). Either way a file moves at least 16 KB a second over each 10 seconds, and whole within 10
  minutes, or the server stops and frees the place: an upload is answered 400 `too_slow`, a download's connection is
  closed. Kestrel's own minimum rate averages over the whole transfer, so a fast start could pay for a long trickle.
  `ml-report --get` saves into `$HERMES_HOME/downloads/message-link` (temporary file, renamed
  once whole, never over another) and prints the path; `SKILL.md` tells Hermes to run the command before answering
  about the file. A conversation restarted in a new session hands over words only: earlier files aren't named again (a
  handoff item is cut at 1 KB, which could cut a command short); the person sends a file again to ask about it there.
- Setup in one command: the page's **Set up…** shows a command carrying a setup code (`mls1_` and 43 base64url; works
  once, 10 minutes, one profile; the server keeps its hash, in memory until used, then on the token's row). It fetches
  `GET /v1/reports/setup/install.sh` (or `install.py` on a Windows server; public source, served anywhere the door
  answers) with curl pinned to the key's SPKI hash and checks the SHA-256 the command names before running it. Inside
  Hermes the installer calls `GET /v1/reports/setup/probe` (204, never uses the code; 10 a minute, 30 a code) and
  `POST /v1/reports/setup/redeem` with `{"token_sha256","address"}` (200 `{"status":"on"}`, the same hash again 200,
  another 409 `already_used`), both from the home network or through the tailnet door, with bare 404s. The token is
  made in the profile; only its hash travels. The code goes in `.env` under two names: `MESSAGELINK_CODE` for the
  plugin and `MESSAGE_LINK_REPORTS` for commands (above), then the installer restarts Hermes.
- What Hermes runs on: both servers' forms ask, Windows (PowerShell, `install.py`) or Linux, macOS or WSL (sh,
  `install.sh`). Measured on a Windows 11 PC with Docker Desktop (engine 29.9.3) and WSL 2 in its default NAT mode: a
  Docker Desktop container reaches a listener on the PC's `127.0.0.1` at `host.docker.internal` and arrives from
  `127.0.0.1`, so the Windows server counts it as home; the container's own `127.0.0.1` is refused. From a WSL distro
  in NAT mode neither the PC's `127.0.0.1` nor `host.docker.internal` answers, so the sh command for This PC can't
  even download its installer there. WSL needs mirrored networking (not tried): the project doesn't use
  `netsh portproxy`, and the Windows server never listens beyond `127.0.0.1`. A Docker Desktop container sees WSL's
  kernel (`microsoft` in `osrelease`) and has `/.dockerenv`; `wslinfo --networking-mode` in a distro prints `nat`.
- Adding an assistant in one command: **Add an assistant** on the page issues a setup code for a profile not set up
  yet, and the same installer runs with `--add`. Where Hermes runs, it reads the profile's key (for the default
  profile, the environment's when `.env` has none) and keeps it when Hermes can use it, so the profile's other clients
  keep working. Otherwise it writes a new 64-hex key to the profile's `.env`. It checks the key at Hermes's API server
  on that computer; the default profile's new key restarts Hermes first. It never creates a profile: a missing one
  stops with the profiles there are and `hermes profile create`. The redemption also carries `api_key`, `hermes` (up to
  four `host:port`, from install.sh: Hermes's container name on a network shared with Message Link's) and `peer_port`
  (the port Docker publishes, or Hermes's own when installed directly, tried at the address the request came from).
  The server tries the key at the saved address. While any assistant uses that address, nothing else is tried, because
  a slow Hermes must not move every assistant, and their keys, to whatever answers elsewhere; moving Hermes is
  **Change assistants**. With none yet, the other addresses follow, 5 s each, and the first that takes the key is
  kept. Any answer at the saved address settles it, an error too. A code is spent after 10 uses that added nothing.
  Failures are 422 with `tried`, and nothing changes; the code waits:
  - `hermes_key_rejected`: the key was refused.
  - `hermes_no_profile`: Hermes doesn't serve the profile.
  - `hermes_error`: Hermes answered with an error.
  - `hermes_saved_unreachable`: nothing answered at the address the other assistants use.
  - `hermes_unreachable`: nothing answered anywhere.

  Otherwise the profile is added and its reports turned on, as in the reports setup; 200 carries `hermes`, the
  address used. The profile is saved under the settings' lock, built on the settings as they are then, and the code
  then stays until reports are on, past its 10 minutes.
- Approvals (protocol 32): a held command is a message of type `approval` in the thread, unread and notified, with the
  command, Hermes's reason, its deadline and its state. Any device answers it with `accounts.hermes.answerApproval`:
  `once` or `deny`, never `session` or `always`. What it takes to answer is saved with it, so one still pending stays
  answerable across a server restart; it closes when its run ends, when Hermes says `approval.settled` or no longer
  lists it in `pending_controls`, and at load when its run has settled. An answer whose outcome is unknown is never
  resent by itself; the card stays answerable while Hermes waits.
- A session Hermes can't continue. People never manage Hermes sessions, so the server does. A turn ending in error
  with a provider status of 400, 413 or 422 moves the thread to a new session with a "Conversation restarted" line.
  The next turn carries a handoff: up to 12 recent messages (the person's, Hermes's and reports Hermes saw; 1 KB each,
  4 KB in all), in a fixed wrapper ahead of any reports, and never reaches back past New conversation. The turn is sent
  once more in the new session only when it certainly ran no tool. The stream must show no tool progress and no
  approval. Hermes's own record must show no tool call after the turn's prompt:
  `GET /p/<profile>/api/sessions/<id>/messages?order=latest`, rows with `id`, `role`, `tool_calls` and
  `tool_call_id`; Hermes saves a tool call's row before running it. That check is needed because a Hermes can turn tool
  progress off (`platforms.api_server.tool_progress_events: false`), and `/v1/capabilities` still says it's on. Without
  a certain no, the thread asks the person to send the message again. A retry refused the same way is marked not sent;
  one that ran a tool stays sent and asks. Either way the thread leaves that session too. Nothing moves when the
  settings changed or the thread left the session (New conversation) while the turn ran. Runs carry no failure text in
  their events, so none shows. 401, 403, 429 and 5xx leave the session as it is.
- Replies that outlive a restart: every turn, repeats included, is a run. The run's id, its events' cursor and the
  reply's id are saved with the person's message before anything else, and a server start follows each run still open,
  sending nothing. A cut connection resumes from the cursor; once Hermes no longer keeps the events the run's status is
  asked at 1, 2, 5, 10 and 30 s, then each minute, for up to a day, and its whole `output` replaces what showed.
  Followed again after a restart, the reply stops filling in and the typing line says Hermes is working until the end.
  A run left `unknown` is resolved by itself ("Hermes restarted before it finished this reply."). One Hermes no longer
  has, or past a day: "Message Link couldn't get Hermes's answer.", the message uncertain. A start whose answer was
  lost is asked once more with the same idempotency key, only when Hermes keeps keys durably; otherwise, and when the
  server stopped before Hermes answered, the message is uncertain. Ends that aren't whole: "Hermes stopped before
  finishing its reply." (`partial`), "Hermes stopped this reply." (cancelled in Hermes), "Hermes couldn't finish its
  reply." (failed). Seen live on a test profile: a reply whose server restarted mid-stream arrived whole with nothing
  sent again.
- Stop: on the server's Hermes page only, not the apps or mlink. While a run is open the assistant's box says
  **Working on a reply** with **Stop**, which posts the run shown (a stale page stops nothing) to
  `POST /v1/runs/{id}/stop`; **Stopping…** until Hermes ends it, then "You stopped this reply." Seen live.
- Privacy: Hermes only ever gets what is typed or sent in its own thread; it is never a forward target or part of a
  merge, and it has no way to send through the other services. Hermes is not a gateway to the other accounts, for
  privacy.
- Repeats: Hermes threads only, in the server's local time zone, wall-clock across daylight saving. After downtime the
  latest missed time is sent if under 15 minutes late, otherwise skipped; never a backlog. Built beside the one-shot
  schedule, not in it: that engine retires an id once sent, holds a missed message for the person and records uncertain
  sends for every client, all right for a contact and wrong for a repeat to an agent.
- Live checks: `tests/MessageLink.ContractTests -- --hermes-live` with `MESSAGES_HERMES_LIVE_ADDRESS`,
  `MESSAGES_HERMES_LIVE_PROFILE` and `MESSAGES_HERMES_LIVE_KEY_FILE`, against a throwaway test profile only, never a
  profile in real use.
