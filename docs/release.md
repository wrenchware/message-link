# Store package and release

How a Windows release is built, checked and packaged, how the source of a build is published, and how the Linux
server image and package reach their channels. The Windows SDK (makeappx, makepri, signtool) is required.

## The Store package

The Store package is the only Windows form. A Store uninstall runs none of the app's code, so the app keeps nothing
outside its data folder and an uninstall leaves nothing behind.

`installer\Publish-App.ps1` publishes Release x64 to `artifacts\publish`. It requires all four helper binaries, each built
from its current source: every `Build.ps1` writes `bin\<exe>.source-sha256` (`tools\HelperStamp.ps1`), and the publish
refuses, naming each one, a helper whose stamp is missing or stale. It also requires all 13 `.xbf` files, `MessageLink.pri`
and the license and notice files, regenerating the third-party listing in `THIRD_PARTY_NOTICES.md` from the helpers'
embedded module lists and the lock files (`tools\New-ThirdPartyNotices.ps1`, deterministic, about 1.5 s; commit the file
whenever it changes), publishes .NET and the Windows App Runtime self-contained (about 116 MB), and refuses a publish still
holding a `MessageLink.App*` file. Bump `<Version>` in `src\MessageLink.App\MessageLink.App.csproj` for an application
release. The publish gate also requires `SMBLibrary.dll` and its license texts, replacement notice and exact source archive
in `licenses\SMBLibrary`. `installer\New-AppIcon.ps1` regenerates `Assets\AppIcon.ico` from `assets\app-icon.png`.

`installer\Build-StorePackage.ps1` makes `artifacts\store\MessageLink-Store-<version>.msix` from that folder (the upload
file, unsigned: the Store signs what it publishes) and, with `-StoreIdentityTest`, `MessageLink-StoreSigned-<version>.msix`
with its `.cer`: the same package signed for sideloading. `tools\Test-StorePackage.ps1` installs the StoreSigned copy
into Windows Sandbox and runs the certification kit; it puts a window on screen for several minutes.

mlink, Message Link in a terminal (`src\MessageLink.Terminal`), ships in two places. The publish takes its Windows build
(the app's Windows framework, ahead of time) beside the app and the server, refusing any shared file that differs, and the
Store package declares the `mlink.exe` alias and a Windows Terminal extension whose fragment `Build-StorePackage.ps1` prints
with `mlink terminal-profile --print --packaged`. The server image and `tools\Build-ServerTarball.ps1` carry its linux-x64
build beside `messages-server`, linked as `/usr/local/bin/mlink` (`docker exec -it messages-server mlink`).

The Store package installs its own Store updates through the Store's API. It starts with Windows and lives in the tray,
and the Store cannot replace a package in use, so it asks the Store about once a day, downloads silently, installs once
it is in the tray with nothing pending, and comes back in the tray (`docs/research/store-updates.md`). The sideloaded
StoreSigned package never asks.

## The test certificate

Every StoreSigned build is signed with one test certificate kept on the build PC, so a PC trusts it once rather than
once per release. `Build-StorePackage.ps1 -StoreIdentityTest` finds it in `Cert:\CurrentUser\My` by its friendly name,
"Message Link test signing", and its subject (the Store publisher's), and makes it the first time: five years, code
signing only, its private key not exportable. The private key never leaves the build PC; only the public `.cer` goes
beside each package. When the certificate kept has under 60 days left, the build makes a new one and warns, and every
PC then trusts the new `.cer` once more.

A PC trusts it from an elevated prompt:
`Import-Certificate -FilePath <cer> -CertStoreLocation Cert:\LocalMachine\TrustedPeople`. The user store is refused
(0x800B0109). `installer\Install Message Link.txt` gives the install steps for a person receiving the package, and the
command that removes earlier per-release certificates: everything with the Store publisher's subject except the current
thumbprint, which is filled in when the package is copied out.

## Installing the test package

Build it with `installer\Build-StorePackage.ps1 -StoreIdentityTest` (or `-SkipPublish` over a publish already made).
Stop Message Link first (`tools\Stop-MessageLink.ps1 -Installed`, or quit from the tray), then, once its certificate is trusted,
`Add-AppxPackage -Path artifacts\store\MessageLink-StoreSigned-<version>.0.msix`, which needs no elevation. It upgrades
an earlier test package in place. Its data is in the package's LocalState, and nothing updates it. Remove the test
package before a real Store install (`installer\Build-StorePackage.ps1`, header).

## Release.ps1

`tools\Release.ps1 -Bump` runs steps 1 to 4 of [After application changes](#after-application-changes) in order (stop
the app and helpers, bump the version, rebuild only stale helpers, build, harness, the probes named by `-Probes` (none by
default), the Store packages) and stops at the first failure, naming the step. `-KnownProbeFailure "photo send
confirmation"` continues past known flaky probes, named by text from their FAIL line; any other failure stops the
release. `-NoProbes -NoPackage` is a quick build-and-harness check, never a release. `-Suites Bubble` runs only the
named harness suites, for a release whose changes touch only the Windows app's look. Steps 5 to 7, the docs, the commit
and its tag, stay by hand.

## Source offer

The helpers link AGPL code (the mautrix bridges), and the code written here is AGPL-3.0-or-later (`LICENSE`), so every
build that ships points at its own source in this repository (`Core\Services\SourceCode.cs`):

- A server image's page links to the commit it was built from (the image's `MESSAGES_REVISION`), which is on `main`.
- Settings > About's "View source" opens the release's `v<version>` tag. The release commit comes after `Release.ps1`,
  so the tag is made by hand once it is pushed (step 7 below); until then the link finds no tag.
- Builds made before the move to this repository link to `wrenchware/message-link-source`, which is archived with its
  tags and releases.
- Code and comments never name the tools a change was written or reviewed with: `.github/scripts/word-check.py` refuses
  them, and a generated image carrying C2PA provenance, in CI on every push and pull request and in the harness's
  `ProvenanceChecks`. It keeps the words only as digests. A generated image has its C2PA chunks removed, pixels
  unchanged, before it is added.

## Server image channels

The image has one tag: every build becomes `latest`. A Windows release ships the newest code of `main` with no wait,
its server included, so holding the Linux server back for a separate stable channel buys nothing; the full harness
gates every push to `main` either way.

Every workflow runs on GitHub's hosted runners (`ubuntu-24.04`), which a public repository uses at no charge. The
publishing workflows (image, promote, website, upstream watch) run only in `wrenchware/message-link`, on pushes to
`main`, schedules and Run workflow, never on pull requests: forks and the private archive build nothing. The image is
built by a BuildKit container on the runner, with the Actions cache (`type=gha`) carrying its layers between builds;
packaging reads the image's files through a BuildKit container of its own (`package-linux.sh`). Pull requests run only
`checks.yml`, which has no secrets.

- **Every build.** `.github/workflows/messages-server.yml` publishes the build's exact tag `:sha-<commit>-run-<run>-<attempt>`
  alone for every push to `main` that touches the image, and for Sunday's Chrome rebuild. Its `stable` job then
  calls `messages-server-promote.yml` with that exact tag, once the image is published, which moves
  `latest` and publishes the Linux package (below). The exact tag is the build's fixed name, which a rollback gives.
- **Stable.** `latest`: the Community Applications template and `install-unraid.sh` follow it. It moves
  only through `.github/workflows/messages-server-promote.yml`: called by every build, or by hand to roll back (Actions,
  "Message Link Server promote", Run workflow on `main`, with a build's exact tag or digest). It points `latest` at that
  image's digest with `docker buildx imagetools create`, with no rebuild, then checks it names that digest. It refuses an
  image that no run of the image workflow on `main` published, a commit no longer on `main`, anything but an image index
  (the form copied unchanged), and an image this repository's image workflow did not sign on `main` at its tag's commit
  (keyless cosign; builds signed under the earlier repository can't be rolled back to). It moves `latest` and publishes
  the Linux release with the run's own token, reads the signing key from the `release` environment, and runs in the image
  workflow's concurrency group (a build's call inside its caller's run), so it never meets a build. GitHub cancels a
  waiting run when another joins the group, so a rollback cancelled that way is run again. A rollback to a build before
  protocol 35 finds the refused sends' warnings renamed from `outbox:` to `refused:`: it hands no device the ones made
  before it, a device that still shows one is told a dismissal worked while the warning stays, and they come back once
  the server is on 35 again. Warnings it makes itself are renamed then.
- **Linux package.** Each move of stable also publishes that image's Linux package as a release of this repository, at
  a `server-<12 hex>` tag made at the image's commit, titled "Message Link Server <version>" and marked latest. Its files: `messages-server-<version>-linux-x64.tar.gz` and its `.sha256`, the same package as
  `messages-server-linux-x64.tar.gz` and its `.sha256`, and that commit's `install-proxmox.sh`. The programs are the
  image's own `/app`, not a rebuild, with the install files of the same commit, laid out as
  `tools/Build-ServerTarball.ps1` lays them out (`docker/messages-server/release/package-linux.sh`; the release is
  `publish-linux.sh`'s). `install-proxmox.sh` and the Linux nightly update use the stable addresses:
  - `https://github.com/wrenchware/message-link/releases/latest/download/messages-server-linux-x64.tar.gz` (and
    `.sha256`)
  - `https://github.com/wrenchware/message-link/releases/latest/download/install-proxmox.sh`

  Hosts installed before the move follow `wrenchware/message-link-source` and keep its last release until
  `install-proxmox.sh`, or the new package's `install.sh`, is run again, which moves that address to this one. Any
  other release made here is never marked latest, since these addresses follow latest.

  The job's token and the package are checked before any tag moves, and the release is published after the stable
  tags are verified. The release is made as a draft, every file is added to it, and only then is it published as latest,
  so a published release always holds every file: the repository's immutable releases let nothing be added to, replaced
  in or removed from a published release, nor its tag moved. A release that exists already is only marked latest again,
  its files untouched, so servers comparing the `.sha256` don't reinstall. If publishing fails after `latest` moved, the
  run is red: re-run the failed job, which points `latest` at the same digest again, adds the files its draft lacks and
  publishes it. A draft left with a file of other bytes is deleted on GitHub before the re-run.
- **Dry run.** Run workflow with "Dry run" ticked builds and checks the package from the given build and keeps it as
  the run's artifact `messages-server-linux-x64` for seven days. It moves no tag, publishes nothing and stays out of the
  image workflow's concurrency group, so it never cancels a waiting build.
- **Package signing key.** Every Linux package carries an SSH signature (`.sig`, namespace `message-link-package`) by the
  key in the secret `MESSAGES_PACKAGE_SIGNING_KEY` of the `release` environment, whose deployment branches are `main`
  alone; it is never committed. `update.sh` and `install-proxmox.sh` carry
  the public key (`signer=`) and install nothing it didn't sign: the `.sha256` comes from the same release as the
  package, so it says only that the download is whole. A new key means changing `signer=` in both, and servers take it
  with the first package signed by the old key.
- Sunday's Chrome rebuild moves stable too, so stable carries that week's Chrome. A rebuild of a commit whose Linux
  release exists only marks it latest again.
- If a build's `stable` job fails, `latest` stays on the last build that passed: re-run the failed job.
- Rolling back is running the promote workflow by hand with an older build while the package still has it: the cleanup
  keeps the newest three images, every image of the last ten days, and whatever `latest` names. Its Linux release
  becomes the latest again (made if it is missing). A Linux host's nightly update refuses an older version than it
  runs, so a host takes a rolled-back package only with `MESSAGES_ALLOW_OLDER=1` in `/etc/messages-server/update`.

## Community Applications listing

`docker/messages-server/unraid/ca/` is the whole content of a separate public template repository,
`wrenchware/unraid-templates` (Unraid's own starter, https://github.com/unraid/unraid-community-apps-starter, has the same
layout: `LICENSE`, `ca_profile.xml` and `templates/` at the root). It is not this repository: this one carries the
local-build template too, and Community Applications refuses two templates of one name in a repository. Requirements,
as of November 2026, at https://ca.unraid.net/submit/new and its help pages: a public, active GitHub repository with an
OSI-approved license, `ca_profile.xml` with a non-empty `<Profile>`, valid templates, and 2FA on the GitHub account
(https://forums.unraid.net/topic/87144-ca-application-policies-notes/, item 4). No rule there covers seccomp, named
volumes or `--user`; a support forum thread is recommended, not required.

The listing installs like any other app, with no step on Unraid's console:

- `/data` and `/keys` are Docker volumes. A volume takes the owner of the image's folder (2787); a host folder does
  not, because Unraid's Docker manager makes a missing one owned by 99:100 (`xmlToCommand` in unraid/webgui's
  `Helpers.php`) and the server could not write to it.
- Chrome keeps its sandbox through `--security-opt=seccomp=unconfined`. `chrome-seccomp.json` would be narrower, but a
  template cannot put a file on the host. Chrome opens Facebook's and Instagram's pages as well as Google's, so running
  it without its sandbox is not the default. The container keeps `--user`, `--cap-drop=ALL` and `no-new-privileges`.
  Chrome's sandbox needs unprivileged user namespaces, which Unraid's kernel allows (verified in October 2026 with the
  narrower profile). The cost: code already running as the server's account reaches more of the kernel (mount inside a
  user namespace, io_uring, keyctl), and with no userns-remap a kernel exploit is root on the host. Without the sandbox
  a renderer exploit has every sign-in at once. The listing keeps the sandbox because it needs no step on the host.
- The volumes count against `docker.img` (20 GB by default), so history and Chrome's profile do too, and Unraid's
  appdata backups never see them; the server's own backups are the backup.
- Unraid stops a container after Settings > Docker > Docker Stop Timeout (10 s unless changed), not its own
  `--stop-timeout` (`DockerClient.php` `stopContainer`), so the Overview's first step sets it to 60.
- `/backups` is optional and blank: Unraid skips a Path whose value and default are both empty, and the page offers a
  network share, which needs no mapping.

Unraid saves the template's values when a person installs and never refreshes them from the listing (`updateUserTemplate`
in `DockerClient.php` returns at once), so a changed default reaches new installs only.

Never install the listing on an Unraid that already runs `install-unraid.sh`'s container: it would reuse that
server's `messages-server-keys` volume. Try it on another machine.

Before submitting, in order:

1. The image the listing pulls (`latest`) is the newest build (above), from a `main` that has passed the full harness.
2. The `messages-server` package is public, and the image workflow's "Refuse an existing package that is not public"
   step stops a build if it ever turns private again.
3. The maintainer creates `wrenchware/unraid-templates` (public, issues on), and copies
   `docker/messages-server/unraid/ca/` into its root.
4. The maintainer submits it at https://ca.unraid.net/submit/new (sign in with an Unraid account, then the repository's
   address; the portal validates and scans it). Approved apps appear after the next catalog build.

## community-scripts listing

Message Link Server is a candidate for the Proxmox VE community scripts (https://community-scripts.org/scripts), but
not eligible yet. Requirements, as of November 2026:

- New scripts go to the testing repository https://github.com/community-scripts/DevScripts (ProxmoxVED until renamed),
  never straight to ProxmoxVE, whose `CONTRIBUTING.md` closes such pull requests unreviewed. Testers report in an issue
  and on Discord; maintainers then move the script to ProxmoxVE.
- The app: at least six months old, actively maintained, 1,000+ GitHub stars, official release tarballs (DevScripts'
  `.github/pull_request_template.md`, "Application Requirements"; `unmet-pr-close.yml` flags a pull request without
  them). Maintainers close below that: "No 1k stars" (DevScripts #2556), "1k stars (for live) or 600 to begin our check"
  (#2482), and #2515, an author's own app: "0 Stars, First release yesterday. Just a call to your own install.sh."
  The earlier source repository, `wrenchware/message-link-source`, had no stars in November 2026, a month after it went
  public.
- The format (DevScripts' `AGENTS.md`): `ct/<app>.sh` sources their engine (https://github.com/community-scripts/core),
  sets the container's resources and defines only `update_script` (`check_for_gh_release`, then
  `fetch_and_deploy_gh_release`); `install/<app>-install.sh` uses their helpers only (`setup_deb822_repo` for an apt
  repository, `msg_info`/`msg_ok`, the `motd_ssh`, `customize`, `cleanup_lxc` footer); `json/<app>.json` feeds the
  website (at most three short notes; `app_vars` for answers given up front, read from exported `var_*` variables). No
  functions of their own, no comments past the header, no calling an install script of the app's own, no Docker, and
  no service account: the app runs as root, since the container is the boundary.
- What fits already: Chrome from Google's repository (their FlareSolverr script does the same), nesting (their engine's
  default, `ui/defaults.func`), a large prebuilt package (the stable release, "Server image channels"), the door's
  userspace Tailscale.
- What would need saying in the pull request: Chrome refuses its sandbox as root, and the server never runs Chrome
  without it, so the service needs an account of its own, a deviation their rules allow only when stated.
- Their pull request template asks which AI models helped write the script, and the answer must be accurate.

Until then `install-proxmox.sh` is the way in, and the website guide's first choice. If a listing is ever accepted,
its script installs the same release, and the guide can lead with it.

## After application changes

1. Stop Message Link and its helpers (`tools\Stop-MessageLink.ps1`) and bump the version.
2. Build the affected helpers and the full solution, and run the full contract harness.
3. Run the native probes the changes touch (`docs/probes.md`).
4. Build the Store packages (`installer\Build-StorePackage.ps1 -StoreIdentityTest`; Windows cannot replace a package
   whose programs are running, hence step 1).
5. Update what the code cannot say, and nothing else: `docs/PROVIDERS.md`, `docs/research/` and the in-app guide
   (`src/MessageLink.Presentation/Help/guide.md`) where the change made them wrong.
6. Commit focused changes and push `main` without force-pushing.
7. Tag the release commit `v<version>` and push the tag (`git tag v<version> <commit>`, `git push origin v<version>`):
   Settings > About's "View source" opens it.
8. Leave Message Link and all helpers closed after installation.
