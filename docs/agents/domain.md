# Domain docs

How to use this repository's domain documentation when exploring the code. The repository has one glossary and no
`docs/adr/`.

## Before exploring, read these

- `docs/GLOSSARY.md` defines the words used here with one meaning, such as thread copy and inbox cache.
- The "Server rules" section of `AGENTS.md` holds the project decisions that every server, protocol and client change
  keeps.
- GitHub issues hold all coding work: open ones are to be built, and closed ones were closed as not planned with their
  reason. Search the closed ones too before proposing anything.

## Where decisions go

Never create `docs/adr/`. Where a decision would otherwise be written up as an architecture decision record:

- A rejected idea becomes an issue closed as not planned, with its reason.
- A new shared term goes into `docs/GLOSSARY.md`.
- A decision about how something works goes in a comment beside the code, or in the area guide it belongs to.

## Use the glossary's vocabulary

When your output names a domain concept, in an issue title, a refactoring proposal, a hypothesis or a test name, use
the term as `docs/GLOSSARY.md` defines it, not a synonym the glossary avoids. A concept missing from the glossary is
either language the project doesn't use, so reconsider the word, or a real gap, so add the term to the glossary.

## Flag decision conflicts

If your output contradicts a server rule or proposes again an idea closed as not planned, say so and bring the new
evidence:

> _Contradicts the server rule on replication, but worth reopening because…_
