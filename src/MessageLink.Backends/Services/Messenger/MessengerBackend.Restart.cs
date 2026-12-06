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

    // Built on first use: the primary constructor can't hand the slot this backend's own refusal and restart.
    private HelperSlot? helperSlot;

    /// <summary>This backend's helper: the one current now, its state, and Connection health's Restart of it.</summary>
    internal HelperSlot Helper => LazyInitializer.EnsureInitialized(ref helperSlot, () =>
    {
        var slot = new HelperSlot("messenger", "messenger-helper", 4, () => new InvalidOperationException("unsupported_protocol"), (code, fields) =>
        {
            MessengerLog.Write($"helper start failed {fields}");
            return new InvalidOperationException(code);
        });
        slot.Serve(RestartRefusal, RestartAsync);
        slot.Recovery.Serve(HelperRecoveryPolicy.Messenger, new Recoverable(this));
        return slot;
    });

    /// <summary>Why a restart may not run now, as a fixed word, or null when it may.</summary>
    internal string? RestartRefusal() => Helper.RefuseRestart(SessionSaved, recovering: Helper.Recovery.IsRunning || Helper.IsRestarting);

    /// <summary>
    /// Stops the helper and connects again from the saved session. Null once reconnected, HelperRestarts.Busy when a
    /// send began before the helper could be stopped (nothing was stopped), or the fixed code it failed with.
    /// </summary>
    internal Task<string?> RestartAsync(bool force, string? through = null) => RestartSavedAsync(force, expected: null, through);

    // Automatic recovery names the exact helper that reported the stall. A user connect, sign-out or other recovery
    // superseding it wins, including when that happens while the saved session is being read.
    private async Task<string?> RestartSavedAsync(bool force, HelperConnection? expected, string? through = null)
    {
        string? code;
        try
        {
            code = await Helper.Recovery.RestartAsync(new(new(expected is null ? HelperRecovery.ByUser : "history_stalled", HelperResumeKind.Restart) { Forced = force }, force, through)
            {
                Refusal = () => RestartRefusal() ?? (Helper.Installed ? null : HelperStartFailure.Missing),
                Prepare = async () =>
                {
                    if (Helper.IsClosing) return HelperSlot.Closing;
                    if (Helper.Recovery.IsRunning || expected is not null && !ReferenceEquals(helper, expected)) return "superseded";
                    // Read before the running helper is put down, so a session that can't be used leaves it running. The
                    // resume reads it again under the same lock.
                    if (await ReadSavedSessionAsync() is not MessengerSavedSession.Usable saved) return "saved_session_unreadable";
                    saved.Cookies.Clear();
                    if (Helper.IsClosing) return HelperSlot.Closing;
                    return expected is not null && !ReferenceEquals(helper, expected) ? "superseded" : null;
                },
                // One that failed before the connect closed the old helper leaves it current; it is closed rather than
                // left refusing every call.
                CloseSealed = _ => CloseAsync(),
            });
        }
        catch (Exception failure)
        {
            code = MessengerFailure.Code(failure);
            MessengerLog.Write($"helper restart failed: {code}");
        }
        // The new helper must be asked for the open page again; announcing only Connected would leave the old rows.
        if (code is null) AnnounceConnected();
        return code;
    }

    private readonly MessengerHistoryRecovery historyRecovery = new(TimeProvider.System);

    private void HistoryStalled(HelperConnection started)
    {
        if (Helper.IsClosing || !ReferenceEquals(helper, started)) return;
        // Events arrive on the helper's own reader. Reconnecting disposes that reader, so it must run elsewhere.
        _ = Task.Run(async () =>
        {
            var outcome = await historyRecovery.RunAsync(started,
                () => !Helper.IsClosing && !Helper.Recovery.IsRunning && ReferenceEquals(helper, started),
                () => started.OwnMutationsInFlight,
                () => RestartSavedAsync(force: false, expected: started));
            if (outcome is not ("already_recovering" or "already_attempted" or "superseded"))
                MessengerLog.Write($"helper history recovery outcome={HelperRestarts.Word(outcome)}");
        });
    }
}
