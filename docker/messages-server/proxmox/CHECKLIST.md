# Checking install-proxmox.sh on a Proxmox host

A test run of `install-proxmox.sh` on a fresh container, from nothing to a phone joined and a Facebook test account
signed in. Use a Facebook test account only: sign no real account in on this test server, and send nothing anywhere but
a Messenger test thread set aside for tests. Each "Expected" line says what a working run shows, and each "Report" line
lists what to record. Open a GitHub issue for the run and attach the results there. The repository's issues are
public, so leave out sign-in links and blur email addresses first.

The setup code, the first-run steps and the QR code (part 3) come with the server's first run and the Tailscale
screen. With a package from before them, set the page password at the script's question instead, sign Tailscale
in with the link the script prints, and add the phone with the pairing code.

The script and the package come from the newest stable release; a promotion publishes both (`docs/release.md`,
"Server image channels"). To try a build that isn't released yet, build the package
`messages-server-<version>-linux-x64.tar.gz` and its `.sha256` with `tools\Build-ServerTarball.ps1` (they land in
`artifacts\server-tarball`), copy them to the host with the script, and use `--tarball`. The nightly update then
leaves that package alone.

Have ready:

- a phone with the regular Message Link app (`com.wrenchware.messages`, sideloaded with
  `android\Build.ps1 -Release -Install -Device <serial>`), never the `.dev` build;
- a Google account that has never used Tailscale or Firebase;
- a PC browser signed in as that account only, in a fresh browser profile so no other account's sign-in is offered;
- a folder for screenshots.

Take a screenshot of every Tailscale and Firebase page and every step on the server's page, for the website's guides.
On Windows, press Win+Shift+S, take the window, and save it into the folder, numbered in order (`01-...png`). Don't
hide the email or project ID while taking them; blur them afterwards, before you attach or publish anything.

## 1. Make the container

1. In the Proxmox web interface, open the node's **Shell** and run:
   `bash -c "$(curl -fsSL --proto '=https' --tlsv1.2 https://github.com/wrenchware/message-link/releases/latest/download/install-proxmox.sh)"`
   For an unreleased build, run `bash /root/install-proxmox.sh --tarball /root/messages-server-<version>-linux-x64.tar.gz` instead.
2. Expected: a blue dialog box titled "Message Link Server <version>" offering **Default** and **Advanced**. Choose
   **Advanced** and take every default with Enter, with two exceptions. For the backups folder, give a test folder
   such as `/mnt/messages-backups-test`. Leave the Tailscale auth key and the page password empty (Enter). Expected:
   the storages and bridges are lists to pick from, and both secrets show as stars.
3. Expected: one last box listing what it will make, with **Make it** and **Cancel**. Choose **Make it**.
4. Expected: a line per step, each ending with a check mark, and no apt or download noise.
5. Note how long it took, whether any box was cut off or hard to read, and whether any question was unclear.

Report the last 20 lines it printed, leaving out the Tailscale link. The setup code and pairing code there are for a
test server and expire. Also report anything it stopped on, and whether **Default** with **Cancel** on the next box
ends with "Nothing was changed." (try it once before the real run).

## 2. The container

In the host's shell (`<id>` is the container's number it printed):

```sh
pct config <id> | grep -E 'features|unprivileged|mp0|tags'
pct exec <id> -- systemctl is-active messages-server messages-server-update.timer
pct exec <id> -- journalctl -u messages-server --no-pager -o cat | grep -E 'server google|google chrome|sandbox|tailnet state|server started|refused'
pct exec <id> -- stat -c '%U %a %n' /var/lib/messages-server/backups
ls -ln /mnt/messages-backups-test -d
pct exec <id> -- cat /etc/messages-server/update
```

Also open the container's **Summary** in the web interface. Expected: notes headed "Message Link Server" with the page's
address as a link, the guide's link and the update command, shown as formatted text.

Report all of it. The run checks two things in particular:

- **Chrome's sandbox in an unprivileged container.** Expected: `server google enabled browser=chrome sandbox=on`, then,
  about a minute after Chrome starts, `google chrome sandbox=active`. If it says `sandbox_unavailable detail=...`,
  report the detail word and the output of
  `cat /proc/sys/user/max_user_namespaces /proc/sys/kernel/apparmor_restrict_unprivileged_userns` on the host. Do not
  turn the sandbox off to make it start.
- **The backups folder.** Expected: owned by `messages-server` with mode 700 inside the container, and by `102787`
  on the host.

## 3. The page and the setup

1. On the PC, open the page address it printed (`https://<address>:8787/`). Accept the certificate warning once.
2. Enter the setup code and choose the page's password.
3. Follow the page's first-run steps:
   - At **Tailscale**, sign in with your own Tailscale account. Expected: the step turns green with no reload, and the
     machine `messages-server` appears in Tailscale's admin console. Report anything the checklist on that step says
     is left.
   - At **Accounts**, connect Facebook (Messenger) with the test account only. Report whether the sign-in window
     showed and finished, and any "Was this you?" prompt.
   - Skip Google this time unless the sandbox line above said `active`; if it did, report whether the Google sign-in
     screen shows on the page (do not sign a real Google account in).
4. On the page, choose **Add a phone** to show the QR code. On the phone, scan it in Message Link. Expected: the phone
   signs in to Tailscale, joins without typing a code, and shows the test account's conversations.
5. On the phone, open the Messenger test thread and send one message there. Nowhere else.

Report: each step's result, the time from scanning to conversations shown, and the phone's Settings, Tailscale section
(direct or relayed).

## 4. Running it again (update)

Run the same command again. Expected: a box "Update Message Link Server" naming the container, then a check-mark line
per step, and the server comes back with the test account still signed in and the phone still joined (no new
pairing). Report what it printed.

## 5. The nightly update and backups

```sh
pct exec <id> -- update
ls -l /mnt/messages-backups-test
```

Expected from `update`: "the installed release is the newest." (installed from the release), or "no release address"
(installed with `--tarball`), and with Google on a line about Chrome. Report the lines, and whether a backup file
appears in the test folder after the page's backups step has been run.

## 5b. Notifications (Firebase)

After part 3 (a phone joined). Follow only what the page says, and its "See these steps with pictures" link, as a new
user would. Take a screenshot of each page on the way. Start a stopwatch.

1. On the page, open the notifications step (the checklist, or Manage, Notifications).
2. Choose **Open Firebase**, signed in as the Google account kept for this run. Add a project named as the page says.
   Expected: Firebase shows its terms once (the first time on this account), and Google Analytics can be turned off.
3. Add an Android app with the one package name the page shows (`com.wrenchware.messages`, its Copy button). Skip the
   steps after it's registered.
4. In **Project settings**, **General**, download `google-services.json`. In **Service accounts**, choose **Generate
   new private key**.
5. Drop both files on the page, in either order, and turn notifications on.
6. Expected: the test push says "Arrived on <phone>", and the phone shows a notification. Nothing on the page or the
   phone mentions a second app or `.dev`.
7. Close Message Link on the phone (swipe it away), then have something arrive in the test thread (the test account,
   from another device). Expected: a notification with the app closed.

Report: the time from Open Firebase to "Arrived", every moment of doubt (a button not where the page said, a word the
page didn't explain, a Firebase screen the page didn't mention), and what the page and the phone showed.

## 6. Messenger and Instagram signed in from the Windows app

The server's own Chrome signs Messenger and Instagram in, shown in the Windows app's window, on a throwaway profile
that is deleted afterwards. **Facebook test account only.** Instagram is never signed in here, because there is no
Instagram test account, so its part stops at the login page.

Needs: a package and a Windows build from the same commit (protocol 27), Google on in the container (the sandbox line
in part 2 says `server google enabled browser=chrome`), and the Facebook test account signed out of the server (on the
page, or skip part 3's Facebook step).

1. On the PC, start the isolated development copy (`powershell -NoProfile -File tools\Run-DevBuild.ps1`), never the
   installed app. In **Settings**, **Connections**, **Message Link Server**, **Manage…**, join this test server
   (**Ask to join**, then approve on the page). The order devices joined in makes no difference.
2. In a second shell on the Proxmox host, follow the log:
   `pct exec <id> -- journalctl -u messages-server -f -o cat | grep -E 'remote sign-in|google chrome|server sign-in'`
3. **Cancel.** In the dev copy's **Settings**, **Connections**, choose **Connect** for Messenger. Expected: a window
   titled "Sign in to Facebook" saying "This is Message Link Server's own browser. Sign in to Facebook here, then
   choose Done.", showing facebook.com's login page with an address bar, and the buttons **Done** and **Cancel**.
   Choose **Cancel**, then try once more and close the window with its X instead. Expected each time: "Facebook
   sign-in was canceled.", `remote sign-in service=messenger outcome=cancelled reason=client`, `keys/SignIn` empty
   (below), and the server's Google sign-in, if any, still working.
4. **Done too early.** Connect again and choose **Done** on the login page without signing in. Expected: the window
   closes, Settings says "The Facebook sign-in didn't finish. Choose Connect to try again.", the log has
   `remote sign-in service=messenger outcome=refused reason=missing_cookies`, and
   `pct exec <id> -- ls -A /var/lib/messages-server/keys/SignIn` prints nothing.
5. **Messenger.** Connect once more.
   - Sign in with the Facebook test account. Answer anything Facebook asks (a code, "Was this you?" on the test
     account's phone, "Trust this browser"). Note each prompt Facebook showed, in order.
   - Choose **Done** only once Facebook shows its home page. The header changes to "Finishing the sign-in on Message
     Link Server…" and the window closes.
   - Expected in Settings: "Loading the Messenger inbox…", "Connected. Turning on encrypted conversations…", then
     "Connected. N conversations joined your chat list. Encrypted conversations are on too: …".
   - Expected in the log, in this order, with nothing that carries a name, an ID or a cookie:
     ```
     remote sign-in service=messenger outcome=started reason=none
     remote sign-in service=messenger outcome=signed_in reason=none
     remote sign-in service=messenger outcome=connected reason=none
     remote sign-in service=messenger outcome=encryption reason=on
     ```
     with `google chrome started` lines between them (Chrome on the throwaway profile, then back on the Google
     profile if one is kept). `reason=e2ee_...` or `reason=TimeoutException` on the last line means encryption did not
     turn on: report it, do not press its Settings button more than once.
   - `pct exec <id> -- ls -A /var/lib/messages-server/keys/SignIn` prints nothing (the profile is gone).
   - On the test account's phone, open Facebook's Settings, Security and login, Where you're logged in. Report what
     the new session is called and where Facebook places it; it should be the server's address, not the PC's.
6. **Instagram, without signing in.** Choose **Connect** for Instagram. Expected: "Sign in to Instagram" at
   Instagram's login page. Do not sign in to any account. Click the address bar, type `instagram.com/direct/inbox/`
   and press Enter. Expected: Chrome's "blocked" page, because the inbox never loads in the server's browser. Then
   choose **Cancel**. Expected: `remote sign-in service=instagram outcome=cancelled reason=client`.

If Connect opens this PC's own Facebook or Instagram window instead of the server's, the server is not offering the
sign-in. Report the output of `pct exec <id> -- journalctl -u messages-server --no-pager -o cat | grep -E 'remote_signin refused|server google'`.

Report: each step's result, Facebook's prompts and how long from Done to "Connected", the log lines, and anything in
the window that looked wrong (a frozen picture, keys that did not type, the Done button doing nothing).

## 7. Remove it

1. On the page, remove the Facebook test account (so Facebook forgets the server's device).
2. Remove the `messages-server` machine in Tailscale's admin console.
3. `pct stop <id> && pct destroy <id>`, then `rm -rf /mnt/messages-backups-test`.
4. Remove the phone's node in the test Google account's Tailscale, the Firebase project (unless you keep it for the
   next run), and the sideloaded app if you don't need it.

Report anything that was left behind.
