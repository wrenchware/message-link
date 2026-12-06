using MessageLink.App.Services.Helpers;

namespace MessageLink.App.Services.Messenger;

// Connection health's Restart: what recovery does after a helper stopped by itself — the saved Facebook session
// connected again, as launch does — once, when somebody asks. It never opens a sign-in window.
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
    private Task<string?> RestartSavedAsync(bool force, HelperConnection? expected, string? through = null) =>
        Helper.RestartHoldingAsync(() => RestartRefusal() ?? (Helper.Installed ? null : HelperStartFailure.Missing), lease => RestartLockedAsync(force, expected, through, lease));

    private async Task<string?> RestartLockedAsync(bool force, HelperConnection? expected, string? through, HelperSlot.StartLease lease)
    {
        Dictionary<string, string>? cookies = null;
        string? code;
        try
        {
            if (Helper.IsClosing) return HelperSlot.Closing;
            if (Helper.Recovery.IsRunning || expected is not null && !ReferenceEquals(helper, expected)) return "superseded";
            // Read before the running helper is put down, so a session that can't be used leaves it running.
            if (await ReadSavedSessionAsync() is not MessengerSavedSession.Usable saved) return "saved_session_unreadable";
            cookies = saved.Cookies;
            if (Helper.IsClosing) return HelperSlot.Closing;
            if (expected is not null && !ReferenceEquals(helper, expected)) return "superseded";
            // Nothing more goes to the old helper: a send sees Messenger reconnecting until the new one is ready. One
            // that failed before the connect closed the old helper leaves it current; it is closed rather than left
            // refusing every call.
            code = await Helper.ReplaceAsync(force, through, async _ =>
            {
                MessengerLog.Write(expected is null ? $"helper restart by=user forced={force}" : "helper restart reason=history_stalled forced=false");
                try
                {
                    // Closes the old helper first, which is not a stop to recover from; adoptLegacy as every
                    // saved-session connect.
                    await ConnectLockedAsync(cookies, automatic: true, adoptLegacy: true);
                    MessengerLog.Write($"helper restarted; {chats.Length} conversations");
                    return null;
                }
                catch (Exception failure) { return Failed(failure); }
            }, closeSealed: _ => CloseAsync());
        }
        catch (Exception failure) { return Failed(failure); }
        finally { cookies?.Clear(); lease.Leave(); }
        // The new helper must be asked for the open page again; announcing only Connected would leave the old rows.
        if (code is null) AnnounceConnected();
        return code;

        static string Failed(Exception failure)
        {
            var code = MessengerFailure.Code(failure);
            MessengerLog.Write($"helper restart failed: {code}");
            return code;
        }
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
