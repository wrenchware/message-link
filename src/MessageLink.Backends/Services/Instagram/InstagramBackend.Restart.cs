using MessageLink.Core.Services;
using MessageLink.App.Services.Helpers;

namespace MessageLink.App.Services.Instagram;

// Connection health's Restart. It is the recovery a helper that stopped by itself gets — the saved session resumed, as
// launch does — run by the slot (HelperRecovery.RestartAsync) through the same resume, and it spends that recovery's
// budget: three sign-ins, back only once a helper has stayed connected two minutes. A session Instagram refused, after
// an account check above all, is never put to it again from here.
internal sealed partial class InstagramBackend
{
    // Why the last start failed, when only the user can change that answer. Cleared by a connection that succeeds.
    private volatile string? startRefused;

    /// <summary>This backend's helper: the one current now, its state, and Connection health's Restart of it.</summary>
    internal HelperSlot Helper { get; }

    // A start already under way (a sign-in, the launch restore, a Reconnect or a recovery) holds the start lock, which the
    // slot asks itself. A session Instagram refused stops it whatever the budget.
    private HelperRestartFacts RestartFacts() => new(store.HasSession)
    {
        Recovering = helper is null && reconnectComing,
        Refused = RefusedWord(RefusedWith()),
    };

    // Where the next connection resumes from, as the helper holds it now (the save quitting makes, for the same reason; a
    // read, answered from memory), then that session read back: the new helper resumes from it, and one that can't be
    // read must be found before the old helper is closed off, which would otherwise be left refusing every call. With no
    // helper there is nothing to keep running, and the resume reads it for itself.
    private async Task<string?> ProbeSessionAsync(HelperConnection? current)
    {
        if (current is null) return null;
        try
        {
            if (IsConnected)
            {
                using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                if (!await ResaveSessionAsync(current, "restart", bound.Token)) InstagramLog.Write("instagram session not saved after=restart");
            }
            var (probe, problem) = await store.ReadSessionAsync();
            if (probe is null) return InstagramConnectionFailure.SavedSession(problem);
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(probe);
            return null;
        }
        catch (Exception failure) { return InstagramConnectionFailure.Code(failure); }
    }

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
