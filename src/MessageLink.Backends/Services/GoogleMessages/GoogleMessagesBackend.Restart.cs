using MessageLink.App.Services.Helpers;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.GoogleMessages;

// Connection health's Restart: the helper is let go as one that stopped by itself is — Disconnected, then the connect
// every read makes, which saves what the old helper last handed over, closes it and starts one from the saved pairing.
// It is never a pairing, a renewal or a sign-in, and it is refused while one of those is under way or needed.
internal sealed partial class GoogleMessagesBackend
{
    // Built on first use: the primary constructor can't hand the slot this backend's own refusal and restart.
    private HelperSlot? helperSlot;

    /// <summary>This backend's helper: the one current now, whether it is connected, and Connection health's Restart of
    /// it. Google's invisible refresh, which also refuses a restart, is the account's keeper's
    /// (HelperRestartTargets).</summary>
    internal HelperSlot Helper => LazyInitializer.EnsureInitialized(ref helperSlot, () =>
    {
        var slot = new HelperSlot("google_messages", "gmessages-helper", 7, () => new BackendException(BackendFailure.Unsupported, HelperStartFailure.OutOfDateSentence),
            (code, fields) =>
            {
                GoogleMessagesLog.Write($"connect start_failed {fields}");
                return new HelperStartException(code);
            });
        slot.Serve(RestartRefusal, RestartAsync);
        slot.Recovery.Serve(HelperRecoveryPolicy.GoogleMessages, new Recoverable(this));
        return slot;
    });

    // A helper that stops by itself is held, said as a lost connection, and replaced by the next read's connect, paced as
    // every failed connect is (HelperRecoveryPolicy.GoogleMessages). The resume is a restart's alone: a recovery never
    // asks for one.
    private sealed class Recoverable(GoogleMessagesBackend backend) : IHelperRecoverable
    {
        public async Task<HelperResumed> ResumeAsync(HelperRecoveryAttempt attempt)
        {
            if (attempt.Run.Kind != HelperResumeKind.Restart) return HelperResumed.Gone;
            backend.Typing.Forget();
            // The connect takes the lock itself.
            attempt.LeaveStart();
            // What a helper that stops by itself publishes; the realtime loop says Connected again once it sees the new
            // one.
            backend.Publish(new(RealtimeKind.Disconnected));
            backend.ClearPause();
            try
            {
                await backend.ConnectAsync(CancellationToken.None);
                return backend.connected ? new HelperResumed.Connected("") : new HelperResumed.Failed("not_connected");
            }
            catch (Exception failure) { return new HelperResumed.Failed(RestartCode(failure)); }
        }

        public void Heard(HelperRecoveryNote note)
        {
            if (note is HelperRecoveryNote.Began { Run.Kind: HelperResumeKind.Restart } began)
                GoogleMessagesLog.Write($"helper restart by=user forced={began.Run.Forced}");
            if (note is not HelperRecoveryNote.Stopped stopped) return;
            GoogleMessagesLog.Write("helper stopped");
            backend.Typing.Forget(stopped.Helper);
            backend.Publish(new(RealtimeKind.Disconnected));
        }
    }

    /// <summary>Why a restart may not run now, as a fixed word, or null when it may.</summary>
    internal string? RestartRefusal() =>
        // Google alone asks whether it is shut down before whether anything is saved.
        stopping ? HelperSlot.Closing
        : Helper.RefuseRestart(Files.SessionSaved,
            // Pairing, a renewal, or the invisible refresh the window runs after a refusal; then a pairing or sign-in
            // Google no longer accepts.
            signIn: signingIn || signIn.Held(DateTimeOffset.UtcNow) ? "signing_in"
                : signIn.PairingLost || signIn.SignInExpired || authenticationRequired ? "needs_sign_in" : null,
            // A connect already under way, which a restart would only queue behind. The start lock alone is no sign of
            // one: Google's connect holds it only for its checks, and pairing, removal and stopping take it too.
            starting: attempt is not null);

    /// <summary>
    /// Stops the helper and connects again from the saved pairing. Null once reconnected, HelperRestarts.Busy when a
    /// send began before the helper could be stopped (nothing was stopped), or the fixed code it failed with.
    /// </summary>
    internal Task<string?> RestartAsync(bool force, string? through = null) =>
        Helper.Recovery.RestartAsync(new(new(HelperRecovery.ByUser, HelperResumeKind.Restart) { Forced = force }, force, through)
        {
            Refusal = RestartRefusal,
            // Waits two seconds for the start lock: anything holding it longer is a connect, and the restart stands aside
            // for it.
            Patience = TimeSpan.FromSeconds(2),
            Prepare = () => Task.FromResult(RestartRefusal() is { } later && later != HelperSlot.Busy ? later : null),
            // The sealed helper is not closed here when the connect fails: the connect lets it go, saving what it last
            // handed over, before it starts another, and one refused before that leaves it for the next connect.
        });

    /// <summary>What a restart answers when Google refused the saved sign-in or the pairing: only signing in again
    /// helps.</summary>
    internal static readonly string RestartSignInRefused = GoogleMessagesLog.Reason(BackendFailure.AuthenticationRequired);

    // The fixed code a restart's failed connect answers. A refusal the window is already renewing invisibly is said as
    // signing in, not as a refusal: nothing needs doing, and in a moment it reconnects.
    internal static string RestartCode(Exception failure) =>
        failure is BackendException { Failure: BackendFailure.AuthenticationRequired, Transient: true } ? "signing_in" : GoogleMessagesLog.Reason(failure);
}
