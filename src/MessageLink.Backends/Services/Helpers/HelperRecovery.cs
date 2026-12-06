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

/// <summary>What a resume run is for. Every one resumes the saved session through the service's one resume
/// (<see cref="IHelperRecoverable.ResumeAsync"/>).</summary>
internal enum HelperResumeKind
{
    /// <summary>A helper stopped by itself, or something began a recovery (<see cref="HelperRecovery.Begin"/>).</summary>
    Recovery,
    /// <summary>The launch's reconnect of a saved session (<see cref="HelperRecovery.RestoreAsync"/>).</summary>
    Restore,
    /// <summary>Connection health's Restart, or a service's own (<see cref="HelperRecovery.RestartAsync"/>): the current
    /// helper sealed and replaced, under the start lock.</summary>
    Restart,
}

/// <summary>One resume run, from its start to its end. A service keeps what it needs for the run's end in
/// <see cref="State"/>.</summary>
internal sealed class HelperRecoveryRun(string reason, HelperResumeKind kind = HelperResumeKind.Recovery)
{
    /// <summary>Why it started: helper_stopped for a stop, launch_restore, or the word the service began it with (a
    /// restart's user).</summary>
    public string Reason => reason;
    public HelperResumeKind Kind => kind;
    /// <summary>A restart's: it seals the helper whatever is in flight.</summary>
    public bool Forced { get; init; }
    public object? State { get; set; }
}

/// <summary>One attempt a resume run makes, handed to the service's resume.</summary>
/// <param name="sealedHelper">A restart's: the helper it sealed, or null when there was none.</param>
/// <param name="leaveStart">A restart's: lets go of the start lock it holds, for a resume whose connect takes the lock its
/// own way.</param>
internal sealed class HelperRecoveryAttempt(int number, Func<bool> superseded, CancellationToken closed, HelperRecoveryRun? run = null,
    HelperConnection? sealedHelper = null, Action? leaveStart = null)
{
    private static readonly HelperRecoveryRun Unnamed = new(HelperRecovery.StopReason);

    public int Number => number;
    /// <summary>Whether a helper the resume must not replace is in place: for a recovery, another put in place, or the
    /// account ready again, since the stop it recovers; for the launch restore, any. Asked again under the service's start
    /// lock (HelperSlot.ConnectAsync), the resume then stands aside rather than replace it. A restart's never is.</summary>
    public bool Superseded => superseded();
    /// <summary>Cancelled once the slot is closed for good.</summary>
    public CancellationToken Closed => closed;
    public HelperRecoveryRun Run => run ?? Unnamed;
    /// <summary>The run holds the start lock already (a restart's), so the resume's connect runs under it rather than
    /// taking it, and replaces whatever is in place.</summary>
    public bool HoldsStart => run?.Kind == HelperResumeKind.Restart && leaveStart is not null;
    public HelperConnection? Sealed => sealedHelper;
    public void LeaveStart() => leaveStart?.Invoke();
}

/// <summary>How the launch's restore ended (<see cref="HelperRecovery.RestoreAsync"/>).</summary>
internal enum HelperRestoredEnd
{
    Connected,
    /// <summary>Another start's helper was in place (a person's connect), so nothing was signed in: done, not a
    /// failure.</summary>
    InPlace,
    /// <summary>Nothing saved any more, or the service being put down (a sign-out).</summary>
    Skipped,
    /// <summary>A failure another attempt can't change.</summary>
    Refused,
    /// <summary>Every attempt failed.</summary>
    GaveUp,
    /// <summary>The host is closing, so no further attempt started.</summary>
    Stopped,
}

/// <summary>A restore's end and the last failure, when one failed.</summary>
internal readonly record struct HelperRestored(HelperRestoredEnd End, HelperResumed.Failed? Last = null);

/// <summary>
/// One restart's own parts for <see cref="HelperRecovery.RestartAsync"/>: why it may not run now; whether it holds the
/// start lock, and how long it waits for it; what it checks or saves under that lock before anything is sealed (a code
/// there ends it with nothing changed); and what the seal hands on (HelperSlot.ReplaceAsync).
/// </summary>
internal sealed record HelperRestart(HelperRecoveryRun Run, bool Force, string? Through)
{
    public Func<string?> Refusal { get; init; } = () => null;
    public bool HoldsStart { get; init; } = true;
    public TimeSpan Patience { get; init; }
    public Func<Task<string?>>? Prepare { get; init; }
    public Func<HelperPreparedFor?>? PreparedFor { get; init; }
    public Func<string?>? Take { get; init; }
    public Action? Refused { get; init; }
    public Func<HelperConnection, Task>? CloseSealed { get; init; }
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
    /// <paramref name="Then"/>: what the service does next, while a recovery is still its own, or once a restart has let
    /// the account go. <paramref name="Cause"/>: the failure itself, for a restore's caller to say or throw; never
    /// logged.</summary>
    public sealed record Failed(string Code, bool Final = false, Func<Task>? Then = null, Exception? Cause = null) : HelperResumed;

    public static readonly HelperResumed StoodAside = new InPlace();
    public static readonly HelperResumed Gone = new Closed();
}

/// <summary>
/// What a recovery did, in order, for the service to say in its own log words and act on: a stop and whether it is
/// recovered, a recovery begun or declined, and each attempt's wait and end.
/// </summary>
internal abstract record HelperRecoveryNote
{
    /// <summary>The kind of run the note is from: a stop, and a recovery declined, are a recovery's.</summary>
    public HelperResumeKind Kind => this is OfRun note ? note.Run.Kind : HelperResumeKind.Recovery;

    /// <summary>A step of one run.</summary>
    public abstract record OfRun(HelperRecoveryRun Run) : HelperRecoveryNote;

    /// <summary>The current helper stopped by itself. <paramref name="Uptime"/> is how long it had been ready (zero when
    /// it never was); <paramref name="Declined"/> is why it is not recovered, or null when a recovery begins.</summary>
    public sealed record Stopped(HelperConnection Helper, TimeSpan Uptime, bool Reached, string? Declined) : HelperRecoveryNote;
    /// <summary>A recovery began, or a restart sealed the helper and is about to resume.</summary>
    public sealed record Began(HelperRecoveryRun Run) : OfRun(Run);
    /// <summary>No recovery begins, and <paramref name="Word"/> says why.</summary>
    public sealed record NotBegun(string Word, string Reason) : HelperRecoveryNote;
    public sealed record Waiting(HelperRecoveryRun Run, int Attempt, TimeSpan Pause) : OfRun(Run);
    public sealed record Recovered(HelperRecoveryRun Run, int Attempt, string Detail) : OfRun(Run);
    public sealed record StoodAside(HelperRecoveryRun Run, int Attempt) : OfRun(Run);
    public sealed record Failed(HelperRecoveryRun Run, int Attempt, string Code) : OfRun(Run);
    public sealed record GaveUp(HelperRecoveryRun Run, int Attempts, string Code) : OfRun(Run);
    public sealed record Gone(HelperRecoveryRun Run, int Attempt) : OfRun(Run);
}

/// <summary>What a service gives its slot's resume runs: why only the user can bring the account back now, its one
/// resume from the saved session, and what it says and does at each step (its log words, by the run's kind).</summary>
internal interface IHelperRecoverable
{
    /// <summary>Why only the user can help now (a refusal, an account gone), or null when recovery may try.</summary>
    string? NeedsUser() => null;
    /// <summary>One attempt, from the saved session, as launch connects, for every kind of run
    /// (<see cref="HelperRecoveryAttempt.Run"/>). Automatic: it stands aside for a helper the attempt says is
    /// <see cref="HelperRecoveryAttempt.Superseded"/>, and answers <see cref="HelperResumed.Gone"/> for a close somebody
    /// asked for or a session gone. A <see cref="HelperResumed.Failed.Final"/> failure is the service's test for one
    /// another attempt can't change. Never throws: a failure is answered.</summary>
    Task<HelperResumed> ResumeAsync(HelperRecoveryAttempt attempt) => Task.FromResult(HelperResumed.Gone);
    /// <summary>Each step, on the thread that made it, in the order made.</summary>
    void Heard(HelperRecoveryNote note);
}

/// <summary>The attempt a restart took from the budget, which its refund names.</summary>
internal readonly record struct HelperRecoveryTaken(int Era);

/// <summary>
/// Every resume of a service's saved session, owned by its <see cref="HelperSlot"/>, as one run of one of three kinds
/// (<see cref="HelperResumeKind"/>): the launch's restore (<see cref="RestoreAsync"/>), a restart
/// (<see cref="RestartAsync"/>), and what happens when its helper stops by itself. For that recovery: the stop taken
/// (only the current helper's), the helper let go or held, how long it was ready, whether it is recovered, the budget
/// and its return, the pause before each attempt, standing aside for another start, and when it ends. The service
/// supplies its one resume, its test for a definite refusal (<see cref="HelperResumed.Failed.Final"/>), why only the
/// user can help, and its log words (<see cref="IHelperRecoverable"/>); its budget and pacing are a
/// <see cref="HelperRecoveryPolicy"/>. The slot owns it because it already owns the start lock and the helper's
/// lifetime, which every resume stands aside for or holds.
/// </summary>
internal sealed class HelperRecovery
{
    public const string StopReason = "helper_stopped";
    public const string RestoreReason = "launch_restore";
    /// <summary>A restart somebody asked for (Connection health's Restart), as its run's reason.</summary>
    public const string ByUser = "user";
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

    /// <summary>
    /// The launch's reconnect of the saved session: the policy's attempts (Messenger's and Instagram's three), the first at
    /// once and each later one after the pause its predecessor's number gives (3 s, then 6 s). Each is the service's
    /// automatic resume, so a helper in place once it has the start lock (a person's connect that landed
    /// meanwhile) is stood aside for and left current, with nothing started, closed or asked; a close somebody
    /// asked for (a sign-out) or a session gone ends it as skipped. A failure another attempt can't change ends it at
    /// once. It spends nothing from the recovery budget and is no recovery under way. <paramref name="stopped"/>: the
    /// host is closing, so no further attempt starts.
    /// </summary>
    public async Task<HelperRestored> RestoreAsync(Func<bool> stopped)
    {
        if (service is not { } heard || policy is not { Attempts: { } attempts } rules)
            throw new InvalidOperationException("A restore needs a served recovery with a bounded budget.");
        var run = new HelperRecoveryRun(RestoreReason, HelperResumeKind.Restore);
        HelperResumed.Failed? last = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            if (attempt > 1)
            {
                var pause = rules.Pause(attempt - 1);
                heard.Heard(new HelperRecoveryNote.Waiting(run, attempt, pause));
                try { await Task.Delay(pause, Clock, closed.Token); }
                catch (OperationCanceledException) { return new(HelperRestoredEnd.Stopped, last); }
            }
            if (stopped()) return new(HelperRestoredEnd.Stopped, last);
            // Asked only under the start lock (HelperSlot.ConnectAsync): a connect that held it first has put its helper in
            // place by then.
            switch (await heard.ResumeAsync(new HelperRecoveryAttempt(attempt, () => slot.Current is not null, closed.Token, run)))
            {
                case HelperResumed.Connected connected:
                    heard.Heard(new HelperRecoveryNote.Recovered(run, attempt, connected.Detail));
                    return new(HelperRestoredEnd.Connected);
                case HelperResumed.InPlace:
                    heard.Heard(new HelperRecoveryNote.StoodAside(run, attempt));
                    return new(HelperRestoredEnd.InPlace);
                case HelperResumed.Closed:
                    heard.Heard(new HelperRecoveryNote.Gone(run, attempt));
                    return new(HelperRestoredEnd.Skipped);
                case HelperResumed.Failed failed:
                    last = failed;
                    heard.Heard(new HelperRecoveryNote.Failed(run, attempt, failed.Code));
                    if (failed.Final)
                    {
                        heard.Heard(new HelperRecoveryNote.GaveUp(run, attempt, failed.Code));
                        return new(HelperRestoredEnd.Refused, failed);
                    }
                    break;
            }
        }
        heard.Heard(new HelperRecoveryNote.GaveUp(run, attempts, last!.Code));
        return new(HelperRestoredEnd.GaveUp, last);
    }

    /// <summary>
    /// A restart as one run of one attempt with no pause: refused as <see cref="HelperRestart.Refusal"/> answers; for a
    /// policy of <see cref="HelperRecoveryPolicy.OneAtATime"/>, refused while anything else owns the account's recovery and
    /// owning it until the restart ends; under the start lock when it holds one (HelperSlot.RestartHoldingAsync); its
    /// preparation; then the current helper sealed (HelperSlot.ReplaceAsync) and the service's resume run in its place.
    /// Null once connected, otherwise the fixed code it ended with. What a failure hands on
    /// (<see cref="HelperResumed.Failed.Then"/>) runs once the run has let the account go.
    /// </summary>
    public async Task<string?> RestartAsync(HelperRestart restart)
    {
        if (service is not { } heard || policy is not { } rules) return "not_started";
        if (restart.Refusal() is { } refused) return refused;
        if (rules.OneAtATime && !TryOwn()) return HelperSlot.Reconnecting;
        Func<Task>? then = null;
        string? code;
        try
        {
            code = restart.HoldsStart
                ? await slot.RestartHoldingAsync(() => null, lease => ReplaceForRestartAsync(heard, restart, lease.Leave, next => then = next), restart.Patience)
                : await ReplaceForRestartAsync(heard, restart, null, next => then = next);
        }
        finally { if (rules.OneAtATime) Disown(); }
        if (then is { } handOn) await handOn();
        return code;
    }

    private async Task<string?> ReplaceForRestartAsync(IHelperRecoverable heard, HelperRestart restart, Action? leaveStart, Action<Func<Task>> handOn)
    {
        if (restart.Prepare is { } prepare && await prepare() is { } stop) return stop;
        var run = restart.Run;
        return await slot.ReplaceAsync(restart.Force, restart.Through, async sealedHelper =>
        {
            heard.Heard(new HelperRecoveryNote.Began(run));
            // Never superseded: a restart replaces whatever is in place, and nothing else starts while it holds the lock.
            var attempt = new HelperRecoveryAttempt(1, () => false, closed.Token, run, sealedHelper, leaveStart);
            switch (await heard.ResumeAsync(attempt))
            {
                case HelperResumed.Connected connected:
                    heard.Heard(new HelperRecoveryNote.Recovered(run, 1, connected.Detail));
                    return null;
                case HelperResumed.Failed failed:
                    heard.Heard(new HelperRecoveryNote.Failed(run, 1, failed.Code));
                    if (failed.Then is { } then) handOn(then);
                    return failed.Code;
                default:
                    heard.Heard(new HelperRecoveryNote.Gone(run, 1));
                    return HelperSlot.Closing;
            }
        }, restart.CloseSealed, restart.Refused, restart.PreparedFor?.Invoke(), restart.Take);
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
                var current = new HelperRecoveryAttempt(attempt, () => slot.Adoptions != baseline || slot.IsReady, closed.Token, run);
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
