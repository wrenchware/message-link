using MessageLink.App.Services.GoogleMessages;

namespace MessageLink.App.Services.Helpers;

/// <summary>How a service's recovery tries again after its helper stopped by itself.</summary>
internal enum HelperRecoveryTries
{
    /// <summary>Nothing is started: the service's next read connects, paced by that connect.</summary>
    OnNextRead,
    /// <summary>One attempt for each stop. One that fails waits for the next stop.</summary>
    OncePerStop,
    /// <summary>Attempts until one connects, the budget is spent, or one fails in a way another attempt can't
    /// change.</summary>
    UntilConnected,
}

/// <summary>
/// A service's recovery budget and pacing, as data. <c>Tries</c> says how it tries. <c>Attempts</c> is the budget, or
/// null for no limit. <c>GivenBackAfter</c> is how long a helper stays ready before its stop gives the budget back
/// whole. <c>Pause</c> is the wait before each attempt, by the attempt's number, which is the budget's count for a
/// bounded budget and the run's own count for an unbounded one. <c>RecoversUnready</c> says whether a helper that never
/// became ready is recovered, <c>HoldsStopped</c> whether a stopped helper is held until something replaces it, and
/// <c>OneAtATime</c> whether only one recovery runs at a time. These values protect the accounts and are never tuned.
/// Each is what the service did before recovery moved onto the slot.
/// </summary>
internal sealed record HelperRecoveryPolicy(HelperRecoveryTries Tries, int? Attempts, TimeSpan? GivenBackAfter, Func<int, TimeSpan> Pause,
    bool RecoversUnready, bool HoldsStopped, bool OneAtATime)
{
    private static readonly TimeSpan TwoMinutes = TimeSpan.FromMinutes(2);
    private static TimeSpan ThreeSecondSteps(int attempt) => TimeSpan.FromSeconds(3 * attempt);

    /// <summary>Held until the next read connects again, paced as every failed connect is (GoogleReconnect.Pause, which
    /// the connect applies).</summary>
    public static readonly HelperRecoveryPolicy GoogleMessages = new(HelperRecoveryTries.OnNextRead, null, null, GoogleReconnect.Pause,
        RecoversUnready: true, HoldsStopped: true, OneAtATime: false);
    /// <summary>One attempt per stop, three in all, given back by a stop after two minutes ready; a helper that died
    /// while connecting is recovered too, and spends from the same three.</summary>
    public static readonly HelperRecoveryPolicy Messenger = new(HelperRecoveryTries.OncePerStop, 3, TwoMinutes, ThreeSecondSteps,
        RecoversUnready: true, HoldsStopped: false, OneAtATime: false);
    /// <summary>Unbounded, paced as Google Messages' connects; one recovery per account at a time, shared with the browser
    /// renewal and a restart somebody asked for.</summary>
    public static readonly HelperRecoveryPolicy GoogleVoice = new(HelperRecoveryTries.UntilConnected, null, null, GoogleReconnect.Pause,
        RecoversUnready: true, HoldsStopped: true, OneAtATime: true);
    /// <summary>Three attempts, given back by a stop after two minutes ready, and only for a helper that connected: one
    /// that dies while starting belongs to whoever was starting it, which has its own attempts.</summary>
    public static readonly HelperRecoveryPolicy Instagram = new(HelperRecoveryTries.UntilConnected, 3, TwoMinutes, ThreeSecondSteps,
        RecoversUnready: false, HoldsStopped: false, OneAtATime: false);
}

/// <summary>One recovery, from its start to its end. A service keeps what it needs for the recovery's end in
/// <see cref="State"/>.</summary>
internal sealed class HelperRecoveryRun(string reason)
{
    /// <summary>Why it started: helper_stopped for a stop, or the word the service began it with.</summary>
    public string Reason => reason;
    public object? State { get; set; }
}

/// <summary>One attempt a recovery makes, handed to the service's resume.</summary>
internal sealed class HelperRecoveryAttempt(int number, Func<bool> superseded, CancellationToken closed)
{
    public int Number => number;
    /// <summary>Whether another helper was put in place, or the account became ready again, since the stop this
    /// recovers. Asked again under the service's start lock, the resume then stands aside rather than replace it.</summary>
    public bool Superseded => superseded();
    /// <summary>Cancelled once the slot is closed for good.</summary>
    public CancellationToken Closed => closed;
}

/// <summary>What one attempt's resume came to.</summary>
internal abstract record HelperResumed
{
    /// <summary>Connected; <paramref name="Detail"/> is what the service's recovered line says.</summary>
    public sealed record Connected(string Detail) : HelperResumed;
    /// <summary>Another start's helper was in place, so nothing was signed in.</summary>
    public sealed record InPlace : HelperResumed;
    /// <summary>The service is being put down, or the account is gone.</summary>
    public sealed record Closed : HelperResumed;
    /// <summary>Failed with a fixed code. <paramref name="Final"/>: another attempt can't change it.
    /// <paramref name="Then"/>: what the service does next while the recovery is still its own.</summary>
    public sealed record Failed(string Code, bool Final = false, Func<Task>? Then = null) : HelperResumed;

    public static readonly HelperResumed StoodAside = new InPlace();
    public static readonly HelperResumed Gone = new Closed();
}

/// <summary>
/// What a recovery did, in order, for the service to say in its own log words and act on: a stop and whether it is
/// recovered, a recovery begun or declined, and each attempt's wait and end.
/// </summary>
internal abstract record HelperRecoveryNote
{
    /// <summary>The current helper stopped by itself. <paramref name="Uptime"/> is how long it had been ready (zero when
    /// it never was); <paramref name="Declined"/> is why it is not recovered, or null when a recovery begins.</summary>
    public sealed record Stopped(HelperConnection Helper, TimeSpan Uptime, bool Reached, string? Declined) : HelperRecoveryNote;
    public sealed record Began(HelperRecoveryRun Run) : HelperRecoveryNote;
    /// <summary>No recovery begins, and <paramref name="Word"/> says why.</summary>
    public sealed record NotBegun(string Word, string Reason) : HelperRecoveryNote;
    public sealed record Waiting(HelperRecoveryRun Run, int Attempt, TimeSpan Pause) : HelperRecoveryNote;
    public sealed record Recovered(HelperRecoveryRun Run, int Attempt, string Detail) : HelperRecoveryNote;
    public sealed record StoodAside(HelperRecoveryRun Run, int Attempt) : HelperRecoveryNote;
    public sealed record Failed(HelperRecoveryRun Run, int Attempt, string Code) : HelperRecoveryNote;
    public sealed record GaveUp(HelperRecoveryRun Run, int Attempts, string Code) : HelperRecoveryNote;
    public sealed record Gone(HelperRecoveryRun Run, int Attempt) : HelperRecoveryNote;
}

/// <summary>What a service gives its slot's recovery: why only the user can bring the account back now, a resume from
/// the saved session, and what it says and does at each step.</summary>
internal interface IHelperRecoverable
{
    /// <summary>Why only the user can help now (a refusal, an account gone), or null when recovery may try.</summary>
    string? NeedsUser() => null;
    /// <summary>One attempt, from the saved session, as launch connects. Never throws: a failure is answered.</summary>
    Task<HelperResumed> ResumeAsync(HelperRecoveryAttempt attempt) => Task.FromResult(HelperResumed.Gone);
    /// <summary>Each step, on the thread that made it, in the order made.</summary>
    void Heard(HelperRecoveryNote note);
}

/// <summary>The attempt a restart took from the budget, which its refund names.</summary>
internal readonly record struct HelperRecoveryTaken(int Era);

/// <summary>
/// What happens when a service's helper stops by itself, owned by its <see cref="HelperSlot"/>: the stop taken (only the
/// current helper's), the helper let go or held, how long it was ready, whether it is recovered, the budget and its
/// return, the pause before each attempt, standing aside for another start, and when the recovery ends. The service
/// supplies its resume and why only the user can help (<see cref="IHelperRecoverable"/>); its budget and pacing are a
/// <see cref="HelperRecoveryPolicy"/>. The slot owns it because it already owns the start lock and the helper's
/// lifetime, which a recovery and a requested restart both stand aside for.
/// </summary>
internal sealed class HelperRecovery
{
    public const string StopReason = "helper_stopped";
    public const string NeverReady = "never_ready";
    public const string Refused = "refused";
    public const string Spent = "budget_spent";
    public const string NextRead = "next_read";
    public const string Connected = "connected";

    private readonly HelperSlot slot;
    private readonly object budget = new();
    private readonly CancellationTokenSource closed = new();
    private HelperRecoveryPolicy? policy;
    private IHelperRecoverable? service;
    private int used;
    // Counts each time the budget is given back whole, so a refund can tell whether the attempt it hands back is still
    // counted.
    private int era;
    private bool exhausted;
    private int running;
    private int owned;
    private volatile ReadyAt? ready;

    private sealed record ReadyAt(HelperConnection Helper, DateTimeOffset At);

    internal HelperRecovery(HelperSlot slot) => this.slot = slot;

    /// <summary>What uptime and the pauses are measured by.</summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>The service's budget, pacing and steps. Given once, as the backend is built; a slot never served
    /// recovers nothing.</summary>
    public void Serve(HelperRecoveryPolicy policy, IHelperRecoverable service)
    {
        this.policy = policy;
        this.service = service;
    }

    /// <summary>Attempts the budget has spent since it was last given back.</summary>
    public int Used { get { lock (budget) return used; } }
    /// <summary>A recovery found the budget spent, and nothing has given it back since.</summary>
    public bool Exhausted { get { lock (budget) return exhausted; } }
    /// <summary>A recovery is waiting or resuming.</summary>
    public bool IsRunning => Volatile.Read(ref running) > 0;

    // One recovery of the account at a time, for a service whose policy says so; its other replacements (a browser
    // renewal, a restart somebody asked for) own it the same way.
    public bool IsOwned => Volatile.Read(ref owned) != 0;
    public bool TryOwn() => Interlocked.CompareExchange(ref owned, 1, 0) == 0;
    public void Disown() => Interlocked.Exchange(ref owned, 0);

    /// <summary>
    /// Begins a recovery that no stop started (a realtime channel that gave up, a restart that failed): declined while
    /// the slot is closing or ready, while only the user can help, while another owns the account's recovery, or with
    /// the budget spent. True when it began.
    /// </summary>
    public bool Begin(string reason)
    {
        if (service is not { } heard || policy is null) return false;
        var declined = Decide(stop: false, reached: false, TimeSpan.Zero, out var attempt);
        if (declined is not null)
        {
            heard.Heard(new HelperRecoveryNote.NotBegun(declined, reason));
            return false;
        }
        Start(heard, new(reason), slot.Adoptions, attempt);
        return true;
    }

    /// <summary>Why a restart somebody asked for may not take an attempt now (<see cref="Spent"/>), taking nothing. A
    /// current helper ready past the policy's time counts the budget as given back, as its stop would.</summary>
    public string? RestartRefusal()
    {
        var earned = CurrentEarned();
        lock (budget) return policy?.Attempts is { } attempts && (earned ? 0 : used) >= attempts ? Spent : null;
    }

    /// <summary>A restart somebody asked for is a sign-in like any recovery, so it takes an attempt from the same budget,
    /// after giving it back whole when the current helper has earned that. <see cref="Spent"/> when none is
    /// left.</summary>
    public string? TakeForRestart(out HelperRecoveryTaken taken)
    {
        var earned = CurrentEarned();
        lock (budget)
        {
            taken = new(era);
            if (policy?.Attempts is { } attempts && (earned ? 0 : used) >= attempts) return Spent;
            if (earned) StartOver();
            used++;
            taken = new(era);
            return null;
        }
    }

    /// <summary>A restart that stopped nothing hands back the attempt it took, and only that one: once the budget has
    /// been given back since, what is counted is another's.</summary>
    public void Refund(HelperRecoveryTaken taken)
    {
        lock (budget) if (taken.Era == era && used > 0) used--;
    }

    // The slot's: a helper became ready, measured from the first time it did.
    internal void NoteReady(HelperConnection started)
    {
        if (!ReferenceEquals(ready?.Helper, started)) ready = new(started, Clock.GetUtcNow());
    }

    // The slot's: closed for good, so a pause under way ends now.
    internal void Close() => closed.Cancel();

    // The slot's: a helper it adopted stopped. Only the current one's stop is taken, checked and let go (or held) in one
    // step, so a replacement put in place meanwhile is never taken for the one that stopped.
    internal void HelperStopped(HelperConnection stopped, long adoption)
    {
        if (service is not { } heard || policy is not { } rules) return;
        if (!(rules.HoldsStopped ? slot.MarkDown(stopped) : slot.Release(stopped))) return;
        var at = ready;
        var reached = at is not null && ReferenceEquals(at.Helper, stopped);
        var uptime = reached ? Clock.GetUtcNow() - at!.At : TimeSpan.Zero;
        var declined = Decide(stop: true, reached, uptime, out var attempt);
        heard.Heard(new HelperRecoveryNote.Stopped(stopped, uptime, reached, declined));
        if (declined is not null) heard.Heard(new HelperRecoveryNote.NotBegun(declined, StopReason));
        else Start(heard, new(StopReason), adoption, attempt);
    }

    // Why no recovery begins, in this order, or null with its first attempt taken.
    private string? Decide(bool stop, bool reached, TimeSpan uptime, out int attempt)
    {
        attempt = 0;
        var rules = policy!;
        if (rules.Tries == HelperRecoveryTries.OnNextRead) return NextRead;
        if (slot.IsClosing) return HelperSlot.Closing;
        if (stop && !reached && !rules.RecoversUnready) return NeverReady;
        if (service!.NeedsUser() is not null) return Refused;
        // A helper that ran properly for a while and then stopped is an accident, and gives the budget back. One that
        // dies soon after every connection is a loop, and the budget holds across it. A stop while closing, or of a
        // session only the user can bring back, gives nothing back.
        if (reached && rules.GivenBackAfter is { } after && uptime > after) lock (budget) StartOver();
        if (slot.IsReady) return Connected;
        if (rules.OneAtATime && !TryOwn()) return HelperSlot.Reconnecting;
        if ((attempt = Take(1)) == 0)
        {
            if (rules.OneAtATime) Disown();
            return Spent;
        }
        return null;
    }

    private void Start(IHelperRecoverable heard, HelperRecoveryRun run, long baseline, int attempt)
    {
        Interlocked.Increment(ref running);
        heard.Heard(new HelperRecoveryNote.Began(run));
        _ = RunAsync(heard, run, baseline, attempt);
    }

    private async Task RunAsync(IHelperRecoverable heard, HelperRecoveryRun run, long baseline, int attempt)
    {
        var rules = policy!;
        try
        {
            string? last = null;
            for (var tries = 1; ; )
            {
                var pause = rules.Pause(attempt);
                heard.Heard(new HelperRecoveryNote.Waiting(run, attempt, pause));
                try { await Task.Delay(pause, Clock, closed.Token); }
                catch (OperationCanceledException) { heard.Heard(new HelperRecoveryNote.Gone(run, attempt)); return; }
                if (slot.IsClosing) { heard.Heard(new HelperRecoveryNote.Gone(run, attempt)); return; }
                var current = new HelperRecoveryAttempt(attempt, () => slot.Adoptions != baseline || slot.IsReady, closed.Token);
                // A start under way when this looks is waited for under the resume's own lock, which asks again.
                if (current.Superseded) { heard.Heard(new HelperRecoveryNote.StoodAside(run, attempt)); return; }
                switch (await heard.ResumeAsync(current))
                {
                    case HelperResumed.Connected connected: heard.Heard(new HelperRecoveryNote.Recovered(run, attempt, connected.Detail)); return;
                    case HelperResumed.InPlace: heard.Heard(new HelperRecoveryNote.StoodAside(run, attempt)); return;
                    case HelperResumed.Closed: heard.Heard(new HelperRecoveryNote.Gone(run, attempt)); return;
                    case HelperResumed.Failed failed:
                        // A helper this attempt put in place and let go again is its own, not a newer start's.
                        baseline = slot.Adoptions;
                        heard.Heard(new HelperRecoveryNote.Failed(run, attempt, failed.Code));
                        if (failed.Then is { } then) await then();
                        if (rules.Tries == HelperRecoveryTries.OncePerStop) return;
                        last = failed.Code;
                        if (failed.Final) { heard.Heard(new HelperRecoveryNote.GaveUp(run, Used, last)); return; }
                        break;
                }
                if ((attempt = Take(++tries)) == 0) { heard.Heard(new HelperRecoveryNote.GaveUp(run, Used, last ?? Spent)); return; }
            }
        }
        finally
        {
            Interlocked.Decrement(ref running);
            if (rules.OneAtATime) Disown();
        }
    }

    // The next attempt's number, or zero with the budget spent: the budget's count when bounded, the run's own when not.
    private int Take(int tries)
    {
        if (policy!.Attempts is not { } attempts) return tries;
        lock (budget)
        {
            if (used >= attempts) { exhausted = true; return 0; }
            return ++used;
        }
    }

    private void StartOver()
    {
        used = 0;
        era++;
        exhausted = false;
    }

    // Whether the helper ready now has been ready long enough to give the budget back.
    private bool CurrentEarned()
    {
        var at = ready;
        return policy?.GivenBackAfter is { } after && slot.ReadyHelper is { } current && at is not null && ReferenceEquals(at.Helper, current)
            && Clock.GetUtcNow() - at.At > after;
    }
}
