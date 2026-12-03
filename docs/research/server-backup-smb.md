# Server backup destinations

The server writes backups to a local or mapped path, or directly to an SMB share entered on the server page. It uses
no mounts, host helpers or extra Docker privileges.

## Dependency choice

- The server uses [SMBLibrary 1.5.8.1](https://www.nuget.org/packages/SMBLibrary/1.5.8.1), a portable .NET Standard
  library, rather than another Go helper, which would have meant another process to run and another set of builds to
  package. Upstream revision
  [582635541d2ec0c84eac5f66cbebd41e2d35c7ae](https://github.com/TalAloni/SMBLibrary/commit/582635541d2ec0c84eac5f66cbebd41e2d35c7ae)
  is the commit for that version. The package is pinned in every lock file that includes it. A NuGet audit, transitive
  packages included, found no known vulnerabilities in 1.5.8.1, and upstream's security page listed no published
  advisories. Neither check proves that the library has none.
- The library is used unmodified and linked dynamically under LGPL-3.0-or-later. Its corresponding source archive, the
  LGPL and GPL texts and a replacement notice ship in `licenses/SMBLibrary`, copied from `third_party/SMBLibrary`. The
  archive's SHA-256 is `A75A1CF74D6B1F40203F3011B6C7C2D1A554BAF70E909DE3765B00EA2AE249F8`.
- From reading the source: on Message Link's path the library uses NTLMv2 and SMB 2 or 3 only. It validates signatures
  when the server requires signing, supports SMB3 share and session encryption, and has DFS namespace lookup turned
  off. SMB1 and guest sign-in are not offered. The library has no client-side switch to require signing, so if the
  NAS's network isn't trusted, require signing and encryption on the NAS. Backup contents are encrypted whether or not
  SMB encrypts them.
- The library connects its socket synchronously. The server limits how long it waits for a connection and discards
  connections that arrive late, and each SMB response must arrive within five seconds. Nothing reconnects in a loop.
  After a failed check from the server page, the next check waits 30 seconds; after a scheduled backup fails, the next
  attempt waits an hour. When the NAS refuses the credentials, automatic access stops, across restarts, until the
  share's credentials are entered again, so repeated attempts cannot lock the NAS account.

## Validation evidence

Windows and Linux .NET clients were tested against a separate Samba 4.24.7 fixture in Fedora 44 under WSL. The fixture
listened on loopback port 14459, required signing and SMB3 encryption, used a synthetic `nobody` account, and kept its
own passdb, configuration and state under `/tmp/message-link-smb-fixture`. No system Samba service was started, and no
real share or configuration was touched.

The `--smb-fixture` run covers:

- probe operations, and refusals of authentication, share, folder and permission
- an encrypted write, then a read-back after a service restart
- a download and a scratch restore with new keys, with every existing integrity check for each store
- retention limited to this install's backups
- the pacing of checks from the server page, daily scheduling, and the hourly retry after a failure
- a real TCP connection cut during upload, which reported failure and left no finished `.msgbackup`
- the authentication pause across a restart, and replacing credentials without losing the destination's backup
  history

The fixture uses public synthetic credentials and is never part of the ordinary harness run.
`tools/smb-fixture.sh start|stop` manages it. After starting it, run the contract harness built with the solution, with
`--smb-fixture`.

The fixture does not cover a real NAS's credentials and permissions, an unattended nightly run, or a real restore.

SMB support changes neither the protocol nor the `.msgbackup` format. Protocol 30 and backup v2 come with multiple
accounts (`multiple-accounts.md`). The protected local file that holds the backup password stores the password and the
time it changed in one atomic write, and older password files still read. After downgrading to a server older than
that file format, set the backup password again before making backups. Existing archives keep the passwords they were
made with.

Other checks cover choosing the same location again, a settings save interrupted after an earlier good backup, the
password surviving a settings failure, and removing a snapshot whose password was wrong. A failure to connect to the
destination is reported differently from a damaged archive. A local destination inside the server's data or keys is
refused, directory links included, and other Docker paths get a warning that they may not persist. The fixture also
runs the local destination checks on Windows and Linux. The general `ServerBackupChecks` suite is not fully portable.
On Linux, its `FinishThatFailsAsync` check cannot prevent a rename by holding a file open with `FileShare.None`, which
blocks a rename only on Windows. SMB2 without required signing has not been tested. Restore downloads have no
configured size limit, and abandoned encrypted snapshots are swept at startup once they are a day old.

With multiple accounts, the Samba fixture passed on Windows and Linux with an original Messenger account and two added
accounts. It verified the encrypted v2 archive, seven history pages across the accounts, a restore of the account
registry under new keys, the refusal of a wrong identity, and the import of each account into its own slot. Eight
exports, alternately failing and with an account disconnected, ran across service restarts. They kept `LastSuccess`
and every account's retention anchor, kept at most five recent copies plus the complete archive, and removed the
superseded archive once a complete backup succeeded again. These runs used the real remote listing, publishing and
deletion, where earlier tests had only simulated a map of file names.
