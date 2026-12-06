using System.Text.Json;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Helpers;

/// <summary>Where a service's current helper stands. One state at a time; <see cref="HelperSlot"/> makes every
/// move.</summary>
internal enum HelperState
{
    /// <summary>Nothing takes calls: no helper yet, one still starting, or one that stopped and is held until a connect
    /// replaces it.</summary>
    Down,
    /// <summary>The current helper takes calls.</summary>
    Ready,
    /// <summary>A restart has closed the helper off and is putting another in its place. Nothing new goes to the old
    /// one, so a send waits for, or is refused until, its replacement rather than reaching a helper that drops it
    /// unwritten.</summary>
    Restarting,
}

/// <summary>
/// Whether the service is being put down on purpose, apart from its helper's state: a closing service still answers
/// on a ready helper until its close lets the helper go, and only refuses to start or recover one.
/// </summary>
internal enum HelperClosing
{
    Open,
    /// <summary>A sign-out, a quit or a hold: only a start somebody asked for opens it again, never a
    /// recovery.</summary>
    Closing,
    /// <summary>For good: the backend disposed, or its host stopping.</summary>
    Closed,
}

/// <summary>
/// One service's helper as its backend holds it: which helper is current, the lock a connect holds while it replaces
/// one, the state that helper is in (<see cref="HelperState"/>) and whether the service is being put down
/// (<see cref="HelperClosing"/>), how a helper comes to be running (started with its scope, its events adopted,
/// greeted), and a restart's seal-then-replace. It owns the rules the services' restarts share: the order a restart is
/// refused in (<see cref="RefuseRestart"/>), the start lock a restart holds (<see cref="RestartHoldingAsync"/>), and the
/// order an account's health is asked in (<see cref="Health"/>), and what happens when a helper stops by itself
/// (<see cref="Recovery"/>). The backend supplies what only it knows: its own refusal steps, its restart, which reads
/// its saved session and connects from it, its recovery's resume, and its account's facts.
/// </summary>
/// <remarks>
/// Connection health's Restart is this slot (<see cref="IHelperRestartTarget"/>): the sends in flight and the mark are
/// read from whichever helper is current. Each Voice account has a slot of its own (GoogleVoiceAccount).
/// </remarks>
internal sealed class HelperSlot(string name, string executable, int protocol, Func<Exception> outOfDate, string? arguments = null) : IHelperRestartTarget
{
    // The refusals every service gives in these words (HelperRestarts.Describe words them for a person).
    public const string NotSignedIn = "not_signed_in";
    public const string Closing = "closing";
    public const string Busy = HelperRestarts.Busy;
    public const string Reconnecting = "reconnecting";

    private readonly object sync = new();
    private readonly SemaphoreSlim startLock = new(1, 1);
    private volatile HelperConnection? current;
    private volatile HelperState state;
    private volatile HelperClosing closing;
    // Counts every change to the current helper or its state, under the lock: a restart that has to put things back
    // does so only when nothing moved meanwhile.
    private long moves;
    // Counts every helper put in place: a recovery stands aside once another was put in place after the one it
    // recovers.
    private long adoptions;
    private HelperRecovery? recovery;
    // A slot no backend serves (a Voice account's: its restart is the key's) restarts nothing.
    private Func<string?> refusal = () => "not_started";
    private Func<bool, string?, Task<string?>> restart = (_, _) => Task.FromResult<string?>("not_started");

    /// <summary>Where its helpers come from: the executable beside the application, or the harness's
    /// stand-in.</summary>
    public IHelperLauncher Launcher { get; set; } = HelperProcesses.Launcher;
    /// <summary>The fixed word the restart log names this helper by: google_messages, messenger, instagram or
    /// gvoice.</summary>
    public string Name => name;
    /// <summary>What happens when a helper stops by itself: the budget, the pacing and the recovery.</summary>
    public HelperRecovery Recovery => LazyInitializer.EnsureInitialized(ref recovery, () => new(this));
    // Read without the lock: a recovery asks whether it has moved since a number it was given under it.
    internal long Adoptions => Interlocked.Read(ref adoptions);
    /// <summary>The protocol this build speaks with the helper, as its hello says it.</summary>
    public int Protocol => protocol;
    /// <summary>Whether the helper is installed where it is started from.</summary>
    public bool Installed => Launcher.Installed(executable);

    /// <summary>The helper calls go to now, or null.</summary>
    public HelperConnection? Current => current;
    public HelperState State => state;
    public bool IsReady => state == HelperState.Ready;
    /// <summary>The current helper while it is ready, read in one step, or null.</summary>
    public HelperConnection? ReadyHelper { get { lock (sync) return state == HelperState.Ready ? current : null; } }
    public bool IsRestarting => state == HelperState.Restarting;
    /// <summary>Put down on purpose, for now or for good.</summary>
    public bool IsClosing => closing != HelperClosing.Open;
    public bool IsClosed => closing == HelperClosing.Closed;
    public bool IsCurrent(HelperConnection helper) => ReferenceEquals(current, helper);

    /// <summary>
    /// Raised after the current helper changed: one put in place, or the one there let go (closed, stopped, replaced),
    /// with the helper that stopped being current, or null when there was none. Raised on the thread that made the
    /// change, outside the slot's lock, so it can arrive after a later change: a listener compares helpers rather than
    /// taking it as news of now.
    /// </summary>
    public event Action<HelperConnection?>? Changed;

    /// <summary>The backend's part of Connection health's Restart: why it may not run now, and the restart itself.
    /// Given once, as the backend is built.</summary>
    public void Serve(Func<string?> refusal, Func<bool, string?, Task<string?>> restart)
    {
        this.refusal = refusal;
        this.restart = restart;
    }

    /// <summary>
    /// Why a restart may not run now, in the order the services share: nothing saved to connect from
    /// (<see cref="NotSignedIn"/>), the service being put down (<see cref="Closing"/>), the service's own sign-in step
    /// (<paramref name="signIn"/>, its word), a start under way (<see cref="Busy"/>: the start lock held, or
    /// <paramref name="starting"/> for a service that says so itself), then a recovery of its own under way
    /// (<see cref="Reconnecting"/>). Null when it may run.
    /// </summary>
    public string? RefuseRestart(bool signedIn, string? signIn = null, bool? starting = null, bool recovering = false) =>
        !signedIn ? NotSignedIn
        : IsClosing ? Closing
        : signIn is not null ? signIn
        : (starting ?? Entered) ? Busy
        : recovering ? Reconnecting
        : null;

    /// <summary>
    /// A restart under the start lock: refused as <paramref name="refusal"/> answers, then the lock taken before anything
    /// is sealed and held until <paramref name="restart"/> ends. Taken only at its connect instead, a start already
    /// holding it could finish first and put in a helper that the restart then closed, under a send begun on it after
    /// the seal. <see cref="Busy"/>, with nothing run, while a start holds it beyond <paramref name="patience"/>. A
    /// restart whose connect takes the lock its own way lets it go early through the lease it is given.
    /// </summary>
    public async Task<string?> RestartHoldingAsync(Func<string?> refusal, Func<StartLease, Task<string?>> restart, TimeSpan patience = default)
    {
        if (refusal() is { } refused) return refused;
        if (!await startLock.WaitAsync(patience)) return Busy;
        var lease = new StartLease(this);
        try { return await restart(lease); }
        finally { lease.Leave(); }
    }

    /// <summary>The start lock as a restart holds it: let go once, early or as the restart ends.</summary>
    internal sealed class StartLease(HelperSlot slot)
    {
        private int left;
        public void Leave()
        {
            if (Interlocked.Exchange(ref left, 1) == 0) slot.Leave();
        }
    }

    /// <summary>
    /// An account's health beside its helper, asked in the order the services share: connected; nothing saved to
    /// connect (not set up); stopped until the person signs in again, and why (<paramref name="waitsOnSignIn"/>, an
    /// <see cref="AccountHealthReasons"/> word, or null); otherwise reconnecting while <paramref name="retrying"/> says
    /// something will connect it again by itself, and gave up when nothing will. A later question is not asked once an
    /// earlier one answers.
    /// </summary>
    public static AccountHealth Health(bool connected, Func<bool> saved, Func<string?> waitsOnSignIn, Func<bool> retrying) =>
        connected ? AccountHealth.Connected
        : !saved() ? AccountHealth.NotSetUp
        : waitsOnSignIn() is { } reason ? AccountHealth.WaitsOnSignIn(reason)
        : retrying() ? AccountHealth.Reconnecting
        : AccountHealth.GaveUp;

    // The lock a connect holds while it replaces the helper, and a restart while it decides to.

    public Task EnterAsync(CancellationToken cancellationToken = default) => startLock.WaitAsync(cancellationToken);
    public bool TryEnter() => startLock.Wait(0);
    public void Leave() => startLock.Release();
    /// <summary>Whether a connect (or anything else that replaces the helper) holds the lock now.</summary>
    public bool Entered => startLock.CurrentCount == 0;

    /// <summary>
    /// Starts a helper with the connection scope it serves, adopts it as the current one with its events, and greets
    /// it. A hello that names another protocol, or none, is refused in the service's words before anything else is
    /// asked of it, and the helper stays current for the caller's cleanup to close. A backend with checks of its own
    /// between the adoption and the hello makes the three steps itself.
    /// </summary>
    public async Task<HelperConnection> StartAsync(string? scope, IReadOnlyDictionary<string, string>? environment, HelperEvents events,
        CancellationToken cancellationToken)
    {
        var started = await LaunchAsync(scope, environment, cancellationToken);
        Adopt(started, events);
        await GreetAsync(started, cancellationToken);
        return started;
    }

    /// <summary>
    /// Puts a started helper in place as the current one. Its events reach the backend only while it is current. Its end
    /// goes to <see cref="Recovery"/>, which takes it only while it is the current helper's. A helper that has ended and
    /// that the slot no longer holds once its end was heard is closed, as one its backend closes is, so it leaves the
    /// live helpers (HelperConnection.LiveCount); one held (HelperRecoveryPolicy.HoldsStopped) is closed by whatever
    /// replaces it.
    /// </summary>
    public void Adopt(HelperConnection started, HelperEvents events)
    {
        if (events.Received is { } received) started.Received += (kind, data) => { if (IsCurrent(started)) received(started, kind, data); };
        // A typing frame arrives on both events (HelperConnection's pump): Instagram takes it from Typing, Google
        // Messages and Messenger from Received with their other events. Either way it comes with the helper that sent
        // it.
        if (events.Typing is { } typing) started.Typing += data => { if (IsCurrent(started)) typing(started, data); };
        // Numbered as it is put in place: read when the stop arrived, a replacement put in place meanwhile would lend the
        // recovery its own number, and the recovery would close it.
        long adoption;
        lock (sync) adoption = ++adoptions;
        started.Disconnected += () =>
        {
            // Closed even when the backend fails while hearing the end: a helper it let go before failing is still let
            // go.
            try { Recovery.HelperStopped(started, adoption); }
            finally
            {
                // A helper its owner already closed, or is closing, is closed once: a close is shared. Run off this
                // thread, which is the helper's own pump (the close waits for it to finish) or a close of the same
                // helper that raised the end inline before its close was recorded as under way. A close that fails is
                // dropped, as every owner's close of its helper drops it: the connection writes its own exit line.
                if (!IsCurrent(started)) _ = Task.Run(async () => { try { await started.DisposeAsync(); } catch (Exception) { } });
            }
        };
        HelperConnection? replaced;
        lock (sync) { replaced = current; current = started; moves++; }
        Changed?.Invoke(replaced);
    }

    /// <summary>
    /// Starts a helper that is nobody's current one (a renewal's), with the connection scope it serves when it has one:
    /// only a scoped helper is a service's own in Connection health (HelperConnection.Scope). Nothing has been said to
    /// it yet.
    /// </summary>
    public async Task<HelperConnection> LaunchAsync(string? scope, IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken)
    {
        var started = await Launcher.StartAsync(executable, arguments, environment, cancellationToken);
        if (scope is not null) started.Scope = scope;
        return started;
    }

    /// <summary>The helper's hello. One that names another protocol, or none, is refused in the service's
    /// words.</summary>
    public async Task GreetAsync(HelperConnection helper, CancellationToken cancellationToken)
    {
        var hello = await helper.CallAsync("hello", null, cancellationToken);
        if (hello.ValueKind != JsonValueKind.Object || !hello.TryGetProperty("protocol", out var spoken)
            || spoken.ValueKind != JsonValueKind.Number || !spoken.TryGetInt32(out var said) || said != protocol) throw outOfDate();
    }

    /// <summary>The started helper is ready for calls: true when it is still the current one. A restart's replacement
    /// ends the restart this way.</summary>
    public bool MarkReady(HelperConnection started)
    {
        lock (sync)
        {
            if (!ReferenceEquals(current, started)) return false;
            state = HelperState.Ready;
            moves++;
            Recovery.NoteReady(started);
            return true;
        }
    }

    /// <summary>The current helper stops taking calls (it stopped answering, the service refused it) while it is kept.
    /// Only a ready helper goes down: a restart keeps its own state.</summary>
    public void MarkDown()
    {
        lock (sync)
        {
            moves++;
            if (state == HelperState.Ready) state = HelperState.Down;
        }
    }

    /// <summary>As <see cref="MarkDown()"/>, only while <paramref name="expected"/> is the current helper, checked and
    /// marked in one step: true when it was. A replacement put in place meanwhile is never marked down as the one that
    /// failed.</summary>
    public bool MarkDown(HelperConnection expected)
    {
        lock (sync)
        {
            if (!ReferenceEquals(current, expected)) return false;
            moves++;
            if (state == HelperState.Ready) state = HelperState.Down;
            return true;
        }
    }

    /// <summary>Lets the current helper go, for its owner to close: returns it, or null when there was none.</summary>
    public HelperConnection? Release()
    {
        HelperConnection? released;
        lock (sync)
        {
            released = current;
            if (released is null) return null;
            current = null;
            moves++;
            if (state == HelperState.Ready) state = HelperState.Down;
        }
        Changed?.Invoke(released);
        return released;
    }

    /// <summary>Lets <paramref name="expected"/> go only while it is the current helper, checked and cleared in one
    /// step: a replacement put in place meanwhile is never cleared as the one that stopped.</summary>
    public bool Release(HelperConnection expected)
    {
        lock (sync)
        {
            if (!ReferenceEquals(current, expected)) return false;
            current = null;
            moves++;
            if (state == HelperState.Ready) state = HelperState.Down;
        }
        Changed?.Invoke(expected);
        return true;
    }

    /// <summary>Put down on purpose: automatic starts and recoveries are refused until <see cref="Reopen"/>.</summary>
    public void BeginClosing()
    {
        lock (sync) if (closing == HelperClosing.Open) closing = HelperClosing.Closing;
    }

    /// <summary>A start somebody asked for opens a closing slot again; false, with nothing changed, once it is closed
    /// for good.</summary>
    public bool Reopen()
    {
        lock (sync)
        {
            if (closing == HelperClosing.Closed) return false;
            closing = HelperClosing.Open;
            return true;
        }
    }

    /// <summary>Put down for good: nothing opens it again. True for the call that did it, false once it already
    /// was.</summary>
    public bool CloseForGood()
    {
        lock (sync)
        {
            if (closing == HelperClosing.Closed) return false;
            closing = HelperClosing.Closed;
        }
        Recovery.Close();
        return true;
    }

    /// <summary>
    /// Seal-then-replace, a restart's middle. The current helper is closed off first
    /// (<see cref="HelperState.Restarting"/>), then sealed. Unforced, only while no call someone else would see is
    /// under way; forced with a mark, only while none has begun since the mark was read; forced alone, whatever is in
    /// flight. When it may not be sealed everything goes back as it was, <paramref name="refused"/> hands back what the
    /// caller took for the restart (in <paramref name="take"/>), and the answer is <see cref="Busy"/>. Otherwise <paramref name="replace"/> puts
    /// another helper in place of the sealed one (or of none) and answers null once connected or a fixed code. When it
    /// failed with the sealed helper still current, that helper is closed by <paramref name="closeSealed"/> rather than
    /// left refusing every call; a service without one replaces it at its next connect. A caller that read or saved
    /// something for one helper first (<paramref name="preparedFor"/>) gets <see cref="Busy"/>, with nothing sealed,
    /// closed, taken or handed back, when another or none is current by then: a start came in meanwhile, or the helper
    /// stopped. <paramref name="take"/> is asked under the slot's lock once the helper is the one prepared for, before
    /// anything is sealed: what the restart spends is taken where no stop of that helper can come between, so a stop
    /// either finds it not yet taken or finds the helper already being restarted. A code it answers ends the restart
    /// with nothing changed.
    /// </summary>
    public async Task<string?> ReplaceAsync(bool force, string? through, Func<HelperConnection?, Task<string?>> replace,
        Func<HelperConnection, Task>? closeSealed = null, Action? refused = null, HelperPreparedFor? preparedFor = null,
        Func<string?>? take = null)
    {
        HelperConnection? sealedHelper;
        HelperState was;
        long movesBefore;
        lock (sync)
        {
            sealedHelper = current;
            if (preparedFor is { } prepared && !ReferenceEquals(sealedHelper, prepared.Helper)) return Busy;
            if (take?.Invoke() is { } spent) return spent;
            was = state;
            state = HelperState.Restarting;
            movesBefore = ++moves;
        }
        if (sealedHelper is not null && !(force ? through is null || sealedHelper.SealThrough(through) : sealedHelper.SealIfIdle()))
        {
            refused?.Invoke();
            // Put back only what this restart changed: a helper that stopped, was let go or went quiet meanwhile keeps
            // what that change gave it, never a ready state with no helper behind it.
            lock (sync)
                if (state == HelperState.Restarting)
                    state = moves == movesBefore && ReferenceEquals(current, sealedHelper) ? was : HelperState.Down;
            return Busy;
        }
        string? code;
        try { code = await replace(sealedHelper); }
        finally
        {
            lock (sync) if (state == HelperState.Restarting) state = HelperState.Down;
        }
        if (code is not null && sealedHelper is not null && closeSealed is not null && IsCurrent(sealedHelper))
            try { await closeSealed(sealedHelper); } catch (Exception) { }
        return code;
    }

    string? IHelperRestartTarget.Refusal() => refusal();
    /// <summary>Contact-visible calls on the current helper still waiting for their answer.</summary>
    public int MutationsInFlight => current?.OwnMutationsInFlight ?? 0;
    /// <summary>Which helper is current and how many contact-visible calls have begun on it
    /// (HelperConnection.OwnMutationMark).</summary>
    public string? Mark => current?.OwnMutationMark;
    public Task<string?> RestartAsync(bool force, string? through = null) => restart(force, through);
}

/// <summary>What a backend hears from its current helper: its events, with the helper they came from, only while it is
/// current. Its end goes to the slot's recovery.</summary>
internal readonly record struct HelperEvents(Action<HelperConnection, string, JsonElement>? Received = null, Action<HelperConnection, JsonElement>? Typing = null);

/// <summary>The helper a restart's caller prepared for (its session saved from it, its successor's session read), or
/// none when there was no helper.</summary>
internal readonly record struct HelperPreparedFor(HelperConnection? Helper);

/// <summary>Where a helper's process comes from: the executable beside the application, or a stand-in.</summary>
internal interface IHelperLauncher
{
    bool Installed(string executable);
    Task<HelperConnection> StartAsync(string executable, string? arguments, IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken);
}
