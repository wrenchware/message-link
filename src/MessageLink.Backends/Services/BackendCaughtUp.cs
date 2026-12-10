using MessageLink.Core.Services;

namespace MessageLink.App.Services;

/// <summary>
/// The three providers' catch-ups as one feed (<see cref="ICaughtUpFeed"/>): what came while the app was closed, named
/// as each connection starts. Messenger delivers its messages as it connects and announces them, so its notice says so
/// (<c>Announced</c>); Instagram's and Google Messages' are page reads that no event follows. Every live account is
/// heard, the first and each added one as it joins. A server serves this as the <c>caughtUp</c> kind of its event feed,
/// and an application in the server's process hears it directly.
/// </summary>
internal sealed class BackendCaughtUp : ICaughtUpFeed, IDisposable
{
    private readonly ProviderAccounts accounts;
    // The live accounts, heard now, each until it leaves the set (AccountKind.HearCaughtUp).
    private readonly Dictionary<ProviderAccounts.Account, IDisposable> heard = new(ReferenceEqualityComparer.Instance);

    public BackendCaughtUp(ProviderAccounts accounts)
    {
        this.accounts = accounts;
        accounts.Changed += Refresh;
        Refresh();
    }

    public event Action<CaughtUpNotice>? CaughtUp;

    private void Refresh()
    {
        lock (heard)
        {
            var live = accounts.Live.ToHashSet(ReferenceEqualityComparer.Instance);
            foreach (var gone in heard.Keys.Where(account => !live.Contains(account)).ToArray())
            {
                heard[gone].Dispose();
                heard.Remove(gone);
            }
            foreach (var account in accounts.Live.Where(account => !heard.ContainsKey(account)))
                heard.Add(account, account.Kind.HearCaughtUp(account, Raise));
        }
    }

    internal int Heard { get { lock (heard) return heard.Count; } }

    private void Raise(CaughtUpNotice notice)
    {
        if (notice.Ids.Count == 0) return;
        CaughtUp?.Invoke(notice);
    }

    public void Dispose()
    {
        accounts.Changed -= Refresh;
        lock (heard)
        {
            foreach (var hearing in heard.Values) hearing.Dispose();
            heard.Clear();
        }
    }
}