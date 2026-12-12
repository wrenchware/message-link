# Store package and release

How a Windows release is built, checked and packaged, how the source of a build is published, and how the Linux
server image and package reach their channels. The Windows SDK (makeappx, makepri, signtool) is required.

## The Store package

The Store package is the only Windows form. A Store uninstall runs none of the app's code, so the app keeps nothing
outside its data folder and an uninstall leaves nothing behind.

`installer\Publish-App.ps1` publishes Release x64 to `artifacts\publish`. Bump `<Version>` in
`src\MessageLink.App\MessageLink.App.csproj` for an application release. The publish refuses to run unless these are
present:

- All four helper binaries, each built from its current source. Every `Build.ps1` writes `bin\<exe>.source-sha256`
  (`tools\HelperStamp.ps1`), and the publish names each helper whose stamp is missing or stale.
- All 13 `.xbf` files and `MessageLink.pri`.
- The license and notice files. The publish regenerates the third-party listing in `THIRD_PARTY_NOTICES.md` from the
  helpers' embedded module lists and the lock files (`tools\New-ThirdPartyNotices.ps1`, deterministic, about 1.5 s).
  Commit the file whenever it changes.
- `SMBLibrary.dll`, with its license texts, replacement notice and exact source archive in `licenses\SMBLibrary`.

It publishes .NET and the Windows App Runtime self-contained (about 116 MB), and it refuses a publish folder that still
holds a `MessageLink.App*` file. `installer\New-AppIcon.ps1` regenerates `Assets\AppIcon.ico` from
`assets\app-icon.png`.

`installer\Build-StorePackage.ps1` makes `artifacts\store\MessageLink-Store-<version>.msix` from that folder. This is
the upload file, and it is unsigned because the Store signs what it publishes. With `-StoreIdentityTest` the script
also makes `MessageLink-StoreSigned-<version>.msix` and its `.cer`, the same package signed for sideloading.
`tools\Test-StorePackage.ps1` installs the StoreSigned copy into Windows Sandbox and runs the certification kit. It puts
a window on screen for several minutes.

mlink, Message Link in a terminal (`src\MessageLink.Terminal`), ships in two places:

- On Windows, the publish puts its build (ahead-of-time compiled, on the app's Windows framework) beside the app and
  the server, and refuses any shared file that differs. The Store package declares the `mlink.exe` alias and a Windows
  Terminal extension. `Build-StorePackage.ps1` prints the extension's fragment with
  `mlink terminal-profile --print --packaged`.
- On Linux, the server image and `tools\Build-ServerTarball.ps1` carry its linux-x64 build beside `messages-server`,
  linked as `/usr/local/bin/mlink` (`docker exec -it messages-server mlink`).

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

`tools\Release.ps1 -Bump` runs steps 1 to 4 of [After application changes](#after-application-changes) in order. It
stops the app and helpers, bumps the version, rebuilds only stale helpers, builds, runs the harness and the probes
named by `-Probes` (none by default), and builds the Store packages. It stops at the first failure and names the step.

- `-KnownProbeFailure "photo send confirmation"` continues past a known flaky probe, named by text from its FAIL line.
  Any other failure stops the release.
- The harness doesn't run again when a full run with Python already passed on the commit being released and the
  release changed only the version number, as after a landing. The release records that pass for the bumped tree, so
  the pre-push hook takes the release commit.
- `-NoProbes -NoPackage` is a quick build-and-harness check, never a release.
- `-Suites Bubble` runs only the named harness suites, for a release whose changes touch only the Windows app's look.

Steps 5 to 7 (the docs, the commit and its tag) are done by hand.

## Source offer

The helpers link AGPL code (the mautrix bridges), and the code written here is AGPL-3.0-or-later (`LICENSE`), so every
build that ships points at its own source in this repository (`Core\Services\SourceCode.cs`):

- A server image's page links to the commit it was built from (the image's `MESSAGES_REVISION`), which is on `main`.
- Settings > About's "View source" opens the release's `v<version>` tag. The release commit comes after `Release.ps1`,
  so the tag is made by hand once it is pushed (step 7 below); until then the link finds no tag.
- Builds made before the move to this repository link to `wrenchware/message-link-source`, which is archived with its
  tags and releases.

## Server image channels

The image has one moving tag, `latest`, and it moves only at a release the maintainer asks for, usually with a
Windows release. Builds between releases publish images under their exact tags and change no server and no release.
Until 0.1.513 every build became `latest` and published a release, which made about fifteen releases a day of one
version while work went on.

Every workflow runs on GitHub's hosted runners (`ubuntu-24.04`), which a public repository uses at no charge. The
publishing workflows (image, promote, website, upstream watch) run only in `natvlabs/message-link`, on pushes to
`main`, on schedules and from Run workflow. They never run on pull requests, so forks and the private archive build
nothing. Pull requests run only `checks.yml`, which has no secrets. A BuildKit container on the runner builds the
image, and the Actions cache (`type=gha`) keeps its layers between builds. Packaging reads the image's files through a
BuildKit container of its own (`package-linux.sh`).

### Every build

`.github/workflows/messages-server.yml` publishes an image for every push to `main` that touches the image, and for
Sunday's Chrome rebuild. It tags the image only with the build's exact tag, `:sha-<commit>-run-<run>-<attempt>`, which
is the build's fixed name and what a release or a rollback asks for. A build moves no tag and publishes no release.

### Releasing the server

After the release commit is pushed, `tools\Publish-ServerRelease.ps1` waits for that commit's image build, then runs
`messages-server-promote.yml` on it and waits for the promotion. A commit that built no image releases the newest
image built before it. `-Commit <sha>` names another commit, and `-DryRun` checks the package without moving anything.

### Stable

`latest` is the stable tag. The Community Applications template and `install-unraid.sh` follow it. Only
`.github/workflows/messages-server-promote.yml` moves it, and only when run by hand: by `Publish-ServerRelease.ps1`
for a release, or to roll back from Actions, "Message Link Server promote", Run workflow on `main`, with a build's
exact tag or digest.

The promote workflow points `latest` at the image's digest with `docker buildx imagetools create`, without rebuilding,
and then checks that `latest` names that digest. It refuses:

- an image that no run of the image workflow on `main` published;
- a commit that is no longer on `main`;
- anything other than an image index, the form that is copied unchanged;
- an image that this repository's image workflow did not sign (keyless cosign) on `main` at its tag's commit. Builds
  signed under the earlier repository therefore can't be rolled back to.

It moves `latest` and publishes the Linux release with the run's own token, and it reads the signing key from the
`release` environment. It runs in the image workflow's concurrency group, so it never runs at the same time as a
build; a build's call runs inside its caller's run. GitHub cancels a waiting run when another joins the group, so a
rollback cancelled that way has to be run again.

A rollback to a build older than protocol 35 meets refused-send warnings that protocol 35 renamed from `outbox:` to
`refused:`. The older server hands devices none of the warnings made before the rollback. A device that still shows
one is told a dismissal worked while the warning stays. The warnings come back once the server is on protocol 35
again, which also renames the warnings the older server made.

### Linux package

Each move of `latest` also publishes that image's Linux package as a release of this repository. The release is tagged
`server-<12 hex>` at the image's commit, titled "Message Link Server <version>" and marked latest. It holds
`messages-server-<version>-linux-x64.tar.gz` and its `.sha256`, the same package again as
`messages-server-linux-x64.tar.gz` with its `.sha256`, and that commit's `install-proxmox.sh`. The package holds the
image's own `/app` rather than a rebuild, with the install files of the same commit, in the layout
`tools/Build-ServerTarball.ps1` uses. `docker/messages-server/release/package-linux.sh` builds it and `publish-linux.sh`
makes the release. `install-proxmox.sh` and the Linux nightly update download from the stable addresses:

- `https://github.com/wrenchware/message-link/releases/latest/download/messages-server-linux-x64.tar.gz` (and
  `.sha256`)
- `https://github.com/wrenchware/message-link/releases/latest/download/install-proxmox.sh`

Hosts installed before the move to this repository follow `wrenchware/message-link-source` and keep its last release.
Running `install-proxmox.sh` again, or the new package's `install.sh`, moves them to this repository's address. No other
release made here is ever marked latest, since these addresses follow latest.

The workflow checks the job's token and the package before it moves any tag, and publishes the release only after it
has verified the stable tags. The repository's releases are immutable: once a release is published, nothing can be
added to it, replaced in it or removed from it, and its tag can't move. So the workflow makes the release as a draft,
adds every file, and only then publishes it as latest. A release that already exists is only marked latest again, with
its files untouched, so servers comparing the `.sha256` don't reinstall.

If publishing fails after `latest` moved, the run is red. Re-run the failed job: it points `latest` at the same digest
again, adds the files its draft lacks and publishes the draft. If the draft holds a file with different bytes, delete
the draft on GitHub before the re-run.

### Dry run

Run workflow with "Dry run" ticked builds and checks the package from the given build and keeps it for seven days as
the run's artifact `messages-server-linux-x64`. A dry run moves no tag and publishes nothing. It stays out of the image
workflow's concurrency group, so it never cancels a waiting build.

### Package signing key

Every Linux package carries an SSH signature (`.sig`, namespace `message-link-package`). The key is the secret
`MESSAGES_PACKAGE_SIGNING_KEY` in the `release` environment, which only `main` can deploy to, and it is never
committed. `update.sh` and `install-proxmox.sh` carry the public key (`signer=`) and install nothing it didn't sign.
The `.sha256` comes from the same release as the package, so it proves only that the download is complete. A new key
means changing `signer=` in both scripts. Servers pick up the new key from the first package that carries it, which
the old key still signs.

### Rebuilds, failures and rollbacks

- Sunday's Chrome rebuild publishes an image like any build and moves nothing; servers get that Chrome at the next
  release. Releasing a commit whose Linux release already exists only marks that release latest again.
- If a promotion fails, `latest` stays where it was. Re-run the failed job, or run `Publish-ServerRelease.ps1` again.
- To roll back, run the promote workflow by hand with an older build that the package registry still holds. The
  cleanup keeps the newest three images, every image from the last ten days, and whatever `latest` names. The older
  build's Linux release becomes the latest again, and is made if it is missing. A Linux host's nightly update refuses a
  version older than the one it runs, so a host takes a rolled-back package only with `MESSAGES_ALLOW_OLDER=1` in
  `/etc/messages-server/update`.

## Community Applications listing

`docker/messages-server/unraid/ca/` is the whole content of a separate public template repository,
`natvlabs/unraid-templates` (Unraid's own starter, https://github.com/unraid/unraid-community-apps-starter, has the same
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

The listing was submitted and approved at 0.1.532 (`wrenchware/unraid-templates`, since moved to `natvlabs/unraid-templates`). The portal installs its GitHub App
on the template repository, with read access to its contents and write access to its issues, to check the templates
and report the repository's health. The app is installed on that one repository only.

When the template or the profile changes here, copy `docker/messages-server/unraid/ca/` into the template repository
again and push it. Before that copy goes out:

1. The image the listing pulls (`latest`) is the last release (above), from a `main` that has passed the full harness.
2. The `messages-server` package is public, and the image workflow's "Refuse an existing package that is not public"
   step stops a build if it ever turns private again.
3. A changed default reaches new installs only (above).

## community-scripts listing

Message Link Server does not yet meet the application requirements of the Proxmox VE community scripts
(https://community-scripts.org/scripts), listed in the "Application Requirements" of the pull request template at
https://github.com/community-scripts/DevScripts. Until it does, `install-proxmox.sh` is the way to install on Proxmox
VE, and the website guide offers it first.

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
8. Release the Linux server: `tools\Publish-ServerRelease.ps1` ("Releasing the server", above).
