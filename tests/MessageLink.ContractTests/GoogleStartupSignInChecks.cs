using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Backend;
using MessageLink.App.Services.Helpers;

// A Google Messages sign-in Google refuses at launch, after hours with the app closed. The refusal comes back from
// connect as a bare authentication_required; it is the same expiry a refused poll is mid-session (not pairing as a new
// device while the phone still has this computer paired), said once, renewed invisibly from the browser profile with
// nothing on screen while that runs, and asked about, leading with Renew sign-in, only when renewing cannot happen or
// has failed.
internal static class GoogleStartupSignInChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 24, 15, 10, 0, TimeSpan.Zero);

    public static Task RunAsync()
    {
        ConnectRefusals();
        RefusedOnce();
        NoticeHeld();
        DialogChoices();
        HoldEnds();
        Wording();
        Wiring();
        Console.WriteLine("7 Google startup sign-in checks passed.");
        return Task.CompletedTask;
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

        var backend = Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.cs");
        Check(backend.Contains("case GoogleConnectRefusal.SignInExpired: MarkSignInExpired(\"connect\"); break;", StringComparison.Ordinal));
        Check(backend.Contains("case GoogleConnectRefusal.PairingLost: MarkPairingLost(\"connect\");", StringComparison.Ordinal));
        // A missing session file throws before the helper is started, so it never reaches the refusal mapping.
        var missing = backend.IndexOf("if (!File.Exists(Files.SessionFile)) throw new BackendException(BackendFailure.AuthenticationRequired", StringComparison.Ordinal);
        Check(missing > 0 && missing < backend.IndexOf("var owner = await Helper.StartAsync(", StringComparison.Ordinal));
        var reconnect = Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.Reconnect.cs");
        var mark = reconnect.IndexOf("private void MarkSignInExpired", StringComparison.Ordinal);
        var body = reconnect[mark..reconnect.IndexOf("internal bool EndSignInRecovery", mark, StringComparison.Ordinal)];
        Check(body.Contains("if (!signIn.Expire(", StringComparison.Ordinal) && body.IndexOf("return;", StringComparison.Ordinal) < body.IndexOf("SignInRefused?.Invoke", StringComparison.Ordinal));
        Check(System.Text.RegularExpressions.Regex.Matches(reconnect, @"SignInRefused\?\.Invoke").Count == 1);
        Console.WriteLine("PASS A refused sign-in is marked expired and raised once, whoever says it first; a lost pairing or a missing session is not");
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

    // The window releases the hold on every path where no refresh is about to run, waits for the launch's own load
    // before stopping synchronization, and a successful refresh leaves the screen as it was.
    private static void Wiring()
    {
        var recovery = Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleSignInKeeper.cs");
        var host = Source("src/MessageLink.App/MainWindow.GoogleRecovery.cs");
        Check(recovery.Contains("if (GoogleRecoveryGate.EndsNoticeHold(verdict, reason)) ReleaseGoogleSignInNotice(backend, reason);", StringComparison.Ordinal));
        Check(recovery.Contains("ReleaseGoogleSignInNotice(backend, \"no_profile\");", StringComparison.Ordinal));
        Check(System.Text.RegularExpressions.Regex.Matches(recovery, "ReleaseGoogleSignInNotice\\(backend, \"failed\"\\);").Count == 2);
        Check(recovery.IndexOf("await host.StartupLoad;", StringComparison.Ordinal) is > 0 and var wait && wait < recovery.IndexOf("await host.PauseSyncAsync();", StringComparison.Ordinal));
        // Only Google Messages reconnects after a refresh: a Messenger or Instagram restore launch gave up on is left
        // alone.
        Check(recovery.Contains("if (!host.Closed) await host.ReconnectAsync();", StringComparison.Ordinal));
        // The window keeps no renewal of its own: the server's keeper renews, and the window only draws the state.
        Check(!host.Contains("IGoogleSignInHost", StringComparison.Ordinal) && !host.Contains("GoogleSignInKeeper", StringComparison.Ordinal));
        // A renewal that finds the pairing gone ends the hold itself; the window draws every such change from one
        // event.
        Check(recovery.Contains("var released = backend.EndSignInRecovery(reason);", StringComparison.Ordinal) &&
            host.Contains("private void ShowGoogleSignInState(IGoogleMessagesAccount account)", StringComparison.Ordinal));
        Check(recovery.Contains("if (backend.SignInExpired) Refused(backend, EventArgs.Empty);", StringComparison.Ordinal));
        var authentication = Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.Authentication.cs");
        Check(authentication.Contains("if (renewing && ex.Message == \"pairing_lost\") MarkPairingLost(\"renew\");", StringComparison.Ordinal));
        var backend = Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.cs");
        Check(backend.Contains("if (signIn.Announce(DateTimeOffset.UtcNow))", StringComparison.Ordinal) && backend.Contains("signIn.ResetAnnouncement();", StringComparison.Ordinal));
        Check(backend.Contains("if (!signIn.SignInExpired) Publish(new(RealtimeKind.Disconnected));", StringComparison.Ordinal));
        // Every "sign in" notice says whether renewing is enough, so the chat console words it as the banner does.
        var reconnect = Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.Reconnect.cs");
        Check(backend.Contains("new(RealtimeKind.AuthenticationRequired, SignInOnly: signIn.SignInExpired)", StringComparison.Ordinal) &&
            System.Text.RegularExpressions.Regex.Matches(reconnect, "new\\(RealtimeKind.AuthenticationRequired, SignInOnly: signIn.SignInExpired\\)").Count == 2);
        Console.WriteLine("PASS The window gives the held notice on every path without a refresh coming, a refresh at launch waits for launch and reconnects only Google, and a renewal that finds the pairing gone marks it lost");
    }

    private static string Source(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Google startup sign-in regression at line {line}"); }
}
