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

## Get it

- **Server:** [install it](docker/messages-server/README.md) on Unraid, Proxmox, Docker or Linux. The image is
  `ghcr.io/wrenchware/messages-server`, and signed Linux packages are on
  [Releases](https://github.com/wrenchware/message-link/releases).
- **Windows and Android apps:** [Downloads](https://wrenchware.github.io/message-link/downloads/).
- **Help:** [the user guide](src/MessageLink.Presentation/Help/guide.md) covers every feature.
- **Bugs:** [open an issue](https://github.com/wrenchware/message-link/issues/new/choose). Report security problems
  privately, as [`SECURITY.md`](SECURITY.md) describes.

## Features

**Your own server**

- **Self-hosted.** Message Link Server runs on your Windows PC, or on Unraid, Proxmox, Docker or Linux. Your
  conversations are kept on hardware you own, with no cloud service in between.
- **Tailscale built in.** Your PC and phone reach the server away from home, with no Tailscale app to install.
- **Encrypted daily backups** to a folder, a network share or OneDrive. The server reads each one back to check it.

**Messaging**

- **One inbox** for Google Messages, Messenger, Google Voice, Instagram and Hermes Agent.
- **Merged conversations.** Combine one person's chats from several services into one timeline. A reply goes out on the
  service they last wrote from.
- **Voicemail in the conversation.** Google Voice calls and voicemail sit among your texts, with Google's transcript
  and the recording to play. If Google Voice answers your phone's voicemail, merge a person's Voice and RCS chats to
  see their texts, calls and voicemail in one timeline.
- **Search across every service**, filtered by person, service, date or photos, links and files.
- **Send later, undo send and Remind me later.**
- **Private reading.** Read a conversation without sending a read receipt, service by service.
- **Labels, pins, saved messages and drafts** that every device shares.
- **Hermes assistants** in conversations of their own. They can message you first, send files, and ask before they run
  a command.

**Windows**

- **A native Windows 11 app** that follows Windows' animation, high contrast and screen reader settings.
- **Notifications** you reply to, mark read, mute or snooze from, even while Message Link is closed.
- **Jump lists** with your pinned and suggested conversations, an unread badge on the taskbar, and a tray icon.
- **Keyboard first.** <kbd>Ctrl+K</kbd> finds any command, <kbd>Ctrl+Tab</kbd> switches between recent conversations,
  and a global shortcut brings Message Link up from any app.
- **Conversations in their own window**, with Keep on top.
- **Send to Message Link** from File Explorer, and **Export conversation** as a web page or text.

**Android**

- **Material 3**, in your wallpaper's colors.
- **Android Auto**, replies from notifications, and conversation shortcuts.
- **Share to Message Link** from any app.

**Terminal**

- **`mlink`**, a chat console. Every service's messages arrive in one live scroll, with tab completion, pipes, `grep`,
  aliases, a `/top` monitor and a full-screen conversation browser. It has themes like phosphor green and amber, and
  `/matrix`, `/fortune` and `/cowsay` for fun.

## Build

You need Windows 11 x64, the .NET SDK pinned in `global.json`, Go, and the Windows SDK for the Store package.
[`docs/development.md`](docs/development.md) covers the setup, [`docs/android.md`](docs/android.md) the Android app,
and [`docs/README.md`](docs/README.md) lists every doc.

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
