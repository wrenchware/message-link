using MessageLink.App.Services.Helpers;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.GoogleMessages;

// Connection health's Restart: the helper is let go as one that stopped by itself is — Disconnected, then the connect
// every read makes, which saves what the old helper last handed over, closes it and starts one from the saved pairing.
// It is never a pairing, a renewal or a sign-in, and it is refused while one of those is under way or needed. The slot
// runs it (HelperRecovery.RestartAsync); a restart that failed keeps the sealed helper for that connect, as a stop does.
internal sealed partial class GoogleMessagesBackend
{
    // Built on first use: the primary constructor can't hand the slot this backend's own recovery.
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
        slot.Refusals = Refusals;
        slot.Recovery.Serve(HelperRecoveryPolicy.GoogleMessages, new Recoverable(this));
        return slot;
    });

    // A helper that stops by itself is held, said as a lost connection, and replaced by the next read's connect, paced as
    // every failed connect is (HelperRecoveryPolicy.GoogleMessages). The resume is a restart's alone: a recovery never
    // asks for one.
    private sealed class Recoverable(GoogleMessagesBackend backend) : IHelperRecoverable
    {
        public HelperAccountFacts Facts() => new(backend.Files.SessionSaved)
        {
            // Pairing, a renewal, or the invisible refresh the window runs after a refusal.
            SigningIn = backend.signingIn || backend.signIn.Held(DateTimeOffset.UtcNow),
            // A pairing or sign-in Google no longer accepts, as the code its slot reads as waiting on a sign-in.
            Refused = backend.signIn.PairingLost || backend.signIn.SignInExpired || backend.authenticationRequired ? RestartSignInRefused : null,
            // A connect already under way, which a restart would only queue behind. The start lock alone is no sign of
            // one: pairing, removal and stopping take it too.
            Starting = backend.attempt is not null,
        };

        public void Disconnected() => backend.Publish(new(RealtimeKind.Disconnected));

        public async Task<HelperResumed> ResumeAsync(HelperRecoveryAttempt attempt)
        {
            if (attempt.Run.Kind != HelperResumeKind.Restart) return HelperResumed.Gone;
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
            if (note is HelperRecoveryNote.Stopped) GoogleMessagesLog.Write("helper stopped");
        }
    }

    /// <summary>What a restart answers when Google refused the saved sign-in or the pairing: only signing in again
    /// helps.</summary>
    internal static readonly string RestartSignInRefused = GoogleMessagesLog.Reason(BackendFailure.AuthenticationRequired);

    /// <summary>Every code as Google's slot reads it (<see cref="HelperRefusals"/>): Google refusing the saved sign-in,
    /// or the helper finding the session or its cookies unusable (invalid_session, missing_cookies), waits on a new
    /// sign-in; anything else may pass on the next read's connect.</summary>
    internal static readonly HelperRefusals Refusals = new("Google Messages", HelperRecoveryPolicy.GoogleMessages, code =>
        code == RestartSignInRefused || code is "invalid_session" or "missing_cookies" ? HelperVerdict.SignIn(AccountHealthReasons.SignInExpired)
        : HelperVerdict.Retry);

    // The fixed code a restart's failed connect answers. A refusal the window is already renewing invisibly is said as
    // signing in, not as a refusal: nothing needs doing, and in a moment it reconnects.
    internal static string RestartCode(Exception failure) =>
        failure is BackendException { Failure: BackendFailure.AuthenticationRequired, Transient: true } ? "signing_in" : GoogleMessagesLog.Reason(failure);
}
