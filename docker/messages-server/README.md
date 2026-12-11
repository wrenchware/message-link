# Message Link Server

This guide installs Message Link Server on Unraid, Proxmox VE, any Docker host or a Linux system with systemd, then
covers running it and fixing common problems. The last section, [Publishing the image](#publishing-the-image), is for
anyone who publishes the image from their own copy of this repository.

## Install

Pick the option that matches what you have. Each one ends at the server's own page, `https://<the server>:8787/`. The
browser warns about the page's certificate on the first visit, because the server made the certificate itself. Compare
its fingerprint before you type a password ([Check the page's certificate once](#check-the-pages-certificate-once)).
On that first visit the page asks for the setup code from the server's log. It then walks you through Tailscale, your
accounts, your phone and PCs, notifications and backups.

### Unraid

- The Community Applications template in `unraid/ca/templates/` installs with no console step. It keeps the data and
  keys in Docker volumes and writes backups to a network share you choose on the server's page. It keeps Chrome's
  sandbox by turning off Docker's system call filter with `seccomp=unconfined` ([Chrome's sandbox](#chromes-sandbox)).
- `install-unraid.sh` runs in Unraid's terminal. It either pulls the image from GitHub's registry
  ([Updates from GitHub's registry](#updates-from-githubs-registry)) or builds it on the server
  ([Build the image on Unraid](#build-the-image-on-unraid)). Its backups go to the `backups` share,
  `/mnt/user/backups/messages`.

### Proxmox VE

In the node's **Shell**, download the install script and its signature, check it with the release key, and run it as
root on the host:

  ```sh
  curl -fsSLO --proto '=https' --tlsv1.2 https://github.com/wrenchware/message-link/releases/latest/download/install-proxmox.sh
  curl -fsSLO --proto '=https' --tlsv1.2 https://github.com/wrenchware/message-link/releases/latest/download/install-proxmox.sh.sig
  echo 'message-link-release ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAICfG0/0uNDU1x5BHlik1LrWyFLf7QfSvHtsigUM9dXdu' > allowed-signers
  ssh-keygen -Y verify -f allowed-signers -I message-link-release -n message-link-script -s install-proxmox.sh.sig < install-proxmox.sh && bash install-proxmox.sh
  ```

This shorter command runs the same script without checking its signature:

  ```sh
  bash -c "$(curl -fsSL --proto '=https' --tlsv1.2 https://github.com/wrenchware/message-link/releases/latest/download/install-proxmox.sh)"
  ```

The script asks a few questions, each with a default. It makes an unprivileged Debian 13 container with the server,
Google Chrome and the server's Tailscale helper, then prints the page's address and the setup code. Running it again
updates the server in the same container. The script's header describes its options.

Until a package is published, copy `messages-server-<version>-linux-x64.tar.gz` to the host and add
`--tarball /root/messages-server-<version>-linux-x64.tar.gz` to the end of the command, after `_` in the shorter one.

### Docker Compose

On any Docker host, use `compose.yaml` in this folder. Its settings are at the top: the data and backups folders, the
port and the tailnet switch. A Tailscale auth key goes in `.env`. Keep `chrome-seccomp.json` beside `compose.yaml`.
Before the first start, make the data and backups folders owned by `2787:2787` with mode 700
([Run it by hand](#run-it-by-hand)).

### Linux with systemd and no Docker

On Debian, Ubuntu or an LXC container you made yourself:

```sh
tar -xzf messages-server-<version>-linux-x64.tar.gz && sudo ./messages-server-<version>-linux-x64/install.sh --google
```

Without `--google` the server has no Chrome, so its page can't connect any account. `systemd/README.md` has the
details.

### Windows

Message Link for Windows installs its own server, `MessageLinkServer.exe`, beside the app, with the same page. The app
can use any server above instead (Settings, Message Link Server).

## Updates from GitHub's registry

`install-unraid.sh --ghcr` installs the image this repository publishes, `ghcr.io/wrenchware/messages-server`, and
needs no source archive. The package is public, so Unraid pulls it with no login.

1. Put `install-unraid.sh` and an `install.env` in a folder on a share. `install.env` holds plain `KEY=VALUE` lines of
   the settings named in the script; the script reads them as data and never runs them. For an update, copy the new
   `install-unraid.sh` beside the existing `install.env`.
2. Right after putting the folder there, copy it off the share and run the script from the copy:

   ```sh
   cp -r /mnt/user/tmp/messages-server /root/
   bash /root/messages-server/install-unraid.sh --ghcr
   ```

   The script runs as root, so it refuses a folder, script or `install.env` that another account could change, and a
   share's files usually are. The copy holds what the share held at that moment. Bash reads a script while it runs it,
   so running it from the share would let a change made mid-run take effect.

Before it makes anything from the image it pulled, the script checks the image's signature ([Signatures](#signatures))
with cosign, at the version the workflows pin, fetched for the run. It pulls and checks the install assets before it
replaces the running container, and it keeps the container's data and keys. It also saves a matching Unraid user
template, so the LAN address binding, Google options, limits and stop timeout survive when Unraid recreates the
container.

Chrome runs in its own sandbox ([Chrome's sandbox](#chromes-sandbox)), with the sandbox profile at
`/boot/config/plugins/dockerMan/messages-server/chrome-seccomp.json`. Add `--no-chrome-sandbox` to run Chrome without
its sandbox on a kernel that can't give it one.

### Automatic updates

In the Auto Update Applications plugin, enable `messages-server` in the plugin's schedule and set **Docker stop
timeout/delay** to at least 60 seconds. Otherwise the plugin uses its own shorter timeout, even though the container has
a 60-second stop timeout ([updateDocker.php](https://github.com/Squidly271/ca.update.applications/blob/9564dc00683b6b662823f3573b654b8e813e5082/source/ca.update.applications/usr/local/emhttp/plugins/ca.update.applications/scripts/updateDocker.php)).
An update restarts the server and restores the same saved sign-ins.

Unraid's own updates (Auto Update and the Update button) pull `latest` without checking a signature, as they do for
any other Docker app. The signature check controls which images `latest` can be moved to.

### Tags

The image is always `ghcr.io/wrenchware/messages-server`, the one this repository signs. Its tags are:

- `latest`, which automatic updates follow;
- the app version, such as `0.1.433`;
- exact builds, `sha-<commit>-run-<run-id>-<attempt>`.

A version tag moves to each new build of that version, with fresh runtime layers. To pin one build, set
`MESSAGES_GHCR_TAG=<exact-build tag>` in `install.env` or the environment. Only the newest three images are kept. Every
tag also exists with a `-google` suffix for servers installed when there were two images; both names point to the same
image.

To return to local builds, turn off this container's automatic updates, provide the source archive and run the script
without `--ghcr`. Remove or update the saved GHCR template before you use DockerMan to recreate the container.

## Build the image on Unraid

Unraid has no git, so copy the committed source over. On a computer with a clone of the repository:

```powershell
git archive -o messages-source.tar.gz main
```

The simplest way to build and install is to let `install-unraid.sh` do both. Make a folder on a share that holds:

- the archive, named `messages-source.tar.gz`;
- `install-unraid.sh` and `uninstall-unraid.sh`, with Unix line endings;
- an `install.env` with `MESSAGES_HOSTNAMES=<names>`, `MESSAGES_BIND_IP=<the server's LAN address>` and
  `MESSAGES_PORT=8787` lines.

On the server, copy that folder off the share and run the script from the copy. The script refuses a folder another
account can change.

```sh
cp -r <that folder> /root/
bash /root/<folder name>/install-unraid.sh
```

The script builds the image, prepares the data and backups folders and starts or restarts the container.

To build the image by hand instead, copy `messages-source.tar.gz` to a share (for example `\\tower\system`), then run
this in the Unraid terminal:

```sh
mkdir -p /tmp/messages-source && tar -xzf /mnt/user/system/messages-source.tar.gz -C /tmp/messages-source
cd /tmp/messages-source
docker build -f docker/messages-server/Dockerfile -t messages-server:local .
```

The build downloads the Go and .NET build images and packages, and takes several minutes the first time. To update, run
it again with a newer archive; the container picks up the new image when it is recreated. Then continue with
[Run it by hand](#run-it-by-hand).

## Run it by hand

The server runs as its own account, 2787:2787, which nothing else on Unraid uses. It is not `nobody:users` (99:100),
which is the Samba guest account and the user most other containers run as. Create the data and backups folders for it,
and the keys volume:

```sh
mkdir -p /mnt/user/appdata/messages-server /mnt/user/backups/messages
chown -R 2787:2787 /mnt/user/appdata/messages-server && chmod 700 /mnt/user/appdata/messages-server
chown 2787:2787 /mnt/user/backups/messages && chmod 700 /mnt/user/backups/messages
docker volume create messages-server-keys
docker run --rm --user 0:0 --network none --entrypoint /bin/sh -v messages-server-keys:/keys messages-server:local \
  -c "chown -R 2787:2787 /keys && chmod 700 /keys"
```

Then start the container one of two ways:

- With the Unraid template, run
  `cp docker/messages-server/unraid/messages-server.xml /boot/config/plugins/dockerMan/templates-user/my-messages-server.xml`,
  then on the Docker tab choose Add Container, pick the messages-server template and choose Apply.
- With Compose, run `cd docker/messages-server && docker compose up -d`. Its settings are at the top of `compose.yaml`.
  On Unraid, Compose needs a compose plugin.

Publish the port on the server's LAN address only, with `MESSAGES_BIND_IP` in compose's `.env` or the install script's
`install.env`. Without one, Docker publishes the port on every interface, a VPN's (Tailscale, WireGuard) included. To
reach the server from your tailnet, turn on its own Tailscale connection ([Your tailnet](#your-tailnet)) rather than
publishing the port there.

## Where things live

- The keys volume, `/keys` in the container, is the Docker named volume `messages-server-keys`. It holds the sealing
  keys, the TLS certificate's private key and everything the Messenger helper keeps: the encrypted device and the
  Messenger history this server has kept. That history's own records say who talks to whom, so it stays off the
  shares. With Tailscale turned on, the volume also holds the server's Tailscale identity (`Tailnet/`). Once you run
  `docker exec -it messages-server mlink`, it holds mlink's own folder too (`mlink/`, with its key, its device token
  and its copy of your settings), which the server's backups leave out.
- The data folder, `/data` in the container and `/mnt/user/appdata/messages-server` on Unraid, holds the signed-in
  sessions, paired devices, the server's own stores and its log. Everything secret in it is sealed with the keys, so a
  copy of this folder alone is useless. Installed from Community Applications, the data is the named volume
  `messages-server-data` instead, beside the keys in `docker.img`; in the commands in this guide, use
  `-v messages-server-data:/data` in place of the appdata folder.
- The backups folder, `/backups` in the container and `/mnt/user/backups/messages` on Unraid, is where the server
  writes its own backups ([Backups](#backups)). Like the data folder, it is owned by 2787:2787 with mode 700.

A named volume lives inside Docker's own storage (`docker.img` on Unraid), outside every user share, so no share
setting, export or permission tool can reach it. Back up the keys volume ([Backups](#backups)), because losing it loses
this server's Messenger history.

An install from before this layout has its keys, certificate and Messenger files moved into the keys volume at the
first start. The log then says `server key moved`, `server tls moved` and `server helper store moved`.

### Logs

Message Link for Windows keeps copies of the server's logs while it is connected, refreshed about once a minute. They
are `server.log` and the run before it, Google Messages and its sign-in history, Google Voice, Instagram, and the
Messenger helper's log from the keys volume. The copies are in `ServerLogs` under the app's data folder
(`%LOCALAPPDATA%\Message Link\ServerLogs`) and in its log viewer as "Server · …". You need no shell on the server to
read them. The server serves these logs only by those names, and nothing else on either volume.

## The server's page

The server has a page of its own on the same port. Open `https://<this server>:8787/` in a browser on the home network
or your Tailscale network. The page shows:

- devices waiting to join, which you can approve;
- the server's version and uptime;
- the accounts it holds, which are connected and removed here and nowhere else;
- its paired devices, which you can remove;
- the end of the server's log;
- what the server keeps on disk, by kind (Storage, measured in the background and refreshed every ten minutes).

**Add a phone** shows a QR code a phone scans to join, and **Add a PC** shows a line a PC pastes. Each asks for the
password again.

### First run

On its first start without a password, the server prints a one-time setup code to the container's output, never to
`server.log`. The line reads `server setup code=XXXXX-XXXXX`, and the code is good for a day. Find it under **Logs** on
Unraid, or with `docker logs messages-server 2>&1 | grep -i "setup code"`. A restart prints a new code until the
password is set.

The page's first visit asks for the code, then for the page's password, 12 characters or more. The server keeps a
salted PBKDF2 hash of the password beside its keys (`server-page.password` in the keys volume), never the password
itself. The page then walks you through Tailscale, your accounts, a phone, notifications, a PC and backups, one screen
each, and you can skip any of them. A checklist on the front page keeps what is left until you finish it or hide it.

### Check the page's certificate once

The page uses the server's own certificate, which a browser can't check, so the browser warns on the first visit.
Someone else on the network could put up a page that warns the same way and collect the password.

Before you type the password the first time, open the browser's certificate viewer (from the warning page or the icon
in the address bar) and compare the certificate's SHA-256 fingerprint with the line the server prints at start:
`server page certificate sha256=AB CD ...`. Find it with `docker logs messages-server 2>&1 | grep "page certificate"`.
The page can't vouch for itself, so what it shows after you sign in is only as trustworthy as this check.

The certificate lives in the keys volume, so the fingerprint stays the same across updates. If a browser suddenly warns
again about a different certificate, stop and check. Through Tailscale, the tailnet already secures the connection.

### Set the password where the server is installed

To set the password at install instead, set `MESSAGES_ADMIN_PASSWORD`. In Unraid, edit the container, choose **Add
another Path, Port, Variable, Label or Device**, pick **Variable**, give it the key `MESSAGES_ADMIN_PASSWORD`, set
**Password Mask** to Yes, enter the password and apply. A template from the install script already has the field. A
password set this way wins over the one kept from the page, which is also how you reset a forgotten password.

The page stays off, and the log says why in `server page off reason=`, for a password that:

- is under 12 characters or over 128 bytes;
- has two spaces in a row, a space at either end, a tab or a line break;
- has an `&`-code such as `&amp;`.

Unraid collapses double spaces and decodes `&`-codes when it recreates the container, so such a password would stop
working at the next update.

Keeping the password in the template has a cost, because **Mask** only hides the field. Unraid puts every variable on
the `docker run` command line when you apply or update the container and shows that command in the window it prints,
and other programs on the Unraid server can see it while it runs. The template sits on the flash drive, so keep the
flash share private, and use a password you use nowhere else.

A reinstall with the install script keeps the running container's password, or the saved template's when no container
is left, and keeps it empty when it was cleared. The script passes the value to Docker by name, so its own command line
never holds it. `install.env` can't hold the password, because that file is replaced whenever the install folder is
updated, and the script refuses the password there.

### Sign-ins and password tries

- A sign-in lasts 7 days and survives updates. **Sign out** ends every sign-in, in every browser. So does changing the
  password or turning the page off, even if an earlier password comes back later.
- A pairing code and removing a device need the password itself, not only the sign-in. A browser sends its cookie to
  any other HTTPS service on the same address too, so a copy of the cookie is never enough to read everything.
- Wrong passwords are slowed down, as wrong pairing codes are, and tries sent at once count as one.
- The password and the sign-in are never logged. The server removes the password from its environment at start, so no
  helper or browser it runs inherits it.

### Home network and tailnet only

The page is served only to home and private-network addresses: the private ranges, a VPN's 100.64.0.0/10, loopback,
and IPv6 unique-local and link-local addresses. If port 8787 were ever reachable from outside, the page would not be
there. The server refuses a form posted from any other page, and nothing on the page can reach the app's connection.

Don't put the server behind a reverse proxy. The page, asking to join and Hermes reports are for the home network and
the tailnet only. A reverse proxy (SWAG, Nginx Proxy Manager, Cloudflare's tunnel) would make every visitor look local,
so the server refuses any request that carries a proxy's forwarding headers (`server network refused reason=proxied`).
Use the tailnet to reach the server from outside.

The install script publishes the port on IPv4 only. With an IPv6 `MESSAGES_BIND_IP`, Docker carries each connection
through its own proxy, so the server sees the proxy's private address for every device. The page then can't tell where
a browser is, and every device shares one limit on password tries.

## Pairing code and fingerprint

The server prints both in the container log when it starts, the pairing code only while no device is paired. Find them
on the Docker tab under the container's icon, **Logs**, or with:

```sh
docker logs messages-server 2>&1 | grep -E "pairing code=|page certificate"
```

The code works once, for 10 minutes. With no device paired, the server prints a new one when it runs out. A wrong code
does not use it up, but tries are slowed down: one a second, and longer for a device that keeps getting it wrong. The
code is never written to the log file in the data folder, only to the container's own log. Before you accept the
server in the app, check that the fingerprint the app shows matches the one in the log.

## Devices

You add and remove devices on the server's page, with its password. No device has more rights than another. Each one
reads and sends, and can remove itself. To remove one lost device, use the server's page.

To start over with no device, stop the container, delete `devices.json` in the data folder and start it again. That
unpairs every device, and the log shows a new pairing code.

## Your tailnet

Message Link on a phone reaches the server through Tailscale, which is built into the app. With `MESSAGES_TAILNET=1`
the server joins your tailnet as a machine of its own, named `messages-server` (`MESSAGES_TAILNET_NAME` changes the
name). It joins from inside the container with Tailscale's `tsnet`, which needs no capability, tun device or host
network. Your devices reach it at `messages-server:8787`. The published port stays on the LAN address, and nothing on
Unraid changes, including Unraid's own Tailscale.

The server joins on its own rather than through Unraid's Tailscale with the port published on it, for two reasons:

- After Unraid's Tailscale restarts, as a plugin update does, it masquerades the connections it forwards to a container
  as Docker's own address, so the server would see every tailnet device as one.
- A port published on the tailnet address keeps the container from starting after a boot where Tailscale has no
  address yet, for example with no internet.

### Turn it on or off

The server's page is the switch. On its **Remote access** screen, **Turn on Tailscale** starts the server's machine at
once, and **Turn off Tailscale** stops it, which also clears Tailscale from **Needs attention**. The server keeps the
choice in its data folder, so it lasts through restarts and updates.

`MESSAGES_TAILNET` sets only how the server first starts: `1` starts with Tailscale on, `0` or nothing with it off. Once
the page's switch has been used, its choice wins, and changing `MESSAGES_TAILNET` does nothing more. The Community
Applications template starts with it on (**Reach from your tailnet**), and the Proxmox script sets it when you choose it
at install. With Compose it is in `.env`, and on Linux or Proxmox in `/etc/messages-server/environment`.

1. Turn it on, from the page or with `MESSAGES_TAILNET=1` before the first start. On Unraid, keep the port on the LAN
   address in Extra Parameters (for example `-p 192.0.2.10:8787:8787`).
2. Open the server's page in a browser at home. Its **Tailscale** card, and the first run's Tailscale screen, walk you
   through the rest. Each step is checked off once the server sees it done, or links to the exact page of Tailscale's
   console:
   - **Sign in to Tailscale** with your own account, with the button or the same link as a QR code to sign in on your
     phone. The card moves on when the sign-in completes. If Tailscale signs the server out later, because its key
     expired or it was logged out in the console, the card shows that and offers **Sign in again**, with no restart.
   - **Approve the server**, when your Tailscale network requires new machines to be approved.
   - **Keep the server signed in** by turning key expiry off; otherwise Tailscale signs it out after 180 days. The card
     lists each Message Link phone by name for the same step.
   - **Only your devices reach it** checks the access rules that apply to the server. Tailscale's default rule, which
     lets every device reach everything, counts as done while your network holds only your own devices. Otherwise the
     card gives the rule to add ([Access rules](#access-rules)), filled in with your login and the server's address.
   - **Sign it for Tailnet Lock** appears only when your network uses Tailnet Lock. **Show the command** gives the
     signing command to run on one of your signing devices. Unraid's Tailscale plugin signs nodes on its Lock page.
   - **Fix it for me** does all of the above except Tailnet Lock. Make an OAuth client in Tailscale (**Settings**,
     **OAuth clients**, with the scopes **Devices: Core** and **Policy File**, both write) and paste its ID and secret
     once. The server keeps them sealed with its keys and never puts them in a backup; **Remove the OAuth client**
     forgets them. It then turns off key expiry for itself and your phones, approves them, adds the rule to your access
     rules when it is missing (it never removes anything), and lists what it changed.
   - **Use another Tailscale account** signs the server out of Tailscale and forgets its machine, so it starts over
     with a new sign-in. Remove the old machine in **Machines**.

   Before the page's first run is done, the sign-in link and the Tailnet Lock key are in the container's log (**Logs**,
   or `docker logs messages-server 2>&1 | grep "tailnet login"`), repeated every 10 minutes while needed. They never go
   to `server.log`. Whoever opens the link chooses the tailnet the server joins, so the link appears only on the page
   or in the container's own output.

When it works, the log says `tailnet state=Running` and `tailnet owner_check=on`.

### Sign in with an auth key

On a headless install, or a server you set up from a script, give the server a Tailscale auth key instead of the link.
Make one in Tailscale's admin console (**Settings**, **Keys**, **Generate auth key**) and set
`MESSAGES_TAILNET_AUTHKEY` to it:

- on Unraid, in the **Tailscale auth key** field (advanced, masked);
- with Compose, as `MESSAGES_TAILNET_AUTHKEY=` in `.env`;
- on Linux, in `/etc/messages-server/environment`;
- on Proxmox, in answer to the install script's question.

The server removes the key from its environment at start and passes it only to its Tailscale helper, on the helper's
standard input, never in an argument or a variable. The key is used only while the server has no Tailscale identity
yet, so clear it once the server is signed in. If Tailscale refuses the key because it expired, was revoked or was used
up, the log says `tailnet authkey refused` and the server offers the sign-in link instead.

### Who gets in

Only devices signed in to Tailscale as the user who signed the server in, which is you, get through. The server's
Tailscale helper turns away another person's device or a tagged device before it reaches the server, and logs
`tailnet connection refused reason=other_user|tagged` for the first one and then one in a hundred. The server then asks
every connection for its device token, as on the home network. Tailnet addresses count as home, so a new device pairs
by asking to join.

That check needs the server's machine to have an owner. A tagged machine has none, so if the server is tagged, the
check is off (`tailnet owner_check=off reason=tagged`) and your access rules alone decide. Every device they let
through counts as home, so it reaches the page's sign-in and can ask to join. A tagged auth key (one made with tags,
such as `tag:server`) makes a tagged machine, so use an untagged key unless your access rules already limit who
reaches the server's port.

### Access rules

Tailscale's default policy lets every device reach every port of every other device. In the admin console, under
**Access controls**, limit the server to its one port, from your devices only. Name its address (from **Machines**)
and give your own account one rule to it, with no other rule, such as the default's `"*"`, reaching it:

```json
"hosts": { "messages-server": "100.x.y.z" },
"grants": [
  { "src": ["you@example.com"], "dst": ["messages-server"], "ip": ["tcp:8787"] }
]
```

### Its identity and logs

The server keeps the machine's identity in the keys volume (`Tailnet/`), so it survives updates and reboots. Turning
Tailscale off leaves the machine offline in your list. To drop it, choose **Use another Tailscale account** on the page
first, then choose **Turn off Tailscale** and remove the machine in **Machines**. A restored keys volume carries the
identity too, so never run it beside the original.

At start the log says `server network listening port=8787 relay=on` and `server tailnet started`. A device that came
through the tailnet is logged as `protocol connection accepted ... via=tailnet`. `tailnet paths direct=N relayed=N`
counts how the active devices reach the server. A phone at home should be direct; a relayed one goes through
Tailscale's relays, which adds a few tens of milliseconds. Tailscale's own logging is turned off, so nothing about your
tailnet is uploaded or kept.

## Notifications on phones

Message Link on Android shows new messages as notifications through a Firebase project of your own, with no relay in
between. Each push is sealed for the phone it goes to, so Google carries it without being able to read it.

Set it up from the server's page. Its **Notifications on phones** card lists the four steps in Firebase's console, then
takes the project's `google-services.json` and a private key from Service accounts, with the server's password. The
server checks that the two files belong to one project with an app for Message Link (`com.wrenchware.messages.dev` or
`com.wrenchware.messages`) and asks Google whether it accepts the key. It then keeps both files in the keys volume
(`push/`) and turns notifications on at once. A phone signs up the next time Message Link on it connects, and the card
then names it. Replacing the files works the same way.

The log shows:

- `push setup outcome=on apps=` when setup succeeds, `outcome=on_unchecked` when Google could not be reached to check
  the key, or `outcome=refused reason=` with nothing changed;
- `push on apps=` at each start;
- `push registered` when a phone signs up;
- `push sent kind=message outcome=sent` for a message while the phone is in the background.

Files put by hand in the data folder's `push/` still work when the keys volume has none. `MESSAGES_PUSH` names one
folder for both.

## Stop and start

Stop the server from the Docker tab, or with `docker stop -t 60 messages-server`. Give it the full 60 seconds so
pending sends finish. The Docker tab, Apply and updates wait only for Settings, Docker, Docker Stop Timeout (10 seconds
unless changed), not for the container's own `--stop-timeout`, so set that to at least 60 seconds.

At start the server signs back in to the accounts it holds, at most 4 times an hour. After a crash it waits first: 1
minute, doubling with each crash in a row, up to 30 minutes. Each restart logs in to Messenger and Instagram again, and
a fast loop of logins is what gets an account checkpointed. While it waits, the log says
`server restore held reason=paced wait_s=...`, and the server still answers devices. A start with no Messenger or
Instagram account to log in does not count (`server restore counted=no`). The first login of accounts moved to this
server counts once for both services.

## Limits

The container starts with limits, so a flood of requests, a runaway browser or a leak can't take the whole server down
with it. `--memory` caps memory, with `--memory-swap` set equal so there is no swap beyond it, and `--pids-limit` caps
threads. The install script sets 4 GB and 2048 threads; Chrome alone takes 0.6 to 1.2 GB and a few hundred threads.

Change them in `install.env` or the environment with `MESSAGES_MEMORY` (such as `3g`) and `MESSAGES_PIDS_LIMIT`. To
cap processor use, set `MESSAGES_CPUS` (such as `2`). It is not set by default, because the script can't know how many
cores the server has. The compose file and the Unraid templates carry the same values.

The server also limits each paired device:

- at most 4 connections open at once; a new one closes the device's oldest;
- 256 requests in flight on a connection; the next is refused as unavailable and can be sent again;
- no more than 64 open connections in all.

## Chrome's sandbox

Chrome runs as the same account that can read the keys volume, so code on a page that broke out of a renderer would
have every service's secrets. Chrome opens Facebook's and Instagram's sign-in pages as well as Google's, so without its
sandbox, such code would reach every sign-in on the server.

Chrome's sandbox is built from user namespaces, and a container with every capability dropped can't make them. So
`install-unraid.sh` by default widens Docker's system call filter by four calls:

```sh
bash /root/messages-server/install-unraid.sh --ghcr
```

The container is started with `docker/messages-server/chrome-seccomp.json` and without
`MESSAGES_CHROMIUM_NO_SANDBOX=1`, and nothing else changes. That profile is Docker's own default seccomp profile, from
github.com/moby/profiles, plus one rule that allows `chroot`, `clone`, `setns` and `unshare` without a capability. The
container is not `--privileged` and gets no `SYS_ADMIN`. Every capability is still dropped and `no-new-privileges`
still holds. The cost is that the container can now create user namespaces, a kernel feature with its own history of
bugs. In exchange, Chrome's renderers are jailed.

Before the server starts Chrome with the sandbox on, it asks the container to make a user namespace. If that fails, it
refuses to start Chrome rather than start it only to fail, and logs
`server google refused reason=sandbox_unavailable detail=userns_disabled|userns_denied|userns_restricted`. Once Chrome
has shown a page, the server reads Chrome's processes from `/proc` and logs one line,
`google chrome sandbox=active renderers=N filtered=N`. `active` means every renderer carries a seccomp filter, which
`--no-sandbox` never gives it; `inactive` or `unknown` means the sandbox is not proven. The line
`server google enabled ... sandbox=on` only records what was asked.

### Community Applications

A Community Applications template can't put `chrome-seccomp.json` on the host, so it turns the sandbox on another way.
`--security-opt=seccomp=unconfined` removes Docker's system call filter for the container instead of widening it by four
calls. The user, `--cap-drop=ALL` and `no-new-privileges` stay, and the server's check before Chrome starts and its
`sandbox=active` line are the same.

### Unraid

On Unraid you need to do nothing if the kernel allows unprivileged user namespaces, which the script checks first.
`cat /proc/sys/user/max_user_namespaces` must print a number above 0, as it does on Unraid's stock kernel. If they are
off, turn them on, or run the script with `--no-chrome-sandbox` to keep Chrome without its sandbox.

### Docker Compose

`compose.yaml` runs Chrome with its sandbox too. Its `security_opt` names `chrome-seccomp.json` beside it, so keep the
two files together. On a kernel without unprivileged user namespaces, or with Ubuntu 24.04's AppArmor rule that
confines them, the log says `sandbox_unavailable` and Chrome doesn't start. Set `MESSAGES_CHROMIUM_NO_SANDBOX=1` in
`.env` to run Chrome without its sandbox.

### Check it

Install as above; the install output shows the `server google` lines. Wait about a minute after Chrome starts and look
for `google chrome sandbox=active` in `docker logs messages-server`. Then sign in as usual and check that the Google
pairing renews. If Chrome does not start, the log says why: `sandbox_unavailable`, or `google chrome start=failed`, with
Chrome's own message in `last-chrome-error.log` on the keys volume. To go back, run the script again with
`--no-chrome-sandbox`; the data and sign-ins stay the same.

## Backups

The server writes its own backups to `/backups` whenever that folder is mapped:

- on Unraid, the template's **Backups** path, `/mnt/user/backups/messages` on a `backups` share;
- with Compose, `MESSAGES_BACKUPS_DIR`;
- on Linux, `/var/lib/messages-server/backups` (`MESSAGES_BACKUPS`);
- on Proxmox, a folder of the Proxmox host.

A server backup holds the history and the server's identity: its certificate, devices and push setup. It never holds a
service sign-in, Messenger's encrypted device or the Tailscale identity, so after restoring one, sign the accounts in
again on the page. Copying the backups folder elsewhere is up to your own backup tool.

For a full copy by hand, keys and sign-ins included, back up only while the container is stopped, and keep every copy
private, never in an exported share. `umask 077` makes the archives readable by root alone. The destinations below are
examples; use a folder that is not shared.

```sh
docker stop -t 60 messages-server
umask 077
mkdir -p /root/messages-backup
# The data (sealed; useless without the keys).
tar -czpf /root/messages-backup/messages-data-$(date +%F).tar.gz -C /mnt/user/appdata messages-server
# The keys, separately: they also hold the Messenger history, so back them up whenever you back up the data.
docker run --rm --network none --user 0:0 --entrypoint /bin/tar -v messages-server-keys:/keys:ro messages-server:local \
  -czpf - -C /keys . > /root/messages-backup/messages-keys-$(date +%F).tar.gz
chmod 600 /root/messages-backup/*.tar.gz
docker start messages-server
```

The keys archive opens everything in the data archive, so keep it apart from the data archive (for example on a USB
stick) and never on a share. It also holds the Messenger device and history, so restore it only to this server. Never
run two servers from the same data at once, such as a restored copy beside the original. They would be the same
Messenger device in two places.

After restoring a backup, remove again any device you removed since that backup was made. The server refuses a device
list older than the one it last wrote while the keys volume still remembers that list, but a restored keys volume
forgets it too.

## Starting the shared choices over

The server keeps every device's pins, names, drafts, labels and saved messages in its shared space. One command starts
that space over. It removes only the server's shared choices (`Server/shared.db` and `Server/space.protected`);
sign-ins, keys and paired devices stay.

Stop the container, run it once by hand with a terminal, type `RESET` when asked, then start it again. The reset runs
from the image the container itself runs, not a guessed name that may be an older build, and with no network:

```sh
docker stop -t 60 messages-server
docker run --rm -it --network none --user 2787:2787 -v /mnt/user/appdata/messages-server:/data -e MESSAGES_DATA=/data \
  "$(docker inspect -f '{{.Config.Image}}' messages-server)" --reset-space
docker start messages-server
```

The reset refuses:

- while the server is running;
- without a terminal (`-it`);
- while the shared state still holds a scheduled message or a send that may not have gone through. It names how many;
  send or cancel them from Message Link first;
- if anything but `RESET` is typed.

The server rejects an argument it does not know, so a typo can't start a full server.

Keep every other device closed, such as Message Link on a second PC or a phone, until the server is running again. A
device that is connected while the space is empty writes its own choices back into it.

## Troubleshooting

### Every ghcr.io pull is denied

Don't log Docker in to ghcr.io for this image. A saved ghcr.io login that has expired makes GitHub refuse every ghcr.io
pull, public images included. As seen in November 2026, the pull fails with `denied: denied`, and every ghcr.io
container shows "not available" on Unraid's Docker tab. `docker logout ghcr.io` removes the login. Also remove any line
that restores the login at boot, such as one in `/boot/config/go`. Unraid's credential lookup is in
[DockerClient.php](https://github.com/unraid/webgui/blob/26eb1b5c1d547ddbf44a38e63956ba24f659098b/emhttp/plugins/dynamix.docker.manager/include/DockerClient.php).

### The server refuses to start with `key_missing` or `key_mismatch`

If the keys volume is lost, for example when `docker.img` is recreated, the server refuses to start with the old data
and logs `key_missing`. Nothing leaks, but this server's Messenger history is gone with the keys. Clear the data folder,
then sign in and pair again. A keys volume from another server is refused too, with `key_mismatch`. Back up the keys
volume ([Backups](#backups)) to keep the history.

### Chrome doesn't start

If the log says `sandbox_unavailable`, the kernel won't give Chrome the user namespaces its sandbox needs. See
[Chrome's sandbox](#chromes-sandbox) for how to turn them on or run Chrome without its sandbox. For
`google chrome start=failed`, Chrome's own message is in `last-chrome-error.log` on the keys volume.

### Forgot the page's password

Set `MESSAGES_ADMIN_PASSWORD` ([Set the password where the server is installed](#set-the-password-where-the-server-is-installed))
and start the server again. That password wins over the kept one.

## Publishing the image

This section is for maintainers, and for anyone who publishes images from their own copy of this repository. Local
builds remain the install script's default. The Community Applications listing is described in `docs/release.md`,
"Community Applications listing".

### Publish from a copy of this repository

1. Turn on GitHub Actions for the repository. In the `messages-server` package's settings, under **Manage Actions
   access**, add the repository with the **Admin** role. The workflows publish with each job's own `GITHUB_TOKEN`,
   which lives only while the job runs. Write lets the token push, and Admin also lets it delete old images. No
   registry token is kept as a secret, so none can leak from a workflow on another branch.
2. Run **Message Link Server image** from Actions on `main`, or wait for the next push to `main`. The workflow builds
   the Linux x64 image on every push to `main` and each Sunday at 06:23 UTC. Runs from other branches can't publish.
3. Make the `messages-server` package **Public** (its Package settings, Change visibility). GHCR creates new packages
   private. Servers pull `latest` with no login, so the workflow refuses to publish while `latest` can't be pulled that
   way, and it never changes the visibility itself. The package is public because its source is public; a private
   package would need a pull token, and when that token expired, servers would stop updating.

[GitHub's Container registry guide](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-container-registry)
covers authentication, scopes and default visibility.

### Signatures

Every build is signed keylessly with [cosign](https://docs.sigstore.dev/cosign/signing/overview/). Sigstore certifies
the run's GitHub identity, and the signature goes to Sigstore's public log with the repository, workflow, commit and
run. The promote workflow moves `latest` only to an image this repository's image workflow signed on `main`.

Package access is granted to the repository, not to a branch. A workflow on another branch, or the account that owns
the package, could still push `latest` directly; a signature check shows whether the image `latest` names was signed.
`install-unraid.sh --ghcr` runs that check. To run it yourself:

```sh
cosign verify ghcr.io/wrenchware/messages-server:latest \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  --certificate-identity https://github.com/wrenchware/message-link/.github/workflows/messages-server.yml@refs/heads/main
```

### What each build refreshes

Each build reuses the cached helpers and locked .NET dependencies, installs the runtime packages again and sets a new
`CHROME_REFRESH`, so it fetches the newest stable Chrome. The weekly schedule therefore refreshes Chrome and the base
image's own packages (`apt-get upgrade` in both runtime stages). It does not move the pinned base-image digests or the
.NET and Go versions; those need source changes, and Dependabot opens a pull request when one moves.

The workflow keeps only the newest three images and deletes older ones with their signatures, which needs the Admin
role from step 1.
