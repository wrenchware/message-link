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

    /// <summary>Why a restart may not run now, as a fixed word, or null when it may. Takes nothing from the
    /// budget.</summary>
    internal string? RestartRefusal() => Refusal() ?? RefusedWord(RefusedWith()) ?? Helper.Recovery.RestartRefusal();

    /// <summary>
    /// Stops the helper and resumes the saved session, run by the slot (HelperRecovery.RestartAsync) through the same
    /// resume as a recovery. Null once reconnected, HelperRestarts.Busy when a send began before the helper could be
    /// stopped (nothing stopped, nothing spent), or the fixed code it failed or was refused with.
    /// </summary>
    internal async Task<string?> RestartAsync(bool force, string? through = null)
    {
        var run = new HelperRecoveryRun(HelperRecovery.ByUser, HelperResumeKind.Restart) { Forced = force };
        HelperConnection? current = null;
        HelperRecoveryTaken attempt = default;
        string? code = null;
        try
        {
            code = await Helper.Recovery.RestartAsync(new(run, force, through)
            {
                // A start already under way holds the start lock.
                Refusal = Refusal,
                Prepare = async () =>
                {
                    current = helper;
                    // Asked now, taken only as the helper is sealed (Take, below): while the session is saved and read
                    // the budget holds nothing of this restart's, so a stop of the helper meanwhile is recovered exactly
                    // as it would be with no restart at all.
                    if ((RefusedWord(RefusedWith()) ?? Helper.Recovery.RestartRefusal()) is { } spent) return spent;
                    if (current is null) return null;
                    // Where the next connection resumes from, as the helper holds it now: the save quitting makes, for
                    // the same reason. A read, answered from memory.
                    if (IsConnected)
                    {
                        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        if (!await ResaveSessionAsync(current, "restart", bound.Token)) InstagramLog.Write("instagram session not saved after=restart");
                    }
                    // The session the new helper resumes from must be readable before the old one is closed off:
                    // otherwise the resume gives up before starting anything, and the closed-off helper would be left
                    // refusing every call.
                    var (probe, problem) = await store.ReadSessionAsync();
                    if (probe is null) return InstagramConnectionFailure.SavedSession(problem);
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(probe);
                    return null;
                },
                // The session was saved from, and probed for, this helper: one that stopped meanwhile is not sealed, and
                // this restart stops nothing and takes nothing.
                PreparedFor = () => new(current),
                // Under the slot's lock with the helper still current: its stop comes after this, and finds it being
                // restarted.
                Take = () => RefusedWord(RefusedWith()) ?? Helper.Recovery.TakeForRestart(out attempt),
                Refused = () => Helper.Recovery.Refund(attempt),
                // A resume that failed before its start closed anything (the helper file gone, an account check, a held
                // refusal) leaves the closed-off helper current: it is closed rather than left refusing every call while
                // Settings says reconnecting.
                CloseSealed = CloseSealedAsync,
            });
            return code;
        }
        finally
        {
            if (code is null) ShownAfterResume(ShownCount);
            if (run.State is ReconnectExpected ours && !IsConnected) ReconnectEnded(ours);
        }
    }

    // The closed-off helper of a restart whose resume gave up before starting anything: closed as a start would close
    // it, under the start lock the restart holds, and only if it is still the current one.
    private async Task CloseSealedAsync(HelperConnection sealedHelper)
    {
        if (Helper.IsCurrent(sealedHelper)) await CloseCoreAsync();
    }

    // A start already under way (a sign-in, the launch restore, a Reconnect or a recovery) holds the start lock.
    private string? Refusal() => Helper.RefuseRestart(store.HasSession, recovering: helper is null && reconnectComing);

    // The account's health beside its helper.
    internal AccountHealth Health => HelperSlot.Health(IsConnected, () => HasSavedSession, SignInStop,
        () => InstagramWaiting.Waits(helper is not null, reconnectComing, Helper.IsClosing, null));

    // Why only a new sign-in brings the account back, or null. A refusal kept across runs (HeldCode) still says why after
    // a server restart, though nothing is tried again and so nothing is refused again; a saved session that can't be
    // opened here is replaced only by a new sign-in.
    private string? SignInStop() => RefusedWith() is { } code ? InstagramConnectionFailure.Settled(code) switch
    {
        InstagramSettled.AccountCheck => AccountHealthReasons.AccountCheck,
        InstagramSettled.Suspended => AccountHealthReasons.AccountSuspended,
        _ when code.StartsWith("saved_session", StringComparison.Ordinal) => AccountHealthReasons.SessionUnreadable,
        _ => AccountHealthReasons.SignedOut,
    } : SavedSessionProblem is not null ? AccountHealthReasons.SessionUnreadable : null;

    // What stopped the last connection, when only the user can change it: the poll's refusal, the realtime
    // connection's, or a start's.
    private string? RefusedWith()
    {
        string? state;
        lock (realtimeGate) state = realtimeState;
        return refused ?? startRefused ?? HeldCode ?? (InstagramConnectionFailure.NeedsUser(state) ? state : null);
    }

    // Why a restart, or a Reconnect, is refused once Instagram refused the session: whatever the budget, never after an
    // account check, and a suspension as itself, since signing in again doesn't lift it.
    private static string? RefusedWord(string? refusedWith) => refusedWith is null ? null : InstagramConnectionFailure.Settled(refusedWith) switch
    {
        InstagramSettled.AccountCheck => "account_check",
        InstagramSettled.Suspended => "account_suspended",
        _ => "needs_sign_in",
    };
}
