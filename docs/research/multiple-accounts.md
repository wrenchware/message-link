# Several accounts of one service

A server can sign in to more than one Google Messages, Messenger or Instagram account. This note records what the
pinned libraries allow, how the server keeps added accounts apart, and why some requests are refused.

## Words used here

- The original account of a service is the one the server had before accounts could be added. It keeps its original
  folders, and its conversation IDs are unchanged.
- A slot is where an added account lives on the server. Each slot has a random 32-character key, its own folder
  `ProviderAccounts\<key>` under the data root, and IDs that carry the key (`messenger:account:<key>:...`). A slot is
  never reused, even after its account is removed, so a draft, scheduled send or cached conversation that names a
  removed slot stays unavailable (`ProviderAccounts.cs`, `ProviderAccountSlot.cs`).
- An account's retention anchor is the newest backup that holds that account's complete Messenger history. Backup
  cleanup never deletes it (`ServerBackupManifest.KeptAfter` in `ServerBackupArchive.cs`).

## What the pinned libraries allow

Read from the pinned sources, without connecting to any service.

- Google Messages: mautrix-gmessages `186284eea622` builds an independent `libgm` client, with its own `AuthData`, for
  each account. The saved `mobile.sourceID` says which account a pairing belongs to, and a slot cannot be safely tied
  to an account without it. Google allows one web pairing and two tablet pairings per phone, and the helper pairs as a
  tablet. Slots do not raise that limit, and they are no reason to pair the same phone twice.
- Messenger: mautrix-meta `4b3889e607c0` builds a separate `messagix` client for each account. The helper's kept
  history and encrypted-device store are keyed by the signed-in Facebook user. On Linux, each slot also gets its own
  private root (`MESSAGES_HELPER_PRIVATE_ROOT` with `slots/<key>` added), not only its own data root. An account's
  encryption identity must never be copied into a second running helper.
- Instagram: the same mautrix-meta pin uses `instameow`, separately from Messenger. The helper's saved account key
  comes from the Instagram user, not the Facebook user. An account whose identity is unknown or conflicts with another
  account's is unavailable. The per-account read budgets and checkpoint holds apply to an added account as they do to
  the original, so a second account adds no live reads beyond them.

Nothing in these libraries limits a process to one account, but a second live account has not been tested. No second
account was linked, no saved device was run twice, and no sign-in window or inbox was opened during this work, so
native Windows sign-in for an added account is untested too.

## Protocol 30

Older clients treat every Google Messages or Messenger ID as belonging to the one account of its service. Hiding added
accounts from those clients would leave shared drafts, history, events and sends inconsistent, so the server requires
protocol 30 once an added account has a saved session. Until then, older clients keep working with the existing IDs
and sessions. Once an added account has been published, the server keeps requiring protocol 30, even after the account
is removed, because rows kept on clients may still name it. Update every device before adding an account.

Clients do not see an added account's first sign-in while it is in progress. Canceling it before a session is saved
removes it. Once the service accepts the session, the server publishes the account even if the browser disconnects
before the sign-in's final answer.

## Backups

The account move between a PC and a server (protocol 16) has no record of slots. It is unavailable while added accounts
exist, rather than moving only the original accounts.

Backup version 2 holds each account's binding (the identity its slot belongs to) and its kept history. It never holds
sessions, browser profiles or encrypted-device stores. After a restore, each account must sign in again as the same
identity before its kept Messenger pages are imported. A backup whose Messenger export is missing or partial is still
kept and can be restored. It never replaces any account's retention anchor, and it does not advance the time of the
last successful backup. While backups keep coming out partial, cleanup keeps the newest complete backup and every
account's retention anchor, as well as the usual few recent copies. Version 1 backups remain readable, and a fixed
version 1 archive in the tests checks that.

## Signing in on a Windows server

On a Windows server, accounts are managed on the server page, and the sign-in itself may open a native window on the
same PC. The page's permission must outlast the one-time ticket that starts that window, and the sign-in must finish
in exactly the service and slot the page chose. The handoff does not go through the app's Settings or open its inbox.

## Google pairings without a source ID

The QR pairing test fixture (`helpers/GoogleMessages/helper/qr_pairing_test.go`) allows a mobile device without a
`sourceID`; no real session was inspected. An original pairing like that keeps working. Adding another Google Messages
account stays unavailable in that case, because the server cannot rule out that it is the same account, and pairing by
QR code again is not offered as a fix. Google confirms the account only after the phone accepts the pairing, so a
refused duplicate may leave an unused device listed on the phone. Message Link does not remove it.

## Abandoned sign-ins

When a sign-in is abandoned, its registration is removed but its slot folder stays. A failed helper may already have
created an encrypted-device store there, and an automatic cleanup must never delete that identity. Folders with no
registration are never routed to and never go into backups.
