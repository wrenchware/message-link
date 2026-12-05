namespace MessageLink.App.Services;

internal sealed partial class ProviderAccounts
{
    /// <summary>
    /// Opens a sign-in on the account <paramref name="key"/> names for <paramref name="service"/>: the service's first
    /// account (<see cref="FirstKey"/>), an added one by its key, or <c>new</c>, an account that stays pending until its
    /// session is saved. The account is begun and then held for this sign-in alone, so a second sign-in and a removal
    /// are refused until <see cref="AccountSignIn.EndAsync"/>. Between the two, <paramref name="open"/> is the host's
    /// own step (the sign-in windows on Windows, Chrome on Linux), and what it makes is returned. A refusal, failure or
    /// cancel before it returns ends the sign-in as <see cref="AccountSignIn.EndAsync"/> would, and is thrown.
    /// </summary>
    internal async Task<T> OpenSignInAsync<T>(string service, string? key, Func<AccountSignIn, T> open, CancellationToken token)
    {
        var account = await SelectForSignInAsync(service, key, token);
        // A first account was begun by the host's own start, which runs its Google keeper.
        if (account.Slot.Key is not null) BeginAccount(account);
        IDisposable? lease = null;
        try
        {
            lease = await HoldSignInAsync(account, token);
            return open(new AccountSignIn(this, account, lease));
        }
        catch
        {
            // Only what this call made or held: a pending account another sign-in holds stays that sign-in's.
            try { if (lease is not null || key == "new") await FinishSignInAsync(account.Registration.Key); }
            finally { lease?.Dispose(); }
            throw;
        }
    }

    /// <summary>One open sign-in on <see cref="Account"/>, from <see cref="OpenSignInAsync"/>.</summary>
    internal sealed class AccountSignIn(ProviderAccounts owner, Account account, IDisposable lease)
    {
        private volatile bool finished;

        internal Account Account => account;

        /// <summary>Whether the account is still there to sign in to: a first account always is, and an added one
        /// until it is removed.</summary>
        internal bool Current => account.Slot.Key is null
            || owner.Available.Any(a => a.Registration.Key == account.Registration.Key && a.Registration.Service == account.Registration.Service);

        /// <summary>The sign-in has ended, however it ended: a new account whose session was saved is published and one
        /// whose session wasn't is discarded, then the account is let go. A call after one whose publish failed (the
        /// registry could not be written) tries it again, so a host that ends on success and again in its cleanup does
        /// not leave a saved session unpublished; after one that went through, a call does nothing.</summary>
        internal async Task EndAsync()
        {
            try
            {
                if (finished) return;
                await owner.FinishSignInAsync(account.Registration.Key);
                finished = true;
            }
            // The lease lets go once however often it is disposed.
            finally { lease.Dispose(); }
        }
    }
}
