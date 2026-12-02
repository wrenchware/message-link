# Message Link

Message Link brings Google Messages, Messenger, Google Voice, Instagram and Hermes Agent into one native Windows 11
app, with an Android app and a terminal client (`mlink`). Your own server, on your PC or a Linux machine, holds the
connections to the services, so every device sees the same conversations, drafts and read state.

Website: https://wrenchware.github.io/message-link/

## Install

- **Server on Linux** (Docker, Unraid, Proxmox or systemd): [`docker/messages-server/README.md`](docker/messages-server/README.md).
- **Windows app** and **Android app**: build them from source for now. The Windows app is a test-signed Store package
  ([`docs/release.md`](docs/release.md), "The Store package" and "Installing the test package") and runs its own
  server on the PC. Android: [`docs/android.md`](docs/android.md).
- **Hermes Agent reports**: [`integrations/hermes-messagelink/README.md`](integrations/hermes-messagelink/README.md).

Using the app: the in-app guide (F1), whose source is
[`src/MessageLink.Presentation/Help/guide.md`](src/MessageLink.Presentation/Help/guide.md).

## Build

Windows 11 x64, the .NET SDK pinned in `global.json`, Go, and the Windows SDK for the Store package.

```powershell
powershell -NoProfile -File helpers\GoogleMessages\Build.ps1   # and Messenger, GoogleVoice, Instagram, Tailnet
dotnet build MessageLink.slnx -p:Platform=x64
dotnet run --project tests\MessageLink.ContractTests --no-build
powershell -NoProfile -File tools\Run-DevBuild.ps1 -Preview        # isolated sample inbox, no accounts
```

Never start the Debug `MessageLink.exe` directly: without `MESSAGELINK_DATA_ROOT` it opens the installed app's real
data. [`AGENTS.md`](AGENTS.md) holds the project's rules (build, test, live-account safety, wording);
[`docs/development.md`](docs/development.md) the development setup; [`docs/PROVIDERS.md`](docs/PROVIDERS.md) what each
service allows.

## License

Message Link is licensed under the GNU Affero General Public License, version 3 or later ([`LICENSE`](LICENSE)). The
helpers derive from the AGPL-licensed mautrix bridges; third-party licenses are in
[`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md). Contributing: [`CONTRIBUTING.md`](CONTRIBUTING.md). Security
reports: [`SECURITY.md`](SECURITY.md).

Message Link is an independent project. It is not affiliated with or endorsed by Google, Meta, Nous Research or any
other service it connects to; their names and logos belong to their owners ([`TRADEMARKS.md`](TRADEMARKS.md)).
