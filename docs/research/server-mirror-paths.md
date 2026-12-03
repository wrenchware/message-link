# How each service's changes reach the server's copy

For each service, every way a conversation changes: what reaches the server (an event, a poll, or nothing), and how long
until its copy (`ConversationHistory`, `history.db`) has it. Read from the code at protocol 25 and updated for the list
rule below. "Gap" means nothing announces it and only a later read of the conversation finds it. The mirror check
(`history mirror` lines) is that later read for the most recently active conversations.

## What the server does with each event

- **A message changed, with ids:** reads those messages (at most 64) into the copy. A message it could not read makes
  the conversation suspect, and its newest page is read again. With no ids, or in a conversation it does not hold yet,
  the conversation is read.
- **A message deleted:** its row is marked removed.
- **A conversation changed:** its list row is read, and the conversation is read again if the row moved past the newest
  held message, once per move. Instagram's are left alone: its arrivals come as their own events.
- **A conversation deleted:** forgotten, and its list row leaves the feed.
- **A disconnect:** everything in its scope becomes suspect. **A connect or resync:** the 100 most recently active
  conversations are read again, the rest when opened.
- **The walk** (20 s after start, then every 30 minutes): fills conversations not held, reads again those whose row
  moved, writes every list row and runs the mirror check.
- **Sends through the server:** a text or reply to Instagram is read back after 1.5 s. Reactions and edits are read
  back at 1.5 s and 6 s, and a delete for this account removes at once. Files, first messages and scheduled sends are
  read back too.

Which feeds run: the Windows server runs all four. The Linux server runs Messenger and Instagram, plus Google Messages
with `MESSAGES_GOOGLE` and Google Voice when its Chrome runs it.

## Google Messages

Each message update reaches the server from the phone as an event with its id. Edits and deleting for everyone do not
exist on the service.

| Change | What reaches the server | Gap |
|---|---|---|
| Arrives, sent here (text, reply, file, scheduled), sent elsewhere | The phone's echo: a message event with its id | no |
| First message | Conversation event at the start, then the echo | no |
| Reaction, delivered, read by them | Message event (the status changes) | no |
| Deleted for this account | Status `*_DELETED`: message event, shown as deleted | no |
| Deleted on the phone (`MESSAGE_DELETED`) | Message event that the app does not read as a deletion | unconfirmed: upstream removes it, but ignores it during a resync |
| Read by me, created, renamed, archived | Conversation event | no |
| Deleted | Conversation deleted | no |
| Spam, blocked | Conversation event: the row moves to spam | no |
| Reconnect | Connect, disconnect and resync events | no |
| Unpaired | Copies kept (only Google's local reset forgets them) | yes, held only |

## Messenger

The helper's store announces messages, receipts and deletions with ids, and conversation changes with their ids.

| Change | What reaches the server | Gap |
|---|---|---|
| Arrives, sent here (text, reply, file, scheduled), sent elsewhere, edited, reacted to | Message event with ids | no |
| Unsent or deleted anywhere | Message deleted | no; an encrypted unsend leaves the list's old snippet |
| Encrypted reaction | Message event; the list's line and time do not move | no: the list row is built from the copy |
| Receipts | Message event, receipt only | no |
| Read elsewhere, created, renamed, archived | Conversation event | no |
| Deleted | Conversation deleted | no |
| Spam | Only a folder field | unverified |
| Reconnect | Connect, plus a conversation event naming every conversation (64 read at once; 100 caught up) | partial: the rest wait for an open, the walk or the mirror check |
| A row the router cannot read (`GetChatAsync` throws) | The walk's check failed (`history work failed work=Check error=BackendException`) | no: the walk reads the conversation from the row it already holds |

## Google Voice

There is no push. Voice's realtime channel only prompts a relist of the main list, at most every 10 s and anyway every
15 minutes. The relist compares each thread's newest time and read flag, and names every message newer than the last
seen.

| Change | What reaches the server | Gap |
|---|---|---|
| Arrives (text, call, voicemail), sent here or elsewhere | Message event with the new ids after the relist, 10 s or more | no |
| A message deleted elsewhere | Nothing: only the newest time falls | yes: the mirror check |
| A voicemail transcript added later | Nothing (same id, same time) | yes: the mirror check |
| Read here or elsewhere | Conversation event | no |
| Archived or marked spam, here or elsewhere | Nothing from the relist (main list only); the list read takes the archive and spam folders' first pages | within those first pages no; past them, the row leaves the list (below) |
| Deleted here | Conversation deleted | no |
| Deleted elsewhere | Nothing | the row leaves the list when it is among the walk's newest ~200 threads (below) |
| Edits, reactions, receipts | The service has none | n/a |

## Instagram

Only polling. The newest page of the inbox is read every 20 s, with a full sweep every 10 minutes, slower while nobody
is looking. The helper's realtime deltas are counted, never applied. An arrival is only the newest message of a thread,
and only when it is incoming, unread and shown. Anything else that moved the thread is a conversation event, which the
server leaves alone for Instagram. Every background read comes out of the hourly budget (`InstagramReadBudget`).

| Change | What reaches the server | Gap |
|---|---|---|
| One message arrives | Message event with its id | no |
| Several arrive between two polls | Only the newest is named | no: an event never calls an Instagram copy whole, and the conversation is read again within the budget |
| Text or reply sent here | Read back after 1.5 s | no |
| File, first message or scheduled send from here | Read back like a text | no |
| Sent elsewhere | Nothing (not an arrival) | yes: the walk if the row moves, or the mirror check |
| Edited or reacted to here | Read back at 1.5 s and 6 s | no |
| Edited or reacted to elsewhere | Nothing | yes: the mirror check, within budget |
| Unsent here | Message deleted | no |
| Unsent elsewhere | Nothing; a page read that spans it shows it went | yes: the mirror check |
| Read by them | Message event, receipt only | no |
| Read by me, renamed, archived | Conversation event, left alone | list only |
| Created elsewhere | The walk fills it | delayed up to 30 minutes |
| Deleted elsewhere | Nothing; the helper's 10-minute sweep drops it from its own list | the row leaves the list (below) |
| Reconnect | Connect and disconnect; the catch-up waits on the budget | partial |

## Rows that leave the list without an event

A rule that removed a row only when one read reached the end of every service's list at once never fired on a real
server: Google Voice's list did not end within the routine read (`listed=666 pages=10 whole=0`) or the daily deep read
(`listed=4466 pages=200 whole=0`). Where it could have fired, Messenger's list stops at its newest 200 and Google
Messages' spam at its newest 100, so rows past them that still existed would have left.

Voice's main list (per number) and Instagram's inbox and spam (per account), each read newest first, are complete down
to the oldest row a read returned of them: a held row newer than that which the read did not return, missed again by a
read 20 minutes or more later, leaves the list. Its messages stay in `history.db`; a later read that lists it writes
the row again. Messenger and Google Messages send their own deletion events, and absence from their capped lists
proves nothing, so no absence rule applies to them. Still open: a Voice conversation deleted elsewhere that is older
than the walk's newest ~200 threads; one whose newest message was deleted elsewhere can leave and come back with the
next daily deep read.

From the code, not re-observed: Google Messages' spam and blocked conversations arrive as a change to spam, not as a
deletion; only `DELETED` is a deletion. Voice's list read takes the first page of its archive and spam folders as well
as the main list.

## Other edge cases

- A copy emptied by removals (every held message removed while older ones exist) would answer an empty newest page
  that says there is more. The server reads such a conversation again from its newest.
- Google's `MESSAGE_DELETED`: one deletion on the phone, read in Messages for Web, would settle whether it should hide
  the message.
