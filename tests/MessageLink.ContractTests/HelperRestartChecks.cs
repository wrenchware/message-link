using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.App.Services.Helpers;

// Connection health's Restart: it waits for sends on that helper, asks past fifteen seconds, is refused while the
// service signs in, runs one at a time per helper, spends Instagram's recovery budget rather than one of its own, and
// each provider's restart is its saved-session resume rather than a pairing or a sign-in. Fake helpers and a clock that
// moves only when something waits on it; no process, session or account is involved.
internal static class HelperRestartChecks
{
    public static async Task RunAsync()
    {
        // The helpers already running when these began; every one these checks start is closed by their end, since later suites count them.
        var live = HelperConnection.LiveCount;
        await WaitsForSendsAsync();
        await StagedByTheHostAsync();
        await StagesAroundTheStopAsync();
        await RefusedWhileSigningInAsync();
        await OneAtATimeAsync();
        await SendBetweenWaitAndStopAsync();
        await BusyWithoutSendAsync();
        InstagramBudget();
        await SealRefusesUnderSendAsync();
        RestoreOnly();
        await InstagramResumeFailsAsync();
        await InstagramRefusedSealRefundsAsync();
        await InstagramRefundAfterBudgetReturnedAsync();
        await InstagramRestartBesideStartAsync();
        await InstagramStopDuringRestartAsync();
        await InstagramRecoveryBesideReconnectAsync();
        await InstagramAutomaticResumeBesideConnectedAsync();
        await InstagramStoodAsideKeepsNewerRecoveryAsync();
        await InstagramRestoreKeepsNewerRecoveryAsync();
        await InstagramReadOfRequestAsync();
        await VoiceRestartSignedOutAsync();
        await VoiceRestartRefusedAsync();
        await SignInRefusedWordedAsync();
        await InstagramStartFailureTypedAsync();
        Check(HelperConnection.LiveCount == live);
        Console.WriteLine("PASS The restart checks leave no helper they started running");
    }

    private static async Task WaitsForSendsAsync()
    {
        var clock = new SteppingClock();
        var lines = new ConcurrentQueue<string>();
        var restarts = new HelperRestarts(clock, lines.Enqueue);
        var target = new FakeTarget("messenger") { Sending = at => at < TimeSpan.FromSeconds(4) ? 1 : 0, Clock = clock };
        Check((await restarts.RunAsync("messenger:", target, settle: true, force: false, token: null)) is { Outcome: "settled", WaitedMs: 4000 } && target.Restarts.Count == 0);
        var result = await restarts.RunAsync("messenger:", target, settle: false, force: false, token: null);
        Check(result is { Outcome: "reconnected", Code: null, Forced: false });
        // Stopped only once the send was answered, and never while it was in flight.
        Check(target.Restarts.Count == 1 && target.Restarts[0] == (false, TimeSpan.FromSeconds(4)));
        Check(lines.SequenceEqual(["helper restart name=messenger outcome=settled waited_ms=4000", "helper restart name=messenger outcome=reconnected waited_ms=0"]));
        Console.WriteLine("PASS Restart waits for a send in flight on that helper to be answered before it stops anything, and logs name, outcome and wait only");
    }

    // The restart for a caller that cannot be asked in the middle (a client of the server): a settle call waits and
    // stops nothing, ending `settled` or `asking` with a token naming the sends in flight; the stop call never waits,
    // and a yes counts only for those sends.
    private static async Task StagedByTheHostAsync()
    {
        var clock = new SteppingClock();
        var lines = new ConcurrentQueue<string>();
        var restarts = new HelperRestarts(clock, lines.Enqueue);

        var idle = new FakeTarget("messenger") { Clock = clock };
        Check((await restarts.RunAsync("messenger:", idle, settle: true, force: false, token: null)) is { Outcome: "settled", WaitedMs: 0 } && idle.Restarts.Count == 0);
        Check((await restarts.RunAsync("messenger:", idle, settle: false, force: false, token: null)) is { Outcome: "reconnected", Forced: false } && idle.Restarts.Count == 1);
        // Sends that settle inside the wait are waited for by the settle call, which still stops nothing.
        var later = new SteppingClock();
        var settling = new FakeTarget("gvoice") { Sending = at => at < TimeSpan.FromSeconds(3) ? 1 : 0, Clock = later };
        Check((await new HelperRestarts(later, _ => { }).RunAsync("gvoice:k:", settling, true, false, null)) is { Outcome: "settled" } settled && settled.WaitedMs == 3000 && settling.Restarts.Count == 0);

        // Sends that outlast it: asked at fifteen seconds with their mark, nothing stopped.
        var stuck = new FakeTarget("instagram") { Sending = _ => 1, Clock = clock, Began = _ => 4 };
        var asking = await restarts.RunAsync("instagram:", stuck, true, false, null);
        Check(asking is { Outcome: "asking", Code: null, Forced: false, Token: "4" } && asking.WaitedMs == 15000 && stuck.Restarts.Count == 0 && !restarts.IsRunning("instagram:"));
        Check(lines.Last() == "helper restart name=instagram outcome=asking waited_ms=15000" && !lines.Any(line => line.Contains("token", StringComparison.OrdinalIgnoreCase)));
        Check(HelperRestarts.Describe(asking, "instagram:") == HelperRestarts.Describe(HelperRestartStep.Asking));
        // The stop call does not wait: a send in flight is `waiting`, and a yes without the token it was asked with is
        // no yes.
        Check((await restarts.RunAsync("instagram:", stuck, false, false, null)) is { Outcome: "waiting" } && stuck.Now == TimeSpan.FromSeconds(15));
        Check((await restarts.RunAsync("instagram:", stuck, false, true, null)) is { Outcome: "waiting" } && stuck.Restarts.Count == 0);
        lines.Clear();
        var forced = await restarts.RunAsync("instagram:", stuck, false, true, asking.Token);
        Check(forced is { Outcome: "reconnected", Forced: true, WaitedMs: 0 } && stuck.Restarts.Single().Force && stuck.Through.Single() == "4");
        Check(lines.Single() == "helper restart name=instagram outcome=reconnected waited_ms=0 forced=true");

        // A send that began after the question is not covered by the yes: asked again, with its own token, and nothing
        // stopped.
        var growing = new FakeTarget("messenger") { Sending = _ => 1, Clock = clock, Began = _ => 7 };
        var question = await restarts.RunAsync("messenger:", growing, true, false, null);
        growing.Began = _ => 8;
        var again = await restarts.RunAsync("messenger:", growing, false, true, question.Token);
        Check(question.Token == "7" && again is { Outcome: "asking", Token: "8", Forced: false } && growing.Restarts.Count == 0);
        // One that begins between that look and the provider's seal is refused by the seal, which is the authority, and
        // asked about too.
        var racing = new FakeTarget("messenger") { Sending = _ => 1, Clock = clock };
        var begun = 7;
        racing.Began = _ => begun;
        racing.OnRestart = () => begun++;
        var raced = await restarts.RunAsync("messenger:", racing, false, true, "7");
        Check(raced is { Outcome: "asking", Token: "8", Forced: false } && racing.Stopped == 0 && racing.Restarts.Count == 1);

        // A yes that came late, the sends having settled meanwhile, is an ordinary restart.
        var inFlight = true;
        var drained = new FakeTarget("google_messages") { Sending = _ => inFlight ? 1 : 0, Clock = clock, Began = _ => 3 };
        var drainedAsk = await restarts.RunAsync("google-direct:", drained, true, false, null);
        inFlight = false;
        Check(drainedAsk.Outcome == "asking" && (await restarts.RunAsync("google-direct:", drained, false, true, drainedAsk.Token)) is { Outcome: "reconnected", Forced: false }
            && drained.Restarts.Single() == (false, drained.Now) && drained.Through.Single() is null);

        // The refusals stand whoever asks, and a yes does not get past a sign-in.
        var signing = new FakeTarget("messenger") { Clock = clock, Sending = _ => 1, Refuse = () => "signing_in", Began = _ => 2 };
        Check((await restarts.RunAsync("messenger:", signing, true, false, null)) is { Outcome: "refused", Code: "signing_in" });
        Check((await restarts.RunAsync("messenger:", signing, false, true, "2")) is { Outcome: "refused", Code: "signing_in" } && signing.Restarts.Count == 0);
        Console.WriteLine("PASS A restart for a caller that cannot be asked waits in a call that stops nothing, asks with the mark of the sends, restarts under exactly those and no others, and an ordinary restart when they are gone");
    }

    // What the client does with those calls (HelperRestartStages): the sign-in flag is read afresh for the stop, and
    // the client's controls are held for the stop alone.
    private static async Task StagesAroundTheStopAsync()
    {
        static (FakeHost Host, FakeClient Client, FakeTarget Target, SteppingClock Clock) Rig(Func<TimeSpan, int>? sending = null, Func<TimeSpan, long>? began = null)
        {
            var clock = new SteppingClock();
            var target = new FakeTarget("messenger") { Clock = clock };
            if (sending is not null) target.Sending = sending;
            if (began is not null) target.Began = began;
            var host = new FakeHost(new HelperRestarts(clock, _ => { }), target);
            var client = new FakeClient(host, clock);
            host.HeldNow = () => client.HeldNow;
            return (host, client, target, clock);
        }
        static string Shape(FakeHost host) => string.Join(" ", host.Calls.Select(call => (call.Settle ? "settle" : call.Force ? "force" : "stop") + (call.Held ? "+held" : "")));

        // Nothing in flight: one call that waits and stops nothing, then the stop with the controls held.
        var (host, client, target, _) = Rig();
        Check((await client.RunAsync()) is { Outcome: "reconnected", Forced: false } && Shape(host) == "settle stop+held" && client.Holds == 1 && client.HeldNow == 0 && target.Restarts.Count == 1);

        // A sign-in begun during the wait is refused just before the stop, in the window's words, with nothing stopped
        // and nothing held.
        (host, client, target, _) = Rig(sending: at => at < TimeSpan.FromSeconds(3) ? 1 : 0);
        host.After = (calls, _) => { if (calls == 1) client.Signing = true; };
        var refused = await client.RunAsync();
        Check(refused is { Outcome: "refused", Code: "signing_in" } && Shape(host) == "settle stop" && host.Calls[1].SigningIn && !host.Calls[0].SigningIn);
        Check(target.Restarts.Count == 0 && client.Holds == 0 && HelperRestarts.Describe(refused, "messenger:").StartsWith("Signing in", StringComparison.Ordinal));

        // The controls are held only while the stop runs: not through the wait for a send, and not through the
        // question.
        (host, client, target, _) = Rig(sending: at => at < TimeSpan.FromSeconds(20) ? 1 : 0, began: _ => 1);
        var held = new List<bool>();
        client.Ask = (_, _) => { held.Add(client.HeldNow > 0); return Task.FromResult(true); };
        var yes = await client.RunAsync();
        Check(yes is { Outcome: "reconnected", Forced: true } && Shape(host) == "settle force+held" && held.SequenceEqual([false]) && client.Holds == 1 && client.HeldNow == 0);

        // The sends were answered while the question was open: it is withdrawn and the restart is an ordinary one, not
        // forced.
        (host, client, target, var clock) = Rig(sending: at => at < TimeSpan.FromSeconds(20) ? 1 : 0, began: _ => 1);
        client.Sending = () => clock.Elapsed < TimeSpan.FromSeconds(17);
        var retracted = false;
        client.Ask = (_, retract) => { retract.Register(() => retracted = true); return new TaskCompletionSource<bool>().Task; };
        var ordinary = await client.RunAsync();
        Check(retracted && client.Asks == 1 && ordinary is { Outcome: "reconnected", Forced: false } && Shape(host) == "settle settle stop+held");
        Check(target.Restarts.Single() == (false, target.Now) && target.Through.Single() is null && client.Holds == 1);

        // A send that begins while the person reads the question is not covered by their yes: they are asked again, and
        // nothing was cut off that they were not asked about.
        var begun = 0L;
        (host, client, target, _) = Rig(sending: _ => 1, began: _ => begun);
        client.Ask = (asks, _) => { if (asks == 1) begun++; return Task.FromResult(true); };
        var twice = await client.RunAsync();
        Check(twice is { Outcome: "reconnected", Forced: true } && client.Asks == 2 && Shape(host) == "settle force+held force+held");
        Check(host.Calls[1].Token == "0" && host.Calls[2].Token == "1" && target.Stopped == 1 && target.Through.Single() == "1");

        // No: nothing stopped, nothing held.
        (host, client, target, _) = Rig(sending: _ => 1, began: _ => 5);
        client.Ask = (_, _) => Task.FromResult(false);
        Check((await client.RunAsync()) is { Outcome: "cancelled" } && target.Restarts.Count == 0 && client.Holds == 0);

        // A send that begins between the wait and the stop is waited for again: the stop call that finds it does not
        // wait, and stops nothing.
        (host, client, target, _) = Rig();
        host.After = (calls, _) =>
        {
            if (calls != 1) return;
            var from = target.Now;
            target.Sending = at => at < from + TimeSpan.FromSeconds(2) ? 1 : 0;
        };
        Check((await client.RunAsync()) is { Outcome: "reconnected", Forced: false } && Shape(host) == "settle stop+held settle stop+held" && client.Holds == 2 && target.Restarts.Count == 1);
        Console.WriteLine("PASS The client's sign-in flag is read afresh for the stop and refuses a sign-in begun during the wait; Connect and Sign out are held for the stop alone; a question is withdrawn when its sends are answered; a new send is asked about again");
    }

    private static async Task RefusedWhileSigningInAsync()
    {
        var clock = new SteppingClock();
        var lines = new ConcurrentQueue<string>();
        var signing = new FakeTarget("google_messages") { Refuse = () => "signing_in", Sending = _ => 1, Clock = clock };
        var result = await new HelperRestarts(clock, lines.Enqueue).RunAsync("google-direct:", signing, settle: true, force: false, token: null);
        Check(result is { Outcome: "refused", Code: "signing_in", WaitedMs: 0 } && signing.Restarts.Count == 0 && signing.Now == TimeSpan.Zero);
        Check(lines.SingleOrDefault() == "helper restart name=google_messages outcome=refused waited_ms=0 code=signing_in");
        Check(HelperRestarts.Describe(result, "google-direct:").StartsWith("Signing in", StringComparison.Ordinal));

        // A sign-in that begins while it waits for a send refuses it too, before anything is stopped.
        var later = new FakeTarget("messenger") { Sending = at => at < TimeSpan.FromSeconds(2) ? 1 : 0, Clock = clock };
        later.Refuse = () => later.Now >= TimeSpan.FromSeconds(1) ? "signing_in" : null;
        var refused = await new HelperRestarts(clock, _ => { }).RunAsync("messenger:", later, settle: true, force: false, token: null);
        Check(refused is { Outcome: "refused", Code: "signing_in" } && later.Restarts.Count == 0);
        Console.WriteLine("PASS Restart is refused while the service is signing in or pairing, before it waits and after, and stops nothing");
    }

    private static async Task OneAtATimeAsync()
    {
        var clock = new SteppingClock();
        var restarts = new HelperRestarts(clock, _ => { });
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new FakeTarget("messenger") { Clock = clock, Outcome = _ => release.Task };
        var first = restarts.RunAsync("messenger:", slow, settle: false, force: false, token: null);
        Check(restarts.IsRunning("messenger:") && !restarts.IsRunning("instagram:"));
        var second = await restarts.RunAsync("messenger:", slow, settle: true, force: false, token: null);
        Check(second is { Outcome: "refused", Code: "already_restarting" } && slow.Restarts.Count == 1);
        // Another helper is not held up by it.
        var other = await restarts.RunAsync("instagram:", new FakeTarget("instagram") { Clock = clock }, settle: false, force: false, token: null);
        Check(other.Outcome == "reconnected");
        release.SetResult("connection_failed");
        var ended = await first;
        Check(ended is { Outcome: "failed", Code: "connection_failed" } && !restarts.IsRunning("messenger:"));
        Check(HelperRestarts.Describe(ended, "messenger:") == "The restart didn't work. Try again in a minute.");
        Console.WriteLine("PASS One restart at a time per helper; a failure is reported with its fixed code");

        // A code that is not a fixed word is never written down as it came.
        var lines = new ConcurrentQueue<string>();
        var odd = await new HelperRestarts(clock, lines.Enqueue).RunAsync("x:", new FakeTarget("gvoice")
        { Clock = clock, Outcome = _ => Task.FromResult<string?>("555 0100 secret@example") }, settle: false, force: false, token: null);
        Check(lines.Single().EndsWith(" code=other", StringComparison.Ordinal) && !lines.Single().Contains("secret", StringComparison.Ordinal));
        Check(!HelperRestarts.Describe(odd, "x:").Contains("secret", StringComparison.Ordinal));
        Console.WriteLine("PASS The restart line carries fixed words only, never a code that could hold an identifier");
    }

    private static async Task SendBetweenWaitAndStopAsync()
    {
        // The provider refused to stop because a send began after the wait: nothing is stopped, and the answer is to
        // wait again (which the client's side does: StagesAroundTheStopAsync).
        var clock = new SteppingClock();
        var sendAt = (TimeSpan?)null;
        var target = new FakeTarget("instagram") { Clock = clock };
        target.Sending = at => sendAt is { } began && at < began + TimeSpan.FromSeconds(1) ? 1 : 0;
        target.Outcome = force =>
        {
            if (sendAt is null) { sendAt = target.Now; return Task.FromResult<string?>(HelperRestarts.Busy); }
            return Task.FromResult<string?>(null);
        };
        var result = await new HelperRestarts(clock, _ => { }).RunAsync("instagram:", target, settle: false, force: false, token: null);
        Check(result is { Outcome: "waiting", Forced: false } && target.Restarts.Count == 1);
        Console.WriteLine("PASS A send that begins between the wait and the stop stops nothing, and is waited for again");
    }

    // Busy with nothing being sent is a connect or recovery holding the helper: said as that refusal at once, or tried
    // again after a pause, never every retry in the same instant ending "failed (busy)".
    private static async Task BusyWithoutSendAsync()
    {
        var clock = new SteppingClock();
        var holding = false;
        var target = new FakeTarget("instagram") { Clock = clock, Refuse = () => holding ? "reconnecting" : null };
        target.Outcome = _ => { holding = true; return Task.FromResult<string?>(HelperRestarts.Busy); };
        var result = await new HelperRestarts(clock, _ => { }).RunAsync("instagram:", target, settle: false, force: false, token: null);
        Check(result is { Outcome: "refused", Code: "reconnecting" } && target.Restarts.Count == 1);
        var calls = 0;
        var paced = new FakeTarget("messenger") { Clock = clock };
        paced.Outcome = _ => Task.FromResult<string?>(++calls < 3 ? HelperRestarts.Busy : null);
        result = await new HelperRestarts(clock, _ => { }).RunAsync("messenger:", paced, settle: false, force: false, token: null);
        Check(result.Outcome == "reconnected" && paced.Restarts.Count == 3 && paced.Restarts[1].At > paced.Restarts[0].At && paced.Restarts[2].At > paced.Restarts[1].At);
        Console.WriteLine("PASS A restart that finds the helper busy with no send in flight says why, or tries again after a pause");
    }

    private static void InstagramBudget()
    {
        var recovery = new InstagramRecovery();
        // Two recoveries after stops, then a restart by hand takes the third; nothing is left for either.
        Check(recovery.Refuse(true, TimeSpan.FromSeconds(30), false, null) is null && recovery.Take() == 1);
        Check(recovery.Take() == 2);
        Check(recovery.RefuseUser(true, TimeSpan.FromSeconds(30), null) is null);
        Check(recovery.TakeForUser(true, TimeSpan.FromSeconds(30), null, out _) is null && recovery.Used == 3);
        Check(recovery.TakeForUser(true, TimeSpan.FromSeconds(30), null, out _) == "budget_spent" && recovery.Used == 3);
        Check(recovery.RefuseUser(false, TimeSpan.Zero, null) == "budget_spent");
        Check(recovery.Take() == 0);
        // A helper that stayed connected two minutes gives the budget back, as its stop would.
        Check(recovery.TakeForUser(true, TimeSpan.FromMinutes(3), null, out var taken) is null && recovery.Used == 1);
        // A restart that stopped nothing (a send began) hands its attempt back.
        recovery.Refund(taken);
        Check(recovery.Used == 0);
        // Only its own: a restart takes an attempt, the helper (up more than two minutes) stops, which starts the budget
        // over, and its recovery takes attempt one; the restart's seal is then refused. Its refund hands back nothing,
        // and the budget counts the recovery's attempt.
        var over = new InstagramRecovery();
        Check(over.Refuse(true, TimeSpan.FromSeconds(30), false, null) is null && over.Take() == 1);
        Check(over.TakeForUser(true, TimeSpan.FromSeconds(30), null, out var restarts) is null && over.Used == 2);
        Check(over.Refuse(true, TimeSpan.FromMinutes(3), false, null) is null && over.Take() == 1);
        over.Refund(restarts);
        Check(over.Used == 1);
        // Never after an account check, or once Instagram refused the session, whatever the budget.
        var fresh = new InstagramRecovery();
        Check(fresh.TakeForUser(true, TimeSpan.FromMinutes(5), "checkpoint_required", out _) == "account_check" && fresh.Used == 0);
        Check(fresh.RefuseUser(true, TimeSpan.FromMinutes(5), "challenge_required") == "account_check");
        Check(fresh.RefuseUser(true, TimeSpan.FromMinutes(5), "session_expired") == "needs_sign_in");
        // A suspension is refused as itself (SignInRefusedWordedAsync words a real one).
        Check(fresh.TakeForUser(true, TimeSpan.FromMinutes(5), "account_suspended", out _) == "account_suspended" && fresh.Used == 0);
        Check(HelperRestarts.Describe(new HelperRestartResult("refused", "budget_spent", 0), "instagram:").Contains("protect the account", StringComparison.Ordinal));
        Console.WriteLine("PASS Instagram's restart spends the recovery budget itself, gets it back only after two connected minutes, and never follows an account check");
    }

    private static async Task SealRefusesUnderSendAsync()
    {
        var frames = Channel.CreateUnbounded<JsonElement>();
        var written = 0;
        var requests = new HelperRequests((frame, _) =>
        {
            Interlocked.Increment(ref written);
            frames.Writer.TryWrite(JsonSerializer.Deserialize<JsonElement>(frame));
            return Task.CompletedTask;
        }, () => { });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var send = requests.CallAsync("ui.sendText", null, deadline.Token, priority: true);
        var sendFrame = await frames.Reader.ReadAsync(deadline.Token);
        // Under a send: not closed, and the send is answered as usual.
        Check(!requests.CloseIfIdle());
        var reply = "{\"id\":" + sendFrame.GetProperty("id").GetInt32() + ",\"result\":{\"id\":\"m1\"}}";
        requests.Accept(JsonSerializer.Deserialize<JsonElement>(reply));
        await send;
        Check(await requests.WhenMutationsSettledAsync(TimeSpan.FromMilliseconds(500)));
        // Once idle it closes, and a send after it fails before anything is written.
        Check(requests.CloseIfIdle() && requests.CloseIfIdle());
        var before = Volatile.Read(ref written);
        try { await requests.CallAsync("ui.sendText", null, deadline.Token, priority: true); throw new Exception("Sealed helper accepted a send"); }
        catch (Exception failure) when (failure is IOException or OperationCanceledException) { }
        Check(Volatile.Read(ref written) == before && requests.MutationsInFlight == 0);
        Console.WriteLine("PASS A helper is sealed for a restart only while no send is in flight, and a send after that is refused before it is written");

        // Under a person's yes: closed under the sends they were asked about, and refused once another has begun.
        var more = Channel.CreateUnbounded<JsonElement>();
        var wrote = 0;
        var yes = new HelperRequests((frame, _) =>
        {
            Interlocked.Increment(ref wrote);
            more.Writer.TryWrite(JsonSerializer.Deserialize<JsonElement>(frame));
            return Task.CompletedTask;
        }, () => { });
        var asked = yes.CallAsync("ui.sendText", null, deadline.Token, priority: true);
        await more.Reader.ReadAsync(deadline.Token);
        var mark = yes.MutationsStarted;
        Check(mark == 1 && yes.MutationsInFlight == 1);
        var after = yes.CallAsync("ui.sendText", null, deadline.Token, priority: true);
        await more.Reader.ReadAsync(deadline.Token);
        Check(yes.MutationsStarted == 2 && !yes.CloseIfNoneStartedSince(mark) && yes.MutationsInFlight == 2 && Volatile.Read(ref wrote) == 2);
        Check(yes.CloseIfNoneStartedSince(yes.MutationsStarted) && yes.CloseIfNoneStartedSince(mark));
        foreach (var call in new[] { asked, after })
        {
            try { await call; throw new Exception("A send under a forced restart was answered"); }
            catch (Exception failure) when (failure is IOException) { }
        }
        var sealedWrites = Volatile.Read(ref wrote);
        try { await yes.CallAsync("ui.sendText", null, deadline.Token, priority: true); throw new Exception("Sealed helper accepted a send"); }
        catch (Exception failure) when (failure is IOException or OperationCanceledException) { }
        Check(Volatile.Read(ref wrote) == sealedWrites && yes.MutationsStarted == 3);
        Console.WriteLine("PASS A helper is sealed under a yes only for the sends it was asked about: one that began after refuses the seal, and nothing is written after it");
    }

    // Instagram's Restart closes the helper off and then resumes. A resume that throws before its start closes anything
    // (an account check, the helper file gone, a held refusal) must not leave the closed-off helper in place, refusing
    // every call while Settings says reconnecting. It is closed, the wait for a reconnect is let go, and a helper put
    // in place meanwhile is left alone: one started during the resume, and one started while the restart saved and read
    // the session for the helper it began with, before any seal, which that restart neither seals nor closes (it answers
    // busy and hands its attempt back). The helpers are stand-ins that answer only their hello.
    private static async Task InstagramResumeFailsAsync()
    {
        foreach (var replaced in new[] { "none", "resume", "preflight" })
        {
            var root = Path.Combine(Path.GetTempPath(), "messages-instagram-restart-" + Guid.NewGuid().ToString("N"));
            HelperConnection? replacement = null, running = null;
            try
            {
                var protector = new Reading();
                var store = new MessageLink.Storage.InstagramSessionStore(root, protector);
                await store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes("{\"accountKey\":\"a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90\",\"seqID\":1}"));
                using var backend = new InstagramBackend(protector, new Present(), store);
                var helpers = new FakeHelper((method, _, _) => Task.FromResult<object?>(method == "hello" ? new { protocol = 2 } : new { }));
                backend.Helper.Launcher = helpers;
                var live = HelperConnection.LiveCount;
                running = await backend.Helper.StartAsync("instagram:", null, default, CancellationToken.None);
                // The restart's own read of the saved session, before it seals anything.
                if (replaced == "preflight") protector.Reads = async () => replacement = await backend.Helper.StartAsync("instagram:", null, default, CancellationToken.None);
                var abandoned = 0;
                backend.ReconnectAbandoned += (_, _) => abandoned++;
                backend.ValidateAccount = async (_, token) =>
                {
                    if (replaced == "resume") replacement = await backend.Helper.StartAsync("instagram:", null, default, token);
                    throw new InvalidOperationException("account_check");
                };
                var code = await backend.RestartAsync(force: false).WaitAsync(TimeSpan.FromSeconds(4));
                if (replaced == "preflight")
                    Check(code == HelperRestarts.Busy && abandoned == 0 && backend.Helper.IsCurrent(replacement!) && !helpers.Started[0].HasExited
                        && !helpers.Started[1].HasExited && HelperConnection.LiveCount == live + 2 && backend.RestartRefusal() is null);
                else Check(code is not null && abandoned == 1);
                if (replaced == "resume")
                {
                    // Neither was closed by the failed restart: the replacement is the one in use, and the closed-off
                    // one is its start's to close.
                    Check(backend.Helper.IsCurrent(replacement!) && !helpers.Started[0].HasExited && HelperConnection.LiveCount == live + 2);
                }
                else if (replaced == "none") Check(backend.Helper.Current is null && helpers.Started[0].HasExited && HelperConnection.LiveCount == live && backend.RestartRefusal() != "reconnecting");
            }
            finally
            {
                if (replacement is not null) await replacement.DisposeAsync();
                if (running is not null) await running.DisposeAsync();
                try { Directory.Delete(root, true); } catch (IOException) { }
            }
        }
        Console.WriteLine("PASS Instagram's restart closes its closed-off helper when the resume fails, lets the wait for it go, and leaves a helper started meanwhile alone");
    }

    // A restart that finds a send in flight stops nothing and hands its attempt back: however often it is asked, the
    // budget Instagram's recovery spends is never spent by it. The helper is a stand-in whose send never answers.
    private static async Task InstagramRefusedSealRefundsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-instagram-refund-" + Guid.NewGuid().ToString("N"));
        HelperConnection? running = null;
        try
        {
            var protector = new TestKit.XorProtector();
            var store = new MessageLink.Storage.InstagramSessionStore(root, protector);
            await store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes("{\"accountKey\":\"a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90\",\"seqID\":1}"));
            using var backend = new InstagramBackend(protector, new Present(), store);
            var helpers = new FakeHelper(async (method, _, token) =>
            {
                if (method == "ui.sendText") await Task.Delay(Timeout.Infinite, token);
                return method == "hello" ? new { protocol = 2 } : new { };
            });
            backend.Helper.Launcher = helpers;
            running = await backend.Helper.StartAsync("instagram:", null, default, CancellationToken.None);
            var send = running.CallAsync("ui.sendText", new { text = "synthetic" }, CancellationToken.None);
            for (var i = 0; i < 200 && backend.Helper.MutationsInFlight == 0; i++) await Task.Delay(5);
            for (var attempt = 0; attempt < 4; attempt++)
                Check(await backend.RestartAsync(force: false).WaitAsync(TimeSpan.FromSeconds(4)) == HelperRestarts.Busy);
            Check(backend.Helper.IsCurrent(running) && backend.RestartRefusal() is null);
            await running.DisposeAsync();
            try { await send; } catch (Exception) { }
        }
        finally
        {
            if (running is not null) await running.DisposeAsync();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS Instagram's restart under a send stops nothing and hands its attempt back to the recovery budget");
    }

    // The same through a connected helper that has stayed up past two minutes: the restart gives the budget back
    // whole, as the helper's stop would, before it takes its attempt, so the attempt it hands back is the one taken
    // after that, not one from before.
    private static async Task InstagramRefundAfterBudgetReturnedAsync()
    {
        const string account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        var root = Path.Combine(Path.GetTempPath(), "messages-instagram-era-" + Guid.NewGuid().ToString("N"));
        Task<JsonElement>? send = null;
        try
        {
            var protector = new TestKit.XorProtector();
            var store = new MessageLink.Storage.InstagramSessionStore(root, protector);
            await store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes($"{{\"accountKey\":\"{account}\",\"seqID\":1}}"));
            var clock = new ManualClock();
            await using var backend = new InstagramBackend(protector, new Present(), store) { UptimeClock = clock };
            backend.Helper.Launcher = new FakeHelper(async (method, _, token) =>
            {
                if (method == "ui.sendText") await Task.Delay(Timeout.Infinite, token);
                return method switch
                {
                    "hello" => new { protocol = 2 },
                    "session" => new { accountKey = account, seqID = 1 },
                    "ui.chats" => Array.Empty<object>(),
                    _ => new { },
                };
            });
            // Reconnect pressed by hand, which spends an attempt, then connected for three minutes.
            Check(await backend.ResumeAsync(automatic: false) == 0 && backend.IsConnected && backend.RecoveryAttemptsUsed == 1);
            clock.Advance(TimeSpan.FromMinutes(3));
            var running = backend.Helper.Current!;
            send = running.CallAsync("ui.sendText", new { text = "synthetic" }, CancellationToken.None);
            for (var i = 0; i < 200 && backend.Helper.MutationsInFlight == 0; i++) await Task.Delay(5);
            Check(await backend.RestartAsync(force: false).WaitAsync(TimeSpan.FromSeconds(4)) == HelperRestarts.Busy);
            Check(backend.Helper.IsCurrent(running) && backend.RecoveryAttemptsUsed == 0);
            await running.DisposeAsync();
        }
        finally
        {
            if (send is not null) try { await send; } catch (Exception) { }
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS Instagram's restart under a send after the budget came back hands back the attempt it took, not one from before");
    }

    // A start (the launch restore, a recovery, a Reconnect) that comes in once the restart has read the session it
    // resumes from, before the restart seals anything. Whichever runs first, the restart never closes a helper it did
    // not seal: the start's helper is the one left, and a send that begins on it once the start is done completes, sent
    // once. Where the restart has left the start lock free at that moment, the start takes it and holds it until the
    // restart has sealed. The start is a stand-in that puts its own helper in place and marks it ready (ResumeAsync's
    // login hook); the restart's own resume is the real one, over stand-in helpers that answer only their hello, so it
    // fails at the session call after closing whatever helper was current.
    private static async Task InstagramRestartBesideStartAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-instagram-beside-" + Guid.NewGuid().ToString("N"));
        HelperConnection? running = null, started = null;
        try
        {
            var protector = new Reading();
            var store = new MessageLink.Storage.InstagramSessionStore(root, protector);
            await store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes("{\"accountKey\":\"a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90\",\"seqID\":1}"));
            await using var backend = new InstagramBackend(protector, new Present(), store);
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sends = 0;
            var helpers = new FakeHelper(async (method, _, token) =>
            {
                if (method == "ui.sendText") { Interlocked.Increment(ref sends); await answer.Task.WaitAsync(token); }
                return method == "hello" ? new { protocol = 2 } : new { };
            });
            backend.Helper.Launcher = helpers;
            running = await backend.Helper.StartAsync("instagram:", null, default, CancellationToken.None);
            var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var came = new TaskCompletionSource<Task<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var raced = false;
            // The restart's own read of the saved session, its last step before the seal.
            protector.Reads = async () =>
            {
                raced = !backend.Helper.Entered;
                var start = backend.ResumeAsync(async (_, _, token) =>
                {
                    holding.TrySetResult();
                    await go.Task;
                    started = await backend.Helper.StartAsync("instagram:", null, default, token);
                    backend.Helper.MarkReady(started);
                    return 0;
                }, automatic: true);
                if (raced) await holding.Task;
                came.TrySetResult(start);
            };
            var restart = backend.RestartAsync(force: false);
            var startDone = await came.Task.WaitAsync(TimeSpan.FromSeconds(4));
            if (raced) for (var i = 0; i < 400 && !backend.Helper.IsRestarting; i++) await Task.Delay(5);
            go.SetResult();
            await startDone.WaitAsync(TimeSpan.FromSeconds(4));
            var send = started!.CallAsync("ui.sendText", new { text = "synthetic" }, CancellationToken.None);
            await restart.WaitAsync(TimeSpan.FromSeconds(4));
            answer.SetResult();
            var sent = false;
            try { await send.WaitAsync(TimeSpan.FromSeconds(4)); sent = true; } catch (Exception) { }
            Check(sent && Volatile.Read(ref sends) == 1);
            Check(backend.Helper.IsCurrent(started) && backend.Helper.IsReady);
        }
        finally
        {
            if (started is not null) await started.DisposeAsync();
            if (running is not null) await running.DisposeAsync();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS Instagram's restart never closes a helper a start put in place beside it, and a send on that helper completes");
    }

    // The connected helper stops by itself while the restart, holding the start lock, reads the session it prepares
    // from. The restart seals and takes nothing, and the stop's recovery, which stood aside for it, resumes the session
    // once, on the attempt it took itself: the budget ends where recovery alone would leave it. From an unspent budget,
    // and from one with a single attempt left, where an attempt the restart held while it prepared would have had the
    // stop's recovery declined. Recovery's pause is replaced so that it is looking at the start lock while the restart
    // holds it. The stopped helper is closed once its stop has let it go, so the recovered one is the only one left
    // running. The helpers are stand-ins that sign in, connect and list nothing.
    private static async Task InstagramStopDuringRestartAsync()
    {
        const string account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        foreach (var spentBefore in new[] { 0, 2 })
        {
            var root = Path.Combine(Path.GetTempPath(), "messages-instagram-stop-" + Guid.NewGuid().ToString("N"));
            var live = HelperConnection.LiveCount;
            try
            {
                var protector = new Reading();
                var store = new MessageLink.Storage.InstagramSessionStore(root, protector);
                await store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes($"{{\"accountKey\":\"{account}\",\"seqID\":1}}"));
                await using var backend = new InstagramBackend(protector, new Present(), store);
                var helpers = new FakeHelper((method, _, _) => Task.FromResult<object?>(method switch
                {
                    "hello" => new { protocol = 2 },
                    "session" => new { accountKey = account, seqID = 1 },
                    "ui.chats" => Array.Empty<object>(),
                    _ => new { },
                }));
                backend.Helper.Launcher = helpers;
                // Connected as the launch restore connects (nothing spent), or by Reconnect pressed twice (two spent).
                if (spentBefore == 0) Check(await backend.ResumeAsync(automatic: true) == 0);
                else for (var i = 0; i < spentBefore; i++) Check(await backend.ResumeAsync(automatic: false) == 0);
                Check(backend.IsConnected && backend.RecoveryAttemptsUsed == spentBefore);
                var pausing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                // Completed with its continuations inline, so recovery looks at the start lock before the restart goes on.
                var paused = new TaskCompletionSource();
                backend.RecoveryPause = _ => { pausing.TrySetResult(); return paused.Task; };
                var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                backend.ChatsChanged += (_, _) => resumed.TrySetResult();
                var running = helpers.Started[^1];
                protector.Reads = async () =>
                {
                    running.Kill();
                    // A stop declined for want of budget never pauses; the bound lets the check fail rather than hang.
                    if (await Task.WhenAny(pausing.Task, Task.Delay(TimeSpan.FromSeconds(2))) == pausing.Task) paused.SetResult();
                };
                var code = await backend.RestartAsync(force: false).WaitAsync(TimeSpan.FromSeconds(4));
                Check(code == HelperRestarts.Busy);
                await resumed.Task.WaitAsync(TimeSpan.FromSeconds(4));
                var logins = helpers.Started.Sum(started => started.Asked.Count(method => method == "login"));
                Check(backend.IsConnected && logins == Math.Max(1, spentBefore) + 1 && backend.RecoveryAttemptsUsed == spentBefore + 1);
                for (var i = 0; i < 200 && HelperConnection.LiveCount != live + 1; i++) await Task.Delay(5);
                Check(HelperConnection.LiveCount == live + 1);
            }
            finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        }
        Console.WriteLine("PASS A helper that stops by itself while Instagram's restart prepares is closed, and resumed once by its recovery, spending what recovery alone would");
    }

    // Recovery looks, finds no helper in place and goes to resume, and a Reconnect takes the start lock before it does
    // and connects. Recovery asks again under the lock it resumes with, finds the Reconnect's helper in place and stands
    // aside: that helper is not closed, a send begun on it completes once, Instagram is signed in once after the stop
    // (by the Reconnect), and the budget holds the attempt recovery took and the one the Reconnect took, as it would had
    // recovery stood aside at its first look. The gap is held open where a restart hands recovery its turn back
    // (RestartAsync): the helper stops while the restart holds the lock, recovery waits for the restart, and the
    // Reconnect queues behind recovery, so it takes the lock as soon as recovery has looked and let it go; it reads the
    // session only once recovery has taken its turn back. The helpers are stand-ins that sign in, connect and list
    // nothing; a send answers only when the check says.
    private static async Task InstagramRecoveryBesideReconnectAsync()
    {
        const string account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var root = Path.Combine(Path.GetTempPath(), "messages-instagram-beside-reconnect-" + Guid.NewGuid().ToString("N"));
        try
        {
            var protector = new EveryRead();
            var store = new MessageLink.Storage.InstagramSessionStore(root, protector);
            await store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes($"{{\"accountKey\":\"{account}\",\"seqID\":1}}"));
            await using var backend = new InstagramBackend(protector, new Present(), store);
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sends = 0;
            var helpers = new FakeHelper(async (method, _, token) =>
            {
                if (method == "ui.sendText") { Interlocked.Increment(ref sends); await answer.Task.WaitAsync(token); }
                return method switch
                {
                    "hello" => new { protocol = 2 },
                    "session" => new { accountKey = account, seqID = 1 },
                    "ui.chats" => Array.Empty<object>(),
                    _ => new { },
                };
            });
            backend.Helper.Launcher = helpers;
            Check(await backend.ResumeAsync(automatic: true) == 0 && backend.IsConnected);
            var running = helpers.Started[^1];
            // No pause: recovery goes straight on to wait for the start lock, which the restart holds, on the stopped
            // helper's own thread, and only then does its stop record it (Recovering). Waiting for that, rather than for
            // a signal sent before recovery gets there, puts recovery ahead of the Reconnect in the lock's queue.
            backend.RecoveryPause = _ => Task.CompletedTask;
            var handedBack = typeof(InstagramBackend).GetField("handedBack", Private)!;
            var reconnecting = new TaskCompletionSource<Task<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stage = 0;
            protector.Reads = async () =>
            {
                // The restart's first read of the session it prepares from, with the lock held.
                if (Interlocked.CompareExchange(ref stage, 1, 0) == 0)
                {
                    running.Kill();
                    for (var i = 0; i < 400 && backend.Recovering.IsCompleted; i++) await Task.Delay(5);
                    reconnecting.SetResult(new InstagramAccountLifecycle(backend).ResumeAsync());
                    return;
                }
                // The Reconnect reads once recovery has looked and taken its turn back.
                for (var i = 0; i < 400 && handedBack.GetValue(backend) is not null; i++) await Task.Delay(5);
                // A resume of recovery's own once the Reconnect has connected, should it get that far, goes on only
                // once a send is on its way.
                if (backend.IsConnected) await Task.WhenAny(sending.Task, Task.Delay(TimeSpan.FromSeconds(2)));
            };
            Check(await backend.RestartAsync(force: false).WaitAsync(TimeSpan.FromSeconds(4)) == HelperRestarts.Busy);
            var reconnect = await reconnecting.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Check(await reconnect.WaitAsync(TimeSpan.FromSeconds(4)) == 0);
            var connected = backend.Helper.Current!;
            var send = connected.CallAsync("ui.sendText", new { text = "synthetic" }, CancellationToken.None);
            for (var i = 0; i < 200 && backend.Helper.MutationsInFlight == 0; i++) await Task.Delay(5);
            sending.TrySetResult();
            await backend.Recovering.WaitAsync(TimeSpan.FromSeconds(4));
            answer.SetResult();
            var sent = false;
            try { await send.WaitAsync(TimeSpan.FromSeconds(4)); sent = true; } catch (Exception) { }
            var logins = helpers.Started.Sum(started => started.Asked.Count(method => method == "login"));
            Check(sent && Volatile.Read(ref sends) == 1 && backend.Helper.IsCurrent(connected) && backend.IsConnected);
            Check(logins == 2 && backend.RecoveryAttemptsUsed == 2);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        Console.WriteLine("PASS Instagram's recovery stands aside for a Reconnect that connected after it looked, and a send on the Reconnect's helper completes once");
    }

    // A recovery that stands aside for a Reconnect's helper, which then stops before the recovery has finished standing
    // aside, leaves the reconnect that helper's stop now expects alone: nothing says Instagram was given up on, it still
    // reads as reconnecting, and the newer recovery connects. The first recovery waits for the start lock, which the
    // check holds, while the Reconnect's helper stops. The helpers are stand-ins that sign in, connect and list nothing.
    private static async Task InstagramStoodAsideKeepsNewerRecoveryAsync()
    {
        const string account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        var root = Path.Combine(Path.GetTempPath(), "messages-instagram-newer-recovery-" + Guid.NewGuid().ToString("N"));
        using var go = new ManualResetEventSlim();
        var later = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var protector = new TestKit.XorProtector();
            var store = new MessageLink.Storage.InstagramSessionStore(root, protector);
            await store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes($"{{\"accountKey\":\"{account}\",\"seqID\":1}}"));
            await using var backend = new InstagramBackend(protector, new Present(), store);
            var helpers = new FakeHelper((method, _, _) => Task.FromResult<object?>(method switch
            {
                "hello" => new { protocol = 2 },
                "session" => new { accountKey = account, seqID = 1 },
                "ui.chats" => Array.Empty<object>(),
                _ => new { },
            }));
            backend.Helper.Launcher = helpers;
            Check(await backend.ResumeAsync(automatic: true) == 0 && backend.IsConnected);
            var abandoned = 0;
            backend.ReconnectAbandoned += (_, _) => Interlocked.Increment(ref abandoned);
            var pauses = 0;
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // The first recovery's pause holds its stop until the check lets it look; it then runs on to wait for the
            // start lock before its stop returns. The second recovery's pause lasts until the check ends it.
            backend.RecoveryPause = _ =>
            {
                if (Interlocked.Increment(ref pauses) > 1) { second.TrySetResult(); return later.Task; }
                first.TrySetResult();
                go.Wait(TimeSpan.FromSeconds(4));
                return Task.CompletedTask;
            };
            helpers.Started[^1].Kill();
            await first.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Check(await new InstagramAccountLifecycle(backend).ResumeAsync() == 0 && backend.IsConnected);
            await backend.Helper.EnterAsync();
            Task standing;
            try
            {
                go.Set();
                for (var i = 0; i < 400 && backend.Recovering.IsCompleted; i++) await Task.Delay(5);
                standing = backend.Recovering;
                Check(!standing.IsCompleted);
                helpers.Started[^1].Kill();
                await second.Task.WaitAsync(TimeSpan.FromSeconds(4));
            }
            finally { backend.Helper.Leave(); }
            await standing.WaitAsync(TimeSpan.FromSeconds(4));
            Check(Volatile.Read(ref abandoned) == 0 && backend.RestartRefusal() == HelperSlot.Reconnecting);
            var newer = backend.Recovering;
            later.SetResult();
            await newer.WaitAsync(TimeSpan.FromSeconds(4));
            Check(backend.IsConnected && Volatile.Read(ref abandoned) == 0 && helpers.Started.Count == 3);
        }
        finally
        {
            go.Set();
            later.TrySetResult();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS Instagram's recovery that stood aside leaves alone the reconnect a newer stop expects");
    }

    // The launch restore connects, and its helper stops before the restore has ended its wait: the stop's recovery now
    // expects the reconnect, and the restore's end leaves it alone. The helper is stopped from the list's change, which
    // the resume raises before it returns. The helpers are stand-ins that sign in, connect and list nothing.
    private static async Task InstagramRestoreKeepsNewerRecoveryAsync()
    {
        const string account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        var root = Path.Combine(Path.GetTempPath(), "messages-instagram-restore-recovery-" + Guid.NewGuid().ToString("N"));
        var later = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var protector = new TestKit.XorProtector();
            var store = new MessageLink.Storage.InstagramSessionStore(root, protector);
            await store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes($"{{\"accountKey\":\"{account}\",\"seqID\":1}}"));
            await using var backend = new InstagramBackend(protector, new Present(), store);
            var helpers = new FakeHelper((method, _, _) => Task.FromResult<object?>(method switch
            {
                "hello" => new { protocol = 2 },
                "session" => new { accountKey = account, seqID = 1 },
                "ui.chats" => Array.Empty<object>(),
                _ => new { },
            }));
            backend.Helper.Launcher = helpers;
            var abandoned = 0;
            backend.ReconnectAbandoned += (_, _) => Interlocked.Increment(ref abandoned);
            var pausing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            backend.RecoveryPause = _ => { pausing.TrySetResult(); return later.Task; };
            var stopped = 0;
            backend.ChatsChanged += (_, _) =>
            {
                if (Interlocked.Exchange(ref stopped, 1) != 0) return;
                helpers.Started[^1].Kill();
                pausing.Task.Wait(TimeSpan.FromSeconds(4));
            };
            var restored = await new InstagramAccountLifecycle(backend).RestoreAsync(() => false).WaitAsync(TimeSpan.FromSeconds(8));
            Check(restored.Conversations == 0 && pausing.Task.IsCompleted);
            Check(Volatile.Read(ref abandoned) == 0 && backend.RestartRefusal() == HelperSlot.Reconnecting);
            var recovery = backend.Recovering;
            later.SetResult();
            await recovery.WaitAsync(TimeSpan.FromSeconds(4));
            Check(backend.IsConnected && Volatile.Read(ref abandoned) == 0 && helpers.Started.Count == 2);
        }
        finally
        {
            later.TrySetResult();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS Instagram's launch restore leaves alone the reconnect a stop expects once its helper stopped");
    }

    // An automatic resume (the launch restore's next try, a recovery) that comes once a Reconnect has connected leaves
    // that helper in place: a send begun on it completes once, nothing signs in again, and the resume answers the
    // conversations already shown. The helpers are stand-ins that sign in, connect and list nothing.
    private static async Task InstagramAutomaticResumeBesideConnectedAsync()
    {
        const string account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        var root = Path.Combine(Path.GetTempPath(), "messages-instagram-connected-" + Guid.NewGuid().ToString("N"));
        try
        {
            var protector = new TestKit.XorProtector();
            var store = new MessageLink.Storage.InstagramSessionStore(root, protector);
            await store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes($"{{\"accountKey\":\"{account}\",\"seqID\":1}}"));
            await using var backend = new InstagramBackend(protector, new Present(), store);
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sends = 0;
            var helpers = new FakeHelper(async (method, _, token) =>
            {
                if (method == "ui.sendText") { Interlocked.Increment(ref sends); await answer.Task.WaitAsync(token); }
                return method switch
                {
                    "hello" => new { protocol = 2 },
                    "session" => new { accountKey = account, seqID = 1 },
                    "ui.chats" => Array.Empty<object>(),
                    _ => new { },
                };
            });
            backend.Helper.Launcher = helpers;
            Check(await new InstagramAccountLifecycle(backend).ResumeAsync() == 0 && backend.IsConnected);
            var connected = backend.Helper.Current!;
            var send = connected.CallAsync("ui.sendText", new { text = "synthetic" }, CancellationToken.None);
            for (var i = 0; i < 200 && backend.Helper.MutationsInFlight == 0; i++) await Task.Delay(5);
            Check(await backend.ResumeAsync(automatic: true).WaitAsync(TimeSpan.FromSeconds(4)) == 0);
            answer.SetResult();
            var sent = false;
            try { await send.WaitAsync(TimeSpan.FromSeconds(4)); sent = true; } catch (Exception) { }
            var logins = helpers.Started.Sum(started => started.Asked.Count(method => method == "login"));
            Check(sent && Volatile.Read(ref sends) == 1 && backend.Helper.IsCurrent(connected) && backend.IsConnected);
            Check(logins == 1 && helpers.Started.Count == 1 && backend.RecoveryAttemptsUsed == 1);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        Console.WriteLine("PASS An automatic Instagram resume leaves a helper already connected in place, and a send on it completes once");
    }

    // A conversation that became a message request between the view's CanMarkReadAsync and its MarkReadAsync: the read
    // is skipped, as it must be, and not answered as done, or the view would show the conversation read and never ask
    // again. The helper is a stand-in that records what it is asked: nothing past its hello.
    private static async Task InstagramReadOfRequestAsync()
    {
        const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var root = Path.Combine(Path.GetTempPath(), "messages-instagram-read-" + Guid.NewGuid().ToString("N"));
        HelperConnection? running = null;
        try
        {
            var protector = new TestKit.XorProtector();
            using var backend = new InstagramBackend(protector, new Present(), new MessageLink.Storage.InstagramSessionStore(root, protector));
            var helpers = new FakeHelper((method, _, _) => Task.FromResult<object?>(method == "hello" ? new { protocol = 2 } : new { }));
            backend.Helper.Launcher = helpers;
            var identity = new InstagramIdentity("a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90");
            running = await backend.Helper.StartAsync("instagram:", null, default, CancellationToken.None);
            // Who the session belongs to, as its login would name it.
            typeof(InstagramBackend).GetField("identity", Private)!.SetValue(backend, identity);
            Check(backend.Helper.MarkReady(running) && backend.IsConnected);
            var chats = typeof(InstagramBackend).GetField("chats", Private)!;
            var inbox = new InstagramChat("t1", "", [], null, 1_700_000_000_000, true, false, false, false, "inbox");
            chats.SetValue(backend, new[] { inbox });
            var chatId = identity.Chat("t1");
            Check(await backend.CanMarkReadAsync(chatId));
            chats.SetValue(backend, new[] { inbox with { Folder = "pending" } });
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await backend.MarkReadAsync(chatId, identity.Message("m1"), deadline.Token);
                throw new Exception("A skipped read of a request was answered as done");
            }
            catch (MessageLink.Core.Backend.BackendException refused) { Check(refused.Failure == MessageLink.Core.Backend.BackendFailure.Unsupported); }
            Check(!deadline.IsCancellationRequested && helpers.Started.Single().Asked.SequenceEqual(["hello"]));
        }
        finally
        {
            if (running is not null) await running.DisposeAsync();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS Instagram refuses a read of a conversation that became a request after it was offered, without asking Instagram");
    }

    // A Voice account signed out while its restart runs answers not_started, and nothing throws. Signed out at two fixed
    // points: as the restart lets its helper go, the first moment after the lookup where anything can come between, and
    // completely while the restart reads the saved session it starts from, before the start. The restart looks the
    // account up once, so the lookup itself has no gap left to sign out in.
    private static async Task VoiceRestartSignedOutAsync()
    {
        foreach (var when in new[] { "let_go", "reading" })
        {
            await using var rig = new VoiceAccountsRig(sid => Task.FromResult(sid));
            var key = await rig.SaveAsync("+15550194", rig.Profile(), madeAt: DateTimeOffset.UtcNow);
            Check((await rig.Accounts.RestoreAsync()).Count == 0 && rig.Accounts.Accounts.Single().IsConnected);
            Task? signOut = null, reading = null;
            if (when == "let_go")
            {
                // The restart's own word that it let the helper go is the first change after it began.
                void SignOut(object? sender, EventArgs e) { rig.Accounts.Changed -= SignOut; signOut = rig.Accounts.SignOutAsync(key); }
                rig.Accounts.Changed += SignOut;
            }
            else reading = rig.Protector.HoldNextRead();
            var restart = rig.Accounts.RestartTarget(key).RestartAsync(false);
            if (reading is not null)
            {
                await reading.WaitAsync(TimeSpan.FromSeconds(4));
                await rig.Accounts.SignOutAsync(key).WaitAsync(TimeSpan.FromSeconds(4));
                rig.Protector.Release();
            }
            var code = await restart.WaitAsync(TimeSpan.FromSeconds(4));
            if (signOut is not null) await signOut.WaitAsync(TimeSpan.FromSeconds(4));
            Check(code == "not_started" && rig.Accounts.Accounts.Count == 0 && !rig.Accounts.KnownAccountKeys.Contains(key));
        }
        Console.WriteLine("PASS A Voice account signed out while its restart runs answers not started, and nothing throws");
    }

    // A Voice restart whose saved sign-in Google refuses stops at Sign in again: the kept browser profile is not asked
    // to renew it, here where it would at once, since that renewal is Voice's own recovery and not a restart's. The
    // account shows Sign in again, and the next restart is refused as needing a sign-in.
    private static async Task VoiceRestartRefusedAsync()
    {
        const string number = "+15550193";
        var refusing = 0;
        await using var rig = new VoiceAccountsRig(sid => Interlocked.Exchange(ref refusing, 0) == 1 ? throw new InvalidOperationException("auth_required") : Task.FromResult(sid));
        var key = await rig.SaveAsync(number, rig.Profile(), madeAt: DateTimeOffset.UtcNow);
        Check((await rig.Accounts.RestoreAsync()).Count == 0 && rig.Accounts.Accounts.Single().IsConnected);
        rig.Browser.Refresh = () => new(new() { ["SID"] = number }, "");
        var asked = rig.Browser.Refreshes;
        Interlocked.Exchange(ref refusing, 1);
        var target = rig.Accounts.RestartTarget(key);
        var code = await target.RestartAsync(false).WaitAsync(TimeSpan.FromSeconds(4));
        Check(code == "auth_required" && rig.Browser.Refreshes == asked);
        Check(HelperRestarts.Describe(new HelperRestartResult("failed", code, 0), MessageLink.Protocol.ProviderScopes.Voice(key)) == "Sign in again in Settings. A restart can't fix this.");
        var account = rig.Accounts.Accounts.Single();
        Check(account.NeedsSignIn && !account.IsConnected && rig.Port.Accounts.Single().State == "Sign in again");
        var refused = new HelperRestartResult("refused", target.Refusal(), 0);
        Check(refused.Code == "needs_sign_in" && HelperRestarts.Describe(refused, MessageLink.Protocol.ProviderScopes.Voice(key)) == "Needs signing in again in Settings. A restart can't fix that.");
        Console.WriteLine("PASS A Voice restart whose saved sign-in Google refuses stops at Sign in again without renewing it from the browser");
    }

    // A restart that failed because the service refused the saved sign-in says to sign in again, for every service, by
    // the code that service's restart answers: Instagram's and Messenger's from a real restart whose login the helper
    // refuses, Google Messages' from a real restart whose connect the helper refuses, Google Voice's in
    // VoiceRestartRefusedAsync. One that ended on a state only the person can change, an Instagram account check or
    // suspension, Messenger's checks at facebook.com or its saved sign-in that can't be read, says what that account's
    // own sentence says. Every other failure says to try again, Google's invisible renewal among them, and the later
    // refusal keeps its own sentence.
    private static async Task SignInRefusedWordedAsync()
    {
        const string SignIn = "Sign in again in Settings. A restart can't fix this.";
        const string Again = "The restart didn't work. Try again in a minute.";
        static string Failed(string scope, string? code) => HelperRestarts.Describe(new HelperRestartResult("failed", code, 0), scope);

        foreach (var (refusal, said) in new[] { ("session_expired", SignIn), ("invalid_cookies", SignIn), ("login_required", Again),
            ("challenge_required", InstagramConnectionFailure.Sentence("challenge_required")), ("checkpoint_required", InstagramConnectionFailure.Sentence("checkpoint_required")),
            ("consent_required", InstagramConnectionFailure.Sentence("consent_required")), ("account_suspended", InstagramConnectionFailure.Sentence("account_suspended")) })
        {
            var root = Path.Combine(Path.GetTempPath(), "messages-instagram-refused-" + Guid.NewGuid().ToString("N"));
            try
            {
                var protector = new TestKit.XorProtector();
                var store = new MessageLink.Storage.InstagramSessionStore(root, protector);
                await store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes("{\"accountKey\":\"a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90\",\"seqID\":1}"));
                await using var backend = new InstagramBackend(protector, new Present(), store);
                backend.Helper.Launcher = new FakeHelper((method, _, _) =>
                    method == "login" ? throw new InvalidOperationException(refusal) : Task.FromResult<object?>(method == "hello" ? new { protocol = 2 } : new { }));
                await backend.Helper.StartAsync("instagram:", null, default, CancellationToken.None);
                var code = await backend.RestartAsync(force: false).WaitAsync(TimeSpan.FromSeconds(4));
                Check(code == refusal && Failed("instagram:", code) == said);
                // The next Restart on a suspended account is turned away before it starts, and says the same.
                if (refusal == "account_suspended")
                {
                    var next = await new HelperRestarts(TimeProvider.System, _ => { }).RunAsync("instagram:", backend.Helper, settle: true, force: false, token: null);
                    Check(next is { Outcome: "refused", Code: "account_suspended" } && HelperRestarts.Describe(next, "instagram:") == said);
                }
            }
            finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        }

        // An Instagram restart whose saved session is there but can't be read stops before the helper is touched, and
        // says to sign in again as Messenger's does.
        {
            const string account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
            var root = Path.Combine(Path.GetTempPath(), "messages-instagram-unreadable-" + Guid.NewGuid().ToString("N"));
            HelperConnection? running = null;
            try
            {
                var protector = new TestKit.XorProtector();
                var store = new MessageLink.Storage.InstagramSessionStore(root, protector);
                await store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes($"{{\"accountKey\":\"{account}\",\"seqID\":1}}"));
                await File.WriteAllBytesAsync(Path.Combine(root, "accounts", account, "session.protected"), [1, 2, 3]);
                await using var backend = new InstagramBackend(protector, new Present(), store);
                backend.Helper.Launcher = new FakeHelper((method, _, _) => Task.FromResult<object?>(method == "hello" ? new { protocol = 2 } : new { }));
                running = await backend.Helper.StartAsync("instagram:", null, default, CancellationToken.None);
                var code = await backend.RestartAsync(force: false).WaitAsync(TimeSpan.FromSeconds(4));
                Check(code is not null && code.StartsWith("saved_session_", StringComparison.Ordinal) && backend.Helper.IsCurrent(running)
                    && Failed("instagram:", code) == "Message Link can't read its saved Instagram sign-in. Sign in again on your Message Link Server's page.");
            }
            finally
            {
                if (running is not null) await running.DisposeAsync();
                try { Directory.Delete(root, true); } catch (IOException) { }
            }
        }

        foreach (var (refusal, said) in new[] { ("session_expired", SignIn), ("missing_cookies", SignIn), ("login_failed", Again),
            ("checkpoint_required", MessengerFailure.ExplainConnect("checkpoint_required", saved: true)), ("challenge_required", MessengerFailure.ExplainConnect("challenge_required", saved: true)),
            ("consent_required", MessengerFailure.ExplainConnect("consent_required", saved: true)), ("saved_session_unreadable", MessengerFailure.ExplainConnect(MessengerFailure.SessionUnusable, saved: true)) })
        {
            var root = Path.Combine(Path.GetTempPath(), "messages-messenger-refused-" + Guid.NewGuid().ToString("N"));
            try
            {
                var protector = new TestKit.XorProtector();
                var helpers = new FakeHelper((method, _, _) =>
                    method == "login" ? throw new InvalidOperationException(refusal) : Task.FromResult<object?>(method == "hello" ? new { protocol = 4 } : new { }));
                await using var messenger = new MessageLink.App.Services.Messenger.MessengerBackend(protector, new MessageLink.App.Services.ProviderAccountSlot(null, root))
                { MayConnect = () => true, Helper = { Launcher = helpers } };
                Directory.CreateDirectory(Path.GetDirectoryName(messenger.SessionFile)!);
                // A saved session that is there but can't be read is refused before the helper is touched.
                await File.WriteAllBytesAsync(messenger.SessionFile, await protector.ProtectAsync(refusal == "saved_session_unreadable" ? "{\"cookies\":"u8.ToArray() : "{\"cookies\":{\"c_user\":\"1\"}}"u8.ToArray()));
                var code = await messenger.RestartAsync(force: false).WaitAsync(TimeSpan.FromSeconds(4));
                Check(code == refusal && Failed("messenger:", code) == said);
            }
            finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        }

        // Google Messages' restart whose connect Google refuses for the sign-in or the pairing, or for a sign-in the
        // window is renewing invisibly (a listener on the refusal, as the account's keeper is), or that can't reach the
        // phone.
        foreach (var (refusal, renewing, answered, said) in new[] { ("authentication_required", false, "backend_authenticationrequired", SignIn),
            ("pairing_lost", false, "backend_authenticationrequired", SignIn), ("authentication_required", true, "signing_in", Again), ("phone_unavailable", false, null, Again) })
        {
            var root = Path.Combine(Path.GetTempPath(), "messages-google-refused-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            MessageLink.App.Services.GoogleMessages.GoogleMessagesBackend? google = null;
            try
            {
                var protector = new StateImportChecks.Protector();
                var slot = new ProviderAccountSlot(new string('d', 32), root);
                var tokens = new MessageLink.App.Services.GoogleMessages.GoogleSessionProfile(protector, slot);
                var state = new MessageLink.Storage.SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector);
                google = new MessageLink.App.Services.GoogleMessages.GoogleMessagesBackend(new MessageLink.App.Services.GoogleMessages.GoogleArchive(
                    new MessageLink.Storage.MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens, new MessageLink.Presentation.Services.PrivateState(state, tokens), protector, slot);
                google.Helper.Launcher = new FakeHelper((method, _, _) =>
                    method == "connect" ? throw new InvalidOperationException(refusal) : Task.FromResult<object?>(method == "hello" ? new { protocol = 7 } : new { }));
                if (renewing) google.SignInRefused += (_, _) => { };
                Directory.CreateDirectory(Path.GetDirectoryName(google.Files.SessionFile)!);
                await File.WriteAllBytesAsync(google.Files.SessionFile, await protector.ProtectAsync("{}"u8.ToArray()));
                var code = await google.RestartAsync(force: false).WaitAsync(TimeSpan.FromSeconds(4));
                Check((answered is null ? code is not null && code != "signing_in" && !HelperRestarts.SignInRefused(code) : code == answered) && Failed("google-direct:", code) == said);
            }
            finally
            {
                // A refused connect leaves its helper for the next connect to replace; the check closes it instead.
                if (google?.Helper.Current is { } left) await left.DisposeAsync();
                google?.Dispose();
                try { Directory.Delete(root, true); } catch (IOException) { }
            }
        }
        // Anything else, a code nobody gave, and the refusal a later restart meets.
        foreach (var scope in new[] { "instagram:", "messenger:", "google-direct:" })
            Check(Failed(scope, "connection_failed") == Again && Failed(scope, "unreadable") == Again && Failed(scope, null) == Again);
        // A code is worded by the service whose restart answered it: Facebook's checkpoint is not Instagram's.
        Check(Failed("messenger:", "checkpoint_required") != Failed("instagram:", "checkpoint_required") && Failed("google-direct:", "checkpoint_required") == Again);
        Check(HelperRestarts.Describe(new HelperRestartResult("refused", "needs_sign_in", 0), "messenger:") == "Needs signing in again in Settings. A restart can't fix that.");
        Console.WriteLine("PASS A restart that failed because the saved sign-in was refused says to sign in again, for every service, and every other failure says to try again");
    }

    // An Instagram sign-in whose helper isn't there fails as the typed start failure, which the server page shows in
    // the platform's words (ServerPageSignInChecks), before anything is asked of Instagram.
    private static async Task InstagramStartFailureTypedAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-instagram-missing-" + Guid.NewGuid().ToString("N"));
        try
        {
            var protector = new TestKit.XorProtector();
            await using var backend = new InstagramBackend(protector, new Present(), new MessageLink.Storage.InstagramSessionStore(root, protector));
            var helpers = new FakeHelper((_, _, _) => Task.FromResult<object?>(new { })) { IsInstalled = false };
            backend.Helper.Launcher = helpers;
            Exception? failure = null;
            try { await backend.ConnectAsync(new() { ["ds_user_id"] = "1" }).WaitAsync(TimeSpan.FromSeconds(4)); }
            catch (Exception caught) { failure = caught; }
            Check(failure is HelperStartException { Code: HelperStartFailure.Missing } && helpers.Started.Count == 0);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        Console.WriteLine("PASS An Instagram sign-in whose helper is missing fails as a helper start failure, asking Instagram nothing");
    }

    // The harness's protector, which runs Reads once, at the next unseal, before it answers.
    private sealed class Reading : IStateProtector
    {
        private readonly TestKit.XorProtector inner = new();
        public Func<Task>? Reads { get; set; }
        public Task<byte[]> ProtectAsync(byte[] value) => inner.ProtectAsync(value);
        public async Task<byte[]> UnprotectAsync(byte[] value)
        {
            if (Reads is { } reads) { Reads = null; await reads(); }
            return await inner.UnprotectAsync(value);
        }
    }

    // The same, running Reads at every unseal rather than once: a session read unseals the pointer and then the session.
    private sealed class EveryRead : IStateProtector
    {
        private readonly TestKit.XorProtector inner = new();
        public Func<Task>? Reads { get; set; }
        public Task<byte[]> ProtectAsync(byte[] value) => inner.ProtectAsync(value);
        public async Task<byte[]> UnprotectAsync(byte[] value)
        {
            if (Reads is { } reads) await reads();
            return await inner.UnprotectAsync(value);
        }
    }

    private sealed class Present : IAppPresence
    {
        bool IAppPresence.Present => true;
        public event Action<bool>? Changed { add { } remove { } }
    }

    // Each provider's restart is its saved-session resume, the one its own recovery uses, through its helper slot's
    // seal-then-replace; none reaches a pairing, a renewal, a sign-in window or an account add, and neither does the
    // slot.
    private static void RestoreOnly()
    {
        var root = RepositoryRoot();
        string Source(string path) => File.ReadAllText(Path.Combine(root, path));
        string[] never = ["SignInAsync", "SignInWindow", "pair.start", "pair.finish", "reauthenticate", "AddAsync", "CreateProfileAsync", "EnableEncrypted", "ConnectAsync(Dictionary",
            // Voice's renewal from the kept browser profile, which only its own recovery runs.
            "RecoverOwnedAsync", "FromBrowserAsync"];
        var files = new Dictionary<string, string[]>
        {
            ["src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.Restart.cs"] = ["ConnectAsync(CancellationToken.None)", "Helper.ReplaceAsync(force, through,", "slot.Serve(RestartRefusal, RestartAsync)"],
            ["src/MessageLink.Backends/Services/Messenger/MessengerBackend.Restart.cs"] = ["ReadSavedSessionAsync()", "ConnectLockedAsync(cookies, adoptLegacy: true)", "Helper.ReplaceAsync(force, through,", "slot.Serve(RestartRefusal, RestartAsync)"],
            ["src/MessageLink.Backends/Services/Instagram/InstagramBackend.Restart.cs"] = ["ResumeLockedAsync(StartLockedAsync, automatic: true,", "Helper.TryEnter()", "TakeForUser(", "Helper.ReplaceAsync(force, through,"],
            ["src/MessageLink.Backends/Services/GoogleVoice/GoogleVoiceAccounts.Restart.cs"] = ["ReadAsync(Path.Combine(Root, account.Key, \"session.protected\"))", "account.Helper.ReplaceAsync(force, through,", "owner.RestartAsync(key, force, through)"],
            ["src/MessageLink.Backends/Services/Helpers/HelperSlot.cs"] = ["SealThrough(through)", "SealIfIdle()"],
            ["src/MessageLink.Backends/Services/HelperRestartTargets.cs"] = ["(google.Helper, () => account.Keeper!.Recovering)", "(messenger.Helper, () => signingIn)", "(instagram.Helper, () => signingIn)", "voice.RestartTarget(", "HelperRestartTargets.For(", "found.SigningIn"],
            ["src/MessageLink.App/MainWindow.HelperRestart.cs"] = ["HelperRestarter", "HelperRestartStages.RunAsync("],
        };
        foreach (var (path, needed) in files)
        {
            var text = Source(path);
            Check(needed.All(part => text.Contains(part, StringComparison.Ordinal)));
            Check(!never.Any(part => text.Contains(part, StringComparison.Ordinal)));
        }
        Check(Source("src/MessageLink.Backends/Services/Instagram/InstagramBackend.cs").Contains("Helper.Serve(RestartRefusal, RestartAsync);", StringComparison.Ordinal));
        // A Voice account's helper is let go only inside the seal-then-replace, once it is sealed.
        var voice = Source("src/MessageLink.Backends/Services/GoogleVoice/GoogleVoiceAccounts.Restart.cs");
        var replace = voice.IndexOf("account.Helper.ReplaceAsync(force, through, async sealedHelper =>", StringComparison.Ordinal);
        Check(replace > 0 && voice.IndexOf("if (sealedHelper is not null) await account.LetGoForRestartAsync(sealedHelper);", StringComparison.Ordinal) > replace
            && voice.Split("LetGoForRestartAsync(").Length == 2);
        Console.WriteLine("PASS Every service's Restart resumes the saved session its own recovery uses, and none reaches pairing or signing in");
    }

    internal sealed class FakeTarget(string name) : IHelperRestartTarget
    {
        public required SteppingClock Clock { get; init; }
        public Func<TimeSpan, int> Sending { get; set; } = _ => 0;
        public Func<string?> Refuse { get; set; } = () => null;
        public Func<bool, Task<string?>> Outcome { get; set; } = _ => Task.FromResult<string?>(null);
        // How many sends have ever begun on this helper, which is all its mark says.
        public Func<TimeSpan, long> Began { get; set; } = _ => 0;
        // Something that happens just as a restart is attempted, such as a send beginning.
        public Action? OnRestart { get; set; }
        public List<(bool Force, TimeSpan At)> Restarts { get; } = [];
        public List<string?> Through { get; } = [];
        // Attempts the provider did not refuse.
        public int Stopped { get; private set; }
        public TimeSpan Now => Clock.Elapsed;
        public string Name => name;
        public string? Refusal() => Refuse();
        public int MutationsInFlight => Sending(Now);
        public string? Mark => Began(Now).ToString(System.Globalization.CultureInfo.InvariantCulture);
        public Task<string?> RestartAsync(bool force, string? through = null)
        {
            lock (Restarts) { Restarts.Add((force, Now)); Through.Add(through); }
            OnRestart?.Invoke();
            // The provider's seal: under a yes, only while no send has begun since the sends it was asked about.
            if (force && through is not null && through != Mark) return Task.FromResult<string?>(HelperRestarts.Busy);
            Stopped++;
            return Outcome(force);
        }
    }

    // The host's port over one fake helper, as the harness's rig and the real ServerHelperRestarter make it: the
    // caller's say-so that it is signing in becomes the helper's refusal for that call.
    internal sealed class FakeHost(HelperRestarts restarts, FakeTarget target) : IHelperRestarter
    {
        public List<(bool Settle, bool SigningIn, bool Force, string? Token, bool Held)> Calls { get; } = [];
        public Func<int> HeldNow { get; set; } = () => 0;
        public Action<int, HelperRestartResult>? After { get; set; }

        public async Task<HelperRestartResult> RestartAsync(string scope, bool signingIn, bool force, string? token = null, bool settle = false)
        {
            Calls.Add((settle, signingIn, force, token, HeldNow() > 0));
            target.Refuse = () => signingIn ? "signing_in" : null;
            var result = await restarts.RunAsync(scope, target, settle, force, token);
            After?.Invoke(Calls.Count, result);
            return result;
        }
    }

    // A window's side of HelperRestartStages, with its sign-in flag, its held controls and its outbox as plain state.
    internal sealed class FakeClient(IHelperRestarter host, SteppingClock clock)
    {
        public bool Signing { get; set; }
        public Func<bool> Sending { get; set; } = () => false;
        public Func<int, CancellationToken, Task<bool>> Ask { get; set; } = (_, _) => Task.FromResult(false);
        public int Asks { get; private set; }
        public int Holds { get; private set; }
        public int HeldNow { get; private set; }

        public Task<HelperRestartResult> RunAsync() => HelperRestartStages.RunAsync(host, "messenger:", () => Signing,
            () => { Holds++; HeldNow++; return new Release(() => HeldNow--); }, Sending, retract => Ask(++Asks, retract), _ => { }, clock);

        private sealed class Release(Action release) : IDisposable { public void Dispose() => release(); }
    }

    // Time moves only when something waits on it, by exactly as long as it waits, and every wait ends at once.
    internal sealed class SteppingClock : TimeProvider
    {
        private static readonly long Start = new DateTimeOffset(2026, 9, 28, 12, 0, 0, TimeSpan.Zero).UtcTicks;
        private long ticks = Start;
        public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref ticks) - Start);
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                Interlocked.Add(ref ticks, dueTime.Ticks);
                ThreadPool.QueueUserWorkItem(_ => callback(state));
            }
            return new Fired();
        }
        private sealed class Fired : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Helper restart regression at line {line}"); }
}
