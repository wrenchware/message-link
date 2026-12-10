using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using System.Threading.Channels;

namespace MessageLink.App.Services;

internal sealed partial class ProviderAccounts
{
    internal Action<Account, CancellationToken>? StartGoogleKeeper { get; set; }
    private readonly HashSet<string> keeperStarted = [];
    private CancellationToken lifetime;

    // The catalog below covers added accounts only: the first account's rows come from the original port
    // (MultipleAccountBackend's, MultipleAccountIdentity's), whose Google row connects Google Messages and whose
    // Messenger and Instagram accounts are no rows of the list at all.
    internal async Task<IReadOnlyList<ChatAccount>> CatalogAsync(CancellationToken token = default)
    {
        await LoadAsync(token);
        var result = new List<ChatAccount>();
        foreach (var account in Added)
        {
            if (account.Google is { } g && g.Files.SessionSaved)
                result.Add(new(g.Models.Account, "Google Messages", g.OwnNumber ?? "Google Messages account", g.CanReceive ? "Connected" : "Signed in", "", "direct"));
            if (account.Messenger is { } m && m.SessionSaved)
                result.Add(new(m.Models.Account, "Messenger", m.OwnName ?? "Messenger account", m.IsConnected ? "Connected" : "Signed in", "", "messenger"));
            if (account.Instagram is { HasSavedSession: true } i)
                foreach (var entry in await i.GetAccountsAsync(token)) result.Add(entry with { DisplayName = i.AccountName ?? "Instagram account" });
        }
        return result;
    }

    internal void NotifyChanged() => Changed?.Invoke();
    internal void BeginAccount(Account account)
    {
        if (account.Registration.Pending) return;
        if (account.Google is not null)
            lock (keeperStarted)
                if (StartGoogleKeeper is not null && keeperStarted.Add(account.Registration.Key))
                {
                    lifetime.Register(() => account.Lifetime.Cancel());
                    StartGoogleKeeper(account, account.Lifetime.Token);
                }
        Changed?.Invoke();
    }

    /// <summary>The start's restore begins (the server's AccountRestores): an account begun from now on, by the
    /// restore or a sign-in, ends its own start (its Google keeper) with <paramref name="stop"/>.</summary>
    internal Task BeginRestoreAsync(CancellationToken stop)
    {
        lifetime = stop;
        return LoadAsync(stop);
    }

    /// <summary>
    /// The start's restore has ended or will not run (the server's AccountRestores): no saved Messenger or Instagram
    /// session waits on it to reconnect, so each account's launch expectation ends (HelperRecovery.EndLaunch), and one
    /// nothing else reconnects says it stopped. Every saved account is in the set by then: the server loads it as it is
    /// composed, and an account added later has nothing saved when it is made, so it expects no launch.
    /// </summary>
    internal void EndLaunch()
    {
        foreach (var account in Live)
        {
            account.Messenger?.Helper.Recovery.EndLaunch();
            account.Instagram?.Helper.Recovery.EndLaunch();
        }
    }

    /// <summary>
    /// Every live account's events, the first account of each service and each added one alike, beside
    /// <paramref name="original"/> (Google Voice's and Hermes'). Each account's feed runs as
    /// <paramref name="hold"/> gives it (the server's gates; null when its service does not run here), under the
    /// account's scope, and is said and run again when it fails (CompositeRealtimeFeed.KeepRunningAsync). An account
    /// that joins gets a feed of its own, and one removed has its feed stopped.
    /// </summary>
    internal IRealtimeFeed Over(IRealtimeFeed original, Func<Account, IRealtimeFeed, IRealtimeFeed?> hold, TimeSpan? rerun = null) =>
        new AccountFeed(this, original, hold, rerun);
    private sealed class AccountFeed(ProviderAccounts owner, IRealtimeFeed original, Func<Account, IRealtimeFeed, IRealtimeFeed?> hold, TimeSpan? rerun) : IRealtimeFeed
    {
        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var wake = Channel.CreateBounded<bool>(1);
            // By the account's scope: every first account's key is the same word.
            var pumps = new Dictionary<string, (CancellationTokenSource Stop, Task Task)>();
            using var serial = new SemaphoreSlim(1);
            async Task Deliver(RealtimeEvent change, CancellationToken token)
            {
                await serial.WaitAsync(token);
                try { await receive(change, token); }
                finally { serial.Release(); }
            }
            var primary = original.RunAsync(Deliver, stop.Token);
            void Changed() => wake.Writer.TryWrite(true);
            owner.Changed += Changed;
            try
            {
                Changed();
                await foreach (var _ in wake.Reader.ReadAllAsync(stop.Token))
                {
                    var accounts = owner.Live;
                    foreach (var scope in pumps.Keys.Except(accounts.Select(a => a.Scope.ToString())).ToArray())
                    {
                        pumps[scope].Stop.Cancel();
                        try { await pumps[scope].Task; } catch (OperationCanceledException) { }
                        pumps[scope].Stop.Dispose();
                        pumps.Remove(scope);
                    }
                    foreach (var account in accounts.Where(a => !pumps.ContainsKey(a.Scope.ToString())))
                    {
                        IRealtimeFeed own = (IRealtimeFeed?)account.Google ?? (IRealtimeFeed?)account.Messenger ?? account.Instagram!;
                        if (hold(account, own) is not { } held) continue;
                        var ownStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                        var scope = account.Scope.ToString();
                        pumps.Add(scope, (ownStop, CompositeRealtimeFeed.KeepRunningAsync(scope, held, Deliver, ownStop.Token, rerun)));
                    }
                }
            }
            finally
            {
                owner.Changed -= Changed;
                stop.Cancel();
                try { await Task.WhenAll(pumps.Values.Select(p => p.Task).Append(primary)); } catch (OperationCanceledException) { }
                foreach (var pump in pumps.Values) pump.Stop.Dispose();
            }
        }
    }
}
