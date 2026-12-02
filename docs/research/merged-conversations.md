# Merged conversations

A merge combines manually selected one-to-one conversations. It does not change provider membership, create a group,
copy messages or need new sign-ins; unmerge removes only the association. Merges are shared rows on the server
(protocol 5 and later), so every device, phones included, shows the same ones.

## Product rules

- One chronological timeline; each message keeps its original provider conversation and message IDs for replies,
  reactions, edits, deletion, media and read markers.
- New messages default to the most recent incoming message's service. A visible composer switcher chooses another
  route. Replies use the quoted message's service.
- Manual choices are protected local state and survive navigation/restart until an incoming message newer than the
  choice is observed. Outgoing echoes, edits, receipts and older paging do not reset it. Drafts and replies prevent an
  automatic switch until sent or cleared.
- Include Google Voice calls and voicemail. Call records for the exact same Voice account and participant identity join
  the selected person's history; names alone never establish identity or merge people.
- When Voice was linked through a call record, its sending choice resolves to the same account/person's `t.<number>`
  text destination, established locally; no request creates a conversation or sends a message. Invalid or ambiguous
  identities produce no text route, and overlapping links to the same Voice person are refused.
- Archive, mute and pin on the combined row are local. Unmerge restores source rows with their existing settings.
- Reaching the bottom acknowledges displayed history on each linked service.
- One status receipt and at most one lock, under the newest message of the whole combined timeline, in that message's
  own service's terms. Older messages keep their state in the tooltip and Message details. Merges are one-to-one, so
  reader faces are never drawn. The lock also needs that newest message to have gone the encrypted way: a Google SMS
  fallback takes the newest place with no lock, and no older message inherits it.
- A receipt redraws the rows it names from each service's own copy; it does not read any linked service's history
  again, which with Instagram would be a request per moved read position.
- Presentation: services stay out of the timeline labels and go in the full-timestamp tooltip. The linked-services
  header uses a text tooltip without icons. The Reply/React/More toolbar and its continuous hover area stay intact. The
  composer chevron or Alt+Down opens service choices with avatar-style badges; the selected service is text-only and
  shown once.
- Adding to an existing merge keeps its name, local preferences and sending choice. The choice counts as made at the
  add, so messages the added service brought (all sent before it was linked) do not end it; a newer arrival does.
- Merge suggestions are local hints only: same phone number (last ten digits, from Google Messages and Voice), same
  name, or similar name (English nickname families, one-letter surname slips). A name alone never says "same person",
  must come from a different service or account, and a lone first name under three letters never matches. Nothing is
  pre-checked; the log carries counts only.
- A failure never changes the sending route or retries an uncertain mutation.

## Failed approach

Google's hidden RCS rows can include the viewer's own number without `IsSelf`. Reading their participant ids as
fallback phones (tried in 0.1.341) exposed that number in Details and the copy menu, and could name the viewer as the
other person in merge suggestions. Only participants carrying Google's counterpart `Phone` field count.
