using MessageLink.Core.Services;
using MessageLink.App.Services.Helpers;

namespace MessageLink.App.Services.Instagram;

// Connection health's Restart. It is the recovery a helper that stopped by itself gets — the saved session resumed, as
// launch does — and it spends that recovery's budget: three sign-ins, back only once a helper has stayed connected two
// minutes. A session Instagram refused, after an account check above all, is never put to it again from here.
internal sealed partial class InstagramBackend
{
    // Why the last start failed, when only the user can change that answer. Cleared by a connection that succeeds.
    private volatile string? startRefused;

    /// <summary>This backend's helper: the one current now, its state, and Connection health's Restart of it.</summary>
    internal HelperSlot Helper { get; }

    /// <summary>What a connected helper's uptime is measured by, which decides when the recovery budget comes back;
    /// the checks age it.</summary>
    internal TimeProvider UptimeClock { get; set; } = TimeProvider.System;

    /// <summary>Why a restart may not run now, as a fixed word, or null when it may. Takes nothing from the
    /// budget.</summary>
    internal string? RestartRefusal()
    {
        var (reached, uptime) = Uptime();
        return Refusal() ?? Budget(recovery => recovery.RefuseUser(reached, uptime, RefusedWith()));
    }

    /// <summary>
    /// Stops the helper and resumes the saved session. Null once reconnected, HelperRestarts.Busy when a send began
    /// before the helper could be stopped (nothing stopped, nothing spent), or the fixed code it failed or was refused
    /// with.
    /// </summary>
    internal async Task<string?> RestartAsync(bool force, string? through = null)
    {
        if (Refusal() is { } refusal) return refusal;
        // The start lock, held from before anything is sealed until the resume is done, as Messenger's and Google
        // Messages' restarts hold theirs. Taken only at the resume, a start already holding it could finish first and
        // put in a helper that the resume then closed, under a send begun on it after the seal.
        if (!Helper.TryEnter()) return HelperSlot.Busy;
        var resumed = false;
        ReconnectExpected? expected = null;
        var shown = -1;
        HelperConnection? current = null;
        try
        {
            current = helper;
            // Asked now, taken only as the helper is sealed (take, below): while the session is saved and read the
            // budget holds nothing of this restart's, so a stop of the helper meanwhile is recovered exactly as it would
            // be with no restart at all.
            var (reached, uptime) = Uptime();
            if (Budget(recovery => recovery.RefuseUser(reached, uptime, RefusedWith())) is { } spent) return spent;
            var used = 0;
            InstagramAttempt attempt = default;
            if (current is not null)
            {
                // Where the next connection resumes from, as the helper holds it now: the save quitting makes, for the
                // same reason. A read, answered from memory.
                if (IsConnected)
                {
                    using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    if (!await ResaveSessionAsync(current, "restart", bound.Token)) InstagramLog.Write("instagram session not saved after=restart");
                }
                // The session the new helper resumes from must be readable before the old one is closed off: otherwise
                // the resume gives up before starting anything, and the closed-off helper would be left refusing every
                // call.
                var (probe, problem) = await store.ReadSessionAsync();
                if (probe is null) return InstagramConnectionFailure.SavedSession(problem);
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(probe);
            }
            // A resume that failed before its start closed anything (the helper file gone, an account check, a held
            // refusal) leaves the closed-off helper current: it is closed rather than left refusing every call while
            // Settings says reconnecting.
            return await Helper.ReplaceAsync(force, through, async _ =>
            {
                resumed = true;
                expected = ExpectReconnect();
                InstagramLog.Write($"instagram helper restart by=user attempt={used} forced={force}");
                try
                {
                    // automatic: a close somebody asked for (signing out, quitting) still wins over this.
                    shown = await ResumeLockedAsync(StartLockedAsync, automatic: true, CancellationToken.None);
                    // It changed between the look above and the resume.
                    if (shown < 0) return InstagramConnectionFailure.SavedSession(SavedSessionProblem);
                    InstagramLog.Write($"instagram helper restarted conversations={shown}");
                    return null;
                }
                catch (Exception failure)
                {
                    var code = InstagramConnectionFailure.Code(failure);
                    InstagramLog.Write($"instagram helper restart failed code={code}");
                    return code;
                }
            }, CloseSealedAsync, refused: () => { lock (recovery) recovery.Refund(attempt); },
                // The session was saved from, and probed for, this helper: one that stopped meanwhile is not sealed, and
                // this restart stops nothing and takes nothing.
                preparedFor: new(current),
                take: () =>
                {
                    // Under the slot's lock with the helper still current: its stop comes after this, and finds it
                    // being restarted.
                    var (reachedNow, uptimeNow) = Uptime();
                    lock (recovery)
                    {
                        if (recovery.TakeForUser(reachedNow, uptimeNow, RefusedWith(), out attempt) is { } refused) return refused;
                        used = recovery.Used;
                        return null;
                    }
                });
        }
        finally
        {
            // The helper prepared for stopped by itself while this held the start lock, and nothing was resumed: its
            // recovery, which stands aside for a start holding the lock, resumes once this lets it go, on its own
            // attempt and schedule (RecoverAsync).
            if (!resumed && current is not null && !Helper.IsCurrent(current)) handedBack = current;
            LeaveAfterResume(shown);
            if (expected is { } ours && !IsConnected) ReconnectEnded(ours);
        }
    }

    // The closed-off helper of a restart whose resume gave up before starting anything: closed as a start would close
    // it, under the start lock the restart holds, and only if it is still the current one.
    private async Task CloseSealedAsync(HelperConnection sealedHelper)
    {
        if (Helper.IsCurrent(sealedHelper)) await CloseCoreAsync();
    }

    private string? Refusal()
    {
        if (!store.HasSession) return HelperSlot.NotSignedIn;
        if (Helper.IsClosing) return HelperSlot.Closing;
        // A start already under way: a sign-in, the launch restore, a Reconnect or a recovery.
        if (Helper.Entered) return HelperSlot.Busy;
        if (helper is null && reconnectComing) return HelperSlot.Reconnecting;
        return null;
    }

    // The account's health beside its helper. A refusal kept across runs (HeldCode) still says why after a server
    // restart, though nothing is tried again and so nothing is refused again.
    internal AccountHealth Health
    {
        get
        {
            if (IsConnected) return AccountHealth.Connected;
            if (!HasSavedSession) return AccountHealth.NotSetUp;
            if (RefusedWith() is { } code) return AccountHealth.WaitsOnSignIn(InstagramConnectionFailure.Settled(code) switch
            {
                InstagramSettled.AccountCheck => AccountHealthReasons.AccountCheck,
                InstagramSettled.Suspended => AccountHealthReasons.AccountSuspended,
                _ when code.StartsWith("saved_session", StringComparison.Ordinal) => AccountHealthReasons.SessionUnreadable,
                _ => AccountHealthReasons.SignedOut,
            });
            // A saved session that can't be opened here: only a new sign-in replaces it.
            if (SavedSessionProblem is not null) return AccountHealth.WaitsOnSignIn(AccountHealthReasons.SessionUnreadable);
            return InstagramWaiting.Waits(helper is not null, reconnectComing, Helper.IsClosing, null) ? AccountHealth.Reconnecting : AccountHealth.GaveUp;
        }
    }

    // What stopped the last connection, when only the user can change it: the poll's refusal, the realtime
    // connection's, or a start's.
    private string? RefusedWith()
    {
        string? state;
        lock (realtimeGate) state = realtimeState;
        return refused ?? startRefused ?? HeldCode ?? (InstagramConnectionFailure.NeedsUser(state) ? state : null);
    }

    private (bool Reached, TimeSpan Uptime) Uptime()
    {
        var since = readySince;
        var reached = IsConnected && since is not null && ReferenceEquals(since.Helper, helper);
        return (reached, reached ? UptimeClock.GetUtcNow() - since!.At : TimeSpan.Zero);
    }

    private string? Budget(Func<InstagramRecovery, string?> decide)
    {
        lock (recovery) return decide(recovery);
    }
}
