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

## Where to start

- **Want to run a server?** [Install Message Link Server](docker/messages-server/README.md) on Unraid, Proxmox, Docker
  or Linux with systemd.
- **Want to use the Windows app?** Build it from source and [install the test package](docs/release.md#installing-the-test-package).
  It runs its own server on the PC. Press F1 in the app for [the guide](src/MessageLink.Presentation/Help/guide.md).
- **Want to use the Android app?** Build it from source with [the Android guide](docs/android.md).
- **Want Hermes Agent to send you reports?** Set up [`ml-report`](integrations/hermes-messagelink/README.md).
- **Want to build from source?** Start with [the development guide](docs/development.md) and
  [the architecture](ARCHITECTURE.md).
- **Looking for a doc?** [`docs/README.md`](docs/README.md) lists every one.
- **Found a bug?** [Open an issue](https://github.com/wrenchware/message-link/issues/new/choose).
- **Found a security problem?** Report it privately, as [`SECURITY.md`](SECURITY.md) describes.

## What each client does

| Feature                                   | Windows app | Android | `mlink` | Server page |
| ----------------------------------------- | ----------- | ------- | ------- | ----------- |
| Read and send messages                    | Yes         | Yes     | Yes     | No          |
| Send photos, files and voice messages     | Yes         | Yes     | No      | No          |
| React, reply and edit                     | Yes         | Yes     | Yes     | No          |
| Search every conversation                 | Yes         | Yes     | Yes     | No          |
| Send later                                | Yes         | Yes     | No      | No          |
| Pin, label, mute and archive              | Yes         | Yes     | Yes     | No          |
| Merge conversations                       | Yes         | Yes     | No      | No          |
| Notifications                             | Yes         | Yes     | No      | No          |
| Chat with Hermes and approve its commands | Yes         | Yes     | Yes     | No          |
| Read the server's log                     | Yes         | No      | Yes     | Yes         |
| Sign in to accounts, add devices, backups | No          | No      | No      | Yes         |

On a PC that runs its own server, the Windows app opens the server page in a window of its own.

## Build

You need Windows 11 x64, the .NET SDK pinned in `global.json`, Go, and the Windows SDK for the Store package.

```powershell
powershell -NoProfile -File helpers\GoogleMessages\Build.ps1   # and Messenger, GoogleVoice, Instagram, Tailnet
dotnet build MessageLink.slnx -p:Platform=x64
dotnet run --project tests\MessageLink.ContractTests --no-build
powershell -NoProfile -File tools\Run-DevBuild.ps1 -Preview        # isolated sample inbox, no accounts
```

> [!WARNING]
> A development build started without `MESSAGELINK_DATA_ROOT` opens the installed app's real data and real
> accounts. Messages you send from it reach real people. Start development builds with `tools\Run-DevBuild.ps1`,
> which gives each one its own data folder.

This public repository starts from a single snapshot of the private development history.

## License

Message Link is licensed under the GNU Affero General Public License, version 3 or later ([`LICENSE`](LICENSE)). The
helpers derive from the AGPL-licensed mautrix bridges; third-party licenses are in
[`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md). [`CONTRIBUTING.md`](CONTRIBUTING.md) covers contributions, and
[`SECURITY.md`](SECURITY.md) covers security reports.

Message Link is an independent project. It is not affiliated with or endorsed by Google, Meta, Nous Research or any
other service it connects to; their names and logos belong to their owners ([`TRADEMARKS.md`](TRADEMARKS.md)).
