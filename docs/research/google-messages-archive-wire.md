# Google Messages archive/unarchive wire shape

## Finding

The public Google Messages Web bundle at application version 20260915 builds archive and unarchive through the conversation-update RPC with outer action values 4 and 3 respectively. Its request includes:

- field 2: action;
- field 3: conversation ID;
- field 6: structured conversation identity.

The identity contains the conversation ID in field 1, an optional nested stable RCS group ID in field 2, and an optional direct participant number in field 3. Archive and unarchive use the same identity builder, so transport changes identity detail rather than the action itself.

The pinned `mautrix-gmessages v0.2608.0` generated schema does not name action values 3 or 4. It also describes request field 6 as delete data and exposes an older nested conversation-status update. A helper that sent that nested status got a successful RPC response but unchanged inbox/archive counts on every authoritative refresh.

## Evidence boundary

Protocol evidence came only from the publicly served Google Messages Web application and public `mautrix-gmessages` source history. The account log used to diagnose the failure contained fixed operation names, counts and outcomes only; no message bodies, contacts, numbers or raw provider identifiers were inspected.

## Block and report spam

A block sent in archive's shape (0.1.433) ended `outcome=rejected`, and the log could not say whether Google refused it or the helper never sent it; the `chat update ... reason=` line now does. A later Google Messages Web bundle builds a block differently from archive. Action 8 (7 is block alone), field 3 conversation ID, field 6 the same identity, and:

- field 5: `{2: source}`, 1 being the conversation's details and 2 the suspected-spam banner; sources 2 and 3 also require `{1: message}`;
- field 8: the shared-location choice, sent when the phone advertises the capability: 1 stop sharing, 2 keep sharing, 3 no choice made;
- field 9: the extensions choice, likewise, under a newer capability.

The response has `success` in field 1, an undo record in field 3 and error codes in field 1 of fields 4 and 5. On error 1 the website goes on to its stop-location-sharing dialog, then sends again with the choice (read from the minified code, not seen running). Unblock is action 2 with the identity alone, which is what the helper sends.

The helper sends source 1, and 3 in both choice fields. The website sends the choices only with the capabilities, which the helper cannot read; a phone without them should ignore the fields. A block sent this way was accepted on the same conversation the same day, and Google filed it as spam within 0.1 s. Which of the additions Google requires is unknown, and the location refusal has not been seen.
