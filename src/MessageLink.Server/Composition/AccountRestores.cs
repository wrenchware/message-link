using MessageLink.App.Services;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

/// <summary>
/// Google's sign-in keeper as the start's restore sees it, where Google Messages runs: started after the added accounts
/// and ahead of the first ones, its mark held for the first Google Messages account's connect, and told when that
/// connect has ended, however it ended.
/// </summary>
internal interface IStartupSignIn
{
    /// <summary>Marks the Google connect as running; null when one already is.</summary>
    IDisposable? BeginConnect();

    /// <summary>The launch's own Google connect has ended, or never began.</summary>
    void EndStartupLoad();
}

/// <summary>
/// The start's restore of the Google Messages, Messenger and Instagram accounts, one step for every account, the first of
/// each service and each added one alike. A step runs once (its own <see cref="RestoreOnce"/> slot: the provider word
/// for a first account, so a client's restore joins it, and the word and slot key for an added one), Messenger's and
/// Instagram's under the account's lifecycle lock (<see cref="ProviderAccounts.Account.Lifecycle"/>, shared with its
/// sign-in, a helper restart and a removal), and is logged as words and counts, never a name. Each service supplies only
/// its own part: Google's pairing check and, for the first account, the keeper's mark around its connect; Messenger's
/// and Instagram's lock.
/// <para>
/// It also says when the start's restore has no step left for an account (<see cref="Settled"/>): its own step has
/// ended, or the restore is over (held, skipped or done, <see cref="End"/>). An Instagram account's feed waits for that,
/// since its inbox poll reads Instagram and would otherwise begin beside the restore's own reads.
/// </para>
/// </summary>
internal sealed class AccountRestores(ProviderAccounts accounts, RestoreOnce restores, Func<IChatBackend> connectPort, Action<string> log)
{
    // The slots whose step has ended, by the same word as their RestoreOnce slot.
    private readonly HashSet<string> ended = new(StringComparer.Ordinal);
    private volatile bool over;

    /// <summary>
    /// The whole start's restore, in one order on both servers: each added account in turn (each started, its Google
    /// keeper, just before its own step); then Google's sign-in keeper (<paramref name="startKeeper"/>, null where Google
    /// Messages doesn't run here); then the first Messenger and Instagram accounts and <paramref name="beside"/> (Google
    /// Voice's) side by side, not awaited before the first Google Messages account, whose connect holds the keeper's
    /// mark, so a stale Google sign-in never holds them up; then <paramref name="openFeed"/>, unless the stop has begun,
    /// since a feed let go connects Google's saved pairing by itself. However it ends, the restore is over
    /// (<see cref="End"/>).
    /// </summary>
    public async Task RestoreAsync(CancellationToken stop, Func<IStartupSignIn>? startKeeper, Func<Task> beside, Action openFeed)
    {
        await RestoreAddedAsync(stop).ConfigureAwait(false);
        var signIn = startKeeper?.Invoke();
        var first = accounts.Live.Where(account => account.Slot.Key is null).ToArray();
        var others = Task.WhenAll([.. first.Where(account => account.Google is null).Select(account => RestoreAsync(account, stop)), beside()]);
        if (signIn is not null)
            try { await RestoreAsync(first.Single(account => account.Google is not null), stop, signIn).ConfigureAwait(false); }
            // However it ended, or never began: a renewal that waited for the launch's connect goes on.
            finally { signIn.EndStartupLoad(); }
        if (!stop.IsCancellationRequested) openFeed();
        await others.ConfigureAwait(false);
    }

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
        // What the added accounts show has changed with their restore (an added Google account's "Connected"), so the
        // clients read their list again now rather than at their next refresh.
        accounts.NotifyChanged();
    }

    /// <summary>One account's step. <paramref name="signIn"/> is the keeper the first Google Messages account's connect
    /// holds the mark of.</summary>
    public async Task RestoreAsync(ProviderAccounts.Account account, CancellationToken stop, IStartupSignIn? signIn = null)
    {
        var slot = Slot(account);
        try { await StepAsync(Logged(account), stop, () => RunAsync(account, slot, stop, signIn)).ConfigureAwait(false); }
        finally { lock (ended) ended.Add(slot); }
    }

    /// <summary>Whether the start's restore has no step left for <paramref name="account"/>: its own has ended, or the
    /// restore is over.</summary>
    public bool Settled(ProviderAccounts.Account account)
    {
        if (over) return true;
        lock (ended) return ended.Contains(Slot(account));
    }

    /// <summary>The start's restore is over, however it ended, or will not run now (held or skipped): no account waits on
    /// a step of it any longer. Unless it is only <paramref name="held"/> for the ledger's wait, after which it runs, no
    /// saved Messenger or Instagram session waits on it to reconnect either (ProviderAccounts.EndLaunch).</summary>
    public void End(bool held = false)
    {
        over = true;
        if (!held) accounts.EndLaunch();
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

    private static string Slot(ProviderAccounts.Account account) =>
        account.Slot.Key is { } key ? $"{account.Registration.Service}:{key}" : account.Registration.Service;

    private static string Logged(ProviderAccounts.Account account) =>
        account.Slot.Key is { } key ? $"{account.Registration.Service} account={ProviderAccounts.Tag(key)}" : account.Registration.Service;

    private Task<string> RunAsync(ProviderAccounts.Account account, string slot, CancellationToken stop, IStartupSignIn? signIn)
    {
        Func<bool> stopped = () => stop.IsCancellationRequested;
        if (account.Google is { } google)
            return restores.RunAsync(slot, async () =>
            {
                // A server that doesn't run Google Messages (its feed held for good) never connects a pairing.
                if (!restores.Owns(RestoreOnce.Google)) return "not_run";
                if (!google.Files.SessionSaved) return "not_saved";
                if (account.Slot.Key is not null)
                {
                    await google.DiscoverAsync(stop).ConfigureAwait(false);
                    return "discovered";
                }
                // The first account's connect is the window's Connect command's: its pairing found and its accounts
                // listed through the connect port, under the keeper's mark, so a renewal that ends meanwhile does not
                // connect again beside it.
                using var connecting = signIn?.BeginConnect();
                var port = connectPort();
                await port.DiscoverAsync(stop).ConfigureAwait(false);
                return $"accounts={(await port.GetAccountsAsync(stop).ConfigureAwait(false)).Count}";
            });
        if (account.Messenger is { } messenger)
        {
            var port = new MessengerAccount(messenger);
            return UnderLockAsync(slot, account.Lifecycle, () => port.State is { Saved: true, Connected: false }, () => port.RestoreAsync(stopped), stop);
        }
        var backend = account.Instagram!;
        // Saved in the account's own slot, the first account's too: the port's state reads only the default place
        // (InstagramBackend.AnySavedSession).
        var instagram = new InstagramAccountLifecycle(backend);
        return UnderLockAsync(slot, account.Lifecycle, () => backend.HasSavedSession && !backend.IsConnected, () => instagram.RestoreAsync(stopped), stop);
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
