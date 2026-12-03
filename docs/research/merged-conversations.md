# Merged conversations

A merge combines manually selected one-to-one conversations. It does not change provider membership, create a group,
copy messages or need new sign-ins; unmerge removes only the association. Merges are shared rows on the server
(protocol 5 and later), so every device, phones included, shows the same ones.

## Product rules

- A merge shows one chronological timeline. Each message keeps its original provider conversation and message IDs, so
  replies, reactions, edits, deletion, media and read markers go to the right service.
- A new message goes by default through the service of the most recent incoming message. A visible switcher in the
  composer chooses another route. A reply goes through the quoted message's service.
- A choice the person makes by hand is protected local state. It survives navigation and restarts until a newer
  incoming message arrives. Outgoing echoes, edits, receipts and paging through older messages do not reset it. While
  a draft or reply is pending, the route does not switch automatically until it is sent or cleared.
- Google Voice calls and voicemail are included. Call records for the exact same Voice account and participant
  identity join the selected person's history. A name alone never establishes identity or merges people.
- When Voice was linked through a call record, its sending choice resolves locally to the same account and person's
  `t.<number>` text destination. No request creates a conversation or sends a message to do it. An invalid or
  ambiguous identity produces no text route, and overlapping links to the same Voice person are refused.
- Archive, mute and pin on the combined row are local. Unmerge restores the source rows with their existing settings.
- Reaching the bottom of the timeline acknowledges the displayed history on each linked service.
- The timeline shows one status receipt and at most one lock, under the newest message of the whole timeline, in that
  message's own service's terms. Older messages keep their state in the tooltip and in Message details. Merges are
  one-to-one, so reader faces are never shown. The lock also needs that newest message to have been sent encrypted. A
  Google SMS fallback takes the newest place with no lock, and an older message's lock does not move to it.
- A receipt redraws the rows it names from each service's own copy. It does not read any linked service's history
  again, which with Instagram would cost a request every time a read position moved.
- Services stay out of the timeline labels and appear in the full-timestamp tooltip. The header listing the linked
  services uses a text tooltip without icons. The Reply, React and More toolbar and its continuous hover area stay
  intact. The composer chevron or Alt+Down opens the service choices with avatar-style badges, and the selected
  service is shown once, as text only.
- Adding a conversation to an existing merge keeps the merge's name, local preferences and sending choice. The choice
  counts as made at the time of the add, so messages the added service brought in (all sent before it was linked) do
  not end it, and a newer arrival does.
- Merge suggestions are local hints only. They come from the same phone number (the last ten digits, from Google
  Messages and Voice), the same name, or a similar name (English nickname families, one-letter slips in a surname). A
  name match never says "same person" on its own, must come from a different service or account, and never matches on
  a lone first name under three letters. No suggestion is selected in advance, and the log records counts only.
- A failure never changes the sending route or retries a change whose outcome is uncertain.

## Failed approach

Google's hidden RCS rows can include the viewer's own number without `IsSelf`. Reading their participant ids as
fallback phones (tried in 0.1.341) exposed that number in Details and the copy menu, and could name the viewer as the
other person in merge suggestions. Only participants carrying Google's counterpart `Phone` field count.
