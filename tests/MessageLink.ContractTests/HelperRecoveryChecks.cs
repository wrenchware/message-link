using System.Text.Json;
using MessageLink.App.Services.Helpers;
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
        await GoogleMessagesAsync();
        await StandsAsideAsync();
        await ClosedDuringPauseAsync();
        await RestartBudgetAsync();
        await ResumeKindsAsync();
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
            Check(waiting.Attempt == attempt && waiting.Pause == TimeSpan.FromSeconds(pause) && rig.Resumes == attempt - 1 && rig.Slot.Recovery.IsRunning);
            // Not a moment early.
            rig.Clock.Advance(waiting.Pause - TimeSpan.FromMilliseconds(1));
            Check(rig.Resumes == attempt - 1 && rig.Clock.Pending == 1, $"attempt {attempt} early");
            rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
            await Until(() => rig.Resumes == attempt);
        }
        var gaveUp = await rig.NoteAsync<Note.GaveUp>();
        Check(gaveUp is { Attempts: 3, Code: "network" } && rig.Slot.Recovery.Exhausted);
        await Until(() => !rig.Slot.Recovery.IsRunning);
        Check(rig.Clock.Pending == 0);

        // Connected again by hand, and stopped a minute later: nothing is left.
        await rig.ReadyAsync();
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Kill();
        Check((await rig.NoteAsync<Note.NotBegun>()).Word == HelperRecovery.Spent && (await rig.NoteAsync<Note.Stopped>(2)).Declined == HelperRecovery.Spent);

        // Two ready minutes give it back whole; the recovery connects on its first attempt.
        rig.Recorded.Resume = rig.ConnectAsync;
        await rig.ReadyAsync();
        rig.Clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        rig.Kill();
        Check((await rig.NoteAsync<Note.Waiting>(4)) is { Attempt: 1 } && !rig.Slot.Recovery.Exhausted);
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
        rig.Recorded.Refusal = "checkpoint_required";
        rig.Kill();
        Check((await rig.NoteAsync<Note.Stopped>(5)).Declined == HelperRecovery.Refused && rig.Slot.Recovery.Used == 1);
        Console.WriteLine("PASS Instagram's recovery: 3, 6 and 9 s apart until connected, gave up with its last code, declined when spent, never-ready or refused, back after 2 ready minutes unless refused");
    }

    // One attempt for each stop, a helper that never became ready included; one that fails waits for the next stop and
    // says no more. The fourth stop finds the budget spent, which only two ready minutes give back.
    private static async Task MessengerAsync()
    {
        await using var rig = new Rig(HelperRecoveryPolicy.Messenger);
        rig.Recorded.Resume = _ => Task.FromResult<HelperResumed>(new HelperResumed.Failed("session_expired"));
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
            rig.Clock.Advance(waiting.Pause);
            Check((await rig.NoteAsync<Note.Failed>(attempt)).Code == "session_expired");
            await Until(() => !rig.Slot.Recovery.IsRunning);
            Check(rig.Clock.Pending == 0 && rig.Recorded.Of<Note.GaveUp>().Length == 0, $"attempt {attempt} went on");
        }
        await rig.ReadyAsync();
        rig.Kill();
        Check((await rig.NoteAsync<Note.NotBegun>()).Word == HelperRecovery.Spent && rig.Slot.Recovery.Exhausted);
        await rig.ReadyAsync();
        rig.Clock.Advance(TimeSpan.FromMinutes(3));
        rig.Kill();
        Check((await rig.NoteAsync<Note.Waiting>(4)).Attempt == 1 && !rig.Slot.Recovery.Exhausted);
        Console.WriteLine("PASS Messenger's recovery: one attempt per stop, 3 s steps, never-ready helpers too, spent after three until 2 ready minutes");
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
        Check(rig.Slot.IsCurrent(stopped) && rig.Slot.State == HelperState.Down, "held");
        Check(!rig.Slot.Recovery.Begin("realtime_final") && rig.Recorded.Of<Note.NotBegun>().Single().Word == HelperSlot.Reconnecting);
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

    // Held and said, and nothing more: the next read connects it, paced by that connect.
    private static async Task GoogleMessagesAsync()
    {
        await using var rig = new Rig(HelperRecoveryPolicy.GoogleMessages);
        var stopped = await rig.ReadyAsync();
        rig.Kill();
        Check((await rig.NoteAsync<Note.NotBegun>()).Word == HelperRecovery.NextRead);
        Check(rig.Slot.IsCurrent(stopped) && rig.Slot.State == HelperState.Down && !rig.Slot.Recovery.IsRunning && rig.Clock.Pending == 0);
        Check(rig.Recorded.Notes.Count == 2 && rig.Recorded.Notes[0] is Note.Stopped { Declined: HelperRecovery.NextRead });
        Console.WriteLine("PASS Google Messages' stopped helper is held for the next read to replace, with no recovery of its own");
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
        for (var used = 1; used <= 3; used++) Check(recovery.RestartRefusal() is null && recovery.TakeForRestart(out _) is null && recovery.Used == used);
        Check(recovery.RestartRefusal() == HelperRecovery.Spent && recovery.TakeForRestart(out _) == HelperRecovery.Spent && recovery.Used == 3);
        rig.Clock.Advance(TimeSpan.FromMinutes(2));
        Check(recovery.RestartRefusal() is null);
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
        Check(MessageLink.App.Services.HelperRestarts.Describe(new MessageLink.Core.Services.HelperRestartResult("refused", HelperRecovery.Spent, 0), "instagram:")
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
        Check(await rig.Slot.Recovery.RestartAsync(new(new(HelperRecovery.ByUser, HelperResumeKind.Restart), Force: false, Through: null)) is null);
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
    private sealed class Rig : IAsyncDisposable
    {
        private int resumes;

        public Rig(HelperRecoveryPolicy policy)
        {
            Helpers = new((method, _, _) => Task.FromResult<object?>(method == "hello" ? new { protocol = 4 } : new { }));
            Slot = Helpers.Slot("messenger", "messenger-helper", 4, () => new InvalidOperationException("unsupported_protocol"));
            Slot.Recovery.Clock = Clock;
            Recorded.Counted = () => Interlocked.Increment(ref resumes);
            Slot.Recovery.Serve(policy, Recorded);
        }

        public FakeHelper Helpers { get; }
        public HelperSlot Slot { get; }
        public ManualClock Clock { get; } = new();
        public Recorded Recorded { get; } = new();
        public int Resumes => Volatile.Read(ref resumes);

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
        public string? Refusal { get; set; }
        public Action<Note>? OnNote { get; set; }
        public Action? Counted { get; set; }
        public IReadOnlyList<Note> Notes { get { lock (notes) return [.. notes]; } }
        public T[] Of<T>() => [.. Notes.OfType<T>()];

        public string? NeedsUser() => Refusal;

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
