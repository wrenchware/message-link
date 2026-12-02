# Instagram helper

Built on `pkg/instameow` from the local `third_party/mautrix-meta`, a different client from Messenger's. Build with
`helpers\Instagram\Build.ps1`; `Build-Linux.ps1` cross-compiles the Linux server's copy (its tests run under Linux,
for example in WSL or the image's build). The helper has three modes:

- **Default:** offline. No client is constructed and no account is contacted; never give it real cookies.
- **`--read-only`:** sign-in, session recovery and every read, and no mutation of any kind. Diagnostics run in this
  mode so they cannot change the account. Keep them on it.
- **`--app`:** what Message Link runs. It is the only mode that sends, reacts, edits, marks read or starts conversations.

The `ui.*` methods `--app` accepts are listed in `helper/dispatch.go`. The `session` reply is a credential envelope:
never print, log or inspect it.

The findings of an earlier diagnostic's scans are in `docs/research/INSTAGRAM_PROTOCOL_BOUNDARY.md`.
