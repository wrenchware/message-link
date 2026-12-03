# Messenger read receipts

The ordinary connection's `ThreadMarkReadTask` must address encrypted hybrid threads using their Facebook thread key in sync group 95. Ordinary threads use group 1. The same distinction exists in `deletechat.go` and upstream encrypted-thread deletion. Group 1 returned an apparently successful task response for the encrypted test conversation without advancing the recipient's Seen position.

## Evidence

One account was signed in on a phone and in Message Link, a second account in a browser, and the checks ran in a direct test conversation between them. Each row says whether the second account saw its Seen marker advance:

| Check | Recipient result |
| --- | --- |
| Phone reads while Message Link is covered by Settings | Seen advances |
| Phone reads while the existing encrypted device is connected through a passive observer | Seen advances |
| Single encrypted receipt to the peer's bare address | No advance despite error-free receipt acknowledgement |
| Single encrypted receipt to the original sending device | No advance despite error-free acknowledgement |
| Thread read, current viewing time, sync group 1 | No advance despite successful task response |
| Same thread read, sync group 95 | Seen advances |
| Complete app helper read path: encrypted batch, message-time watermark, sync group 95 | Seen advances |

The final check included 39 encrypted IDs spanning archived history. Batch size, primary ID ordering and timestamp precision therefore do not explain this failure by themselves. The phone's forwarded read receipts use seconds, type `read`, one message ID and no children. Forwarded receipts do not establish the exact original outgoing phone frame, so encrypted wire formatting is not changed on that observation alone.

Sends keep `SendFBMessage`'s server timestamp, as upstream does: with the computer's clock, Facebook's read watermark could fall before the message it covered.

## Diagnostics

Both are modes of `helpers/Messenger/MessageLink.Messenger.Diagnostics` (`docs/development.md`).

`--observe-receipts <helper> [seconds]` reuses the app's existing device with Message Link closed. It refuses device registration, device recovery and user actions, omits presence, does not write the saved session, and reports only hashes, counts and protocol fields. Normal protocol acknowledgements and message archival remain enabled.

`--test-receipt <helper> <exact test conversation name> single|device|batch|thread|app` is an explicitly opted-in action mode, for a conversation set aside for tests, never one with a real contact. It requires one exact matching encrypted DM, snapshots existing messages, waits for a fresh incoming message, and attempts the selected read once. `thread` uses current viewing time; `app` invokes the actual helper mark-read entry point. It never retries an uncertain attempt and blocks all other user actions and device registration. No names, bodies, credentials, session contents or raw protocol nodes are printed.

These checks used a direct conversation. Read receipts to the members of an encrypted group are a separate limitation that they do not cover.
