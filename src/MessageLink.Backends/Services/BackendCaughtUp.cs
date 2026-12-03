using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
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
    private readonly Action<string, IReadOnlyList<string>> fromInstagram, fromMessenger, fromGoogle;
    // The backends heard so far; a removed account's backend is disposed and raises nothing more.
    private readonly HashSet<object> heard = new(ReferenceEqualityComparer.Instance);

    public BackendCaughtUp(ProviderAccounts accounts)
    {
        this.accounts = accounts;
        fromInstagram = (chat, ids) => Raise(chat, ids, announced: false);
        fromMessenger = (chat, ids) => Raise(chat, ids, announced: true);
        fromGoogle = (chat, ids) => Raise(chat, ids, announced: false);
        accounts.Changed += Refresh;
        Refresh();
    }

    public event Action<CaughtUpNotice>? CaughtUp;

    private void Refresh()
    {
        lock (heard)
            foreach (var account in accounts.Live)
            {
                if (account.Google is { } g && heard.Add(g)) g.CaughtUp += fromGoogle;
                if (account.Messenger is { } m && heard.Add(m)) m.CaughtUp += fromMessenger;
                if (account.Instagram is { } i && heard.Add(i)) i.CaughtUp += fromInstagram;
            }
    }

    private void Raise(string chat, IReadOnlyList<string> ids, bool announced)
    {
        if (ids.Count == 0) return;
        CaughtUp?.Invoke(new CaughtUpNotice(chat, ids, announced));
    }

    public void Dispose()
    {
        accounts.Changed -= Refresh;
        lock (heard)
        {
            foreach (var backend in heard)
                switch (backend)
                {
                    case GoogleMessagesBackend g: g.CaughtUp -= fromGoogle; break;
                    case MessengerBackend m: m.CaughtUp -= fromMessenger; break;
                    case InstagramBackend i: i.CaughtUp -= fromInstagram; break;
                }
            heard.Clear();
        }
    }
}
