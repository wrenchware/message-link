using System.Text.Json;
using MessageLink.App;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Helpers;

// Google refuses every Google-account sign-in this app makes about two hours after it was made (Google Messages and
// Google Voice alike, eleven times in a row), and the helper's cookie renewal never moved that clock while its log said
// "renewed". So an old sign-in is refreshed before a connect Google would refuse, the refusal is caught on the first
// refused request, the renewal is written before anything can undo it, nothing tells the user to renew or re-pair
// while the window renews it, and the log says which cookies moved and when.
internal static class GoogleSignInLifetimeChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 25, 8, 0, 0, TimeSpan.Zero);

    public static Task RunAsync()
    {
        PresumedExpiry();
        HoldGenerations();
        Clock();
        CookieComparison();
        CookieNames();
        History();
        RefreshReasons();
        Schedule();
        Wiring();
        VoiceClock();
        VoiceSchedule();
        VoiceWiring();
        Console.WriteLine("12 Google sign-in lifetime checks passed.");
        return Task.CompletedTask;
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

    // Where it is wired: an old sign-in is refreshed before the connect, a renewal is written before its bookkeeping
    // and whatever its caller does meanwhile, the invisible refresh never pairs, a send the helper refused is not
    // "unknown", a second logout marker asks the renewal rather than declaring the pairing lost, and a dead listener
    // reconnects.
    private static void Wiring()
    {
        var backend = Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.cs");
        var presume = backend.IndexOf("PresumeExpired()) throw GoogleReadFailure.Renewing();", StringComparison.Ordinal);
        Check(presume > 0 && presume < backend.IndexOf("var owner = await Helper.StartAsync(", StringComparison.Ordinal));
        Check(backend.Contains("else if (state==\"listen_failed\" && !signIn.SignInExpired && !signIn.PairingLost && Helper.MarkDown(reporter))", StringComparison.Ordinal));

        var authentication = Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.Authentication.cs");
        // The new pairing's bookkeeping (which cannot fail it) first, then the durable write, then nothing that can
        // undo it.
        var commit = authentication.IndexOf("await CommitSessionAsync(encrypted);", StringComparison.Ordinal);
        var keep = authentication.IndexOf("if (replaced is not null) await KeepLocalProfileAsync(", StringComparison.Ordinal);
        Check(keep > 0 && commit > keep && commit < authentication.IndexOf("NoteSignedIn();", StringComparison.Ordinal));
        Check(authentication.Contains("catch (Exception failure) { GoogleMessagesLog.Write($\"sign_in new_device profile_kept=failed", StringComparison.Ordinal));
        Check(!authentication.Contains("token.ThrowIfCancellationRequested();", StringComparison.Ordinal));
        Check(!authentication.Contains("File.WriteAllBytesAsync(GoogleSessionProfile.SessionPath", StringComparison.Ordinal));
        Check(authentication.Contains("if (renewOnly && fresh) throw", StringComparison.Ordinal));

        var session = Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.Session.cs");
        Check(System.Text.RegularExpressions.Regex.Matches(session, @"DurableFile\.WriteAsync\(temporary,encrypted\)").Count == 2);

        var recovery = Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleSignInKeeper.cs");
        var host = Source("src/MessageLink.App/MainWindow.GoogleRecovery.cs");
        // The refusal-driven refresh is the one invisible renewal; the early look takes nothing.
        Check(System.Text.RegularExpressions.Regex.Matches(recovery, @"asNewDevice: false, renewOnly: true\)").Count == 1);
        Check(recovery.Contains("backend.SilentRefreshAvailable = () => browser.RefreshBeforeConnect && backend.Files.BrowserProfile.Id is not null;", StringComparison.Ordinal));
        Check(recovery.Contains("if (refreshed.SignInNeeded) googleRecovery.NoteFailed();", StringComparison.Ordinal));

        var sending = Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.Sending.cs");
        var call = sending.IndexOf("try { result = await connection.CallAsync(\"ui.sendText\"", StringComparison.Ordinal);
        var refused = sending.IndexOf("catch (InvalidOperationException refused)", StringComparison.Ordinal);
        // Only the call is read as "never sent"; the answer after it keeps the uncertain wording.
        Check(call > 0 && refused > call && refused < sending.IndexOf("// Durations only", StringComparison.Ordinal));

        var reconnect = Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.Reconnect.cs");
        Check(reconnect.Contains("MarkSignInExpired(\"logged_out_twice\")", StringComparison.Ordinal) && !reconnect.Contains("MarkPairingLost(\"logged_out_twice\")", StringComparison.Ordinal));
        Check(reconnect.Contains("if (authenticationRequired && signIn.Held(DateTimeOffset.UtcNow)) throw GoogleReadFailure.Renewing();", StringComparison.Ordinal));

        // The early renewal never stops synchronization or replaces the running helper, so it cannot cost a send: new
        // cookies go to the helper in place (cookies.replace), and the checks of the sign-in they replaced are kept.
        var earlyStart = recovery.IndexOf("private async Task EarlyGoogleRefreshAsync", StringComparison.Ordinal);
        var early = recovery[earlyStart..recovery.IndexOf("private void ReleaseGoogleSignInNotice", earlyStart, StringComparison.Ordinal)];
        Check(!early.Contains("Sync.StopAsync", StringComparison.Ordinal) && !early.Contains("PauseSyncAsync", StringComparison.Ordinal) && !early.Contains("backend.SignInAsync(", StringComparison.Ordinal));
        Check(early.Contains("adopted = await backend.AdoptCookiesAsync(cookies, adopt.Token);", StringComparison.Ordinal) &&
            early.Contains("if (adopted == \"adopted\") googleSchedule.Adopted(made);", StringComparison.Ordinal) &&
            early.Contains("if (adopted == \"adopted\" && outcome is \"refused\" or \"superseded\") Ended(\"adopted_refused\");", StringComparison.Ordinal) &&
            recovery.Contains("var (check, checkFor, early) = googleSchedule.Tick(now, made);", StringComparison.Ordinal) &&
            recovery.Contains("googleSchedule.CheckAnswered(checkFor, outcome)", StringComparison.Ordinal));
        Check(session.Contains("await connection.CallAsync(\"cookies.replace\", new { cookies }, token);", StringComparison.Ordinal) &&
            Source("helpers/GoogleMessages/helper/main.go").Contains("case \"cookies.replace\":", StringComparison.Ordinal));
        // The helper is tried a moment after every look that got new cookies, and the flag the look let go of for that
        // is not taken back from a renewal the check may have started.
        Check(early.Contains("outcome = await backend.CheckSignInAsync(check.Token);", StringComparison.Ordinal) && early.Contains("if (holding) googleRecovering = false;", StringComparison.Ordinal) && early.Contains("\"skipped\" : null;", StringComparison.Ordinal));
        // How long Google set the short-lived cookie to last is logged at every refresh, as minutes or a fixed word.
        Check(recovery.Contains("browser cookies sidts_lifetime_min={refreshed.SidtsLifetime}", StringComparison.Ordinal));
        Check(GoogleRefreshResult.Lifetime(true, 0, At) == "session" && GoogleRefreshResult.Lifetime(false, -1, At) == "session" &&
            GoogleRefreshResult.Lifetime(false, At.AddMinutes(10).ToUnixTimeSeconds() + 1, At) == "10" &&
            GoogleRefreshResult.Lifetime(false, At.AddMinutes(-3).ToUnixTimeSeconds(), At) == "past" &&
            GoogleRefreshResult.Lifetime(false, At.AddYears(40).ToUnixTimeSeconds(), At) == "5256000");
        // The helper never asks RotateCookies; it only watches and saves what Google's answers set.
        var helperWatch = Source("helpers/GoogleMessages/helper/cookie_watch.go");
        Check(!helperWatch.Contains("net/http", StringComparison.Ordinal) && !File.Exists(Path.Combine(RepositoryRoot(), "helpers/GoogleMessages/helper/cookie_rotation.go")));
        // A presumed attempt that renewed nothing, or failed for a reason that says nothing about the sign-in, does not
        // count against the refresh a real refusal will need; it is asked again at each decision.
        Check(recovery.Contains("else if (Presumed()) googleRecovery.Withdraw();", StringComparison.Ordinal) &&
            recovery.Contains("if (Presumed() && (await backend.ChangedFromSavedAsync(cookies)).Length == 0)", StringComparison.Ordinal) &&
            recovery.Contains("if (Presumed()) googleRecovery.Withdraw();\n            else googleRecovery.NoteFailed();", StringComparison.Ordinal));
        // What the sign-in state says is drawn in one place, from the backend's event, including the Google card's
        // line, which never clears the account list; a cleared presumption finishes the launch load it interrupted.
        Check(host.Contains("account.Changed += StateChanged;", StringComparison.Ordinal) &&
            host.Contains("Connection.ReportStopped(", StringComparison.Ordinal) && recovery.Contains("host.ReloadAfterRelease();", StringComparison.Ordinal));
        // One read at the two hours, and a refused helper never retries with the refused cookies for hours.
        Check(recovery.Contains("backend.CheckSignInAsync(", StringComparison.Ordinal) && reconnect.Contains("_ = RetireRefusedHelperAsync();", StringComparison.Ordinal));
        Check(!sending.Contains("helper!.CallAsync(\"ui.sendText\"", StringComparison.Ordinal) && sending.Contains("outcome=not_sent reason=no_helper", StringComparison.Ordinal));

        // The window pairs nothing itself (the server's page does), so no pairing of its own can be silent.
        Check(!File.Exists(Path.Combine(RepositoryRoot(), "src/MessageLink.App/MainWindow.GoogleSignIn.cs")));
        Check(GoogleReadFailure.Renewing().Failure == MessageLink.Core.Backend.BackendFailure.AuthenticationRequired &&
            !GoogleReadFailure.Renewing().Message.Contains("Settings", StringComparison.Ordinal));
        Console.WriteLine("PASS Refresh before a doomed connect, commit before bookkeeping, no silent pairing, honest send and marker handling");
    }

    private static string Source(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Google sign-in lifetime regression at line {line}"); }
}
