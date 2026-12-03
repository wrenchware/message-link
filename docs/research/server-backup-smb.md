# Server backup destinations

The server writes backups to a local or mapped path, or directly to an SMB share entered on the server page. It uses
no mounts, host helpers or extra Docker privileges.

## Dependency choice

- [SMBLibrary 1.5.8.1](https://www.nuget.org/packages/SMBLibrary/1.5.8.1), portable .NET Standard, was selected over another Go helper to avoid a new process and packaging matrix.
  Upstream revision [582635541d2ec0c84eac5f66cbebd41e2d35c7ae](https://github.com/TalAloni/SMBLibrary/commit/582635541d2ec0c84eac5f66cbebd41e2d35c7ae) is the version commit.
  The package is pinned in every affected lockfile. NuGet audit including transitive packages found no known vulnerabilities at 1.5.8.1,
  and upstream's security page listed no published advisories. Neither result proves the absence of vulnerabilities.
- The unmodified library is dynamically linked under LGPL-3.0-or-later. Its corresponding source archive, LGPL/GPL texts and replacement notice ship in
  `licenses/SMBLibrary`, from `third_party/SMBLibrary`. Archive SHA-256: `A75A1CF74D6B1F40203F3011B6C7C2D1A554BAF70E909DE3765B00EA2AE249F8`.
- Source inspection: NTLMv2, SMB2/3 only on Message Link's path, signature validation when the server requires signing, SMB3 share/session encryption,
  and DFS namespace lookup disabled. SMB1 and guest sign-in are not offered. Require signing/encryption on the NAS if its network isn't trusted;
  the library does not expose a client-side signing-required switch. Backup contents are encrypted independently of SMB.
- The library's socket connect is synchronous. The server's connect wait is bounded and late connections are discarded; individual SMB responses have a five-second bound.
  Connections have no reconnect loop. A failed page check waits 30 seconds; a scheduled backup failure waits an hour.
  An authentication refusal pauses automatic access across restarts until the share credentials are entered again, to avoid NAS account lockout.

## Validation evidence

Windows and Linux .NET clients were tested against an independent Samba 4.24.7 fixture in Fedora 44 under WSL, loopback port 14459,
mandatory signing, required SMB3 encryption, synthetic `nobody` account and separate passdb/config/state under `/tmp/message-link-smb-fixture`.
No system Samba service was started, and no real share or configuration was touched.

The explicit `--smb-fixture` run covers probe operations, authentication/share/folder/permission refusals, encrypted write and read-back after a service restart,
download and scratch restore with new keys and every existing per-store integrity assertion, retention isolated to this install,
page-check pacing, daily scheduling and hourly retry after failure, and a real TCP connection cut during upload. A cut transfer reported failure and left no finished `.msgbackup`.
It also covers authentication pause across restart and credential replacement without losing the same destination's backup history.
The fixture uses public synthetic credentials and is never part of the ordinary contract run. `tools/smb-fixture.sh start|stop` manages it;
run the solution-built contract harness with `--smb-fixture` after starting it.

Not covered by the fixture: a real NAS's credentials and permissions, an unattended nightly run, and a real restore.
SMB support changes neither the protocol nor the `.msgbackup` format; protocol 30 and backup v2 come with multiple accounts (`multiple-accounts.md`).
The protected local backup-password file stores the password and its change time atomically; older password files still read.
After downgrading to a server that predates that file format, set the backup password again before making backups. Existing archives retain their original passwords.

Checks also cover same-location selection, interrupted settings persistence after a previously good backup,
password persistence despite a settings failure, and wrong-password snapshot removal. Destination connection failures are distinct from damaged archives.
Local destinations inside the server's data or keys are refused (including directory links); other Docker paths carry a persistence warning.
The fixture also runs the local destination checks on Windows and Linux. The general `ServerBackupChecks` suite is not fully portable:
on Linux its `FinishThatFailsAsync` check cannot prevent a rename by holding a file open with `FileShare.None` (Windows semantics).
SMB2 without required signing has not been exercised. Restore downloads have no configured size limit; abandoned encrypted snapshots are swept at startup after a day.

With multiple accounts, the Samba fixture passed on Windows and Linux with a legacy Messenger account plus two
additional accounts. It verified the encrypted v2 archive, seven aggregate history pages, registry restore under new
keys, wrong-identity refusal and each exact account's import. Eight alternating failed and disconnected-account exports
across service restarts preserved LastSuccess and all shared anchors, kept at most five recent copies plus the complete
archive, and pruned the superseded archive after complete recovery. This exercised the actual remote
listing/publication/deletion path, beyond the earlier filename-map simulations.
