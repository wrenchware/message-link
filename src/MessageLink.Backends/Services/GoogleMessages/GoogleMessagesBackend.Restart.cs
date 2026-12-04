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
        var slot = new HelperSlot("google_messages", "gmessages-helper", 7, () => new BackendException(BackendFailure.Unsupported, HelperStartFailure.OutOfDateSentence));
        slot.Serve(RestartRefusal, RestartAsync);
        return slot;
    });

    /// <summary>Why a restart may not run now, as a fixed word, or null when it may.</summary>
    internal string? RestartRefusal()
    {
        if (stopping) return HelperSlot.Closing;
        if (!Files.SessionSaved) return HelperSlot.NotSignedIn;
        // Pairing, a renewal, or the invisible refresh the window runs after a refusal.
        if (signingIn || signIn.Held(DateTimeOffset.UtcNow)) return "signing_in";
        if (signIn.PairingLost || signIn.SignInExpired || authenticationRequired) return "needs_sign_in";
        // A connect already under way, which a restart would only queue behind.
        if (attempt is not null) return HelperSlot.Busy;
        return null;
    }

    /// <summary>
    /// Stops the helper and connects again from the saved pairing. Null once reconnected, HelperRestarts.Busy when a
    /// send began before the helper could be stopped (nothing was stopped), or the fixed code it failed with.
    /// </summary>
    internal async Task<string?> RestartAsync(bool force, string? through = null)
    {
        if (RestartRefusal() is { } refusal) return refusal;
        // Held for a whole connect; anything longer than a moment is one, and the restart stands aside for it.
        if (!await Helper.TryEnterAsync(TimeSpan.FromSeconds(2))) return HelperSlot.Busy;
        var held = true;
        try
        {
            if (RestartRefusal() is { } later && later != HelperSlot.Busy) return later;
            // The sealed helper is not closed here when the connect fails: the next connect replaces it, saving what it
            // last handed over first.
            return await Helper.ReplaceAsync(force, through, async _ =>
            {
                Typing.Forget();
                GoogleMessagesLog.Write($"helper restart by=user forced={force}");
                Helper.Leave();
                held = false;
                // What a helper that stops by itself publishes; the realtime loop says Connected again once it sees the
                // new one.
                Publish(new(RealtimeKind.Disconnected));
                ClearPause();
                try
                {
                    await ConnectAsync(CancellationToken.None);
                    return connected ? null : "not_connected";
                }
                catch (Exception failure) { return RestartCode(failure); }
            });
        }
        finally { if (held) Helper.Leave(); }
    }

    /// <summary>What a restart answers when Google refused the saved sign-in or the pairing: only signing in again
    /// helps.</summary>
    internal static readonly string RestartSignInRefused = GoogleMessagesLog.Reason(BackendFailure.AuthenticationRequired);

    // The fixed code a restart's failed connect answers. A refusal the window is already renewing invisibly is said as
    // signing in, not as a refusal: nothing needs doing, and in a moment it reconnects.
    internal static string RestartCode(Exception failure) =>
        failure is BackendException { Failure: BackendFailure.AuthenticationRequired, Transient: true } ? "signing_in" : GoogleMessagesLog.Reason(failure);
}
