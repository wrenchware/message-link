using MessageLink.App.Services;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

/// <summary>
/// The start's restore of the Google Messages, Messenger and Instagram accounts, one step for every account, the first of
/// each service and each added one alike. A step runs once (its own <see cref="RestoreOnce"/> slot: the provider word
/// for a first account, so a client's restore joins it, and the word and slot key for an added one), Messenger's and
/// Instagram's under the account's lifecycle lock (<see cref="ProviderAccounts.Account.Lifecycle"/>, shared with its
/// sign-in, a helper restart and a removal), and is logged as words and counts, never a name. The first Google
/// account's own step is <see cref="ComposedServer.RestoreGoogleAsync"/>, which holds its sign-in keeper's connect.
/// </summary>
internal sealed class AccountRestores(ProviderAccounts accounts, RestoreOnce restores, IMessengerAccount firstMessenger,
    IInstagramAccount firstInstagram, Action<string> log)
{
    /// <summary>Each added account in turn, each started (its Google keeper) just before its own step.</summary>
    public async Task RestoreAddedAsync(CancellationToken stop)
    {
        await accounts.BeginRestoreAsync(stop).ConfigureAwait(false);
        foreach (var account in accounts.Added)
        {
            stop.ThrowIfCancellationRequested();
            accounts.BeginAccount(account);
            await RestoreAsync(account, stop).ConfigureAwait(false);
        }
        // A stop ends the start's restore here, before the first accounts' keeper and steps.
        stop.ThrowIfCancellationRequested();
        accounts.EndAddedRestore();
    }

    /// <summary>The first Messenger and Instagram accounts, side by side.</summary>
    public Task RestoreFirstAsync(CancellationToken stop) =>
        Task.WhenAll(accounts.Live.Where(account => account.Slot.Key is null && account.Google is null).Select(account => RestoreAsync(account, stop)));

    /// <summary>One account's step.</summary>
    public Task RestoreAsync(ProviderAccounts.Account account, CancellationToken stop)
    {
        var provider = account.Registration.Service;
        var key = account.Slot.Key;
        var slot = key is null ? provider : $"{provider}:{key}";
        var logged = key is null ? provider : $"{provider} account={ProviderAccounts.Tag(key)}";
        Func<bool> stopped = () => stop.IsCancellationRequested;
        if (account.Google is { } google)
            return StepAsync(logged, stop, () => restores.RunAsync(slot, async () =>
            {
                // As the first account's: a server that doesn't run Google Messages (its feed held for good) never
                // connects a pairing.
                if (!restores.Owns(RestoreOnce.Google)) return "not_run";
                if (!google.Files.SessionSaved) return "not_saved";
                await google.DiscoverAsync(stop).ConfigureAwait(false);
                return "discovered";
            }));
        if (account.Messenger is { } messenger)
        {
            var port = key is null ? firstMessenger : new MessengerAccount(messenger);
            return StepAsync(logged, stop, () => UnderLockAsync(slot, account.Lifecycle, () => port.State is { Saved: true, Connected: false }, () => port.RestoreAsync(stopped), stop));
        }
        var backend = account.Instagram!;
        var instagram = key is null ? firstInstagram : new InstagramAccountLifecycle(backend);
        // An added account's own slot says whether it has a saved session: the port's state reads the first slot's
        // (InstagramBackend.AnySavedSession).
        Func<bool> restorable = key is null ? () => instagram.State is { Saved: true, Connected: false } : () => backend.HasSavedSession && !backend.IsConnected;
        return StepAsync(logged, stop, () => UnderLockAsync(slot, account.Lifecycle, restorable, () => instagram.RestoreAsync(stopped), stop));
    }

    /// <summary>One step of the restore, logged by <paramref name="provider"/>: nothing is started once the stop has
    /// begun, and a failure is logged by its type alone.</summary>
    public async Task StepAsync(string provider, CancellationToken stop, Func<Task<string>> restore)
    {
        // Checked before the step starts anything, since each of them is the first thing that touches its provider.
        if (stop.IsCancellationRequested) { log($"server restore provider={provider} outcome=stopped"); return; }
        try { log($"server restore provider={provider} outcome={await restore().ConfigureAwait(false)}"); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { log($"server restore provider={provider} outcome=stopped"); }
        catch (Exception failure) { log($"server restore provider={provider} outcome=error type={failure.GetType().Name}"); }
    }

    // An account with no saved session, or already connected, is not restored: the answer a client gets for it is
    // "skipped", as the app's own restore says.
    private async Task<string> UnderLockAsync(string slot, SemaphoreSlim gate, Func<bool> restorable, Func<Task<AccountRestore>> restore, CancellationToken stop)
    {
        var outcome = "not_saved";
        await restores.RunAsync(slot, async () =>
        {
            // The same lock as a removal: whichever comes second finds the account already connected, or gone. A stop
            // while it waits, or by the time it has it, ends the step there (its slot answers skipped): a removal or
            // restart holding the lock never holds up the stop.
            await gate.WaitAsync(stop).ConfigureAwait(false);
            try
            {
                stop.ThrowIfCancellationRequested();
                if (!restorable()) return new AccountRestore(null, Skipped: true);
                var restored = await restore().ConfigureAwait(false);
                outcome = Describe(restored);
                return restored;
            }
            finally { gate.Release(); }
        }).ConfigureAwait(false);
        return outcome;
    }

    private static string Describe(AccountRestore restored) =>
        restored.Skipped ? "skipped" : restored.Refusal is not null ? "refused" : restored.Conversations is { } count ? $"connected chats={count}" : "failed";
}
