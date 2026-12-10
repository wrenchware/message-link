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
/// (<see cref="HelperClosing"/>), one connect attempt (<see cref="ConnectAsync{T}"/> and <see cref="AttemptAsync{T}"/>:
/// the account gate, standing aside, the helper started with its scope, its events adopted and greeted, the backend's
/// sign-in, then ready or closed), and a restart's seal-then-replace. It owns the rules the services' restarts share:
/// the start lock a restart holds (<see cref="RestartHoldingAsync"/>) and the account's availability
/// (<see cref="Availability"/>), and every resume of the saved session, the launch's restore, a restart and a recovery, as one
/// run (<see cref="Recovery"/>), which also owns the order a restart is refused and run in. The backend supplies what
/// only it knows: its sign-in steps and failure words, the facts its restart is refused by, its read of the session a
/// restart resumes from, its one resume, and its account's facts.
/// </summary>
/// <remarks>
/// Connection health's Restart is this slot (<see cref="IHelperRestartTarget"/>): the sends in flight and the mark are
/// read from whichever helper is current, and the refusal and the restart are its recovery's. Each Voice account has a
/// slot of its own (GoogleVoiceAccount), whose Restart is asked by the account's key.
/// </remarks>
/// <param name="outOfDate">What a hello naming another protocol, or none, is refused with.</param>
/// <param name="startFailed">What a start the system refused is said as, from its code (HelperStartFailure) and the fields
/// a log line names it by; the backend writes its own line.</param>
internal sealed class HelperSlot(string name, string executable, int protocol, Func<Exception> outOfDate, Func<string, string, Exception> startFailed,
    string? arguments = null) : IHelperRestartTarget
{
    // The refusals every service gives in these words (HelperRestarts.Describe words them for a person).
    public const string NotSignedIn = "not_signed_in";
    public const string Closing = "closing";
    public const string Busy = HelperRestarts.Busy;
    public const string Reconnecting = "reconnecting";
    /// <summary>A sign-in, pairing or renewal of the service's own is under way.</summary>
    public const string SigningIn = "signing_in";
    /// <summary>Only the person can bring the account back by signing in again.</summary>
    public const string NeedsSignIn = "needs_sign_in";
    /// <summary>A service's own restart of one helper found another, or none, current: nothing changed.</summary>
    public const string Superseded = "superseded";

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
    // The helper held current after it stopped (HelperRecoveryPolicy.HoldsStopped), until something replaces it.
    private HelperConnection? heldStopped;
    private HelperRecovery? recovery;

    /// <summary>Where its helpers come from: the executable beside the application, or the harness's
    /// stand-in.</summary>
    public IHelperLauncher Launcher { get; set; } = HelperProcesses.Launcher;
    /// <summary>The fixed word the restart log names this helper by: google_messages, messenger, instagram or
    /// gvoice.</summary>
    public string Name => name;
    /// <summary>Every resume of the saved session (the launch's restore, a restart, and what happens when a helper stops by
    /// itself): the budget, the pacing and the run.</summary>
    public HelperRecovery Recovery => LazyInitializer.EnsureInitialized(ref recovery, () => new(this));
    // Read without the lock: a recovery asks whether it has moved since a number it was given under it.
    internal long Adoptions => Interlocked.Read(ref adoptions);
    /// <summary>The service's reading of its helper's refusal codes: whether an attempt that failed with one is final, and
    /// why the account then waits on the person. Given once, as the backend is built.</summary>
    public HelperRefusals Refusals { get; set; } = HelperRefusals.Unread;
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
    /// Raised after the current helper changed or stopped taking calls: one put in place, or the one there let go
    /// (closed, stopped, replaced), marked down (it stopped, or stopped answering, and is kept) or sealed for a restart,
    /// with the helper that went, or null when there was none. Raised on the thread that made the change, outside the
    /// slot's lock, so it can arrive after a later change: a listener compares helpers rather than taking it as news of
    /// now.
    /// </summary>
    public event Action<HelperConnection?>? Changed;

    /// <summary>
    /// A restart under the start lock: the lock taken before anything is sealed and held until <paramref name="restart"/>
    /// ends. Taken only at its connect instead, a start already holding it could finish first and put in a helper that
    /// the restart then closed, under a send begun on it after the seal. <see cref="Busy"/>, with nothing run, while a
    /// start holds it beyond <paramref name="patience"/>. A restart whose connect takes the lock its own way lets it go
    /// early through the lease it is given.
    /// </summary>
    public async Task<string?> RestartHoldingAsync(Func<StartLease, Task<string?>> restart, TimeSpan patience = default)
    {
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
    /// The account's availability (<see cref="HelperAvailability.Of"/>), the one verdict its health, a send, a read and a
    /// restart's refusal are answered from. The slot owns it because it holds what every answer needs: the helper's
    /// readiness, the facts its backend gives (<see cref="IHelperRecoverable.Facts"/>), the backend's reading of its
    /// refusal codes (<see cref="Refusals"/>) and whether anything will reconnect it (<see cref="ReconnectComing"/>). A
    /// service whose recovery waits for its next read (Google Messages) never gives up.
    /// </summary>
    public HelperAvailability Availability => HelperAvailability.Of(IsReady, Recovery.Facts(), Refusals, ReconnectComing, Recovery.WaitsForNextRead);

    /// <summary>Whether the account will connect without the user: a helper is <see cref="Running"/>, or, unless the
    /// service is being put down, its recovery expects a reconnect (<see cref="HelperRecovery.ReconnectExpected"/>).
    /// What a service asked before it connects waits on, rather than refusing.</summary>
    public bool ReconnectComing => Running || !IsClosing && Recovery.ReconnectExpected;

    /// <summary>A helper is current and has not stopped: one held after it stopped
    /// (<see cref="HelperRecoveryPolicy.HoldsStopped"/>) is no longer running.</summary>
    public bool Running { get { lock (sync) return current is not null && !ReferenceEquals(current, heldStopped); } }

    // The lock a connect holds while it replaces the helper, and a restart while it decides to.

    public Task EnterAsync(CancellationToken cancellationToken = default) => startLock.WaitAsync(cancellationToken);
    public bool TryEnter() => startLock.Wait(0);
    public void Leave() => startLock.Release();
    /// <summary>Whether a connect (or anything else that replaces the helper) holds the lock now.</summary>
    public bool Entered => startLock.CurrentCount == 0;

    /// <summary>
    /// The server's gate on this account (ProviderAccounts): false once the account it serves is removed. Null lets it.
    /// Every connect asks it under the start lock, before its helper starts and again once it has, so a removal that
    /// closed the helper while it started is not followed by a sign-in.
    /// </summary>
    public Func<bool>? MayStart { get; set; }

    private void RefuseMovedAway()
    {
        if (MayStart?.Invoke() == false) throw new InvalidOperationException("account_moved_away");
    }

    /// <summary>
    /// A connect under the start lock. The account gate is asked first. An <paramref name="automatic"/> connect (a resume
    /// run's attempt) then stands aside: <see cref="HelperEntry.Closing"/> while the service is being put down, since it
    /// never undoes a close somebody asked for, and <see cref="HelperEntry.StoodAside"/> when the attempt says a helper
    /// it must not replace is in place (<see cref="HelperRecoveryAttempt.Superseded"/>), since replacing it would cut off
    /// a send begun on it and sign the account in a second time. For a recovery that is a helper put in place since the
    /// stop it recovers; for the launch restore, any; with no attempt, any. Both are asked here because whoever held the
    /// lock first may have put its helper in place after the caller last looked. Otherwise <paramref name="locked"/> runs
    /// under the lock: the backend reads what it signs in with and makes its <see cref="AttemptAsync{T}"/>. A restart's
    /// attempt already holds the lock (<see cref="HelperRecoveryAttempt.HoldsStart"/>), so its part runs under that one,
    /// still refused for a close.
    /// </summary>
    public async Task<HelperConnect<T>> ConnectAsync<T>(bool automatic, HelperRecoveryAttempt? recovery, Func<Task<T>> locked,
        CancellationToken cancellationToken)
    {
        if (recovery is { HoldsStart: true })
        {
            RefuseMovedAway();
            return IsClosing ? new(HelperEntry.Closing, default) : new(HelperEntry.Entered, await locked());
        }
        await EnterAsync(cancellationToken);
        try
        {
            RefuseMovedAway();
            if (automatic && IsClosing) return new(HelperEntry.Closing, default);
            if (automatic && (recovery is { } attempt ? attempt.Superseded : current is not null)) return new(HelperEntry.StoodAside, default);
            return new(HelperEntry.Entered, await locked());
        }
        finally { Leave(); }
    }

    /// <summary>
    /// One connect attempt, made under the start lock (a <see cref="ConnectAsync{T}"/>'s, or a restart's), in the order
    /// every service shares. A helper missing from the install is refused before anything changes. Then the account
    /// gate; the current helper let go (<see cref="HelperAttempt{T}.Close"/>); a close somebody asked for wins over an
    /// automatic attempt, and a start somebody asked for opens it again, but never once closed for good. The helper is
    /// started, adopted and greeted, with the gate and the close asked again once it has started, since either may have
    /// come while it started and found no helper to close. The backend's sign-in steps follow
    /// (<see cref="HelperAttempt{T}.SignIn"/>), and the helper is ready only if it is still the current one and nothing
    /// closed the service meanwhile: a helper that stopped during the sign-in is no connection, whatever its calls
    /// answered. When the attempt fails, the helper it let in is closed, and a start the system refused is said in the
    /// service's words.
    /// </summary>
    public async Task<T> AttemptAsync<T>(HelperAttempt<T> attempt, CancellationToken cancellationToken)
    {
        if (!Installed) throw startFailed(HelperStartFailure.Missing, $"reason={HelperStartFailure.Missing} win32=none");
        var close = attempt.Close ?? CloseCurrentAsync;
        HelperConnection? started = null;
        var stopped = false;
        try
        {
            RefuseMovedAway();
            await close();
            if (attempt.Automatic ? IsClosing : !Reopen()) throw new OperationCanceledException("The helper is closing.");
            if (attempt.BeforeLaunch is { } beforeLaunch) await beforeLaunch();
            started = await LaunchAsync(attempt.Scope, attempt.Environment, cancellationToken);
            // Heard before anything is asked of it. A service that holds a stopped helper
            // (HelperRecoveryPolicy.HoldsStopped) keeps it current, so being current alone does not say it still runs.
            started.Disconnected += () => Volatile.Write(ref stopped, true);
            Adopt(started, attempt.Events);
            RefuseMovedAway();
            StillOpen(started);
            await GreetAsync(started, cancellationToken);
            var signedIn = await attempt.SignIn(started, cancellationToken);
            lock (sync)
            {
                if (Volatile.Read(ref stopped) || !ReferenceEquals(current, started)) throw new IOException("Helper disconnected.");
                if (closing != HelperClosing.Open) throw new OperationCanceledException("The helper is closing.");
                MarkReady(started);
            }
            return signedIn;
        }
        catch (Exception failure)
        {
            // Only the attempt's own helper, or the one it was replacing when it failed before starting another: one
            // that stopped or was let go meanwhile has been closed by whoever let it go.
            if (started is null || IsCurrent(started))
                try { await close(); } catch (Exception) { }
            if (HelperStartFailure.Code(failure) is { } code) throw startFailed(code, HelperStartFailure.Fields(failure));
            throw;
        }
    }

    /// <summary>Throws when the service is being put down or <paramref name="started"/> is no longer the current helper:
    /// a sign-in step's check that it still has a helper to sign in.</summary>
    public void StillOpen(HelperConnection started)
    {
        if (IsClosing || !IsCurrent(started)) throw new OperationCanceledException("The helper is closing.");
    }

    // An attempt's letting go of the current helper when its backend has nothing of its own to do around it.
    private async Task CloseCurrentAsync()
    {
        if (Release() is { } released) await released.DisposeAsync();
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
    private async Task GreetAsync(HelperConnection helper, CancellationToken cancellationToken)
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

    /// <summary>The current helper stops taking calls (it stopped answering, the service refused it) while it is kept,
    /// which is a change of it (<see cref="Changed"/>). Only a ready helper goes down: a restart keeps its own
    /// state.</summary>
    public void MarkDown()
    {
        HelperConnection? down;
        lock (sync)
        {
            moves++;
            if (state == HelperState.Ready) state = HelperState.Down;
            down = current;
        }
        if (down is not null) Changed?.Invoke(down);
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
        }
        Changed?.Invoke(expected);
        return true;
    }

    /// <summary>As <see cref="MarkDown(HelperConnection)"/> for a helper that stopped and is held until something
    /// replaces it: it is no longer <see cref="Running"/>.</summary>
    internal bool HoldStopped(HelperConnection stopped)
    {
        lock (sync)
        {
            if (!ReferenceEquals(current, stopped)) return false;
            moves++;
            if (state == HelperState.Ready) state = HelperState.Down;
            heldStopped = stopped;
        }
        Changed?.Invoke(stopped);
        return true;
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

    /// <summary>Put down on purpose: automatic starts and recoveries are refused until <see cref="Reopen"/>, and no
    /// reconnect is expected.</summary>
    public void BeginClosing()
    {
        lock (sync) if (closing == HelperClosing.Open) closing = HelperClosing.Closing;
        Recovery.EndExpectedForClose();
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
    /// Seal-then-replace, a restart's middle (HelperRecovery.RestartAsync runs it). <paramref name="ready"/> is asked
    /// first, under the slot's lock, with the current helper: a code it answers ends the restart with nothing changed,
    /// and what the restart spends is taken there, where no stop of that helper can come between, so a stop either finds
    /// it not yet taken or finds the helper already being restarted. The current helper is then closed off
    /// (<see cref="HelperState.Restarting"/>) and sealed. Unforced, only while no call someone else would see is under
    /// way; forced with a mark, only while none has begun since the mark was read; forced alone, whatever is in flight.
    /// When it may not be sealed everything goes back as it was, <paramref name="refused"/> hands back what
    /// <paramref name="ready"/> took, and the answer is <see cref="Busy"/>. Otherwise the sealed helper stops taking calls
    /// (<see cref="Changed"/>) and <paramref name="replace"/> puts another helper in place of it (or of none), answering
    /// null once connected or a fixed code. When it failed with the sealed helper still current, that helper goes to
    /// <paramref name="closeSealed"/>; without one it is kept, down, for the next connect to replace.
    /// </summary>
    public async Task<string?> ReplaceAsync(bool force, string? through, Func<HelperConnection?, Task<string?>> replace,
        Func<HelperConnection, Task>? closeSealed = null, Action? refused = null, Func<HelperConnection?, string?>? ready = null)
    {
        HelperConnection? sealedHelper;
        HelperState was;
        long movesBefore;
        lock (sync)
        {
            sealedHelper = current;
            if (ready?.Invoke(sealedHelper) is { } stop) return stop;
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
        if (sealedHelper is not null) Changed?.Invoke(sealedHelper);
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

    /// <summary>Why Connection health's Restart may not run now (HelperRecovery.RestartRefusal), or null.</summary>
    public string? RestartRefusal() => Recovery.RestartRefusal();
    string? IHelperRestartTarget.Refusal() => RestartRefusal();
    /// <summary>Contact-visible calls on the current helper still waiting for their answer.</summary>
    public int MutationsInFlight => current?.OwnMutationsInFlight ?? 0;
    /// <summary>Which helper is current and how many contact-visible calls have begun on it
    /// (HelperConnection.OwnMutationMark).</summary>
    public string? Mark => current?.OwnMutationMark;
    /// <summary>Connection health's Restart (HelperRecovery.RestartAsync): somebody asked for it.</summary>
    public Task<string?> RestartAsync(bool force, string? through = null) => Recovery.RestartAsync(HelperRecovery.ByUser, force, through);
}

/// <summary>How far a <see cref="HelperSlot.ConnectAsync{T}"/> got: its locked part ran, or it stood aside for another
/// start's helper or for a close.</summary>
internal enum HelperEntry { Entered, StoodAside, Closing }

/// <summary>A <see cref="HelperSlot.ConnectAsync{T}"/>'s answer: what its locked part returned, when it ran.</summary>
internal readonly record struct HelperConnect<T>(HelperEntry Entry, T? Value);

/// <summary>
/// One connect attempt's own parts (<see cref="HelperSlot.AttemptAsync{T}"/>): the backend's sign-in steps on the
/// started helper (login, session, save, connect, the first list read) and what they return; the connection scope and
/// environment it starts with and the events it hears; whether it is automatic (a launch restore, a recovery, a
/// restart), which never opens a close somebody asked for; the backend's own letting go of the current helper, before
/// the start and when the attempt fails (null: let go and closed); and what the backend resets once the old helper is
/// gone and before the new one starts.
/// </summary>
internal sealed record HelperAttempt<T>(Func<HelperConnection, CancellationToken, Task<T>> SignIn)
{
    public string? Scope { get; init; }
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
    public HelperEvents Events { get; init; }
    public bool Automatic { get; init; }
    public Func<Task>? Close { get; init; }
    public Func<Task>? BeforeLaunch { get; init; }
}

/// <summary>What a backend hears from its current helper: its events, with the helper they came from, only while it is
/// current. Its end goes to the slot's recovery.</summary>
internal readonly record struct HelperEvents(Action<HelperConnection, string, JsonElement>? Received = null, Action<HelperConnection, JsonElement>? Typing = null);

/// <summary>Where a helper's process comes from: the executable beside the application, or a stand-in.</summary>
internal interface IHelperLauncher
{
    bool Installed(string executable);
    Task<HelperConnection> StartAsync(string executable, string? arguments, IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken);
}
