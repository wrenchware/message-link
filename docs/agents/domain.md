# Domain Docs

How the engineering skills should use this repo's domain documentation when exploring the codebase. This repo is
single-context: one glossary, and no `docs/adr/`.

## Before exploring, read these

- **`docs/GLOSSARY.md`**: words used here with one meaning (thread copy, inbox cache).
- **`AGENTS.md`, "Server rules"**: the project decisions every server, protocol and client change keeps.
- **GitHub issues**: all coding work, open (to build) or closed as not planned with its reason. Search closed ones
  too before proposing.

## Where decisions go

Never create `docs/adr/`. When a skill (such as `/domain-modeling`) would write an ADR:

- A rejected idea becomes an issue closed as not planned, with its reason.
- A new shared term goes into `docs/GLOSSARY.md`.
- A decision about how something works goes in a comment beside the code, or in the area guide it belongs to.

## Use the glossary's vocabulary

When your output names a domain concept (in an issue title, a refactor proposal, a hypothesis, a test name), use the
term as `docs/GLOSSARY.md` defines it, not a synonym it avoids. A concept missing from the glossary means either
language the project doesn't use (reconsider) or a real gap (note it for `/domain-modeling`).

## Flag decision conflicts

If your output contradicts a server rule or re-proposes an issue closed as not planned, say so and bring the new
evidence:

> _Contradicts the server rule on replication, but worth reopening because…_
