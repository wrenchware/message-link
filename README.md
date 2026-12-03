# Message Link

Message Link brings Google Messages, Messenger, Google Voice, Instagram and Hermes Agent into one native Windows 11
app, with an Android app and a terminal client (`mlink`). A server you run on your PC or a Linux machine connects to
the services, so every device sees the same conversations, drafts and read state.

Website: https://wrenchware.github.io/message-link/ · [Downloads](https://wrenchware.github.io/message-link/downloads/)

[![OpenSSF Scorecard](https://api.scorecard.dev/projects/github.com/wrenchware/message-link/badge)](https://scorecard.dev/viewer/?uri=github.com/wrenchware/message-link)

<p>
  <img src="website/assets/badges/microsoft-store.svg" alt="Microsoft Store (coming soon)" height="44" align="middle">
  &nbsp;
  <img src="website/assets/badges/google-play.png" alt="Google Play (invite-only testing)" height="64" align="middle">
</p>

*Microsoft Store: coming soon · Google Play: invite-only testing · Message Link Server: available now for Docker, Linux and Proxmox.*

<p>
  <img src="website/assets/windows.png" alt="Message Link on Windows: the conversation list beside a merged conversation from three services." width="620">
  <img src="website/assets/phone-inbox.png" alt="Message Link on Android: conversations from Google Messages, Messenger, Google Voice, Instagram and Hermes in one list." width="195">
</p>

*Screenshots are from the built-in demo. More screenshots are on the [Windows](https://wrenchware.github.io/message-link/windows/) and [Android](https://wrenchware.github.io/message-link/android/) pages.*

## Install

- **Server on Linux** (Docker, Unraid, Proxmox or systemd): [`docker/messages-server/README.md`](docker/messages-server/README.md).
- **Windows app** and **Android app**: build them from source for now. The Windows app is a test-signed Store package
  ([`docs/release.md`](docs/release.md), "The Store package" and "Installing the test package") and runs its own
  server on the PC. Android: [`docs/android.md`](docs/android.md).
- **Hermes Agent reports**: [`integrations/hermes-messagelink/README.md`](integrations/hermes-messagelink/README.md).

The app has an in-app guide, opened with F1. Its source is
[`src/MessageLink.Presentation/Help/guide.md`](src/MessageLink.Presentation/Help/guide.md).

## Build

You need Windows 11 x64, the .NET SDK pinned in `global.json`, Go, and the Windows SDK for the Store package.

```powershell
powershell -NoProfile -File helpers\GoogleMessages\Build.ps1   # and Messenger, GoogleVoice, Instagram, Tailnet
dotnet build MessageLink.slnx -p:Platform=x64
dotnet run --project tests\MessageLink.ContractTests --no-build
powershell -NoProfile -File tools\Run-DevBuild.ps1 -Preview        # isolated sample inbox, no accounts
```

Never start the Debug `MessageLink.exe` directly. Without `MESSAGELINK_DATA_ROOT` set, it opens the installed app's
real data.

Further reading:

- [`CONTRIBUTING.md`](CONTRIBUTING.md): issues, and what to know before pointing a build at your own accounts.
- [`docs/development.md`](docs/development.md): the development setup.
- [`docs/PROVIDERS.md`](docs/PROVIDERS.md): what each service allows and how it has behaved.
- [`AGENTS.md`](AGENTS.md): the project's working rules for build, test, live-account safety and wording.

This public repository starts from a single snapshot of the private development history.

## License

Message Link is licensed under the GNU Affero General Public License, version 3 or later ([`LICENSE`](LICENSE)). The
helpers derive from the AGPL-licensed mautrix bridges; third-party licenses are in
[`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md). [`CONTRIBUTING.md`](CONTRIBUTING.md) covers contributions, and
[`SECURITY.md`](SECURITY.md) covers security reports.

Message Link is an independent project. It is not affiliated with or endorsed by Google, Meta, Nous Research or any
other service it connects to; their names and logos belong to their owners ([`TRADEMARKS.md`](TRADEMARKS.md)).
