using System.Text.Json;
using MessageLink.App;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Services;

// Google refuses every Google-account sign-in this app makes about two hours after it was made (Google Messages and
// Google Voice alike, eleven times in a row), and the helper's cookie renewal never moved that clock while its log said
// "renewed". So an old sign-in is refreshed before a connect Google would refuse, the refusal is caught on the first
// refused request, the renewal is written before anything can undo it, nothing tells the user to renew or re-pair
// while the window renews it, and the log says which cookies moved and when.
internal static class GoogleSignInLifetimeChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 25, 8, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        PresumedExpiry();
        HoldGenerations();
        Clock();
        CookieComparison();
        CookieNames();
        History();
        RefreshReasons();
        Schedule();
        await PresumedBeforeConnectAsync();
        await RenewingReadsAsync();
        await MidSessionAsync();
        await PairingWrittenAsync();
        await AttemptsCountedAsync();
        await EarlyRenewalAsync();
        await SendsAsync();
        await QuitDuringConnectAsync();
        OutsideTheBackend();
        VoiceClock();
        VoiceSchedule();
        VoiceWiring();
        Console.WriteLine("20 Google sign-in lifetime checks passed.");
    }

    // A quit while a connect waits on Google still asks that helper for its sign-in before closing it: the helper may
    // have refreshed the sign-in during the connect, and the next start would otherwise connect with the older one.
    private static async Task QuitDuringConnectAsync()
    {
        await using var rig = new GoogleAccountRig();
        await rig.SaveSessionAsync();
        var (asked, _) = rig.Hold("connect");
        rig.Answer("snapshot", () => new
        {
            mobile = new { userID = "synthetic-device", sourceID = "synthetic-account" },
            cookies = new Dictionary<string, string> { ["__Secure-1PSIDTS"] = "refreshed" },
        });
        var connecting = GoogleAccountRig.FailureOf(rig.Google.DiscoverAsync());
        await asked.WaitAsync(Waits.Patience);
        await rig.Google.StopAsync().WaitAsync(Waits.Patience);
        Check(await connecting is not null && rig.Calls("snapshot") == 1 && (await rig.SavedSessionAsync()).Contains("refreshed"),
            "a quit during a connect closed its helper without asking for its last sign-in");
    }

    // Google Voice keeps the time its sign-in was made with the saved session, and moves it only when Google issued a
    // new __Secure-1PSIDTS; SIDCC and the Voice host's own cookies change with every answer and say nothing about it.
    private static void VoiceClock()
    {
        var before = At.AddMinutes(-50);
        var saved = new Dictionary<string, string> { ["SID"] = "s", ["__Secure-1PSIDTS"] = "t1", ["SIDCC"] = "c1" };
        var answered = new Dictionary<string, string>(saved) { ["SIDCC"] = "c2", ["COMPASS"] = "x" };
        var renewed = new Dictionary<string, string>(saved) { ["__Secure-1PSIDTS"] = "t2", ["__Secure-3PSIDTS"] = "t2" };
        Check(GoogleVoiceSignIn.MadeAt(saved, before, answered, At) == before);
        Check(GoogleVoiceSignIn.MadeAt(saved, before, renewed, At) == At);
        // A new account here, or an older saved session whose time was never kept.
        Check(GoogleVoiceSignIn.MadeAt(null, null, saved, At) == At && GoogleVoiceSignIn.MadeAt(saved, null, answered, At) is null);
        Check(GoogleVoiceSignIn.MadeAt(saved, before, new Dictionary<string, string> { ["SID"] = "s" }, At) is null);
        Check(GoogleVoiceSignIn.Changed(saved, answered).Length == 0 &&
            GoogleVoiceSignIn.Changed(saved, renewed) is ["__Secure-1PSIDTS", "__Secure-3PSIDTS"]);
        Check(!GoogleVoiceSignIn.StaleAtLaunch(null, At) && !GoogleVoiceSignIn.StaleAtLaunch(At.AddMinutes(-99), At) &&
            GoogleVoiceSignIn.StaleAtLaunch(At.AddMinutes(-100), At) && GoogleVoiceSignIn.StaleAtLaunch(At.AddDays(-3), At));
        Console.WriteLine("PASS Voice sign-in time moves only with a new __Secure-1PSIDTS");
    }

    // One early try per Voice sign-in, in Google Messages' window; only an answer that would repeat stops it.
    private static void VoiceSchedule()
    {
        TimeSpan M(double minutes) => TimeSpan.FromMinutes(minutes);
        var s = new GoogleVoiceEarlyRenewal();
        Check(!s.Due(At + M(109), At) && !s.Due(At + M(5), null));
        Check(s.Due(At + M(110), At) && !s.Due(At + M(111), At));
        var late = new GoogleVoiceEarlyRenewal();
        Check(!late.Due(At + M(117), At) && !late.Due(At + M(130), At));
        // A passing failure costs that sign-in's try; the next sign-in gets its own.
        Check(!s.Ended("timeout") && !s.Ended("busy") && !s.Ended("gate_timeout") && !s.Off);
        var next = At + M(125);
        Check(s.Due(next + M(112), next));
        foreach (var repeating in new[] { "same", "no_profile", "sign_in_needed", "missing_cookies", "new_window", "wrong_account", "refused" })
        {
            var stopped = new GoogleVoiceEarlyRenewal();
            Check(stopped.Ended(repeating) && stopped.Off && !stopped.Ended(repeating) && !stopped.Due(At + M(110), At));
        }
        Check(!new GoogleVoiceEarlyRenewal().Ended("adopted"));
        Console.WriteLine("PASS Voice renews each sign-in once, at 110 minutes, in place");
    }

    // The Voice helper never calls RotateCookies. How it takes a renewed sign-in in place instead, and what the
    // accounts do around it, is checked through their behavior: VoiceSignInRenewalChecks here, and the helper's Go
    // tests (cookie_replace_test.go, TestRealtimeFailuresCountOnlyInARow).
    private static void VoiceWiring()
    {
        var helper = Source("helpers/GoogleVoice/helper/session.go") + Source("helpers/GoogleVoice/helper/main.go");
        Check(!helper.Contains("RotateCookies\"", StringComparison.Ordinal) && !helper.Contains("rotateLoop", StringComparison.Ordinal) &&
            !helper.Contains("startRotation", StringComparison.Ordinal) && !helper.Contains("\"rotated\"", StringComparison.Ordinal) &&
            !File.Exists(Path.Combine(RepositoryRoot(), "helpers/GoogleVoice/helper/rotate.go")));
        // The saved session is written through to disk, since losing it means signing in again.
        Check(Source("src/MessageLink.Backends/Services/GoogleVoice/GoogleVoiceAccounts.cs").Contains("DurableFile.WriteAsync(", StringComparison.Ordinal));
        // A helper diagnostic about the hand-over reaches the Voice log.
        Check(GoogleVoiceLog.Fields(JsonDocument.Parse("{\"replace\":\"adopted\",\"status\":200}").RootElement) == "replace=adopted status=200");
        Console.WriteLine("PASS Voice takes a renewed sign-in in place and never calls RotateCookies");
    }

    // The early renewal and the two-hour checks, run against a clock of their own.
    private static void Schedule()
    {
        var made = At;
        TimeSpan M(double minutes) => TimeSpan.FromMinutes(minutes);

        // Before 110 minutes nothing; at 110 one early try per sign-in; none past 117, where it could not finish in
        // time.
        var s = new GoogleSignInSchedule();
        Check(s.Tick(made + M(5), made) == (false, default, false));
        Check(s.Tick(made + M(110), made).Early && !s.Tick(made + M(111), made).Early);
        var late = new GoogleSignInSchedule();
        Check(!late.Tick(made + M(118), made).Early);

        // Adopted at 110: the replaced sign-in keeps its checks at 120:20 and 130, and the new one gets its own.
        s.Adopted(made);
        var renewed = made + M(110);
        Check(s.Tick(renewed + M(1), renewed) == (false, default, false) && s.Pending == 4);
        var (check, checkFor, _) = s.Tick(made + M(120.5), renewed);
        Check(check && checkFor == made && s.Pending == 3);
        // Accepted at the old mark: the early renewal worked, and it goes on (the next early try at 110 after renewed).
        Check(!s.CheckAnswered(checkFor, "accepted"));
        Check(s.Tick(made + M(130.5), renewed).Check && s.Pending == 2);
        Check(s.Tick(renewed + M(110), renewed).Early);

        // Refused at the mark of a sign-in it replaced: Google counts from the first sign-in regardless, so it stops.
        var old = new GoogleSignInSchedule();
        old.Tick(made + M(110), made);
        old.Adopted(made);
        old.Tick(renewed, renewed);
        var (_, oldFor, _) = old.Tick(made + M(121), renewed);
        Check(oldFor == made && old.CheckAnswered(oldFor, "refused") && old.EarlyOff && !old.CheckAnswered(oldFor, "refused"));
        Check(old.Tick(made + M(131), renewed).Check && !old.Tick(renewed + M(110), renewed).Early);

        // The same when the refusal is heard first by a ping (as the one observed live was): the renewal after it makes
        // a new sign-in, whose own schedule drops the replaced one's checks, and early renewal stays off.
        var pinged = new GoogleSignInSchedule();
        pinged.Tick(made + M(110), made);
        pinged.Adopted(made);
        pinged.Tick(renewed, renewed);
        Check(!pinged.Refused(made + M(100)) && pinged.Refused(made + M(120)) && pinged.EarlyOff);
        var afterPing = made + M(120.5);
        Check(!pinged.Tick(afterPing, afterPing).Check && pinged.Pending == 2 && !pinged.Tick(afterPing + M(110), afterPing).Early);
        // A refusal at the new sign-in's own two hours says nothing about the replaced one.
        var own = new GoogleSignInSchedule();
        own.Tick(made + M(110), made);
        own.Adopted(made);
        own.Tick(renewed, renewed);
        Check(!own.Refused(renewed + M(120)) && !own.EarlyOff);

        // A new interactive sign-in (a new profile) starts early renewal again.
        var signedIn = new GoogleSignInSchedule();
        signedIn.EarlyEnded("sign_in_needed");
        signedIn.SignedIn();
        Check(!signedIn.EarlyOff && signedIn.Tick(made + M(110), made).Early);

        // A sign-in renewed after a refusal (not adopted early) drops the old one's checks.
        var refused = new GoogleSignInSchedule();
        refused.Tick(made + M(5), made);
        var recovered = made + M(120);
        Check(refused.Tick(recovered + M(1), recovered) == (false, default, false) && refused.Pending == 2);

        // Ticks that missed several marks read once; when the current sign-in's mark is among them, the read is for it,
        // so its own expiry is never taken for the replaced sign-in's.
        var missed = new GoogleSignInSchedule();
        missed.Tick(made, made);
        var (once, onceFor, _) = missed.Tick(made + M(140), made);
        Check(once && onceFor == made && missed.Pending == 0 && !missed.Tick(made + M(141), made).Check);
        var both = new GoogleSignInSchedule();
        both.Tick(made + M(110), made);
        both.Adopted(made);
        both.Tick(renewed, renewed);
        var (_, bothFor, _) = both.Tick(renewed + M(125), renewed);
        Check(bothFor == renewed && !both.CheckAnswered(bothFor, "refused") && !both.EarlyOff);

        // Early renewal withheld once off, even with no check pending.
        var off = new GoogleSignInSchedule();
        off.EarlyEnded("same");
        Check(!off.Tick(made + M(110), made).Early);

        // Only answers that would come again every time stop the early renewal for the run; a dialog, a slow page, a
        // reconnect, a refusal of the sign-in in use meanwhile or a cancelled call cost that sign-in's try alone.
        foreach (var passing in new[] { "dialog", "closed", "stale", "skipped", "not_connected", "refused_meanwhile", "cancelled", "gate_timeout", "browser_slow", "load_failed", "incomplete", "network_unavailable", "history_failed", "request_cancelled" })
        {
            var one = new GoogleSignInSchedule();
            Check(!one.EarlyEnded(passing) && !one.EarlyOff);
        }
        foreach (var lasting in new[] { "same", "no_profile", "sign_in_needed", "wrong_account", "authentication_required", "adopted_refused" })
        {
            var one = new GoogleSignInSchedule();
            Check(one.EarlyEnded(lasting) && one.EarlyOff && !one.EarlyEnded(lasting));
        }
        Console.WriteLine("PASS The early renewal tries once per sign-in, keeps a replaced sign-in's checks, and stops only for answers that repeat");
    }

    // An expiry presumed from the sign-in's age runs the refresh like a refusal; if the refresh cannot help it is
    // cleared silently and the saved sign-in is tried, and a refusal that arrives meanwhile turns it into a real
    // expiry.
    private static void PresumedExpiry()
    {
        var state = new GoogleSignInState();
        Check(state.Expire(At, refreshListening: true, out var held, presumed: true) && held);
        Check(state.SignInExpired && state.Presumed && state.Held(At));
        Check(!state.Expire(At, true, out _, presumed: true));
        Check(state.ClearPresumed() && !state.SignInExpired && !state.Held(At) && !state.ClearPresumed());
        // Cleared, the next refusal is said again.
        Check(state.Expire(At.AddMinutes(1), true, out _));

        var confirmed = new GoogleSignInState();
        confirmed.Expire(At, true, out _, presumed: true);
        Check(!confirmed.Expire(At, true, out _));
        Check(confirmed.SignInExpired && !confirmed.Presumed && !confirmed.ClearPresumed());

        var lost = new GoogleSignInState();
        lost.Expire(At, true, out _, presumed: true);
        lost.LosePairing();
        Check(!lost.Presumed && !lost.ClearPresumed());

        var renewed = new GoogleSignInState();
        renewed.Expire(At, true, out _, presumed: true);
        renewed.SignedIn();
        Check(!renewed.Presumed && !renewed.SignInExpired);
        Console.WriteLine("PASS An expiry presumed from age refreshes first, clears quietly if the refresh cannot help, and a refusal meanwhile makes it real");
    }

    // The timer that ends a hold after five minutes belongs to its own expiry and cannot end the next one's.
    private static void HoldGenerations()
    {
        var state = new GoogleSignInState();
        state.Expire(At, true, out _);
        var first = state.Generation;
        state.SignedIn();
        state.Expire(At.AddMinutes(3), true, out _);
        Check(state.Generation != first && !state.Release(first) && state.Held(At.AddMinutes(3)));
        Check(state.Release(state.Generation) && !state.Held(At.AddMinutes(3)));

        var presumed = new GoogleSignInState();
        presumed.Expire(At, true, out _, presumed: true);
        Check(!presumed.ClearPresumed(presumed.Generation + 1) && presumed.ClearPresumed(presumed.Generation));
        Console.WriteLine("PASS A hold's own timer ends only that hold");
    }

    // The age is kept as one time, read back as written, and a time ahead of the clock is not believed.
    private static void Clock()
    {
        var made = At.AddMinutes(-30);
        Check(GoogleSignInClock.Parse(made.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture), At) == made);
        Check(GoogleSignInClock.Parse(At.AddHours(1).UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture), At) is null);
        Check(GoogleSignInClock.Parse("", At) is null && GoogleSignInClock.Parse("yesterday", At) is null);
        Check(GoogleSignInClock.Stale < TimeSpan.FromHours(2) && GoogleSignInClock.Stale >= TimeSpan.FromMinutes(90));
        Console.WriteLine("PASS The sign-in's age is one time, and a clock that moved makes it unknown rather than wrong");
    }

    // Whether Google issued a new sign-in is read from the sign-in cookies alone: the SIDCC family changes on every
    // answer.
    private static void CookieComparison()
    {
        using var saved = JsonDocument.Parse("""{"cookies":{"SID":"a","__Secure-1PSID":"b","__Secure-1PSIDTS":"c","SIDCC":"d","OSID":"e"}}""");
        var same = new Dictionary<string, string> { ["SID"] = "a", ["__Secure-1PSID"] = "b", ["__Secure-1PSIDTS"] = "c", ["SIDCC"] = "x", ["OSID"] = "y" };
        Check(GoogleSignInCookies.Changed(saved.RootElement, same).Length == 0);
        var rotated = new Dictionary<string, string>(same) { ["__Secure-1PSIDTS"] = "c2" };
        Check(GoogleSignInCookies.Changed(saved.RootElement, rotated) is ["__Secure-1PSIDTS"]);
        var added = new Dictionary<string, string>(same) { ["__Secure-3PSIDTS"] = "f" };
        Check(GoogleSignInCookies.Changed(saved.RootElement, added) is ["__Secure-3PSIDTS"]);
        using var empty = JsonDocument.Parse("{}");
        Check(GoogleSignInCookies.Changed(empty.RootElement, same).Length == 3);
        // Once the browser has handed something over this run, it is compared with that, not with the helper's copy,
        // which the library and the renewal change on their own: the same browser cookies are "same" whatever the saved
        // session says.
        try
        {
            GoogleSignInCookies.Remember(same);
            using var drifted = JsonDocument.Parse("""{"cookies":{"SID":"a","__Secure-1PSID":"b","__Secure-1PSIDTS":"moved-by-the-helper"}}""");
            Check(GoogleSignInCookies.Changed(drifted.RootElement, same).Length == 0);
            Check(GoogleSignInCookies.Changed(drifted.RootElement, rotated) is ["__Secure-1PSIDTS"]);
        }
        finally { GoogleSignInCookies.Forget(); }
        Console.WriteLine("PASS A new sign-in is told from the sign-in cookies only, by name, against what the browser last gave");
    }

    // Cookie names from the helper reach the log checked again, names only; anything else is dropped.
    private static void CookieNames()
    {
        using var ok = JsonDocument.Parse("""{"changed":["SIDCC","__Secure-1PSIDCC"],"added":["a b","x=y",7]}""");
        Check(GoogleReconnect.CookieNames(ok.RootElement, "changed") == "[SIDCC,__Secure-1PSIDCC]");
        Check(GoogleReconnect.CookieNames(ok.RootElement, "added") == "[]" && GoogleReconnect.CookieNames(ok.RootElement, "removed") == "[]");
        Check(HelperErrorCodes.IsKnown("pair_attestation_32") && HelperErrorCodes.IsKnown("pair_failed_code_17"));
        Console.WriteLine("PASS Only cookie names in their own shape reach the log");
    }

    // The dated sign-in history keeps seven days and a bounded size, newest first to survive, and only lines that say
    // something about the connection or the sign-in.
    private static void History()
    {
        string Line(DateTimeOffset at, string text) => GoogleMessagesLog.HistoryStamp(at) + " " + text;
        // The stamp is the same under any regional format, which would otherwise change the time separator and the
        // year.
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            foreach (var name in new[] { "fi-FI", "th-TH", "ar-SA" })
            {
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(name);
                Check(GoogleMessagesLog.KeepHistory([Line(At.AddMinutes(-1), "connect ok")], At).Length == 1);
                Check(GoogleMessagesLog.KeepHistory([Line(At.AddDays(-8), "connect ok")], At).Length == 0);
            }
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = culture; }
        var lines = new[] { Line(At.AddDays(-8), "sign_in saved"), "garbage", Line(At.AddDays(-2), "connect ok"), Line(At.AddMinutes(-1), "cookies merged added=[] changed=[SIDCC] removed=[]") };
        var kept = GoogleMessagesLog.KeepHistory(lines, At);
        Check(kept.Length == 2 && kept[0].EndsWith("connect ok", StringComparison.Ordinal));
        var many = Enumerable.Range(0, 20000).Select(i => Line(At.AddSeconds(-i), new string('x', 60))).Reverse().ToArray();
        var bounded = GoogleMessagesLog.KeepHistory(many, At);
        Check(bounded.Sum(line => line.Length + 1) <= GoogleMessagesLog.HistoryLimit / 2 && bounded[^1] == many[^1]);
        Check(GoogleMessagesLog.InHistory("connection state=signed_out reason=ping_unauthenticated") && GoogleMessagesLog.InHistory("sign_in saved minted=yes changed=[SID]") &&
            GoogleMessagesLog.InHistory("browser early=same action=off") && !GoogleMessagesLog.InHistory("history chat=abc returned=50") && !GoogleMessagesLog.InHistory("event=message state=new"));
        Check(MessageLink.App.Services.DiagnosticLogs.Sources.Any(source => source.Path == GoogleMessagesLog.HistoryFile));
        Console.WriteLine("PASS The sign-in history keeps a week of dated lines, bounded, and nothing about messages");
    }

    // Only a refresh that met the account or password page, or ended without its cookies, counts against the profile.
    private static void RefreshReasons()
    {
        foreach (var reason in new[] { "sign_in_needed", "missing_cookies", "incomplete", "new_window" })
            Check(new GoogleRefreshResult(null, reason).SignInNeeded);
        foreach (var reason in new[] { "gate_timeout", "browser_slow", "load_failed", "no_profile" })
            Check(!new GoogleRefreshResult(null, reason).SignInNeeded);
        Check(!new GoogleRefreshResult(new() { ["SID"] = "x" }, "").SignInNeeded);

        var gate = new GoogleRecoveryGate();
        gate.NoteRefused(At); gate.NoteAttempt(At); gate.NoteFailed();
        gate.NoteRefused(At.AddMinutes(11)); gate.NoteAttempt(At.AddMinutes(11)); gate.NoteFailed();
        Check(gate.Decide(At.AddMinutes(30), true, false, false, false).Verdict == GoogleRecoveryVerdict.Stop);
        gate.NoteSignedIn(At.AddMinutes(31));
        Check(gate.Decide(At.AddMinutes(45), true, false, false, false).Verdict != GoogleRecoveryVerdict.Stop);
        Console.WriteLine("PASS Only a sign-in the profile cannot renew stops the silent refresh, and renewing by hand re-arms it");
    }

    // A sign-in about as old as Google allows, with a kept profile to refresh it from, is refreshed before any helper
    // connects with it. Without a profile, or on a browser whose sign-ins outlast that age (the server's own Chrome),
    // the connect goes ahead.
    private static async Task PresumedBeforeConnectAsync()
    {
        foreach (var (kept, beforeConnect, presumed) in new[] { (true, true, true), (false, true, false), (true, false, false) })
        {
            await using var rig = new GoogleAccountRig();
            await rig.SaveSessionAsync(DateTimeOffset.UtcNow.AddHours(-3));
            if (kept) await rig.KeepProfileAsync();
            rig.Browser.RefreshBeforeConnect = beforeConnect;
            var (refreshing, _) = rig.Browser.Hold();
            rig.StartKeeper();
            var failure = await GoogleAccountRig.FailureOf(rig.Google.DiscoverAsync());
            var what = $"profile={kept} before_connect={beforeConnect}";
            if (presumed)
            {
                Check(failure is MessageLink.Core.Backend.BackendException { Transient: true } && rig.Helpers.Started.Count == 0, what);
                await Within(refreshing, "the refresh before the connect");
            }
            else Check(failure is null && rig.Calls("connect") == 1 && rig.Browser.Refreshes == 0, what);
        }
        Console.WriteLine("PASS An old sign-in with a kept profile is refreshed before any helper connects; without one, or on Chrome, it connects");
    }

    // While the keeper renews, a refused connect and every read after it say that it is renewing, not to go and renew.
    private static async Task RenewingReadsAsync()
    {
        await using var rig = new GoogleAccountRig();
        await rig.SaveSessionAsync();
        await rig.KeepProfileAsync();
        rig.Refuse("connect", "authentication_required");
        var (refreshing, _) = rig.Browser.Hold();
        rig.StartKeeper();
        var renewing = GoogleReadFailure.Renewing().Message;
        Check(await GoogleAccountRig.FailureOf(rig.Google.DiscoverAsync()) is { } connect && connect.Message == renewing, "the refused connect");
        await Within(refreshing, "the refresh");
        Check(await GoogleAccountRig.FailureOf(rig.Google.GetAccountsAsync()) is { } read && read.Message == renewing && rig.Calls("connect") == 1, "a read while it renews");

        // Refused mid-session: the helper says signed_out before it fails the read in flight, and it stays in place while
        // the keeper renews. Neither that read nor a listener the library then gives up on says the account disconnected
        // over the held notice.
        await using var refused = new GoogleAccountRig();
        await refused.SaveSessionAsync();
        await refused.KeepProfileAsync();
        var (renewingMidSession, _) = refused.Browser.Hold();
        refused.StartKeeper();
        refused.Listen();
        await Until(() => refused.Heard(RealtimeKind.Connected).Count == 1, "the connection");
        refused.Answer("ui.chatList", _ =>
        {
            refused.SayConnection("signed_out");
            return Task.FromException<object?>(new InvalidOperationException("authentication_required"));
        });
        Check(await refused.Google.CheckSignInAsync(CancellationToken.None) == "refused", "the refused read");
        await Within(renewingMidSession, "the refresh after the refused read");
        refused.SayConnection("listen_failed");
        // Fixed: an event that should not come has no event to wait for, only time for it to arrive.
        await Task.Delay(200);
        Check(refused.Heard(RealtimeKind.Disconnected).Count == 0 && refused.Helpers.Started.Count == 1, "a disconnect said over the held notice");
        Console.WriteLine("PASS While the sign-in is renewed, the refused connect and every read after it say it is renewing, and nothing says the account disconnected");
    }

    // A listener the library gave up on reconnects; Google's logout marker reconnects once and, said again, is a refused
    // sign-in for the renewal to look into rather than a pairing declared lost.
    private static async Task MidSessionAsync()
    {
        await using (var rig = new GoogleAccountRig())
        {
            await rig.SaveSessionAsync();
            rig.Listen();
            await Until(() => rig.Heard(RealtimeKind.Connected).Count == 1, "the connection");
            rig.SayConnection("listen_failed");
            await Until(() => rig.Heard(RealtimeKind.Disconnected).Count == 1 && rig.Heard(RealtimeKind.Connected).Count == 2, "the reconnect after a dead listener");
            Check(rig.Helpers.Started.Count == 2 && !rig.Google.SignInExpired);
        }
        await using (var rig = new GoogleAccountRig())
        {
            await rig.SaveSessionAsync();
            rig.Listen();
            await Until(() => rig.Heard(RealtimeKind.Connected).Count == 1, "the connection");
            rig.SayConnection("logged_out");
            await Until(() => rig.Heard(RealtimeKind.Connected).Count == 2, "the reconnect after one logout marker");
            Check(!rig.Google.SignInExpired && !rig.Google.PairingLost, "one logout marker");
            rig.SayConnection("logged_out");
            await Until(() => rig.Google.SignInExpired, "the second logout marker");
            Check(!rig.Google.PairingLost);
        }
        Console.WriteLine("PASS A dead listener reconnects; a second logout marker is a refused sign-in, not a lost pairing");
    }

    // A pairing or renewal the phone accepted is written whatever happens after the answer (the caller giving up, the
    // copy of the old pairing failing), and nothing counts it signed in until it is written. A new pairing keeps the old
    // one beside it. The invisible renewal never pairs: with nothing saved it fails, from the backend or the keeper.
    private static async Task PairingWrittenAsync()
    {
        var cookies = new Dictionary<string, string> { ["__Secure-1PSIDTS"] = "renewed" };
        object Paired(string device) => new { mobile = new { userID = device, sourceID = "synthetic-account" } };
        async Task<GoogleAccountRig> ExpiredAsync()
        {
            var rig = new GoogleAccountRig();
            await rig.SaveSessionAsync();
            rig.Refuse("connect", "authentication_required");
            await GoogleAccountRig.FailureOf(rig.Google.DiscoverAsync());
            Check(rig.Google.SignInExpired);
            rig.Accept("connect");
            return rig;
        }

        await using (var rig = await ExpiredAsync())
        {
            var before = await File.ReadAllBytesAsync(rig.Google.Files.SessionFile);
            rig.Answer("pair.finish", () => Paired("synthetic-new-device"));
            await Within(rig.Google.SignInAsync(cookies, new Progress<string>(), CancellationToken.None, asNewDevice: true));
            Check((await File.ReadAllBytesAsync(rig.Google.Files.SessionFile + ".previous")).SequenceEqual(before) && (await rig.SavedSessionAsync()).Contains("synthetic-new-device", StringComparison.Ordinal)
                && !rig.Google.SignInExpired, "a new pairing over a saved one");
        }
        await using (var rig = await ExpiredAsync())
        {
            Directory.CreateDirectory(rig.Google.Files.SessionFile + ".previous");
            rig.Answer("pair.finish", () => Paired("synthetic-new-device"));
            await Within(rig.Google.SignInAsync(cookies, new Progress<string>(), CancellationToken.None, asNewDevice: true));
            Check((await rig.SavedSessionAsync()).Contains("synthetic-new-device", StringComparison.Ordinal) && !rig.Google.SignInExpired, "the old pairing's copy failing undid the new one");
        }
        await using (var rig = await ExpiredAsync())
        {
            using var cancel = new CancellationTokenSource();
            rig.Google.ValidateAccount = (_, _) => { cancel.Cancel(); return Task.CompletedTask; };
            rig.Answer("reauthenticate", () => Paired("synthetic-renewed-device"));
            await Within(rig.Google.SignInAsync(cookies, new Progress<string>(), cancel.Token));
            Check((await rig.SavedSessionAsync()).Contains("synthetic-renewed-device", StringComparison.Ordinal) && !rig.Google.SignInExpired, "a caller giving up after the answer lost the renewal");
        }
        await using (var rig = await ExpiredAsync())
        {
            rig.Answer("reauthenticate", () => Paired("synthetic-renewed-device"));
            Exception? failure;
            using (new FileStream(rig.Google.Files.SessionFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                failure = await GoogleAccountRig.FailureOf(rig.Google.SignInAsync(cookies, new Progress<string>(), CancellationToken.None));
            Check(failure is not null && rig.Google.SignInExpired, "a renewal that could not be written counted as signed in");
        }
        await using (var rig = new GoogleAccountRig())
        {
            Check(await GoogleAccountRig.FailureOf(rig.Google.SignInAsync(cookies, new Progress<string>(), CancellationToken.None, renewOnly: true))
                is MessageLink.Core.Backend.BackendException { Failure: MessageLink.Core.Backend.BackendFailure.AuthenticationRequired } && rig.Calls("pair.start") == 0, "an invisible renewal paired");
        }
        await using (var rig = new GoogleAccountRig())
        {
            await rig.SaveSessionAsync();
            await rig.KeepProfileAsync();
            rig.Refuse("connect", "authentication_required");
            var (refreshing, answer) = rig.Browser.Hold();
            var keeper = rig.StartKeeper();
            await GoogleAccountRig.FailureOf(rig.Google.DiscoverAsync());
            await Within(refreshing, "the refresh");
            File.Delete(rig.Google.Files.SessionFile);
            answer.SetResult(GoogleAccountRig.StandInBrowser.Renewed());
            await Until(() => rig.Host.Resumes == 1 && !keeper.Recovering, "the keeper's renewal");
            Check(rig.Calls("pair.start") == 0 && rig.Google.SignInExpired, "the keeper's renewal paired");
        }
        Console.WriteLine("PASS An accepted pairing is written whatever follows its answer and only then counted; a new one keeps the old beside it; nothing invisible pairs");
    }

    // A refresh that found the sign-in needs the person counts against the next; two such stop the refresh until the person
    // signs in, while a page that did not load does not. A refresh made only for the sign-in's age, which renewed nothing
    // or failed for a reason that says nothing about the sign-in, does not count: Google's own refusal right after it is
    // refreshed at once.
    private static async Task AttemptsCountedAsync()
    {
        foreach (var (reason, counted) in new[] { ("sign_in_needed", true), ("page_failed", false) })
        {
            var clock = new ManualClock(DateTimeOffset.UtcNow);
            await using var rig = new GoogleAccountRig();
            await rig.SaveSessionAsync();
            await rig.KeepProfileAsync();
            rig.Browser.Next = () => GoogleAccountRig.StandInBrowser.Failed(reason);
            rig.Refuse("connect", "authentication_required");
            rig.StartKeeper(clock);
            await GoogleAccountRig.FailureOf(rig.Google.DiscoverAsync());
            // The age tick, and the spacing's wait for the next refresh.
            await Until(() => rig.Browser.Refreshes == 1 && clock.Pending == 2, $"{reason}: the first refresh and the wait after it");
            clock.Advance(GoogleRecoveryGate.Spacing);
            if (counted)
            {
                await Until(() => rig.Browser.Refreshes == 2, $"{reason}: the second refresh");
                // Fixed: a refresh that should not come has no event to wait for, only time for it to be put off.
                await Task.Delay(200);
                clock.Advance(GoogleRecoveryGate.Spacing);
                await Task.Delay(200);
                Check(rig.Browser.Refreshes == 2, $"{reason}: refreshes={rig.Browser.Refreshes}");
            }
            else
            {
                await Until(() => rig.Browser.Refreshes == 2 && clock.Pending == 2, $"{reason}: the second refresh and the wait after it");
                clock.Advance(GoogleRecoveryGate.Spacing);
                await Until(() => rig.Browser.Refreshes == 3, $"{reason}: the third refresh");
            }
        }

        foreach (var ending in new[] { "same", "page_failed", "renewal_failed" })
        {
            await using var rig = new GoogleAccountRig();
            await rig.SaveSessionAsync(DateTimeOffset.UtcNow.AddHours(-3));
            await rig.KeepProfileAsync();
            rig.Browser.Next = ending switch
            {
                "same" => () => GoogleAccountRig.StandInBrowser.Renewed("saved"),
                "page_failed" => () => GoogleAccountRig.StandInBrowser.Failed("page_failed"),
                _ => () => GoogleAccountRig.StandInBrowser.Renewed(),
            };
            rig.Refuse("reauthenticate", "phone_unavailable");
            rig.Refuse("connect", "authentication_required");
            var keeper = rig.StartKeeper();
            await GoogleAccountRig.FailureOf(rig.Google.DiscoverAsync());
            await Until(() => rig.Host.Reloads == 1 && !keeper.Recovering && !rig.Google.SignInExpired, $"{ending}: the presumption let go");
            Check(rig.Helpers.Started.Count == (ending == "renewal_failed" ? 1 : 0), ending);
            await GoogleAccountRig.FailureOf(rig.Google.DiscoverAsync());
            await Until(() => rig.Browser.Refreshes == 2, $"{ending}: the refresh for Google's own refusal");
        }
        Console.WriteLine("PASS A refresh that needs the person counts and two stop it; a page that did not load, or an age refresh that renewed nothing, does not count");
    }

    // Ten minutes before the two hours, new cookies from the kept profile go to the running helper in place: nothing
    // pauses, reconnects or pairs, and the helper is read 15 s later. The reads at the two hours of the sign-in it
    // replaced still happen. If Google refuses right after an adoption, early renewal stops. A refusal the read hears
    // starts a renewal whose hold the early renewal does not take back. The read at the two hours happens without one.
    private static async Task EarlyRenewalAsync()
    {
        async Task<(GoogleAccountRig Rig, ManualClock Clock, GoogleSignInKeeper Keeper)> ConnectedAsync(TimeSpan age)
        {
            var clock = new ManualClock(DateTimeOffset.UtcNow);
            var rig = new GoogleAccountRig();
            await rig.SaveSessionAsync();
            await rig.KeepProfileAsync();
            await Within(rig.Google.DiscoverAsync());
            await rig.Google.Files.Clock.RecordAsync(clock.GetUtcNow() - age);
            return (rig, clock, rig.StartKeeper(clock));
        }
        var tick = TimeSpan.FromSeconds(15);

        // The keeper lets its flag go just before it starts the 15 s wait: the clock moves on only once that wait is on it,
        // beside the age timer and the time limit of the refresh.
        var (adopting, adoptingClock, adoptingKeeper) = await ConnectedAsync(TimeSpan.FromMinutes(111));
        await using (adopting)
        {
            var made = adopting.Google.Files.Clock.MadeAt!.Value;
            adoptingClock.Advance(tick);
            await Until(() => adopting.Calls("cookies.replace") == 1 && !adoptingKeeper.Recovering && adoptingClock.Pending == 3, "the adoption");
            Check(adopting.Host.Pauses == 0 && adopting.Host.Reconnects == 0 && adopting.Calls("reauthenticate") == 0 && adopting.Calls("pair.start") == 0
                && adopting.Helpers.Started.Count == 1 && adopting.Browser.Refreshes == 1, "the early renewal stopped or replaced something");
            adoptingClock.Advance(tick);
            await Until(() => adopting.Calls("ui.chatList") == 2, "the read after the adoption");
            while (adoptingClock.GetUtcNow() - made < GoogleSignInSchedule.Checks[0]) adoptingClock.Advance(tick);
            await Until(() => adopting.Calls("ui.chatList") == 3, "the read at the replaced sign-in's two hours");
            // Refused at the replaced sign-in's second read, past the stretch where any refusal counts as its two
            // hours: only the read's own answer says the early renewal did not help.
            var once = 0;
            adopting.Answer("ui.chatList", _ =>
            {
                if (Interlocked.Exchange(ref once, 1) == 1) return Task.FromResult<object?>(Array.Empty<object>());
                adopting.SayConnection("signed_out");
                return Task.FromException<object?>(new InvalidOperationException("authentication_required"));
            });
            while (adoptingClock.GetUtcNow() - made < GoogleSignInSchedule.Checks[1]) adoptingClock.Advance(tick);
            await Until(() => adopting.Calls("reauthenticate") == 1 && !adoptingKeeper.Recovering && adopting.Google.CanReceive && !adopting.Google.SignInExpired, "the renewal after the refused read");
            Check(adopting.Browser.Refreshes == 2);
            await adopting.Google.Files.Clock.RecordAsync(adoptingClock.GetUtcNow() - TimeSpan.FromMinutes(111));
            adoptingClock.Advance(tick);
            // Fixed: an early renewal that should not start has no event to wait for, only time for it to start.
            await Task.Delay(200);
            Check(adopting.Browser.Refreshes == 2, $"early renewal went on after Google refused the replaced sign-in at its mark: refreshes={adopting.Browser.Refreshes}");
        }

        var (refused, refusedClock, refusedKeeper) = await ConnectedAsync(TimeSpan.FromMinutes(111));
        await using (refused)
        {
            refusedClock.Advance(tick);
            await Until(() => refused.Calls("cookies.replace") == 1 && !refusedKeeper.Recovering && refusedClock.Pending == 3, "the adoption");
            var once = 0;
            refused.Answer("ui.chatList", _ =>
            {
                if (Interlocked.Exchange(ref once, 1) == 1) return Task.FromResult<object?>(Array.Empty<object>());
                refused.SayConnection("signed_out");
                return Task.FromException<object?>(new InvalidOperationException("authentication_required"));
            });
            refusedClock.Advance(tick);
            await Until(() => refused.Host.Reconnects == 1 && !refusedKeeper.Recovering && refused.Google.CanReceive && !refused.Google.SignInExpired, "the renewal after the refusal");
            Check(refused.Browser.Refreshes == 2);
            await refused.Google.Files.Clock.RecordAsync(refusedClock.GetUtcNow() - TimeSpan.FromMinutes(111));
            refusedClock.Advance(tick);
            // Fixed: an early renewal that should not start has no event to wait for, only time for it to start.
            await Task.Delay(200);
            Check(refused.Browser.Refreshes == 2, $"early renewal went on after Google refused an adoption: refreshes={refused.Browser.Refreshes}");
        }

        var (holding, holdingClock, holdingKeeper) = await ConnectedAsync(TimeSpan.FromMinutes(111));
        await using (holding)
        {
            holdingClock.Advance(tick);
            await Until(() => holding.Calls("cookies.replace") == 1 && !holdingKeeper.Recovering && holdingClock.Pending == 3, "the adoption");
            var (renewing, _) = holding.Browser.Hold();
            holding.SayConnection("signed_out");
            await Within(renewing, "the renewal after the refusal");
            holdingClock.Advance(tick);
            // Fixed: the early renewal's end has no event of its own, only time to run.
            await Task.Delay(200);
            Check(holdingKeeper.Recovering, "the early renewal took back the flag of the renewal its check started");
        }

        var (checking, checkingClock, _) = await ConnectedAsync(GoogleSignInSchedule.Checks[0] + TimeSpan.FromSeconds(10));
        await using (checking)
        {
            checkingClock.Advance(tick);
            await Until(() => checking.Calls("ui.chatList") == 2, "the read at the two hours");
            Check(checking.Browser.Refreshes == 0);
        }
        Console.WriteLine("PASS Early renewal hands new cookies to the running helper without pausing, reconnecting or pairing, reads it after, keeps the replaced sign-in's reads, stops when Google refuses an adoption, and leaves a renewal's hold alone");
    }

    // A send the helper refused at the call never went, and says so; an error the helper answers after the call keeps the
    // uncertain wording.
    private static async Task SendsAsync()
    {
        await using var rig = new GoogleAccountRig();
        await rig.SaveSessionAsync();
        await Within(rig.Google.DiscoverAsync());
        var chat = rig.Google.Models.Qualify("synthetic-chat");
        rig.Answer("ui.sendPermission", () => new { allowed = true, maxTextLength = 65536 });
        rig.Refuse("ui.sendText", "send_rejected");
        Check(await GoogleAccountRig.FailureOf(rig.Google.SendTextAsync(chat, "synthetic")) is MessageLink.Core.Services.SendException { OutcomeUnknown: false }
            && rig.Calls("ui.sendText") == 1, "a refused send");
        rig.Answer("ui.sendText", () => new { outcome = "unknown" });
        Check(await GoogleAccountRig.FailureOf(rig.Google.SendTextAsync(chat, "synthetic")) is MessageLink.Core.Services.SendException { OutcomeUnknown: true }
            && rig.Calls("ui.sendText") == 2, "an error after the call");
        // A code the helper does not list as a refusal may have come after the send (internal_error is its catch-all).
        rig.Refuse("ui.sendText", "internal_error");
        Check(await GoogleAccountRig.FailureOf(rig.Google.SendTextAsync(chat, "synthetic")) is MessageLink.Core.Services.SendException { OutcomeUnknown: true }
            && rig.Calls("ui.sendText") == 3, "an unlisted code");
        Console.WriteLine("PASS A send the helper refused never went and says so; an error after the call is uncertain");
    }

    // Outside the backend: how long Google set the short-lived cookie to last is put in words; the helper only watches the
    // cookies Google's answers set and takes new ones in place; the window pairs nothing itself; and while the sign-in is
    // renewed nobody is sent to Settings.
    private static void OutsideTheBackend()
    {
        Check(GoogleRefreshResult.Lifetime(true, 0, At) == "session" && GoogleRefreshResult.Lifetime(false, -1, At) == "session" &&
            GoogleRefreshResult.Lifetime(false, At.AddMinutes(10).ToUnixTimeSeconds() + 1, At) == "10" &&
            GoogleRefreshResult.Lifetime(false, At.AddMinutes(-3).ToUnixTimeSeconds(), At) == "past" &&
            GoogleRefreshResult.Lifetime(false, At.AddYears(40).ToUnixTimeSeconds(), At) == "5256000");
        var helperWatch = Source("helpers/GoogleMessages/helper/cookie_watch.go");
        Check(!helperWatch.Contains("net/http", StringComparison.Ordinal) && !File.Exists(Path.Combine(RepositoryRoot(), "helpers/GoogleMessages/helper/cookie_rotation.go")));
        Check(Source("helpers/GoogleMessages/helper/main.go").Contains("case \"cookies.replace\":", StringComparison.Ordinal));
        Check(!File.Exists(Path.Combine(RepositoryRoot(), "src/MessageLink.App/MainWindow.GoogleSignIn.cs")));
        Check(GoogleReadFailure.Renewing().Failure == MessageLink.Core.Backend.BackendFailure.AuthenticationRequired &&
            !GoogleReadFailure.Renewing().Message.Contains("Settings", StringComparison.Ordinal));
        Console.WriteLine("PASS Cookie lifetimes are put in words, the helper takes cookies in place without asking Google, and nothing sends a renewing person to Settings");
    }

    private static string Source(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool condition, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Google sign-in lifetime regression at line {line}{(what is null ? "" : ": " + what)}"); }
}
