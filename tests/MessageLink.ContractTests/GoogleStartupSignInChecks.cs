using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Backend;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Services;

// A Google Messages sign-in Google refuses at launch, after hours with the app closed. The refusal comes back from
// connect as a bare authentication_required; it is the same expiry a refused poll is mid-session (not pairing as a new
// device while the phone still has this computer paired), said once, renewed invisibly from the browser profile with
// nothing on screen while that runs, and asked about, leading with Renew sign-in, only when renewing cannot happen or
// has failed.
internal static class GoogleStartupSignInChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 24, 15, 10, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        ConnectRefusals();
        RefusedOnce();
        await RefusedAtConnectAsync();
        NoticeHeld();
        DialogChoices();
        HoldEnds();
        Wording();
        await NoticeReleasedAsync();
        await RefreshAtLaunchAsync();
        await AnnouncedAsync();
        WindowWiring();
        Console.WriteLine("11 Google startup sign-in checks passed.");
    }

    // Only a 401 at connect is the sign-in; a lost pairing is the pairing; nothing else proves either.
    private static void ConnectRefusals()
    {
        GoogleConnectRefusal Crossed(string code) => GoogleSignInState.ConnectRefusal(HelperErrorCodes.Sanitize(code));
        Check(Crossed("authentication_required") == GoogleConnectRefusal.SignInExpired);
        Check(Crossed("pairing_lost") == GoogleConnectRefusal.PairingLost);
        foreach (var code in new[] { "pairing_required", "invalid_session", "session_already_started", "access_denied", "rate_limited",
                     "phone_unavailable", "remote_unavailable", "network_unavailable", "connection_closed", "history_failed" })
            Check(Crossed(code) == GoogleConnectRefusal.Other);
        Check(GoogleSignInState.ConnectRefusal(null) == GoogleConnectRefusal.Other && GoogleSignInState.ConnectRefusal("") == GoogleConnectRefusal.Other);
        Console.WriteLine("PASS A refusal at connect is an expired sign-in only for authentication_required; pairing_required and the rest prove nothing");
    }

    // The helper's signed_out event and the connect's own code both report the one refusal; the window hears it once. A
    // lost pairing outranks it, and a missing session never reaches the helper.
    private static void RefusedOnce()
    {
        var state = new GoogleSignInState();
        Check(state.Expire(At, refreshListening: true, out _));
        Check(!state.Expire(At, refreshListening: true, out _));
        Check(state.SignInExpired && !state.PairingLost);

        var lost = new GoogleSignInState();
        Check(lost.LosePairing() && !lost.LosePairing());
        Check(!lost.Expire(At, true, out var heldAfterLoss) && !heldAfterLoss && !lost.SignInExpired);

        var laterLost = new GoogleSignInState();
        laterLost.Expire(At, true, out _);
        laterLost.LosePairing();
        Check(!laterLost.SignInExpired && !laterLost.Held(At));

        // Renewing clears it, and the next expiry is said again.
        state.SignedIn();
        Check(!state.SignInExpired && state.Expire(At.AddHours(1), true, out _));
        Console.WriteLine("PASS The sign-in state expires once per expiry, a lost pairing outranks it, and renewing clears it");
    }

    // A connect Google refuses marks the sign-in expired and wakes the keeper once, whether the connect's own code says it
    // or the helper said it first; a lost pairing marks the pairing and wakes nothing; and with nothing saved no helper
    // is started at all.
    private static async Task RefusedAtConnectAsync()
    {
        foreach (var helperSaysFirst in new[] { false, true })
        {
            await using var rig = new GoogleAccountRig();
            await rig.SaveSessionAsync();
            rig.CountRefusals();
            rig.Answer("connect", _ =>
            {
                if (helperSaysFirst) rig.SayConnection("signed_out");
                return Task.FromException<object?>(new InvalidOperationException("authentication_required"));
            });
            Check(await GoogleAccountRig.FailureOf(rig.Google.DiscoverAsync()) is BackendException { Failure: BackendFailure.AuthenticationRequired });
            Check(rig.Google.SignInExpired && !rig.Google.PairingLost && rig.Refusals == 1, $"helper first={helperSaysFirst}: refusals={rig.Refusals}");
        }
        await using (var rig = new GoogleAccountRig())
        {
            await rig.SaveSessionAsync();
            rig.CountRefusals();
            rig.Refuse("connect", "pairing_lost");
            Check(await GoogleAccountRig.FailureOf(rig.Google.DiscoverAsync()) is BackendException { Failure: BackendFailure.AuthenticationRequired });
            Check(rig.Google.PairingLost && !rig.Google.SignInExpired && rig.Refusals == 0, "a lost pairing at connect");
            // Nothing connects again until it is paired again, and a refusal Google says after it changes nothing.
            Check(await GoogleAccountRig.FailureOf(rig.Google.GetAccountsAsync()) is BackendException && rig.Helpers.Started.Count == 1);
            rig.SayConnection("signed_out");
            Check(!rig.Google.SignInExpired && rig.Refusals == 0);
        }
        await using (var rig = new GoogleAccountRig())
        {
            rig.CountRefusals();
            Check(await GoogleAccountRig.FailureOf(rig.Google.DiscoverAsync()) is BackendException { Failure: BackendFailure.Unavailable });
            Check(rig.Helpers.Started.Count == 0 && !rig.Google.SignInExpired && rig.Refusals == 0, "a missing session reached a helper");
        }
        Console.WriteLine("PASS A refused connect is marked expired and raised once, whoever says it first; a lost pairing is not, and a missing session starts no helper");
    }

    // Every way the keeper's refresh cannot help gives the held notice at once, saying that renewing is enough: no kept
    // profile, a browser that wants the person, a renewal Google refuses, and a refusal soon after a refresh that
    // worked, whose next refresh must wait out the spacing. The helper Google refused is ended rather than left retrying.
    private static async Task NoticeReleasedAsync()
    {
        foreach (var way in new[] { "no_profile", "sign_in_needed", "renewal_refused" })
        {
            await using var rig = new GoogleAccountRig();
            await rig.SaveSessionAsync();
            if (way != "no_profile") await rig.KeepProfileAsync();
            if (way == "sign_in_needed") rig.Browser.Next = () => GoogleAccountRig.StandInBrowser.Failed("sign_in_needed");
            if (way == "renewal_refused") rig.Refuse("reauthenticate", "authentication_required");
            rig.Refuse("connect", "authentication_required");
            rig.StartKeeper();
            rig.Listen();
            var notice = await Until(() => rig.Heard(RealtimeKind.AuthenticationRequired), heard => heard.Count > 0, $"the notice after {way}");
            Check(notice.All(change => change.SignInOnly) && !rig.Google.SignInHeld && rig.Google.SignInExpired, way);
            Check(rig.Browser.Refreshes == (way == "no_profile" ? 0 : 1), $"{way}: refreshes={rig.Browser.Refreshes}");
            await Until(() => rig.Helpers.Started[0].HasExited, $"{way}: the refused helper's end");
        }

        await using (var rig = new GoogleAccountRig())
        {
            await rig.SaveSessionAsync();
            await rig.KeepProfileAsync();
            var renewed = 0;
            rig.Answer("reauthenticate", () => { Interlocked.Exchange(ref renewed, 1); return GoogleAccountRig.Session; });
            rig.Answer("connect", _ => Volatile.Read(ref renewed) == 1 ? Task.FromResult<object?>(new { }) : Task.FromException<object?>(new InvalidOperationException("authentication_required")));
            rig.StartKeeper();
            rig.Listen();
            await Until(() => rig.Calls("reauthenticate") == 1 && rig.Google.CanReceive && rig.Heard(RealtimeKind.Connected).Count > 0, "the first renewal's reconnect");
            Check(rig.Heard(RealtimeKind.AuthenticationRequired).Count == 0, "the notice was given while the first refresh could still renew");
            rig.SayConnection("signed_out");
            var notice = await Until(() => rig.Heard(RealtimeKind.AuthenticationRequired), heard => heard.Count > 0, "the notice of a refusal inside the spacing");
            Check(notice.All(change => change.SignInOnly) && rig.Browser.Refreshes == 1 && !rig.Google.SignInHeld, $"refreshes={rig.Browser.Refreshes}");
        }
        Console.WriteLine("PASS The held notice is given, as renew rather than pair, whenever the refresh cannot help: no profile, a browser that wants the person, a refused renewal, or the spacing after one that worked; the refused helper is ended");
    }

    // A refresh at launch waits for the launch's own load before it stops synchronization, renews rather than pairs, and
    // reconnects afterwards unless the host closed meanwhile; a keeper started after Google refused renews at once; and a
    // renewal that finds the pairing gone marks it lost, which the notice says.
    private static async Task RefreshAtLaunchAsync()
    {
        await using (var rig = new GoogleAccountRig())
        {
            await rig.SaveSessionAsync();
            await rig.KeepProfileAsync();
            rig.Refuse("connect", "authentication_required");
            var launch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Host.StartupLoad = launch.Task;
            rig.StartKeeper();
            await GoogleAccountRig.FailureOf(rig.Google.DiscoverAsync());
            await Until(() => rig.Browser.Refreshes == 1, "the refresh");
            // Fixed: waiting for the launch has no event of its own, only time for the renewal not to start.
            await Task.Delay(200);
            Check(rig.Host.Pauses == 0 && rig.Calls("reauthenticate") == 0, "the refresh stopped synchronization before the launch's load ended");
            rig.Accept("connect");
            launch.SetResult();
            await Until(() => rig.Host.Reconnects == 1 && rig.Host.Resumes == 1, "the renewal's reconnect");
            Check(rig.Host.Pauses == 1 && rig.Calls("reauthenticate") == 1 && rig.Calls("pair.start") == 0 && !rig.Google.SignInExpired && rig.Google.CanReceive);
        }
        await using (var rig = new GoogleAccountRig())
        {
            await rig.SaveSessionAsync();
            await rig.KeepProfileAsync();
            rig.Refuse("connect", "authentication_required");
            var (renewing, renew) = rig.Hold("reauthenticate");
            var keeper = rig.StartKeeper();
            await GoogleAccountRig.FailureOf(rig.Google.DiscoverAsync());
            await Within(renewing, "the renewal");
            rig.Host.Closed = true;
            renew.SetResult();
            await Until(() => !keeper.Recovering, "the renewal's end");
            Check(rig.Host.Reconnects == 0 && rig.Host.Resumes == 0 && rig.Calls("reauthenticate") == 1, "a closed host was reconnected");
        }
        await using (var rig = new GoogleAccountRig())
        {
            await rig.SaveSessionAsync();
            await rig.KeepProfileAsync();
            rig.Refuse("connect", "authentication_required");
            await GoogleAccountRig.FailureOf(rig.Google.DiscoverAsync());
            Check(rig.Google.SignInExpired && !rig.Google.SignInHeld);
            rig.StartKeeper();
            await Until(() => rig.Browser.Refreshes == 1, "a refresh for the refusal from before the keeper listened");
        }
        await using (var rig = new GoogleAccountRig())
        {
            await rig.SaveSessionAsync();
            await rig.KeepProfileAsync();
            rig.Refuse("connect", "authentication_required");
            rig.Refuse("reauthenticate", "pairing_lost");
            rig.StartKeeper();
            rig.Listen();
            await Until(() => rig.Google.PairingLost && rig.Heard(RealtimeKind.AuthenticationRequired).Count > 0, "the lost pairing's notice");
            Check(!rig.Google.SignInExpired && rig.Heard(RealtimeKind.AuthenticationRequired).All(change => !change.SignInOnly) && rig.Host.Reloads == 0);
        }
        Console.WriteLine("PASS A refresh at launch waits for launch, renews rather than pairs and reconnects unless the host closed; a refusal from before the keeper listened is renewed; a renewal that finds the pairing gone marks it lost");
    }

    // With nothing to renew it, the realtime loop says a refusal once per run however often it tries, and a new run says
    // it again; Google refusing mid-session is said at once. Each says that renewing is enough.
    private static async Task AnnouncedAsync()
    {
        await using (var rig = new GoogleAccountRig())
        {
            await rig.SaveSessionAsync();
            rig.Refuse("connect", "authentication_required");
            rig.Listen();
            await Until(() => rig.Heard(RealtimeKind.AuthenticationRequired).Count == 1, "the first run's notice");
            // Fixed: the loop's later passes have no event of their own, only time to run (one every 50 ms here).
            await Task.Delay(300);
            Check(rig.Heard(RealtimeKind.AuthenticationRequired).Count == 1, "said more than once in one run");
            await rig.StopListeningAsync();
            rig.Listen();
            await Until(() => rig.Heard(RealtimeKind.AuthenticationRequired).Count == 2, "the next run's notice");
            Check(rig.Heard(RealtimeKind.AuthenticationRequired).All(change => change.SignInOnly) && rig.Heard(RealtimeKind.Disconnected).Count == 0);
        }
        await using (var rig = new GoogleAccountRig())
        {
            await rig.SaveSessionAsync();
            rig.Listen();
            await Until(() => rig.Heard(RealtimeKind.Connected).Count == 1, "the connection");
            rig.SayConnection("signed_out");
            await Until(() => rig.Heard(RealtimeKind.AuthenticationRequired).Count > 0, "the mid-session notice");
            Check(rig.Heard(RealtimeKind.AuthenticationRequired).All(change => change.SignInOnly) && rig.Heard(RealtimeKind.Disconnected).Count == 0);
        }
        Console.WriteLine("PASS A refusal nothing can renew is said once per run of the realtime loop and again by the next, at once mid-session, each as renew rather than pair");
    }

    // Nothing says "renew" while the refresh may still make it unnecessary; once it cannot, it is said once per run of
    // the realtime loop; the hold runs out by itself; and with nobody to refresh it, nothing is held.
    private static void NoticeHeld()
    {
        var state = new GoogleSignInState();
        state.Expire(At, refreshListening: true, out var held);
        Check(held && state.Held(At) && !state.Announce(At) && !state.Announce(At.AddMinutes(4)));
        Check(state.Release() && !state.Release() && !state.Held(At));
        Check(state.Announce(At) && !state.Announce(At.AddSeconds(3)));
        state.ResetAnnouncement();
        Check(state.Announce(At.AddMinutes(1)));

        var slow = new GoogleSignInState();
        slow.Expire(At, true, out _);
        Check(!slow.Announce(At + GoogleSignInState.Hold - TimeSpan.FromSeconds(1)) && slow.Announce(At + GoogleSignInState.Hold));

        var alone = new GoogleSignInState();
        alone.Expire(At, refreshListening: false, out var heldAlone);
        Check(!heldAlone && !alone.Held(At) && !alone.Release() && alone.Announce(At));

        var renewed = new GoogleSignInState();
        renewed.Expire(At, true, out _);
        renewed.SignedIn();
        Check(!renewed.Held(At) && !renewed.Release());

        var lost = new GoogleSignInState();
        lost.Expire(At, true, out _);
        lost.LosePairing();
        Check(!lost.Held(At) && lost.Announce(At));
        Console.WriteLine("PASS The renew notice is held while the refresh runs, given once it cannot help, and never held past five minutes");
    }

    // After a refusal at launch the dialog leads with renewing; only a known lost pairing drops it.
    private static void DialogChoices()
    {
        var state = new GoogleSignInState();
        state.Expire(At, true, out _);
        Check(GoogleSignInRules.DialogChoices(firstPair: false, state.PairingLost, state.SignInExpired) == ("Renew sign-in", "Pair as a new device"));
        state.LosePairing();
        Check(GoogleSignInRules.DialogChoices(false, state.PairingLost, state.SignInExpired) == ("Pair as a new device", ""));
        Check(GoogleSignInRules.DialogChoices(true, false, false) == ("Continue", ""));
        // Nothing known about a saved pairing still leads with renewing it: a new pairing abandons the one the phone
        // has.
        Check(GoogleSignInRules.DialogChoices(false, false, false) == ("Renew sign-in", "Pair as a new device"));
        Console.WriteLine("PASS After a refusal at launch the pairing dialog leads with Renew sign-in; Pair as a new device leads only for a lost pairing");
    }

    // The gate gives the held notice when it stops or must wait out the spacing, and keeps it while a refresh runs or a
    // dialog is open. A first refusal at launch runs a refresh straight away.
    private static void HoldEnds()
    {
        Check(GoogleRecoveryGate.EndsNoticeHold(GoogleRecoveryVerdict.Stop, "failed_again"));
        Check(GoogleRecoveryGate.EndsNoticeHold(GoogleRecoveryVerdict.Defer, "spacing"));
        Check(!GoogleRecoveryGate.EndsNoticeHold(GoogleRecoveryVerdict.Defer, "busy") && !GoogleRecoveryGate.EndsNoticeHold(GoogleRecoveryVerdict.Defer, "dialog"));
        Check(!GoogleRecoveryGate.EndsNoticeHold(GoogleRecoveryVerdict.Run, "") && !GoogleRecoveryGate.EndsNoticeHold(GoogleRecoveryVerdict.Skip, "not_expired"));
        var launch = new GoogleRecoveryGate();
        launch.NoteRefused(At);
        Check(launch.Decide(At, expired: true, recovering: false, dialogOpen: false, closed: false).Verdict == GoogleRecoveryVerdict.Run);
        // A refresh that failed: the next decision is the spacing, which gives the notice.
        launch.NoteAttempt(At);
        launch.NoteFailed();
        var (verdict, reason, _) = launch.Decide(At.AddSeconds(5), true, false, false, false);
        Check(GoogleRecoveryGate.EndsNoticeHold(verdict, reason));
        Console.WriteLine("PASS A refusal at launch refreshes at once, and the held notice is given when the refresh fails, stops or must wait");
    }

    // What the user is told when renewing is needed says renew rather than pair.
    private static void Wording()
    {
        var expired = GoogleReadFailure.Map("authentication_required");
        Check(expired.Failure == BackendFailure.AuthenticationRequired && expired.Message.Contains("Sign in again on your Message Link Server's page", StringComparison.Ordinal) &&
            !expired.Message.Contains("Sign in with Google", StringComparison.Ordinal) && !expired.Message.Contains("pair", StringComparison.OrdinalIgnoreCase));
        var unpaired = GoogleReadFailure.Map("pairing_required");
        Check(unpaired.Failure == BackendFailure.AuthenticationRequired && unpaired.Message.Contains("needs pairing again", StringComparison.Ordinal));
        Console.WriteLine("PASS An expired sign-in is told to renew it; a pairing that is needed says so; both point to the server's page");
    }

    // The window keeps no renewal of its own: the server's keeper renews, and the window draws every change of the
    // sign-in state from one event.
    private static void WindowWiring()
    {
        var host = Source("src/MessageLink.App/MainWindow.GoogleRecovery.cs");
        Check(!host.Contains("IGoogleSignInHost", StringComparison.Ordinal) && !host.Contains("GoogleSignInKeeper", StringComparison.Ordinal));
        Check(host.Contains("private void ShowGoogleSignInState(IGoogleMessagesAccount account)", StringComparison.Ordinal));
        // It listens for every change of the account's state, and a refused or lost sign-in stops its status line.
        Check(host.Contains("account.Changed += StateChanged;", StringComparison.Ordinal) && host.Contains("Connection.ReportStopped(", StringComparison.Ordinal));
        Console.WriteLine("PASS The window renews nothing itself and draws the sign-in state from one event");
    }

    private static string Source(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool condition, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Google startup sign-in regression at line {line}{(what is null ? "" : ": " + what)}"); }
}
