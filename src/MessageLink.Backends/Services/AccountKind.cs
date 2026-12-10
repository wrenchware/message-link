using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services;

/// <summary>
/// One kind of helper account (docs/GLOSSARY.md, "Account kind"): Google Messages, Messenger, Instagram or Google Voice.
/// Each owns how its accounts restore, sign in, restart and stop, and what is different about its first account, so the
/// server's composition, its restore and both hosts go through the kinds in a loop (<see cref="ProviderAccounts.Kinds"/>)
/// rather than branching on the service. Hermes is not a helper account and has no kind.
/// </summary>
internal abstract class AccountKind
{
    /// <summary>The word the account registry, the restore slots (RestoreOnce) and the restore's log name the kind
    /// by.</summary>
    public abstract string Service { get; }

    public abstract ServiceTag Tag { get; }

    /// <summary>The word a PC's sign-in window names the kind by.</summary>
    public abstract string SignInService { get; }

    /// <summary>The service a sign-in window's browser profile is kept for (GoogleSignInProfile); null for a kind whose
    /// sign-in keeps no profile.</summary>
    public virtual string? ProfileService => null;

    /// <summary>The word the start's restore logs the kind's first step by.</summary>
    public virtual string Logged => Service;

    /// <summary>The helper Connection health's Restart restarts for <paramref name="scope"/>, a scope of this kind, with
    /// who is signing in to it (a sign-in the client says it runs is <paramref name="signingIn"/>); null for an account no
    /// longer here.</summary>
    public abstract (IHelperRestartTarget Target, Func<bool> SigningIn)? RestartTarget(ConnectionScope scope, ProviderAccounts accounts, bool signingIn);

    /// <summary>What the shutdown's bounded step closes for this kind, by the names its log gives them.</summary>
    public abstract IEnumerable<(string Name, Func<Task> Stop)> Stops(ProviderAccounts accounts);

    /// <summary>The kind's whole step of the start's restore, in <paramref name="slot"/>, for a kind whose accounts are
    /// no slots (a slot kind restores account by account, <see cref="SlotAccountKind.RestoreAsync"/>); the outcome is a
    /// word for the log.</summary>
    public virtual Task<string> RestoreAsync(IAccountRestoreSlot slot, CancellationToken stop) => throw new NotSupportedException();
}

/// <summary>
/// A kind whose accounts are slots of <see cref="ProviderAccounts"/> (Google Messages, Messenger and Instagram): a first
/// account at the original paths and added ones beside it, each a <see cref="ProviderAccounts.Account"/> made by its kind.
/// Google Voice adds its numbers itself (GoogleVoiceAccounts).
/// </summary>
internal abstract class SlotAccountKind : AccountKind
{
    /// <summary>The kind's first account, in the original slot.</summary>
    public abstract ProviderAccounts.Account First { get; }

    /// <summary>An added account for <paramref name="row"/> in <paramref name="slot"/>, its backend made and not yet
    /// started.</summary>
    public abstract ProviderAccounts.Account Make(ProviderAccounts.Registration row, ProviderAccountSlot slot);

    /// <summary>Whether a session is saved in the slot folder <paramref name="root"/>, before its account is made.</summary>
    public abstract bool SessionSavedAt(string root);

    /// <summary>Ties an account's backend to its set: <paramref name="validate"/> binds the identity it signs in as, and
    /// for an added account <paramref name="mayStart"/> says whether its helper may start and <paramref name="changed"/>
    /// is called when what it shows in the server's account list changes.</summary>
    public abstract void Attach(ProviderAccounts.Account account, Func<string?, CancellationToken, Task> validate, Func<bool>? mayStart, Action? changed);

    public abstract bool SessionSaved(ProviderAccounts.Account account);
    public abstract Task<string?> SavedIdentityAsync(ProviderAccounts.Account account);

    /// <summary>The refusal for adding an account while the first account's saved session can't tell which account it
    /// is.</summary>
    public abstract AccountRefusal UntoldFirst { get; }

    /// <summary>Whether that refusal is given as the sign-in opens (Google, whose pairing names no account) rather than
    /// once the account signing in is known.</summary>
    public virtual bool RefusesUntoldFirstAtOpen => false;

    /// <summary>Whether a first account's saved session that can't tell its account keeps the original slot for it, so
    /// another account signing in there is refused.</summary>
    public virtual bool UntoldFirstKeepsSlot => true;

    public abstract IRealtimeFeed Feed(ProviderAccounts.Account account);
    public abstract IChatReader Reader(ProviderAccounts.Account account);

    /// <summary>Whether the account's feed waits on the server's Google gate rather than the providers' gate: it
    /// connects a saved pairing by itself once let go.</summary>
    public virtual bool FeedOnGoogleGate => false;

    /// <summary>What the account's feed waits for once its gate opens, or null for nothing; <paramref name="restored"/>
    /// says whether the start's restore has no step left for it.</summary>
    public virtual Func<bool>? FeedRuns(ProviderAccounts.Account account, Func<bool> restored) => null;

    /// <summary>Whether the account has a sign-in keeper, started as it begins and around its first connect.</summary>
    public virtual bool KeepsSignIn => false;

    /// <summary>The lock its sign-in, a helper restart and its restore share (its lifecycle lock), or null when they take
    /// none.</summary>
    public virtual SemaphoreSlim? Lock(ProviderAccounts.Account account) => null;

    /// <summary>Whether the start's restore would log the account in, which the restore ledger counts.</summary>
    public virtual bool CountsTowardLedger(ProviderAccounts.Account account) => false;

    /// <summary>The account's step of the start's restore, in its restore slot; the outcome is a word for the log.</summary>
    public abstract Task<string> RestoreAsync(ProviderAccounts.Account account, AccountRestoreStep step);

    /// <summary>The account ports it signs in through on the server's page or a PC's sign-in window.</summary>
    public abstract AccountPorts SignInPorts(ProviderAccounts.Account account);

    /// <summary>A sign-in in a browser has saved the account's session.</summary>
    public virtual void SignedIn(ProviderAccounts.Account account) { }

    /// <summary>The start's restore has ended: a saved session no longer waits on it to reconnect.</summary>
    public virtual void EndLaunch(ProviderAccounts.Account account) { }

    public abstract Task StopAsync(ProviderAccounts.Account account);

    /// <summary>A removal, under the account's lifecycle lock: its sign-out, then <paramref name="close"/>, then what is
    /// left of its session.</summary>
    public abstract Task RemoveAsync(ProviderAccounts.Account account, Func<Task> close, CancellationToken token);

    public abstract ValueTask CloseAsync(ProviderAccounts.Account account);

    /// <summary>The added account's rows of the server's account list, once a session is saved.</summary>
    public abstract Task<IEnumerable<ChatAccount>> CatalogAsync(ProviderAccounts.Account account, CancellationToken token);

    /// <summary>The account's own name or number, once known.</summary>
    public abstract string? OwnName(ProviderAccounts.Account account);

    /// <summary>Hears the account's catch-ups (ICaughtUpFeed) until disposed.</summary>
    public abstract IDisposable HearCaughtUp(ProviderAccounts.Account account, Action<CaughtUpNotice> heard);

    public override (IHelperRestartTarget Target, Func<bool> SigningIn)? RestartTarget(ConnectionScope scope, ProviderAccounts accounts, bool signingIn) =>
        accounts.Of(scope) is { } account ? RestartTarget(account, signingIn) : null;

    protected abstract (IHelperRestartTarget Target, Func<bool> SigningIn) RestartTarget(ProviderAccounts.Account account, bool signingIn);

    // Every account of the kind, the first and each added one, in the providers' bounded step. Left to the sweep, an added
    // Instagram account's helper would be gone before ProviderAccounts' disposal asked it to save the session, and the
    // next run would resume from an older one. A first account is named by its service, an added one also by its slot
    // key, which is also its folder name.
    public override IEnumerable<(string Name, Func<Task> Stop)> Stops(ProviderAccounts accounts) =>
        accounts.Live.Where(account => account.Kind == this).Select(account =>
            (account.Slot.Key is { } key ? $"{Service}:{key}" : Service, (Func<Task>)(() => StopAsync(account))));

    // An account with no saved session, or already connected, is not restored: the answer a client gets for it is
    // "skipped", as the app's own restore says. Under the account's lifecycle lock, the same lock as a removal: whichever
    // comes second finds the account already connected, or gone. A stop while it waits, or by the time it has it, ends
    // the step there (its slot answers skipped): a removal or restart holding the lock never holds up the stop.
    protected static async Task<string> RestoreUnderLockAsync(ProviderAccounts.Account account, AccountRestoreStep step, Func<bool> restorable,
        Func<Task<AccountRestore>> restore)
    {
        var outcome = "not_saved";
        await step.Slot.RunAsync(async () =>
        {
            await account.Lifecycle.WaitAsync(step.Stop).ConfigureAwait(false);
            try
            {
                step.Stop.ThrowIfCancellationRequested();
                if (!restorable()) return new AccountRestore(null, Skipped: true);
                var restored = await restore().ConfigureAwait(false);
                outcome = restored.Skipped ? "skipped" : restored.Refusal is not null ? "refused" : restored.Conversations is { } count ? $"connected chats={count}" : "failed";
                return restored;
            }
            finally { account.Lifecycle.Release(); }
        }).ConfigureAwait(false);
        return outcome;
    }

    // A catch-up handler on one backend, let go when disposed.
    protected sealed class Hearing(Action leave) : IDisposable
    {
        private int left;
        public void Dispose() { if (Interlocked.Exchange(ref left, 1) == 0) leave(); }
    }
}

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

/// <summary>An account's slot of the start's restore (the server's RestoreOnce): it runs the step once, and a client
/// asking for the same restore joins it.</summary>
internal interface IAccountRestoreSlot
{
    /// <summary>Whether the server restores the account's kind at all (a server that doesn't run Google Messages never
    /// connects a pairing).</summary>
    bool KindRuns { get; }

    Task<T> RunAsync<T>(Func<Task<T>> restore);
}

/// <summary>What one account's step of the start's restore runs with: its slot, the stop, the keeper whose mark the
/// first Google Messages account's connect holds, and the connect port that connect goes through.</summary>
internal sealed record AccountRestoreStep(IAccountRestoreSlot Slot, CancellationToken Stop, IStartupSignIn? SignIn, Func<IChatBackend> ConnectPort)
{
    public Func<bool> Stopped => () => Stop.IsCancellationRequested;
}
