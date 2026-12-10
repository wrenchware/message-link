using MessageLink.App.Services;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;


/// <summary>
/// The start's restore of every account kind's accounts, one step for every account, the first of each kind and each
/// added one alike, and the kinds with no slots (Google Voice) beside the first accounts. A step runs once (its own
/// <see cref="RestoreOnce"/> slot: the kind's word for a first account, so a client's restore joins it, and the word and
/// slot key for an added one) and is logged as words and counts, never a name. Each kind supplies its own step
/// (<see cref="SlotAccountKind.RestoreAsync"/>): which accounts can restore, the lock it holds and its outcome words.
/// <para>
/// It also says when the start's restore has no step left for an account (<see cref="Settled"/>): its own step has
/// ended, or the restore is over (held, skipped or done, <see cref="End"/>). An Instagram account's feed waits for that,
/// since its inbox poll reads Instagram and would otherwise begin beside the restore's own reads.
/// </para>
/// </summary>
internal sealed class AccountRestores(ProviderAccounts accounts, RestoreOnce restores, Func<IChatBackend> connectPort, Action<string> log, Func<AccountKind, bool>? runs = null)
{
    // The slots whose step has ended, by the same word as their RestoreOnce slot.
    private readonly HashSet<string> ended = new(StringComparer.Ordinal);
    private volatile bool over;

    /// <summary>
    /// The whole start's restore, in one order on both servers: each added account in turn (each started, its sign-in
    /// keeper, just before its own step); then the first account's sign-in keeper (<paramref name="startKeeper"/>, null
    /// where the kind that keeps one, Google Messages, doesn't run here); then the other first accounts and Google
    /// Voice's numbers where it runs here side by side, not awaited before the first account whose connect holds the
    /// keeper's mark, so a stale Google sign-in never holds them up; then <paramref name="openFeed"/>, unless the stop has
    /// begun, since a feed let go connects Google's saved pairing by itself. However it ends, the restore is over
    /// (<see cref="End"/>).
    /// </summary>
    public async Task RestoreAsync(CancellationToken stop, Func<IStartupSignIn>? startKeeper, Action openFeed)
    {
        await RestoreAddedAsync(stop).ConfigureAwait(false);
        var signIn = startKeeper?.Invoke();
        var first = accounts.SlotKinds.Select(kind => kind.First).ToArray();
        // Each kind with no slots of its own (Google Voice) restores as one step, beside the first accounts.
        var whole = accounts.Kinds.Where(kind => kind is not SlotAccountKind && runs?.Invoke(kind) == true)
            .Select(kind => StepAsync(kind.Logged, stop, () => kind.RestoreAsync(new Slot(restores, kind.Service, kind.Service), stop)));
        var others = Task.WhenAll([.. first.Where(account => !account.Kind.KeepsSignIn).Select(account => RestoreAsync(account, stop)), .. whole]);
        if (signIn is not null)
            try { await RestoreAsync(first.Single(account => account.Kind.KeepsSignIn), stop, signIn).ConfigureAwait(false); }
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

    /// <summary>One account's step, as its kind runs it. <paramref name="signIn"/> is the keeper the first Google
    /// Messages account's connect holds the mark of.</summary>
    public async Task RestoreAsync(ProviderAccounts.Account account, CancellationToken stop, IStartupSignIn? signIn = null)
    {
        var slot = SlotOf(account);
        try
        {
            await StepAsync(Logged(account), stop, () => account.Kind.RestoreAsync(account,
                new AccountRestoreStep(new Slot(restores, slot, account.Kind.Service), stop, signIn, connectPort))).ConfigureAwait(false);
        }
        finally { lock (ended) ended.Add(slot); }
    }

    /// <summary>Whether the start's restore has no step left for <paramref name="account"/>: its own has ended, or the
    /// restore is over.</summary>
    public bool Settled(ProviderAccounts.Account account)
    {
        if (over) return true;
        lock (ended) return ended.Contains(SlotOf(account));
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

    private static string SlotOf(ProviderAccounts.Account account) =>
        account.Slot.Key is { } key ? $"{account.Registration.Service}:{key}" : account.Registration.Service;

    private static string Logged(ProviderAccounts.Account account) =>
        account.Slot.Key is { } key ? $"{account.Registration.Service} account={ProviderAccounts.Tag(key)}" : account.Registration.Service;

    // An account's slot of the server's RestoreOnce, under its own word; whether its kind runs here is its kind's word's.
    private sealed class Slot(RestoreOnce restores, string word, string kind) : IAccountRestoreSlot
    {
        public bool KindRuns => restores.Owns(kind);
        public Task<T> RunAsync<T>(Func<Task<T>> restore) => restores.RunAsync(word, restore);
    }
}