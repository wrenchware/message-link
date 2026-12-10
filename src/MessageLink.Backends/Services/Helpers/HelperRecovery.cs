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
/// became ready is recovered, <c>HoldsStopped</c> whether a stopped helper is held until something replaces it (and a
/// restart that failed keeps the helper it sealed rather than closing it), and <c>OneAtATime</c> whether only one
/// recovery runs at a time. A restart waits <c>RestartPatience</c> for the start lock, or takes none when null (its
/// resume's start takes it), and takes an attempt from the budget when <c>RestartSpends</c>. These values protect the
/// accounts and are never tuned. Each is what the service did before recovery moved onto the slot.
/// </summary>
internal sealed record HelperRecoveryPolicy(HelperRecoveryTries Tries, int? Attempts, TimeSpan? GivenBackAfter, Func<int, TimeSpan> Pause,
    bool RecoversUnready, bool HoldsStopped, bool OneAtATime)
{
    private static readonly TimeSpan TwoMinutes = TimeSpan.FromMinutes(2);
    private static TimeSpan ThreeSecondSteps(int attempt) => TimeSpan.FromSeconds(3 * attempt);

    public TimeSpan? RestartPatience { get; init; } = TimeSpan.Zero;
    public bool RestartSpends { get; init; }

    /// <summary>Held until the next read connects again, paced as every failed connect is (GoogleReconnect.Pause, which
    /// the connect applies). A restart waits two seconds for the start lock: anything holding it longer is a connect,
    /// and the restart stands aside for it.</summary>
    public static readonly HelperRecoveryPolicy GoogleMessages = new(HelperRecoveryTries.OnNextRead, null, null, GoogleReconnect.Pause,
        RecoversUnready: true, HoldsStopped: true, OneAtATime: false) { RestartPatience = TimeSpan.FromSeconds(2) };
    /// <summary>One attempt per stop, three in all, given back by a stop after two minutes ready; a helper that died
    /// while connecting is recovered too, and spends from the same three.</summary>
    public static readonly HelperRecoveryPolicy Messenger = new(HelperRecoveryTries.OncePerStop, 3, TwoMinutes, ThreeSecondSteps,
        RecoversUnready: true, HoldsStopped: false, OneAtATime: false);
    /// <summary>Unbounded, paced as Google Messages' connects; one recovery per account at a time, shared with the browser
    /// renewal and a restart somebody asked for, whose start takes the start lock itself.</summary>
    public static readonly HelperRecoveryPolicy GoogleVoice = new(HelperRecoveryTries.UntilConnected, null, null, GoogleReconnect.Pause,
        RecoversUnready: true, HoldsStopped: true, OneAtATime: true) { RestartPatience = null };
    /// <summary>Three attempts, given back by a stop after two minutes ready, and only for a helper that connected: one
    /// that dies while starting belongs to whoever was starting it, which has its own attempts. A restart is a sign-in
    /// like any recovery, so it spends from the same three.</summary>
    public static readonly HelperRecoveryPolicy Instagram = new(HelperRecoveryTries.UntilConnected, 3, TwoMinutes, ThreeSecondSteps,
        RecoversUnready: false, HoldsStopped: false, OneAtATime: false) { RestartSpends = true };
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

/// <summary>One resume run, from its start to its end.</summary>
internal sealed class HelperRecoveryRun(string reason, HelperResumeKind kind = HelperResumeKind.Recovery)
{
    /// <summary>Why it started: helper_stopped for a stop, launch_restore, or the word the service began it with (a
    /// restart's user).</summary>
    public string Reason => reason;
    public HelperResumeKind Kind => kind;
    /// <summary>A restart's: it seals the helper whatever is in flight.</summary>
    public bool Forced { get; init; }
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

/// <summary>What one attempt's resume came to.</summary>
internal abstract record HelperResumed
{
    /// <summary>Connected; <paramref name="Detail"/> is what the service's recovered line says.</summary>
    public sealed record Connected(string Detail) : HelperResumed;
    /// <summary>Another start's helper was in place, so nothing was signed in.</summary>
    public sealed record InPlace : HelperResumed;
    /// <summary>The service is being put down, or the account is gone.</summary>
    public sealed record Closed : HelperResumed;
    /// <summary>Failed with a fixed code, which the slot's reading (<see cref="HelperSlot.Refusals"/>) says is final or
    /// not. <paramref name="Final"/>: final whatever the code, for a failure no code names (a close somebody asked for, a
    /// helper missing or out of date). <paramref name="Then"/>: what the service does next, while a recovery is still its
    /// own, or once a restart has let the account go. <paramref name="Cause"/>: the failure itself, for a restore's caller
    /// to say or throw; never logged.</summary>
    public sealed record Failed(string Code, bool Final = false, Func<Task>? Then = null, Exception? Cause = null) : HelperResumed;

    public static readonly HelperResumed StoodAside = new InPlace();
    public static readonly HelperResumed Gone = new Closed();
}

/// <summary>
/// What a recovery did, in order, for the service to say in its own log words and act on: a stop and whether it is
/// recovered, a recovery begun or declined, each attempt's wait and end, and the account no longer expected to
/// reconnect by itself.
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
    /// <summary>A restart's resume failed with the helper it sealed still current, and it was let go to be closed, as a
    /// stop lets it go: only for a service that does not hold a stopped helper.</summary>
    public sealed record LetGo(HelperRecoveryRun Run, HelperConnection Helper) : OfRun(Run);
    /// <summary>A restart ended, having let go of the start lock and the account's recovery: <paramref name="Code"/> is
    /// null once it reconnected. Heard only for a restart that got past its first refusal.</summary>
    public sealed record Restarted(HelperRecoveryRun Run, string? Code) : OfRun(Run);
    /// <summary>Nothing will reconnect the account by itself any more, and it is not connected
    /// (<see cref="HelperRecovery.ReconnectExpected"/> ended): the one "gave up" signal every service hears, whichever
    /// run or decline ended it.</summary>
    public sealed record Abandoned : HelperRecoveryNote;
}

/// <summary>What a service gives its slot: the facts of its account the slot's availability is decided from, its read of
/// the session a restart resumes from, its one resume from the saved session, how it tells its clients the account
/// went down or came back, and what it says at each step (its log words, by the run's kind).</summary>
internal interface IHelperRecoverable
{
    /// <summary>What only the service knows of its account (<see cref="HelperAccountFacts"/>). Asked whenever the
    /// account's availability is, including by a restart under its start lock and by a recovery deciding whether to
    /// begin.</summary>
    HelperAccountFacts Facts();
    /// <summary>The account went down: its helper stopped by itself, or a restart let go of the helper it sealed. Said
    /// to the service's clients, once per helper.</summary>
    void Disconnected() { }
    /// <summary>A restart reconnected the account, after it let go of the start lock: the service tells its clients
    /// to read again from the new helper.</summary>
    void Reconnected() { }
    /// <summary>
    /// A restart's last step before it seals anything, under its start lock: the service reads (and, where its helper
    /// holds the newest copy, saves first) the session the restart resumes from, for <paramref name="current"/>, the
    /// helper the restart is for, or none. A code ends the restart with nothing sealed or spent, and the running helper
    /// left running. Never throws: a failure is answered.
    /// </summary>
    Task<string?> ProbeSessionAsync(HelperConnection? current) => Task.FromResult<string?>(null);
    /// <summary>One attempt, from the saved session, as launch connects, for every kind of run
    /// (<see cref="HelperRecoveryAttempt.Run"/>). Automatic: it stands aside for a helper the attempt says is
    /// <see cref="HelperRecoveryAttempt.Superseded"/>, and answers <see cref="HelperResumed.Gone"/> for a close somebody
    /// asked for or a session gone. Whether a failure is final is its code's, read by the slot (<see cref="HelperSlot.Refusals"/>), or
    /// <see cref="HelperResumed.Failed.Final"/> for one no code names. Never throws: a failure is answered.</summary>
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
/// supplies its one resume, its reading of a refusal code (<see cref="HelperSlot.Refusals"/>), why only the
/// user can help, and its log words (<see cref="IHelperRecoverable"/>); its budget and pacing are a
/// <see cref="HelperRecoveryPolicy"/>. The slot owns it because it already owns the start lock and the helper's
/// lifetime, which every resume stands aside for or holds. It also owns whether a reconnect is expected
/// (<see cref="ReconnectExpected"/>), which the account's health reads, because it is the only module that sees every
/// run begin and end.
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
    private int running;
    private int owned;
    private volatile ReadyAt? ready;
    // Whether a reconnect is expected, and the number of whoever holds the expectation now: each holder takes the next
    // number, and only the newest may end it, so a run that ends after a newer one began never says "gave up" over it.
    private readonly object expectation = new();
    private long expectedBy;
    private bool expected;
    // The launch's own holder (ExpectLaunch), until EndLaunch: the restore's run takes over from it as a newer holder.
    private long? launch;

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
    /// <summary>
    /// Whether something will reconnect the account by itself: the launch's restore until it ends, a restart from its
    /// seal until it ends, a recovery from its start until its run ends (a once-per-stop attempt that failed included),
    /// or a service's own recovery that holds one (<see cref="Expect"/>). Only the newest holder ends it. A stop or a
    /// recovery declined ends it whoever holds it, unless the helper never became ready (its starter's to end) or another
    /// recovery owns the account (that one holds it). A helper becoming ready, and the slot closed for good, end it
    /// without a word; anything else that ends it with nothing connected is heard as
    /// <see cref="HelperRecoveryNote.Abandoned"/>.
    /// </summary>
    public bool ReconnectExpected { get { lock (expectation) return expected; } }

    /// <summary>A reconnect on its way that only its holder ends (<see cref="Unexpect"/>), or a newer one takes over:
    /// a run's, or a service's own recovery beside its runs (Google Voice's browser renewal).</summary>
    public long Expect()
    {
        lock (expectation)
        {
            expected = true;
            return ++expectedBy;
        }
    }

    /// <summary>A saved session the launch's restore will reconnect: expected from the start, so an account read before
    /// the restore begins says reconnecting. The restore's run takes it over (<see cref="RestoreAsync"/>); a restore that
    /// has ended or will not run ends it (<see cref="EndLaunch"/>).</summary>
    public void ExpectLaunch()
    {
        lock (expectation) launch = Expect();
    }

    /// <summary>The launch's restore has ended or will not run (the server's ledger skipped it): the reconnect
    /// <see cref="ExpectLaunch"/> promised is over, and an account nothing else reconnects says it stopped
    /// (<see cref="HelperRecoveryNote.Abandoned"/>). Nothing changes once a newer holder has taken over, or a second
    /// time.</summary>
    public void EndLaunch()
    {
        long? held;
        lock (expectation)
        {
            held = launch;
            launch = null;
        }
        if (held is { } holder) Unexpect(holder);
    }

    /// <summary>The reconnect <paramref name="holder"/> expected is over, connected or not. Nothing changes once a newer
    /// one has taken over.</summary>
    public void Unexpect(long holder) => EndExpected(holder, announce: true);

    // Ends the expectation its holder holds, or whichever is held when holder is null. Heard as abandoned only when it
    // was held, announce asks for it, and nothing is connected.
    private void EndExpected(long? holder, bool announce)
    {
        bool was;
        lock (expectation)
        {
            if (holder is { } held && held != expectedBy) return;
            was = expected;
            expected = false;
        }
        if (was && announce && !slot.IsReady) service?.Heard(new HelperRecoveryNote.Abandoned());
    }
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
            Declined(declined);
            return false;
        }
        Start(heard, new(reason), slot.Adoptions, attempt, Expect());
        return true;
    }

    /// <summary>The facts of the account its service gives, or nothing saved for a slot never served.</summary>
    internal HelperAccountFacts Facts() => service?.Facts() ?? default;

    /// <summary>The service's recovery waits for its next read (<see cref="HelperRecoveryTries.OnNextRead"/>): a
    /// connect is always coming, and a realtime loop rather than a run brings the account back.</summary>
    internal bool WaitsForNextRead => policy?.Tries == HelperRecoveryTries.OnNextRead;

    /// <summary>
    /// Why a restart may not run now, in this order: nothing saved to resume from (<see cref="HelperSlot.NotSignedIn"/>),
    /// the service being put down (<see cref="HelperSlot.Closing"/>), a sign-in of the service's own under way
    /// (<c>signing_in</c>), the account needing the person (<see cref="HelperAvailability.RestartWord"/>), a start under
    /// way (<see cref="HelperSlot.Busy"/>: the start lock held, or the service's own word for one), a recovery bringing
    /// the account back by itself (<see cref="HelperSlot.Reconnecting"/>: a run under way, or a reconnect expected while
    /// no helper runs; never for a service whose next read reconnects it), another replacement owning the account's
    /// recovery (a policy of one at a time), then the budget spent, for a restart that spends it. Null when it may run.
    /// <paramref name="self"/>: asked by the restart itself, holding the start lock and the account's recovery, which are
    /// then no refusal; a helper that is not installed is, since the restart would close one that runs and start none.
    /// </summary>
    public string? RestartRefusal(bool self = false)
    {
        if (service is null || policy is not { } rules) return "not_started";
        var facts = Facts();
        return !facts.Saved ? HelperSlot.NotSignedIn
            : slot.IsClosing ? HelperSlot.Closing
            : facts.SigningIn ? HelperSlot.SigningIn
            : HelperAvailability.Stopped(facts, slot.Refusals)?.RestartWord(slot.Refusals) is { } word ? word
            : !self && (facts.Starting ?? slot.Entered) ? HelperSlot.Busy
            : !WaitsForNextRead && (IsRunning || !slot.Running && ReconnectExpected) ? HelperSlot.Reconnecting
            : !self && rules.OneAtATime && IsOwned ? HelperSlot.Reconnecting
            : rules.RestartSpends && BudgetRefusal() is { } spent ? spent
            : self && !slot.Installed ? HelperStartFailure.Missing
            : null;
    }

    /// <summary>Why a restart somebody asked for may not take an attempt now (<see cref="Spent"/>), taking nothing. A
    /// current helper ready past the policy's time counts the budget as given back, as its stop would.</summary>
    public string? BudgetRefusal()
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
        var holder = Expect();
        try { return await RestoreRunAsync(heard, rules, attempts, run, stopped); }
        finally { Unexpect(holder); }
    }

    private async Task<HelperRestored> RestoreRunAsync(IHelperRecoverable heard, HelperRecoveryPolicy rules, int attempts, HelperRecoveryRun run,
        Func<bool> stopped)
    {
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
                    if (IsFinal(failed))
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
    /// A restart as one run of one attempt with no pause, in this order. Refused as <see cref="RestartRefusal"/> answers;
    /// for a policy of <see cref="HelperRecoveryPolicy.OneAtATime"/>, refused while anything else owns the account's
    /// recovery and owning it until the restart ends; then under the start lock, waited for as long as the policy's
    /// patience (HelperSlot.RestartHoldingAsync), unless the policy takes none. There the refusal is asked again, the
    /// service probes the session it resumes from (<see cref="IHelperRecoverable.ProbeSessionAsync"/>) for the helper
    /// current then (or <paramref name="of"/>, which must still be), and the refusal is asked once more. Under the
    /// slot's lock, with that helper still the current one and the service refusing nothing of its own, an attempt is
    /// taken from the budget for a policy that spends it; then the helper is sealed (HelperSlot.ReplaceAsync), and a seal refused under a send hands that attempt back.
    /// The service's resume runs in its place. A resume that failed with the sealed helper still current lets it go to
    /// be closed, unless the policy holds a stopped helper. What a failure hands on
    /// (<see cref="HelperResumed.Failed.Then"/>) runs once the run has let the account go, and the service then hears
    /// that the restart ended (<see cref="HelperRecoveryNote.Restarted"/>). Null once connected, otherwise the fixed
    /// code it ended with.
    /// </summary>
    /// <param name="reason">What the run is named by: <see cref="ByUser"/>, or the service's own word.</param>
    /// <param name="of">The helper a service's own restart is for: <see cref="HelperSlot.Superseded"/>, with nothing
    /// changed, once another or none is current.</param>
    public async Task<string?> RestartAsync(string reason, bool force, string? through = null, HelperConnection? of = null)
    {
        if (service is not { } heard || policy is not { } rules) return "not_started";
        if (RestartRefusal() is { } refused) return refused;
        if (rules.OneAtATime && !TryOwn()) return HelperSlot.Reconnecting;
        var run = new HelperRecoveryRun(reason, HelperResumeKind.Restart) { Forced = force };
        Func<Task>? then = null;
        long? holder = null;
        string? code;
        try
        {
            code = rules.RestartPatience is { } patience
                ? await slot.RestartHoldingAsync(lease => ReplaceForRestartAsync(heard, rules, run, through, of, lease.Leave, next => then = next, () => holder = Expect()), patience)
                : await ReplaceForRestartAsync(heard, rules, run, through, of, null, next => then = next, () => holder = Expect());
        }
        finally { if (rules.OneAtATime) Disown(); }
        // What a failure hands on (a recovery begun) takes the expectation over before this restart's ends.
        if (then is { } handOn) await handOn();
        if (holder is { } held) Unexpect(held);
        heard.Heard(new HelperRecoveryNote.Restarted(run, code));
        if (code is null) heard.Reconnected();
        return code;
    }

    private async Task<string?> ReplaceForRestartAsync(IHelperRecoverable heard, HelperRecoveryPolicy rules, HelperRecoveryRun run, string? through,
        HelperConnection? of, Action? leaveStart, Action<Func<Task>> handOn, Action expect)
    {
        if (RestartRefusal(self: true) is { } refused) return refused;
        // The helper this restart is for: what the service probes is for it alone. A helper put in place or stopped since
        // is not this restart's to seal, and comes first: what refuses the restart then (a recovery under way, the budget
        // it took) is that change's.
        var prepared = slot.Current;
        string? Moved(HelperConnection? current) => ReferenceEquals(current, prepared) ? null : of is null ? HelperSlot.Busy : HelperSlot.Superseded;
        if (of is not null && !ReferenceEquals(prepared, of)) return HelperSlot.Superseded;
        if (await heard.ProbeSessionAsync(prepared) is { } unusable) return unusable;
        // The probe can take a while (a save, a read): anything could have changed meanwhile.
        if ((Moved(slot.Current) ?? RestartRefusal(self: true)) is { } later) return later;
        HelperRecoveryTaken taken = default;
        return await slot.ReplaceAsync(run.Forced, through, async sealedHelper =>
        {
            // Expected from the seal on.
            expect();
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
        },
        // Let go as a stop lets it go, rather than left refusing every call; a service that holds a stopped helper keeps
        // it for its next connect to replace.
        closeSealed: rules.HoldsStopped ? null : async sealedHelper =>
        {
            if (!slot.Release(sealedHelper)) return;
            heard.Heard(new HelperRecoveryNote.LetGo(run, sealedHelper));
            heard.Disconnected();
            try { await sealedHelper.DisposeAsync(); } catch (Exception) { }
        },
        refused: () => { if (rules.RestartSpends) Refund(taken); },
        // Taken where no stop of the helper can come between: a stop either finds the attempt not yet taken or the
        // helper already being restarted. The service's own refusal is asked once more right there: one that lands
        // after the last ask (an account check) would otherwise spend an attempt on a sign-in its resume then declines.
        ready: current => Moved(current) ?? (rules.RestartSpends ? NeedsUser()?.RestartWord(slot.Refusals) ?? TakeForRestart(out taken) : null));
    }

    // The slot's: a helper became ready, measured from the first time it did.
    internal void NoteReady(HelperConnection started)
    {
        if (!ReferenceEquals(ready?.Helper, started)) ready = new(started, Clock.GetUtcNow());
        // Connected: nothing is waiting to reconnect. Whether something will once this helper stops is its stop's.
        EndExpected(null, announce: false);
    }

    // The slot's: put down on purpose, so nothing reconnects it by itself; the service says so in its own words.
    internal void EndExpectedForClose() => EndExpected(null, announce: false);

    // The slot's: closed for good, so a pause under way ends now.
    internal void Close()
    {
        closed.Cancel();
        EndExpectedForClose();
    }

    // The slot's: a helper it adopted stopped. Only the current one's stop is taken, checked and let go (or held) in one
    // step, so a replacement put in place meanwhile is never taken for the one that stopped.
    internal void HelperStopped(HelperConnection stopped, long adoption)
    {
        if (service is not { } heard || policy is not { } rules) return;
        if (!(rules.HoldsStopped ? slot.HoldStopped(stopped) : slot.Release(stopped))) return;
        var at = ready;
        var reached = at is not null && ReferenceEquals(at.Helper, stopped);
        var uptime = reached ? Clock.GetUtcNow() - at!.At : TimeSpan.Zero;
        var declined = Decide(stop: true, reached, uptime, out var attempt);
        // Expected before the stop is heard: the service tells its clients of the stop then, and the account must say
        // reconnecting, not stopped, when a recovery follows.
        long? holder = declined is null ? Expect() : null;
        heard.Heard(new HelperRecoveryNote.Stopped(stopped, uptime, reached, declined));
        heard.Disconnected();
        if (declined is not null)
        {
            heard.Heard(new HelperRecoveryNote.NotBegun(declined, StopReason));
            Declined(declined);
        }
        else Start(heard, new(StopReason), adoption, attempt, holder!.Value);
    }

    // A recovery declined ends the expectation for good, whoever held it: nothing else is coming. Unless the helper never
    // became ready, which its starter (a restore's attempt, a person's connect) ends, or another recovery owns the
    // account and holds the expectation itself.
    private void Declined(string word)
    {
        if (word is not (NeverReady or HelperSlot.Reconnecting)) EndExpected(null, announce: true);
    }

    // Another attempt can't change it: the service's reading of its code, or a failure no code names.
    private bool IsFinal(HelperResumed.Failed failed) => failed.Final || slot.Refusals.Read(failed.Code).Final;

    // Only the person can bring the account back, whether or not a helper is still ready: nothing saved to resume from,
    // or a refusal the service's reading says only a new sign-in changes. No recovery begins and no restart runs.
    private HelperAvailability? NeedsUser() => HelperAvailability.Stopped(Facts(), slot.Refusals);

    // Why no recovery begins, in this order, or null with its first attempt taken.
    private string? Decide(bool stop, bool reached, TimeSpan uptime, out int attempt)
    {
        attempt = 0;
        var rules = policy!;
        if (rules.Tries == HelperRecoveryTries.OnNextRead) return NextRead;
        if (slot.IsClosing) return HelperSlot.Closing;
        if (stop && !reached && !rules.RecoversUnready) return NeverReady;
        if (NeedsUser() is not null) return Refused;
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

    private void Start(IHelperRecoverable heard, HelperRecoveryRun run, long baseline, int attempt, long holder)
    {
        Interlocked.Increment(ref running);
        heard.Heard(new HelperRecoveryNote.Began(run));
        _ = RunAsync(heard, run, baseline, attempt, holder);
    }

    // Every end of a run ends its expectation, a once-per-stop attempt that failed included: that one waits for the next
    // stop with nothing coming.
    private async Task RunAsync(IHelperRecoverable heard, HelperRecoveryRun run, long baseline, int attempt, long holder)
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
                        if (IsFinal(failed)) { heard.Heard(new HelperRecoveryNote.GaveUp(run, Used, last)); return; }
                        break;
                }
                if ((attempt = Take(++tries)) == 0) { heard.Heard(new HelperRecoveryNote.GaveUp(run, Used, last ?? Spent)); return; }
            }
        }
        finally
        {
            // Ended before the run stops counting as running, so a run no longer running has said whether anything is
            // still coming.
            Unexpect(holder);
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
            if (used >= attempts) return 0;
            return ++used;
        }
    }

    private void StartOver()
    {
        used = 0;
        era++;
    }

    // Whether the helper ready now has been ready long enough to give the budget back.
    private bool CurrentEarned()
    {
        var at = ready;
        return policy?.GivenBackAfter is { } after && slot.ReadyHelper is { } current && at is not null && ReferenceEquals(at.Helper, current)
            && Clock.GetUtcNow() - at.At > after;
    }
}
