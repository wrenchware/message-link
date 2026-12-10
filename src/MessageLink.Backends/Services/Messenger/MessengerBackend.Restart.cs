using MessageLink.App.Services.Helpers;

namespace MessageLink.App.Services.Messenger;

// Connection health's Restart: what recovery does after a helper stopped by itself — the saved Facebook session
// connected again, as launch does — once, when somebody asks, run by the slot (HelperRecovery.RestartAsync) through the
// same resume. It never opens a sign-in window.
internal sealed partial class MessengerBackend
{
    // From just before the old helper is closed off until the new one is ready or the restart has failed
    // (HelperState.Restarting), a send is refused as not sent. The replacement is current before it has signed in, so
    // a send that reached it would be refused in words about connecting Messenger, and a file staged on the closed-off
    // helper would stop as a cancellation.
    private void ThrowIfRestarting()
    {
        if (Helper.IsRestarting) throw new MessageLink.Core.Services.SendException(false, MessageLink.Core.Services.Sentence.Of(MessengerFailure.Reconnecting));
    }

    // Built on first use: the primary constructor can't hand the slot this backend's own recovery.
    private HelperSlot? helperSlot;

    /// <summary>This backend's helper: the one current now, its state, and Connection health's Restart of it.</summary>
    internal HelperSlot Helper => LazyInitializer.EnsureInitialized(ref helperSlot, () =>
    {
        var slot = new HelperSlot("messenger", "messenger-helper", 4, () => new InvalidOperationException("unsupported_protocol"), (code, fields) =>
        {
            MessengerLog.Write($"helper start failed {fields}");
            return new InvalidOperationException(code);
        });
        slot.Refusals = MessengerFailure.Refusals;
        slot.Recovery.Serve(HelperRecoveryPolicy.Messenger, new Recoverable(this));
        // The launch's restore reconnects a saved session (RestoreAsync); until it begins, the account says it is on its
        // way. The server ends it once its restore has ended or will not run (ProviderAccounts.EndLaunch). An account
        // with nothing saved yet waits on no restore: its sign-in connects it.
        if (SessionSaved) slot.Recovery.ExpectLaunch();
        return slot;
    });

    // A restart is refused while a recovery, or another restart, is already bringing the account back.
    private HelperRestartFacts RestartFacts() => new(SessionSaved) { Recovering = Helper.Recovery.IsRunning || Helper.IsRestarting };

    // Read before the running helper is put down, so a session that can't be used leaves it running. The resume reads it
    // again under the same lock.
    private async Task<string?> ProbeSessionAsync()
    {
        try
        {
            if (await ReadSavedSessionAsync() is not MessengerSavedSession.Usable saved) return "saved_session_unreadable";
            saved.Cookies.Clear();
            return null;
        }
        catch (Exception failure) { return MessengerFailure.Code(failure); }
    }

    private readonly MessengerHistoryRecovery historyRecovery = new(TimeProvider.System);

    private void HistoryStalled(HelperConnection started)
    {
        if (Helper.IsClosing || !ReferenceEquals(helper, started)) return;
        // Events arrive on the helper's own reader. Reconnecting disposes that reader, so it must run elsewhere. The
        // restart is for the helper that reported the stall: a user connect, sign-out or other recovery superseding it
        // wins, including when that happens while the saved session is being read.
        _ = Task.Run(async () =>
        {
            var outcome = await historyRecovery.RunAsync(started,
                () => !Helper.IsClosing && !Helper.Recovery.IsRunning && ReferenceEquals(helper, started),
                () => started.OwnMutationsInFlight,
                () => Helper.Recovery.RestartAsync("history_stalled", force: false, of: started));
            if (outcome is not ("already_recovering" or "already_attempted" or HelperSlot.Superseded))
                MessengerLog.Write($"helper history recovery outcome={HelperRestarts.Word(outcome)}");
        });
    }
}
