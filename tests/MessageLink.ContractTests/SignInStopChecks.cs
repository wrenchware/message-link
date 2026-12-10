using System.Collections.Concurrent;
using System.Text.Json;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Services;

// The sign-in stops that happen with no account listed to say so: each raises AuthenticationRequired for its own scope,
// which the server's state counts as waiting on a sign-in (StatePublisher). Synthetic helpers, browser and sessions in
// the harness's own data root; no service is reached.
internal static class SignInStopChecks
{
    public static async Task RunAsync()
    {
        await VoiceRestoreRefusedAsync();
        await MessengerRefusedAsync();
    }

    // A saved Voice number whose restore Google refuses, and whose kept browser profile can't renew it because the
    // browser fails outright, is never listed: it is told as stopped for a sign-in all the same, once, and no longer
    // once it is not saved.
    private static async Task VoiceRestoreRefusedAsync()
    {
        const string number = "+15550199";
        var key = GoogleVoiceAccounts.KeyFor(number);
        var folder = AppPaths.Combine("GoogleVoice", key);
        var profileId = Guid.NewGuid().ToString("N");
        // Where a kept profile is looked for (GoogleSignInProfile.Root): the server's chosen folder when one was, else
        // beside the data.
        var chosen = (string?)typeof(GoogleSignInProfile).GetField("profilesRoot", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null);
        var profile = Path.Combine(chosen is { } root ? Path.Combine(root, GoogleSignInProfile.VoiceService) : AppPaths.Combine(GoogleSignInProfile.VoiceService, "WebViewProfiles"), profileId);
        var protector = new XorProtector();
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(profile);
        try
        {
            Check(GoogleSignInProfile.TryOpen(profileId, out _), "the kept profile is not where it is looked for");
            var session = JsonSerializer.SerializeToUtf8Bytes(new { Number = number, Cookies = new Dictionary<string, string> { ["SID"] = "synthetic" }, ProfileId = profileId });
            await File.WriteAllBytesAsync(Path.Combine(folder, "session.protected"), await protector.ProtectAsync(session));
            var helpers = new FakeHelper((method, _, _) => method switch
            {
                "hello" => Task.FromResult<object?>(new { protocol = 1 }),
                "login" => throw new InvalidOperationException("auth_required"),
                _ => Task.FromResult<object?>(new { }),
            });
            var browser = new VoiceAccountsRig.VoiceBrowser();
            await using var accounts = new GoogleVoiceAccounts(browser, protector) { Launcher = helpers };
            var backend = new GoogleVoiceBackend(accounts, null!);
            var heard = new ConcurrentQueue<RealtimeEvent>();
            using var stop = new CancellationTokenSource();
            var feed = backend.RunAsync((change, _) => { heard.Enqueue(change); return Task.CompletedTask; }, stop.Token);
            var failures = await accounts.RestoreAsync();
            var scope = $"gvoice:{key}:";
            Check(browser.Refreshes > 0, "the kept profile was never asked");
            Check(failures.Contains("auth_required") && accounts.Accounts.Count == 0 && accounts.RefusedAtRestore.SequenceEqual([key]), string.Join(",", failures));
            await Until(() => heard.Any(change => change is { Kind: RealtimeKind.AuthenticationRequired } && change.Scope == scope), "the refused restore's sign-in stop");
            Check(heard.Count(change => change.Kind == RealtimeKind.AuthenticationRequired) == 1, "told more than once");
            // Its session gone, it is no longer stopped: told as gone.
            Directory.Delete(folder, true);
            Check(accounts.RefusedAtRestore.Count == 0);
            accounts.NotifyChanged();
            await Until(() => heard.Any(change => change is { Kind: RealtimeKind.Disconnected } && change.Scope == scope), "the signed-out number's end");
            stop.Cancel();
            try { await feed; } catch (OperationCanceledException) { }
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            if (Directory.Exists(profile)) Directory.Delete(profile, true);
        }
        Console.WriteLine("PASS A saved Voice number whose restore Google refuses and whose browser fails is told as stopped for a sign-in, once, and no longer once it is not saved");
    }

    // Messenger's saved session refused by Facebook (session_expired, or the helper's own missing_cookies) says
    // AuthenticationRequired, which the feed scopes to its account; no network says nothing of the kind, nor does a
    // session gone from this disk; none is tried again for it.
    private static async Task MessengerRefusedAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-messenger-signin-" + Guid.NewGuid().ToString("N"));
        try
        {
            var protector = new XorProtector();
            var refusal = "login_failed";
            var logins = 0;
            // Facebook's answer to the helper's login with the saved session, every time.
            Task<object?> Refuse()
            {
                Interlocked.Increment(ref logins);
                throw new InvalidOperationException(refusal);
            }
            var helpers = new FakeHelper((method, _, _) => method switch
            {
                "hello" => Task.FromResult<object?>(new { protocol = 4 }),
                "login" => Refuse(),
                _ => Task.FromResult<object?>(new { }),
            });
            using var messenger = new MessengerBackend(protector, new ProviderAccountSlot(null, root))
            { SessionReadRetry = TimeSpan.FromMilliseconds(10), Helper = { Launcher = helpers } };
            var clock = new ManualClock();
            messenger.Helper.Recovery.Clock = clock;
            // A recovery as a helper's stop begins one, run to its end.
            async Task RecoverAsync()
            {
                Check(messenger.Helper.Recovery.Begin("check"), "a recovery declined");
                clock.Advance(TimeSpan.FromSeconds(9));
                await Until(() => !messenger.Helper.Recovery.IsRunning, "the recovery's end");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(messenger.SessionFile)!);
            await File.WriteAllBytesAsync(messenger.SessionFile, await protector.ProtectAsync("{\"cookies\":{\"c_user\":\"1\"}}"u8.ToArray()));
            var heard = new ConcurrentQueue<RealtimeEvent>();
            using var stop = new CancellationTokenSource();
            var feed = messenger.RunAsync((change, _) => { heard.Enqueue(change); return Task.CompletedTask; }, stop.Token);
            int Stops() => heard.Count(change => change.Kind == RealtimeKind.AuthenticationRequired);
            await RecoverAsync();
            // No network is no sign-in stop. The one recovery a stop gets has failed and nothing else is coming, so the
            // account says it gave up, with no sign-in reason.
            Check(messenger.Health == AccountHealth.GaveUp, "a failed login read as a stop: " + messenger.Health);
            Check(Stops() == 0, "a failed login raised a sign-in stop");
            // A launch's restore that runs out of tries with no network all along ends the same way.
            var restoring = messenger.RestoreAsync(() => false);
            // Its pauses, 3 s and then 6 s, on the check's clock.
            while (!restoring.IsCompleted) { if (clock.Pending > 0) clock.Advance(TimeSpan.FromSeconds(6)); await Task.Delay(1); }
            try { await restoring; Check(false, "a restore with no network connected"); }
            catch (InvalidOperationException) { }
            Check(messenger.Health == AccountHealth.GaveUp, "a restore out of tries: " + messenger.Health);
            // And a conversation's send says so too, rather than waiting for a connection nothing will make.
            Check(await messenger.GetSendPermissionAsync("messenger:pat") is { Allowed: false, Pending: false }, "a send waited on an account that gave up");
            refusal = "session_expired";
            await RecoverAsync();
            await Until(() => Stops() == 1, "the refused session's sign-in stop");
            // The account itself keeps why it stopped, beside its helper, for the server's state to say after any restart.
            Check(messenger.Health == AccountHealth.WaitsOnSignIn(AccountHealthReasons.SignedOut), "the stop's health: " + messenger.Health);
            refusal = "missing_cookies";
            try { await messenger.ConnectAsync(new(), adoptLegacy: true); Check(false, "connected"); }
            catch (InvalidOperationException failure) { Check(failure.Message == "missing_cookies"); }
            await Until(() => Stops() == 2, "the helper's missing_cookies as a sign-in stop");
            // A launch's restore that the helper answers so ends as Facebook's refusal, not as a sign-out meanwhile.
            var refused = await messenger.RestoreAsync(() => false);
            Check(refused is { Skipped: false, Refusal: "missing_cookies" } && logins == 7, $"logins={logins}");
            await Until(() => Stops() == 3, "the restore's missing_cookies as a sign-in stop");
            // A saved session still here that can't be read (cut short, sealed elsewhere): no login runs, and it stops
            // for a sign-in all the same.
            var sealedSession = await File.ReadAllBytesAsync(messenger.SessionFile);
            foreach (var (damaged, stops) in new (byte[], int)[] { (sealedSession[..^4], 4), (new byte[] { 1, 2, 3 }, 5) })
            {
                await File.WriteAllBytesAsync(messenger.SessionFile, damaged);
                var unusable = await messenger.RestoreAsync(() => false);
                Check(unusable is { Skipped: false, Refusal: MessengerFailure.SessionUnusable } && logins == 7, $"logins={logins} stops={stops}");
                await Until(() => Stops() == stops, "the unreadable session's sign-in stop");
                Check(messenger.Health == AccountHealth.WaitsOnSignIn(AccountHealthReasons.SessionUnreadable), "the unreadable session's health: " + messenger.Health);
            }
            // Whoever asks which account a session sealed elsewhere belongs to (a sign-in into this slot) hears that it
            // can't be told, with no store here naming one.
            Check(messenger.SessionSaved && await messenger.SavedIdentityAsync() is null, "a session sealed elsewhere named its account");
            await File.WriteAllBytesAsync(messenger.SessionFile, sealedSession);
            // A session file another program holds for longer than the reads wait is unusable too, one sign-in stop,
            // not a failure retried and dropped.
            using (new FileStream(messenger.SessionFile, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var held = await messenger.RestoreAsync(() => false);
                Check(held is { Skipped: false, Refusal: MessengerFailure.SessionUnusable } && logins == 7, $"held logins={logins}");
                await Until(() => Stops() == 6, "the held session's sign-in stop");
                // A recovery after a helper stop is declined: only a new sign-in brings the account back, so nothing is
                // read or tried for it.
                Check(!messenger.Helper.Recovery.Begin("check") && messenger.Health == AccountHealth.WaitsOnSignIn(AccountHealthReasons.SessionUnreadable),
                    "a recovery began for an account waiting on a sign-in");
            }
            // The session gone from this disk (a sign-out meanwhile): no login runs, nothing says Facebook refused it, and a
            // restore skips.
            File.Delete(messenger.SessionFile);
            var restore = await messenger.RestoreAsync(() => false);
            Check(restore is { Skipped: true, Refusal: null }, "a session gone meanwhile was not skipped");
            try { await messenger.ConnectAsync(new(), adoptLegacy: true); Check(false, "connected"); }
            catch (InvalidOperationException failure) { Check(failure.Message == MessengerFailure.SessionGone); }
            // Fixed: nothing signals that the code under test decided to do nothing.
            await Task.Delay(50);
            Check(logins == 7 && Stops() == 6, $"logins={logins} stops={Stops()}");
            stop.Cancel();
            try { await feed; } catch (OperationCanceledException) { }
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        Console.WriteLine("PASS Messenger's saved session refused by Facebook says it stops for a sign-in, a launch's restore and a saved session it can't read included; no network or a session gone from the disk says nothing of the kind (the restore skips it), and none is tried again");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at SignInStopChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
