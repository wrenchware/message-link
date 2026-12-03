# Google Messages per-message encryption mark

Evidence from 0.1.314–0.1.315. The summary is in `docs/PROVIDERS.md`.

## Why the lock was usually missing

The phone says end-to-end encrypted on nearly every RCS thread (long-press a message), and Messages for Web draws a
lock beside each sent message's receipts. Message Link knew encryption only from switch lines, which are rarely loaded.
The conversation's undeclared field 39 is not the general answer: it is non-zero on a minority of RCS conversations
(7 bytes in 1:1 chats, 18 bytes in groups) and `{1=0;2=0}` on the rest, most of which the phone calls encrypted.

## How it was found

A temporary diagnostic logged each message's undeclared fields and status codes per conversation.
`undeclared_fields.go` in the helper keeps the field summary for the next unnamed field.

## The finding

Google marks each message that went end-to-end encrypted: its status carries `thirdCode=1` and an undeclared field 8
of 1 or 2 (probably the two protocols; the chat holding both has a different field 39). In one session it was on every
RCS message in two encrypted 1:1 chats, on a single message in a group that switched to encryption, and on no SMS or MMS
message. No RCS message was found that the phone or Messages for Web called unencrypted.
