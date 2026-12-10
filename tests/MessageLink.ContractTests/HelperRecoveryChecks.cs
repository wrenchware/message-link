using System.Text.Json;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Services;
using Note = MessageLink.App.Services.Helpers.HelperRecoveryNote;

// What a helper slot does when its helper stops by itself (HelperSlot.Recovery), for each service's budget and pacing
// (HelperRecoveryPolicy): the stop taken only for the current helper, let go or held, how long it was ready, whether
// it is recovered and why not, each pause before an attempt, the budget spent and given back, standing aside for
// another start, and an end for every recovery. The pacing is account protection, so each service's values are pinned
// here exactly as they were. Over stand-in helpers (FakeHelper) and a clock that moves only when a check moves it
// (ManualClock); the service's side is a recorder whose resume the check scripts. No process, session or account is
// involved.
internal static class HelperRecoveryChecks
{
    private static readonly CancellationToken None = CancellationToken.None;

    public static async Task RunAsync()
    {
        Policies();
        await InstagramAsync();
        await MessengerAsync();
        await GoogleVoiceAsync();
        await VoiceRenewalAsync();
        await GoogleMessagesAsync();
        await StandsAsideAsync();
        await NewestRunEndsAsync();
        await ClosedDuringPauseAsync();
        await RestartBudgetAsync();
        await ResumeKindsAsync();
        await RefusalOrderAsync();
        await RestartOrderAsync();
        await RestartLetsGoAsync();
        await RestartBesideAStartOrStopAsync();
    }

    // The four services side by side, as they were before recovery moved onto the slot: Instagram and Messenger three
    // attempts three seconds further apart each time, given back by a stop after two minutes ready; Google Voice
    // without limit at Google Messages' connect pacing, one at a time; Google Messages on its next read.
    private static void Policies()
    {
        static TimeSpan[] Pauses(HelperRecoveryPolicy policy, int count) => [.. Enumerable.Range(1, count).Select(policy.Pause)];
        static TimeSpan[] Seconds(params int[] values) => [.. values.Select(value => TimeSpan.FromSeconds(value))];
        var instagram = HelperRecoveryPolicy.Instagram;
        Check(instagram is { Tries: HelperRecoveryTries.UntilConnected, Attempts: 3, RecoversUnready: false, HoldsStopped: false, OneAtATime: false }
            && instagram.GivenBackAfter == TimeSpan.FromMinutes(2) && Pauses(instagram, 3).SequenceEqual(Seconds(3, 6, 9)), "Instagram");
        var messenger = HelperRecoveryPolicy.Messenger;
        Check(messenger is { Tries: HelperRecoveryTries.OncePerStop, Attempts: 3, RecoversUnready: true, HoldsStopped: false, OneAtATime: false }
            && messenger.GivenBackAfter == TimeSpan.FromMinutes(2) && Pauses(messenger, 3).SequenceEqual(Seconds(3, 6, 9)), "Messenger");
        var voice = HelperRecoveryPolicy.GoogleVoice;
        Check(voice is { Tries: HelperRecoveryTries.UntilConnected, Attempts: null, GivenBackAfter: null, RecoversUnready: true, HoldsStopped: true, OneAtATime: true }
            && Pauses(voice, 7).SequenceEqual(Seconds(15, 30, 60, 120, 300, 300, 300)), "Google Voice");
        var google = HelperRecoveryPolicy.GoogleMessages;
        Check(google is { Tries: HelperRecoveryTries.OnNextRead, HoldsStopped: true }, "Google Messages");
        Console.WriteLine("PASS Each service's recovery budget and pacing: Instagram and Messenger 3 attempts at 3 s steps back after 2 ready minutes, Voice unbounded at 15 s to 5 min, Google on the next read");
    }

    // Three attempts per run until one connects, paused 3, 6 and 9 s by the budget's count, then gave up with the last
    // code; a stop with the budget spent is declined, and one after two ready minutes gets it back whole. A helper that
    // never became ready is its starter's, and a refused session is the user's.
    private static async Task InstagramAsync()
    {
        await using var rig = new Rig(HelperRecoveryPolicy.Instagram);
        var helper = await rig.ReadyAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        // Each attempt puts a helper in place and lets it go again, as a sign-in that fails after starting its helper
        // does: its own helper is no newer start to stand aside for.
        rig.Recorded.Resume = async _ =>
        {
            Check(rig.Slot.Release(await rig.StartAsync()));
            return new HelperResumed.Failed("network");
        };
        rig.Kill();
        var stopped = await rig.NoteAsync<Note.Stopped>();
        Check(stopped.Helper == helper && stopped.Reached && stopped.Uptime == TimeSpan.FromSeconds(30) && stopped.Declined is null);
        Check(rig.Slot.Current is null, "the stopped helper is let go");
        foreach (var (attempt, pause) in new[] { (1, 3), (2, 6), (3, 9) })
        {
            var waiting = await rig.NoteAsync<Note.Waiting>(attempt);
            Check(waiting.Attempt == attempt && waiting.Pause == TimeSpan.FromSeconds(pause) && rig.Resumes == attempt - 1 && rig.Slot.Recovery.IsRunning
                && rig.Health == AccountHealth.Reconnecting);
            // Not a moment early.
            rig.Clock.Advance(waiting.Pause - TimeSpan.FromMilliseconds(1));
            Check(rig.Resumes == attempt - 1 && rig.Clock.Pending == 1, $"attempt {attempt} early");
            rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
            await Until(() => rig.Resumes == attempt);
        }
        var gaveUp = await rig.NoteAsync<Note.GaveUp>();
        Check(gaveUp is { Attempts: 3, Code: "network" });
        await Until(() => !rig.Slot.Recovery.IsRunning);
        Check(rig.Clock.Pending == 0 && rig.Health == AccountHealth.GaveUp && rig.Recorded.Of<Note.Abandoned>().Length == 1);

        // Connected again by hand, and stopped a minute later: nothing is left.
        await rig.ReadyAsync();
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Kill();
        Check((await rig.NoteAsync<Note.NotBegun>()).Word == HelperRecovery.Spent && (await rig.NoteAsync<Note.Stopped>(2)).Declined == HelperRecovery.Spent);
        Check(rig.Health == AccountHealth.GaveUp, "declined as spent");

        // Two ready minutes give it back whole; the recovery connects on its first attempt.
        rig.Recorded.Resume = rig.ConnectAsync;
        await rig.ReadyAsync();
        rig.Clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        rig.Kill();
        Check((await rig.NoteAsync<Note.Waiting>(4)) is { Attempt: 1 } && rig.Health == AccountHealth.Reconnecting);
        rig.Clock.Advance(TimeSpan.FromSeconds(3));
        Check((await rig.NoteAsync<Note.Recovered>()).Attempt == 1 && rig.Slot.Recovery.Used == 1);
        await Until(() => !rig.Slot.Recovery.IsRunning);
        Check(rig.Slot.IsReady);

        // One that never became ready, and a refusal only the user can answer.
        await rig.StartAsync();
        rig.Kill();
        Check((await rig.NoteAsync<Note.Stopped>(4)) is { Reached: false, Declined: HelperRecovery.NeverReady });
        // Refused after two ready minutes: the refusal gives nothing back.
        await rig.ReadyAsync();
        rig.Clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        rig.Recorded.FactsOf = () => new(Saved: true) { Refused = Rig.AccountCheck };
        rig.Kill();
        Check((await rig.NoteAsync<Note.Stopped>(5)).Declined == HelperRecovery.Refused && rig.Slot.Recovery.Used == 1);
        Console.WriteLine("PASS Instagram's recovery: 3, 6 and 9 s apart until connected, gave up with its last code, declined when spent, never-ready or refused, back after 2 ready minutes unless refused");
    }

    // One attempt for each stop, a helper that never became ready included; one that fails waits for the next stop and
    // says no more, and the account then says it gave up: nothing is coming until that stop. The fourth stop finds the
    // budget spent, which only two ready minutes give back.
    private static async Task MessengerAsync()
    {
        await using var rig = new Rig(HelperRecoveryPolicy.Messenger);
        rig.Recorded.Resume = _ => Task.FromResult<HelperResumed>(new HelperResumed.Failed("session_expired"));
        // What the account says as its stop is heard (the service tells its clients then): reconnecting when a recovery
        // follows.
        var atStop = new List<AccountHealth>();
        rig.Recorded.OnNote = note => { if (note is Note.Stopped { Declined: null }) lock (atStop) atStop.Add(rig.Health); };
        await rig.ReadyAsync();
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            // Stopped while it connects, after the first; one that never became ready earns nothing back, however long it
            // ran.
            if (attempt > 1) await rig.StartAsync();
            if (attempt == 3) rig.Clock.Advance(TimeSpan.FromMinutes(3));
            rig.Kill();
            var waiting = await rig.NoteAsync<Note.Waiting>(attempt);
            Check(waiting.Attempt == attempt && waiting.Pause == TimeSpan.FromSeconds(3 * attempt));
            Check(rig.Health == AccountHealth.Reconnecting, $"attempt {attempt} coming");
            rig.Clock.Advance(waiting.Pause);
            Check((await rig.NoteAsync<Note.Failed>(attempt)).Code == "session_expired");
            await Until(() => !rig.Slot.Recovery.IsRunning);
            Check(rig.Clock.Pending == 0 && rig.Recorded.Of<Note.GaveUp>().Length == 0, $"attempt {attempt} went on");
            Check(rig.Health == AccountHealth.GaveUp && rig.Recorded.Of<Note.Abandoned>().Length == attempt, $"attempt {attempt} failed: {rig.Health}");
        }
        lock (atStop) Check(atStop.Count == 3 && atStop.All(health => health == AccountHealth.Reconnecting), "as each stop was heard: " + string.Join(", ", atStop));
        await rig.ReadyAsync();
        rig.Kill();
        Check((await rig.NoteAsync<Note.NotBegun>()).Word == HelperRecovery.Spent && rig.Health == AccountHealth.GaveUp);
        await rig.ReadyAsync();
        rig.Clock.Advance(TimeSpan.FromMinutes(3));
        rig.Kill();
        Check((await rig.NoteAsync<Note.Waiting>(4)).Attempt == 1 && rig.Health == AccountHealth.Reconnecting);
        Console.WriteLine("PASS Messenger's recovery: one attempt per stop, 3 s steps, never-ready helpers too, gave up once that attempt fails, spent after three until 2 ready minutes");
    }

    // Held, paced 15 s to 5 minutes without limit, numbered by the run, until it connects. One recovery at a time: a
    // second asked for meanwhile is declined. A failure only the browser renewal can answer ends the run, the renewal
    // running while the recovery still owns the account.
    private static async Task GoogleVoiceAsync()
    {
        await using var rig = new Rig(HelperRecoveryPolicy.GoogleVoice);
        var failures = 0;
        rig.Recorded.Resume = attempt => ++failures < 6 ? Task.FromResult<HelperResumed>(new HelperResumed.Failed("network")) : rig.ConnectAsync(attempt);
        var stopped = await rig.ReadyAsync();
        rig.Kill();
        await rig.NoteAsync<Note.Began>();
        Check(rig.Slot.IsCurrent(stopped) && rig.Slot.State == HelperState.Down && !rig.Slot.Running, "held");
        Check(!rig.Slot.Recovery.Begin("realtime_final") && rig.Recorded.Of<Note.NotBegun>().Single().Word == HelperSlot.Reconnecting);
        // The run that owns the account still expects the reconnect, though a second was declined.
        Check(rig.Health == AccountHealth.Reconnecting, "held, with its recovery coming");
        int[] pauses = [15, 30, 60, 120, 300, 300];
        for (var attempt = 1; attempt <= pauses.Length; attempt++)
        {
            var waiting = await rig.NoteAsync<Note.Waiting>(attempt);
            Check(waiting.Attempt == attempt && waiting.Pause == TimeSpan.FromSeconds(pauses[attempt - 1]) && waiting.Run.Reason == HelperRecovery.StopReason);
            Check(rig.Slot.Recovery.IsOwned);
            rig.Clock.Advance(waiting.Pause);
        }
        Check((await rig.NoteAsync<Note.Recovered>()).Attempt == 6);
        await Until(() => !rig.Slot.Recovery.IsRunning);
        Check(!rig.Slot.Recovery.IsOwned && rig.Slot.IsReady);

        // Begun by the service (its realtime channel gave up), and ended by a refusal the renewal takes over.
        var owned = false;
        rig.Recorded.Resume = _ => Task.FromResult<HelperResumed>(new HelperResumed.Failed("auth_required", Final: true,
            Then: () => { owned = rig.Slot.Recovery.IsOwned; return Task.CompletedTask; }));
        rig.Slot.MarkDown();
        Check(rig.Slot.Recovery.Begin("realtime_final"));
        var next = await rig.NoteAsync<Note.Waiting>(7);
        Check(next is { Attempt: 1, Run.Reason: "realtime_final" });
        rig.Clock.Advance(next.Pause);
        Check((await rig.NoteAsync<Note.GaveUp>()).Code == "auth_required");
        await Until(() => !rig.Slot.Recovery.IsRunning);
        Check(owned && !rig.Slot.Recovery.IsOwned);
        Console.WriteLine("PASS Google Voice's recovery: held, 15 s to 5 min without limit until connected, one at a time, a refusal handed to the renewal it still owns");
    }

    // A Voice account whose browser renewal failed waits on a sign-in, yet a later renewal its still-running helper asks
    // for (Google refused a read again) says reconnecting while it runs, and the sign-in again once it fails.
    private static async Task VoiceRenewalAsync()
    {
        const string number = "+15550194";
        await using var rig = new VoiceAccountsRig(sid => Task.FromResult(sid));
        await rig.SaveAsync(number, rig.Profile(), madeAt: DateTimeOffset.UtcNow);
        Check((await rig.Accounts.RestoreAsync()).Count == 0);
        var account = rig.Accounts.Accounts.Single();
        var helper = rig.Helpers.Started[^1];
        var signIn = AccountHealth.WaitsOnSignIn(AccountHealthReasons.SignedOut);
        rig.Browser.Refresh = () => new(null, "unavailable");
        helper.Emit("auth", null);
        await Until(() => account.NeedsSignIn && account.Health == signIn, "the first renewal failed");
        using var held = new ManualResetEventSlim();
        rig.Browser.Refresh = () => { held.Wait(Waits.Patience); return new(null, "unavailable"); };
        helper.Emit("auth", null);
        await Until(() => rig.Browser.Refreshes == 2, "the second renewal");
        Check(account.Health == AccountHealth.Reconnecting, "while the second renewal runs: " + account.Health);
        held.Set();
        await Until(() => !account.Helper.Recovery.IsOwned && account.Health == signIn, "the second renewal failed");
        Console.WriteLine("PASS A Voice account waiting on a sign-in says reconnecting while a later browser renewal runs, and waits on the sign-in again once it fails");
    }

    // Held and said, and nothing more: the next read connects it, paced by that connect.
    private static async Task GoogleMessagesAsync()
    {
        await using var rig = new Rig(HelperRecoveryPolicy.GoogleMessages);
        var stopped = await rig.ReadyAsync();
        var went = new List<HelperConnection?>();
        rig.Slot.Changed += helper => { lock (went) went.Add(helper); };
        rig.Kill();
        Check((await rig.NoteAsync<Note.NotBegun>()).Word == HelperRecovery.NextRead);
        Check(rig.Slot.IsCurrent(stopped) && rig.Slot.State == HelperState.Down && !rig.Slot.Recovery.IsRunning && rig.Clock.Pending == 0);
        Check(rig.Recorded.Notes.Count == 2 && rig.Recorded.Notes[0] is Note.Stopped { Declined: HelperRecovery.NextRead });
        // Held, it is still the current one, and its stop is a change all the same: what it reported (who was typing)
        // goes with it.
        lock (went) Check(went.SequenceEqual([stopped]), "the held helper's stop raised no change");
        Console.WriteLine("PASS Google Messages' stopped helper is held for the next read to replace, with no recovery of its own, and its stop is a change of the slot's");
    }

    // A recovery never replaces a helper put in place after the one it recovers: one a start put in place during the
    // pause, or one put in place while the stop was being taken, which the stop must not take for the one that stopped.
    // The replacement stays current and open, and nothing is resumed.
    private static async Task StandsAsideAsync()
    {
        await using (var rig = new Rig(HelperRecoveryPolicy.Messenger))
        {
            await rig.ReadyAsync();
            rig.Kill();
            var waiting = await rig.NoteAsync<Note.Waiting>();
            var replacement = await rig.ReadyAsync();
            rig.Clock.Advance(waiting.Pause);
            Check((await rig.NoteAsync<Note.StoodAside>()).Attempt == 1 && rig.Resumes == 0 && rig.Slot.IsCurrent(replacement));
        }
        await using (var rig = new Rig(HelperRecoveryPolicy.Messenger))
        {
            await rig.StartAsync();
            HelperConnection? replacement = null;
            rig.Recorded.OnNote = note =>
            {
                if (note is not Note.Stopped || replacement is not null) return;
                replacement = rig.Helpers.StartAsync("messenger-helper", null, null, None).Result;
                rig.Slot.Adopt(replacement, default);
            };
            rig.Kill();
            var waiting = await rig.NoteAsync<Note.Waiting>();
            rig.Clock.Advance(waiting.Pause);
            await rig.NoteAsync<Note.StoodAside>();
            Check(rig.Resumes == 0 && rig.Slot.IsCurrent(replacement!) && rig.Helpers.Started[^1].HasExited == false);
        }
        Console.WriteLine("PASS A recovery stands aside for a helper put in place after the one it recovers, and never closes it");
    }

    // Only the newest run ends the expected reconnect. A restore that stands aside after a stop's recovery began, or a
    // recovery that stands aside for a newer stop's, leaves the account reconnecting until the newer one ends.
    private static async Task NewestRunEndsAsync()
    {
        await using (var rig = new Rig(HelperRecoveryPolicy.Messenger))
        {
            rig.Recorded.Resume = async attempt =>
            {
                if (attempt.Run.Kind != HelperResumeKind.Restore) return await rig.ConnectAsync(attempt);
                // A person's connect lands under the restore and its helper stops at once: the stop's recovery begins.
                await rig.ReadyAsync();
                rig.Kill();
                await rig.NoteAsync<Note.Waiting>();
                return HelperResumed.StoodAside;
            };
            Check((await rig.Slot.Recovery.RestoreAsync(() => false)).End == HelperRestoredEnd.InPlace);
            Check(rig.Slot.Recovery.IsRunning && rig.Health == AccountHealth.Reconnecting && rig.Recorded.Of<Note.Abandoned>().Length == 0, "the restore ended the stop's");
            rig.Clock.Advance(TimeSpan.FromSeconds(3));
            await Until(() => !rig.Slot.Recovery.IsRunning);
            Check(rig.Slot.IsReady && rig.Health == AccountHealth.Connected && rig.Recorded.Of<Note.Abandoned>().Length == 0, "recovered");
        }
        await using (var rig = new Rig(HelperRecoveryPolicy.Instagram))
        {
            rig.Recorded.Resume = rig.ConnectAsync;
            await rig.ReadyAsync();
            rig.Kill();
            var older = await rig.NoteAsync<Note.Waiting>();
            await rig.ReadyAsync();
            rig.Kill();
            var newer = await rig.NoteAsync<Note.Waiting>(2);
            Check(older.Pause < newer.Pause);
            rig.Clock.Advance(older.Pause);
            await rig.NoteAsync<Note.StoodAside>();
            Check(rig.Health == AccountHealth.Reconnecting && rig.Recorded.Of<Note.Abandoned>().Length == 0, "the older run ended the newer's");
            rig.Clock.Advance(newer.Pause);
            await Until(() => !rig.Slot.Recovery.IsRunning);
            Check(rig.Slot.IsReady && rig.Recorded.Of<Note.Abandoned>().Length == 0, "recovered");
        }
        Console.WriteLine("PASS Only the newest run ends the expected reconnect: a restore or recovery that stands aside leaves a newer stop's recovery expected");
    }

    // Closed for good while a recovery pauses: it ends at once, gone, with nothing resumed and its ownership let go.
    private static async Task ClosedDuringPauseAsync()
    {
        await using var rig = new Rig(HelperRecoveryPolicy.GoogleVoice);
        await rig.ReadyAsync();
        rig.Kill();
        await rig.NoteAsync<Note.Waiting>();
        Check(rig.Slot.CloseForGood());
        await rig.NoteAsync<Note.Gone>();
        await Until(() => !rig.Slot.Recovery.IsRunning);
        Check(rig.Resumes == 0 && !rig.Slot.Recovery.IsOwned && !rig.Slot.Recovery.Begin("realtime_final"));
        Console.WriteLine("PASS A recovery pausing when its slot closes for good ends at once, resuming nothing");
    }

    // A restart somebody asked for spends the same budget: refused with nothing taken when it is spent, given back whole
    // first when the current helper has been ready two minutes, and a refund hands back only the attempt it took, not
    // one counted after the budget started over.
    private static async Task RestartBudgetAsync()
    {
        await using var rig = new Rig(HelperRecoveryPolicy.Instagram);
        var recovery = rig.Slot.Recovery;
        await rig.ReadyAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        for (var used = 1; used <= 3; used++) Check(recovery.BudgetRefusal() is null && recovery.TakeForRestart(out _) is null && recovery.Used == used);
        Check(recovery.BudgetRefusal() == HelperRecovery.Spent && recovery.TakeForRestart(out _) == HelperRecovery.Spent && recovery.Used == 3);
        rig.Clock.Advance(TimeSpan.FromMinutes(2));
        Check(recovery.BudgetRefusal() is null);
        Check(recovery.TakeForRestart(out var taken) is null && recovery.Used == 1);
        recovery.Refund(taken);
        Check(recovery.Used == 0);

        // The restart takes an attempt, the helper (ready more than two minutes) stops, which starts the budget over, and
        // its recovery takes attempt one; the restart's refund then hands back nothing.
        rig.Recorded.Resume = rig.ConnectAsync;
        Check(recovery.TakeForRestart(out var restarts) is null && recovery.Used == 1);
        rig.Kill();
        await rig.NoteAsync<Note.Waiting>();
        recovery.Refund(restarts);
        Check(recovery.Used == 1);
        Check(MessageLink.App.Services.HelperRestarts.Describe(new MessageLink.Core.Services.HelperRestartResult("refused", HelperRecovery.Spent, 0), HelperRefusals.Of("instagram:"))
            .Contains("protect the account", StringComparison.Ordinal));
        Console.WriteLine("PASS A restart spends the recovery budget, gets it back after 2 ready minutes, and refunds only its own attempt");
    }

    // A restart, a recovery and the launch's restore are runs of one resume, each attempt naming its run's kind. The
    // restart holds the start lock throughout, seals the current helper and names it, and its resume connects under that
    // lock; the recovery takes the stop after its pause and its resume takes the lock itself; the restore stands aside
    // for the helper in place.
    private static async Task ResumeKindsAsync()
    {
        await using var rig = new Rig(HelperRecoveryPolicy.Messenger);
        var attempts = new List<HelperRecoveryAttempt>();
        rig.Recorded.Resume = async attempt =>
        {
            lock (attempts) attempts.Add(attempt);
            Check(rig.Slot.Entered == attempt.HoldsStart, "the start lock as the attempt says");
            // As a service's resume connects (HelperSlot.ConnectAsync).
            var connect = await rig.Slot.ConnectAsync(automatic: true, attempt, async () => { await rig.ReadyAsync(); return true; }, None);
            return connect.Entry == HelperEntry.Entered ? new HelperResumed.Connected("1") : HelperResumed.StoodAside;
        };
        var before = await rig.ReadyAsync();
        Check(await rig.Slot.RestartAsync(force: false) is null);
        Check(attempts is [{ Run.Kind: HelperResumeKind.Restart, HoldsStart: true } restart] && ReferenceEquals(restart.Sealed, before), "the restart's attempt");
        Check(!rig.Slot.Entered && rig.Slot.IsReady && !rig.Slot.IsCurrent(before), "the restart's replacement");

        rig.Kill();
        rig.Clock.Advance((await rig.NoteAsync<Note.Waiting>()).Pause);
        await Until(() => !rig.Slot.Recovery.IsRunning);
        Check(attempts is [_, { Run.Kind: HelperResumeKind.Recovery, HoldsStart: false, Sealed: null }] && rig.Slot.IsReady, "the recovery's attempt");

        Check((await rig.Slot.Recovery.RestoreAsync(() => false)).End == HelperRestoredEnd.InPlace && attempts is [_, _, { Run.Kind: HelperResumeKind.Restore }], "the restore's attempt");
        Check(rig.Recorded.Of<Note.Began>().Select(began => began.Run.Kind).SequenceEqual([HelperResumeKind.Restart, HelperResumeKind.Recovery])
            && rig.Recorded.Of<Note.Recovered>().Select(recovered => recovered.Run.Kind).SequenceEqual([HelperResumeKind.Restart, HelperResumeKind.Recovery])
            && rig.Recorded.Of<Note.StoodAside>().Single().Kind == HelperResumeKind.Restore, "the notes' kinds");
        Console.WriteLine("PASS A restart, a recovery and the launch's restore run through the same resume: the restart seals and holds the start lock, the recovery takes it, the restore stands aside");
    }

    // One slot over stand-in helpers, a clock the check moves, and the service's side recorded.
    // Why a restart may not run, in this order: nothing saved, the slot closing, the service's own sign-in, the account
    // needing the person (the refusal code itself where the service has the account's own sentence for it, otherwise
    // needs_sign_in), a start under way (the start lock, or the service's own word for one), a recovery on its way,
    // another replacement owning a one-at-a-time account's recovery, then the budget spent. The restart asking about
    // itself holds the start lock and the account's recovery, which then refuse nothing, and needs its helper installed.
    private static async Task RefusalOrderAsync()
    {
        await using (var rig = new Rig(HelperRecoveryPolicy.Messenger))
        {
            var recovery = rig.Slot.Recovery;
            var facts = new HelperAccountFacts(Saved: true);
            rig.Recorded.FactsOf = () => facts;
            Check(rig.Slot.RestartRefusal() is null && recovery.RestartRefusal(self: true) is null, "nothing refuses");
            // A recovery expected while nothing is ready.
            var expected = recovery.Expect();
            Check(rig.Slot.RestartRefusal() == HelperSlot.Reconnecting && recovery.RestartRefusal(self: true) == HelperSlot.Reconnecting, "a recovery on its way");
            Check(rig.Slot.TryEnter());
            Check(rig.Slot.RestartRefusal() == HelperSlot.Busy, "the start lock");
            // A service that says itself whether a start is under way is answered by its word, not the lock's.
            facts = facts with { Starting = false };
            Check(rig.Slot.RestartRefusal() == HelperSlot.Reconnecting, "a start the service says is not under way");
            rig.Slot.Leave();
            facts = facts with { Starting = true };
            Check(rig.Slot.RestartRefusal() == HelperSlot.Busy && recovery.RestartRefusal(self: true) == HelperSlot.Reconnecting, "the service's own start");
            facts = facts with { Refused = Rig.SignInRefused };
            Check(rig.Slot.RestartRefusal() == HelperSlot.NeedsSignIn && recovery.RestartRefusal(self: true) == HelperSlot.NeedsSignIn, "a refused sign-in");
            facts = facts with { Refused = Rig.AccountCheck };
            Check(rig.Slot.RestartRefusal() == Rig.AccountCheck, "a refusal with the account's own sentence");
            // A code the service reads as worth another try refuses nothing.
            facts = facts with { Refused = "network" };
            Check(rig.Slot.RestartRefusal() == HelperSlot.Busy, "a refusal another try may pass");
            facts = facts with { Refused = Rig.SignInRefused, SigningIn = true };
            Check(rig.Slot.RestartRefusal() == HelperSlot.SigningIn, "the sign-in step");
            rig.Slot.BeginClosing();
            Check(rig.Slot.RestartRefusal() == HelperSlot.Closing, "closing");
            facts = facts with { Saved = false };
            Check(rig.Slot.RestartRefusal() == HelperSlot.NotSignedIn && recovery.RestartRefusal(self: true) == HelperSlot.NotSignedIn, "nothing saved");
            Check(rig.Slot.Reopen());
            recovery.Unexpect(expected);
            // The restart would close a helper that runs and start none.
            facts = new(Saved: true);
            rig.Helpers.IsInstalled = false;
            Check(rig.Slot.RestartRefusal() is null && recovery.RestartRefusal(self: true) == MessageLink.App.Services.HelperStartFailure.Missing, "the helper not installed");
        }
        // A refusal heard while its helper is still ready refuses a restart all the same.
        await using (var rig = new Rig(HelperRecoveryPolicy.Messenger))
        {
            await rig.ReadyAsync();
            rig.Recorded.FactsOf = () => new(Saved: true) { Refused = Rig.SignInRefused };
            Check(rig.Slot.RestartRefusal() == HelperSlot.NeedsSignIn && rig.Slot.Availability.IsConnected, "refused while ready");
        }
        // A service whose next read reconnects it allows a restart while a reconnect is expected.
        await using (var rig = new Rig(HelperRecoveryPolicy.GoogleMessages))
        {
            rig.Slot.Recovery.Expect();
            Check(rig.Slot.RestartRefusal() is null, "next read");
        }
        await using (var rig = new Rig(HelperRecoveryPolicy.GoogleVoice))
        {
            Check(rig.Slot.Recovery.TryOwn());
            Check(rig.Slot.RestartRefusal() == HelperSlot.Reconnecting && rig.Slot.Recovery.RestartRefusal(self: true) is null, "another replacement owns the account");
            rig.Recorded.FactsOf = () => new(Saved: true) { Refused = Rig.SignInRefused };
            Check(rig.Slot.RestartRefusal() == HelperSlot.NeedsSignIn, "the person before the owner");
            rig.Slot.Recovery.Disown();
        }
        await using (var rig = new Rig(HelperRecoveryPolicy.Instagram))
        {
            for (var used = 0; used < 3; used++) Check(rig.Slot.RestartRefusal() is null && rig.Slot.Recovery.TakeForRestart(out _) is null);
            Check(rig.Slot.RestartRefusal() == HelperRecovery.Spent && rig.Slot.Recovery.RestartRefusal(self: true) == HelperRecovery.Spent, "the budget");
            rig.Recorded.FactsOf = () => new(Saved: true) { Refused = Rig.AccountCheck };
            Check(rig.Slot.RestartRefusal() == Rig.AccountCheck, "the person before the budget");
        }
        Console.WriteLine("PASS A restart is refused as not signed in, closing, the service's sign-in, the account needing the person, busy, reconnecting, owned elsewhere and the budget spent, in that order; the restart's own holds refuse it nothing, and a missing helper does");
    }

    // A restart in the order the slot runs it, with a scripted service: refused as anyone is asked, then under the start
    // lock asked again, the session probed for the current helper, asked once more, and once again just before an attempt
    // is taken as the helper is sealed, the service's resume in its place, and the end heard once the lock is let go.
    private static async Task RestartOrderAsync()
    {
        await using var rig = new Rig(HelperRecoveryPolicy.Instagram);
        var before = await rig.ReadyAsync();
        var steps = new List<string>();
        void Step(string step) { lock (steps) steps.Add(step); }
        string Held() => rig.Slot.Entered ? "held" : "free";
        string Which(HelperConnection? helper) => ReferenceEquals(helper, before) ? "before" : helper is null ? "none" : "other";
        rig.Recorded.FactsOf = () => { Step("refusal " + Held()); return new(Saved: true); };
        rig.Recorded.Probe = current =>
        {
            Step($"probe {Held()} for={Which(current)} used={rig.Slot.Recovery.Used} {rig.Slot.State}");
            return Task.FromResult<string?>(null);
        };
        rig.Recorded.OnNote = note => Step(note switch
        {
            Note.Began => $"began {Held()} used={rig.Slot.Recovery.Used} {rig.Slot.State}",
            Note.Restarted restarted => $"restarted {Held()} code={restarted.Code}",
            _ => note.GetType().Name,
        });
        rig.Recorded.Resume = attempt =>
        {
            Step($"resume holds={attempt.HoldsStart} sealed={Which(attempt.Sealed)}");
            return rig.ConnectAsync(attempt);
        };
        Check(await rig.Slot.RestartAsync(force: false) is null);
        string[] expected = ["refusal free", "refusal held", "probe held for=before used=0 Ready", "refusal held", "refusal held", "began held used=1 Restarting",
            "resume holds=True sealed=before", "Recovered", "restarted free code="];
        lock (steps) Check(steps.SequenceEqual(expected), string.Join(" | ", steps));
        Check(rig.Slot.IsReady && !rig.Slot.IsCurrent(before) && !rig.Slot.Entered && rig.Slot.Recovery.Used == 1, "the restart's end");
        Console.WriteLine("PASS A restart is refused, asked again under its start lock, probes the session for the current helper, is asked once more and again as it takes its attempt and seals, resumes, and ends once it lets go");
    }

    // A resume that failed with the sealed helper still current: a service that holds a stopped helper keeps it, down,
    // for its next connect; any other has it let go and closed, and hears so, rather than left refusing every call.
    private static async Task RestartLetsGoAsync()
    {
        foreach (var policy in new[] { HelperRecoveryPolicy.Messenger, HelperRecoveryPolicy.GoogleMessages })
        {
            await using var rig = new Rig(policy);
            var before = await rig.ReadyAsync();
            rig.Recorded.Resume = _ => Task.FromResult<HelperResumed>(new HelperResumed.Failed("synthetic"));
            Check(await rig.Slot.RestartAsync(force: false) == "synthetic");
            var letGo = rig.Recorded.Of<Note.LetGo>();
            if (policy.HoldsStopped) Check(letGo.Length == 0 && rig.Slot.IsCurrent(before) && rig.Slot.State == HelperState.Down && !rig.Helpers.Started[0].HasExited, "kept");
            else
            {
                Check(letGo is [{ } gone] && ReferenceEquals(gone.Helper, before) && rig.Slot.Current is null && rig.Slot.State == HelperState.Down, "let go");
                await Until(() => rig.Helpers.Started[0].HasExited);
                // Nothing will reconnect it now: it says so.
                Check(rig.Health == AccountHealth.GaveUp && rig.Recorded.Of<Note.Abandoned>().Length == 1, "gave up once let go");
            }
            Check(rig.Recorded.Of<Note.Restarted>() is [{ Code: "synthetic" }], "the end heard");
        }
        Console.WriteLine("PASS A restart that failed keeps its sealed helper for a service that holds a stopped one, and otherwise lets it go and closes it");
    }

    // Whatever comes in while the service probes the session, under the restart's start lock. A helper a start put in
    // place, or the current helper stopping by itself, makes the restart answer busy with nothing sealed, closed or
    // spent, and the stop's recovery resumes once on the attempt it took itself, from an unspent budget and from one with
    // a single attempt left. A refusal that comes meanwhile is asked again. A service's own restart of one helper stands
    // aside once another is current.
    private static async Task RestartBesideAStartOrStopAsync()
    {
        await using (var rig = new Rig(HelperRecoveryPolicy.Instagram))
        {
            await rig.ReadyAsync();
            HelperConnection? meanwhile = null;
            rig.Recorded.Probe = async _ => { meanwhile = await rig.ReadyAsync(); return null; };
            Check(await rig.Slot.RestartAsync(force: false) == HelperSlot.Busy);
            Check(rig.Slot.IsCurrent(meanwhile!) && rig.Slot.IsReady && rig.Slot.Recovery.Used == 0 && rig.Resumes == 0, "a start's helper");
            Check(!rig.Helpers.Started[0].HasExited && !rig.Helpers.Started[1].HasExited && rig.Recorded.Of<Note.Began>().Length == 0, "nothing closed or sealed");
        }
        // A start that asks for the lock while the restart holds it waits for the restart to end, failed here, and its
        // helper is then put in place and left alone.
        await using (var rig = new Rig(HelperRecoveryPolicy.Instagram))
        {
            await rig.ReadyAsync();
            Task<HelperConnect<HelperConnection>>? start = null;
            rig.Recorded.Probe = _ =>
            {
                start = rig.Slot.ConnectAsync(automatic: false, null, rig.ReadyAsync, None);
                return Task.FromResult<string?>(null);
            };
            rig.Recorded.Resume = _ => Task.FromResult<HelperResumed>(new HelperResumed.Failed("synthetic"));
            Check(await rig.Slot.RestartAsync(force: false) == "synthetic");
            var started = (await start!).Value!;
            Check(rig.Slot.IsCurrent(started) && rig.Slot.IsReady && rig.Helpers.Started.Count == 2 && !rig.Helpers.Started[1].HasExited, "the waiting start's helper");
        }
        foreach (var spentBefore in new[] { 0, 2 })
        {
            await using var rig = new Rig(HelperRecoveryPolicy.Instagram);
            for (var i = 0; i < spentBefore; i++) Check(rig.Slot.Recovery.TakeForRestart(out _) is null);
            await rig.ReadyAsync();
            rig.Recorded.Resume = rig.ConnectAsync;
            Note.Waiting? waiting = null;
            rig.Recorded.Probe = async _ =>
            {
                rig.Kill();
                waiting = await rig.NoteAsync<Note.Waiting>();
                return null;
            };
            Check(await rig.Slot.RestartAsync(force: false) == HelperSlot.Busy && rig.Slot.Recovery.IsRunning && rig.Slot.Recovery.Used == spentBefore + 1, "the stop's recovery");
            rig.Clock.Advance(waiting!.Pause);
            await Until(() => !rig.Slot.Recovery.IsRunning);
            Check(rig.Resumes == 1 && rig.Slot.IsReady && rig.Slot.Recovery.Used == spentBefore + 1 && rig.Recorded.Of<Note.Began>() is [{ Run.Kind: HelperResumeKind.Recovery }], "recovered once");
        }
        await using (var rig = new Rig(HelperRecoveryPolicy.Instagram))
        {
            var before = await rig.ReadyAsync();
            var signing = false;
            rig.Recorded.FactsOf = () => new(Saved: true) { SigningIn = signing };
            rig.Recorded.Probe = _ => { signing = true; return Task.FromResult<string?>(null); };
            Check(await rig.Slot.RestartAsync(force: false) == "signing_in" && rig.Slot.IsCurrent(before) && rig.Slot.IsReady && rig.Slot.Recovery.Used == 0, "a sign-in meanwhile");
            // What the probe answers ends it the same way.
            rig.Recorded.FactsOf = () => new(Saved: true);
            rig.Recorded.Probe = _ => Task.FromResult<string?>("saved_session_unreadable");
            Check(await rig.Slot.RestartAsync(force: false) == "saved_session_unreadable" && rig.Slot.IsCurrent(before) && rig.Slot.IsReady && rig.Slot.Recovery.Used == 0, "the probe's answer");
            // A refusal of the account (a checkpoint) that lands after the last ask before the seal: asked once more
            // where the attempt is taken, it still spends and seals nothing.
            var asks = 0;
            rig.Recorded.FactsOf = () => new(Saved: true) { Refused = ++asks > 3 ? Rig.AccountCheck : null };
            rig.Recorded.Probe = _ => Task.FromResult<string?>(null);
            Check(await rig.Slot.RestartAsync(force: false) == Rig.AccountCheck && rig.Slot.IsCurrent(before) && rig.Slot.IsReady && rig.Slot.Recovery.Used == 0
                && rig.Recorded.Of<Note.Began>().Length == 0, "a refusal at the seal");
        }
        await using (var rig = new Rig(HelperRecoveryPolicy.Messenger))
        {
            var named = await rig.ReadyAsync();
            var other = await rig.ReadyAsync();
            Check(await rig.Slot.Recovery.RestartAsync("history_stalled", force: false, of: named) == HelperSlot.Superseded && rig.Slot.IsCurrent(other), "named another");
            rig.Recorded.Probe = async _ => { await rig.ReadyAsync(); return null; };
            Check(await rig.Slot.Recovery.RestartAsync("history_stalled", force: false, of: other) == HelperSlot.Superseded && rig.Resumes == 0, "replaced while probed");
        }
        Console.WriteLine("PASS A restart seals and spends nothing when a start's helper, a stop, a refusal or the probe's answer comes while it probes the session; the stop is recovered once, and a restart of one helper stands aside for another");
    }

    private sealed class Rig : IAsyncDisposable
    {
        private int resumes;

        public Rig(HelperRecoveryPolicy policy)
        {
            Helpers = new((method, _, _) => Task.FromResult<object?>(method == "hello" ? new { protocol = 4 } : new { }));
            Slot = Helpers.Slot("messenger", "messenger-helper", 4, () => new InvalidOperationException("unsupported_protocol"));
            Slot.Recovery.Clock = Clock;
            Slot.Refusals = new("Test", policy, code => code switch
            {
                SignInRefused => HelperVerdict.SignIn(AccountHealthReasons.SignedOut),
                AccountCheck => HelperVerdict.SignIn(AccountHealthReasons.AccountCheck, "Confirm it's you in the service's own app."),
                _ => HelperVerdict.Retry,
            });
            Recorded.Counted = () => Interlocked.Increment(ref resumes);
            Slot.Recovery.Serve(policy, Recorded);
        }

        // Codes this rig's service reads as waiting on the person: a refused sign-in, and an account check with a
        // sentence of its own.
        public const string SignInRefused = "sign_in_refused";
        public const string AccountCheck = "account_held";

        public FakeHelper Helpers { get; }
        public HelperSlot Slot { get; }
        public ManualClock Clock { get; } = new();
        public Recorded Recorded { get; } = new();
        public int Resumes => Volatile.Read(ref resumes);
        /// <summary>The account's health as a service with a saved session reads it from its slot.</summary>
        public AccountHealth Health => Slot.Availability.Health;

        // Every helper this rig started, closed when it is put down: an unclosed one stays in HelperConnection's live
        // count for the rest of the process, where a later suite expects none.
        private readonly List<HelperConnection> started = [];

        public async Task<HelperConnection> StartAsync()
        {
            var helper = await Slot.StandInAsync("messenger:", default, None);
            lock (started) started.Add(helper);
            return helper;
        }

        public async Task<HelperConnection> ReadyAsync()
        {
            var started = await StartAsync();
            Check(Slot.MarkReady(started));
            return started;
        }

        // A resume that connects, as a service's does: a new helper put in place and ready.
        public async Task<HelperResumed> ConnectAsync(HelperRecoveryAttempt attempt)
        {
            if (attempt.Superseded) return HelperResumed.StoodAside;
            await ReadyAsync();
            return new HelperResumed.Connected("0");
        }

        // The newest helper's process ends, as a crash ends it.
        public void Kill() => Helpers.Started[^1].Kill();

        /// <summary>The <paramref name="nth"/> note of its kind, once heard.</summary>
        public async Task<T> NoteAsync<T>(int nth = 1) where T : Note
        {
            await Until(() => Recorded.Of<T>().Length >= nth, typeof(T).Name);
            // A pause is told before its timer is set, on the thread that took the stop: the clock moves only once the
            // timer is there to move.
            if (typeof(T) == typeof(Note.Waiting)) await Until(() => Clock.Pending > 0, "the pause's timer");
            return Recorded.Of<T>()[nth - 1];
        }

        public async ValueTask DisposeAsync()
        {
            Slot.CloseForGood();
            foreach (var process in Helpers.Started) process.Kill();
            await Until(() => !Slot.Recovery.IsRunning);
            HelperConnection[] all;
            lock (started) all = [.. started];
            foreach (var helper in all) await helper.DisposeAsync();
        }
    }

    // The service's side of recovery as a check plays it: every note in order, a resume the check scripts, and a refusal
    // only the user could answer.
    internal sealed class Recorded : IHelperRecoverable
    {
        private readonly List<Note> notes = [];
        public Func<HelperRecoveryAttempt, Task<HelperResumed>> Resume { get; set; } = _ => Task.FromResult(HelperResumed.Gone);
        public Func<HelperAccountFacts> FactsOf { get; set; } = () => new(Saved: true);
        public Func<HelperConnection?, Task<string?>> Probe { get; set; } = _ => Task.FromResult<string?>(null);
        public Action<Note>? OnNote { get; set; }
        public Action? Counted { get; set; }
        public IReadOnlyList<Note> Notes { get { lock (notes) return [.. notes]; } }
        public T[] Of<T>() => [.. Notes.OfType<T>()];

        public HelperAccountFacts Facts() => FactsOf();
        public Task<string?> ProbeSessionAsync(HelperConnection? current) => Probe(current);

        public Task<HelperResumed> ResumeAsync(HelperRecoveryAttempt attempt)
        {
            Counted?.Invoke();
            return Resume(attempt);
        }

        public void Heard(Note note)
        {
            lock (notes) notes.Add(note);
            OnNote?.Invoke(note);
        }
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Helper recovery regression at line {line}{(what is null ? "" : $": {what}")}");
    }
}
