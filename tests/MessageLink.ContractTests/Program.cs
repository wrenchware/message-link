// Started again as a helper or app stand-in by LifecycleProbeChecks: that, and nothing else.
if (LifecycleProbeChecks.IsChild(args)) return await LifecycleProbeChecks.RunChildAsync(args);
// Started as a stand-in browser by the Linux launcher (FakeChromium), or asked for the real-browser smoke run
// (ChromiumSmoke); neither runs the checks.
if (FakeChromium.IsChild(args)) return await FakeChromium.RunChildAsync(args);
// The backup file's Argon2id at its least, so the many backups the checks write and open don't each spend 64 MiB and
// three passes (BackupChecks derives once at the real cost).
MessageLink.App.Services.Backup.BackupFile.Kdf = new(8, 1, 1);
// The harness starts its helpers on Windows, as the PC's server does (NewcomerSignInChecks reads Linux's table itself).
MessageLink.App.Services.HelperStartFailure.Platform = MessageLink.WindowsPlatform.WindowsHelperStarts.Table;
if (args.Contains("--smb-fixture", StringComparer.Ordinal)) return await ServerBackupChecks.RunSmbFixtureAsync();
// The real Hermes test profile, only on request and only with its address, profile and key file given
// (HermesLiveChecks); never part of a run.
if (args.Contains("--hermes-live", StringComparer.Ordinal)) { await HermesLiveChecks.RunAsync(); return 0; }
if (ChromiumSmoke.Asked(args))
{
    var smoked = await ChromiumSmoke.RunAsync(args);
    await HarnessIsolation.RemoveAsync();
    return smoked;
}
// The sign-in browser against a real Chromium and local pages, by hand.
if (ChromiumSignInSmoke.Asked(args))
{
    var signInSmoked = await ChromiumSignInSmoke.RunAsync(args);
    await HarnessIsolation.RemoveAsync();
    return signInSmoked;
}
return await HarnessRun.RunAsync(args);
