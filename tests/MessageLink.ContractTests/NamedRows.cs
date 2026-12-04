using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// The server's list as a check of the list's presentation stands in for it, with no server: every conversation an event names comes back changed, as
// the server's row event for it would, and is read from the check's own reader; a deletion's conversations leave; a catch-up reads the whole list again.
// The real follower (ListFollower) and what it reads are ProtocolListFollowChecks'.
internal sealed class NamedRows : IListFollower
{
    private readonly List<string> waiting = [];

    /// <summary>How many follows there were, how many caught up, and how many times the server's newest page was asked for.</summary>
    public int Follows, CatchUps, Newest;

    public event EventHandler? Waiting;

    /// <summary>Rows the server announced with no event (its row events alone): taken at the next follow.</summary>
    public void Announce(params string[] ids)
    {
        lock (waiting) waiting.AddRange(ids);
        Waiting?.Invoke(this, EventArgs.Empty);
    }

    public Task<ListChanges> FollowAsync(IReadOnlyList<RealtimeEvent> events, bool catchUp, CancellationToken cancellationToken)
    {
        Follows++;
        if (catchUp) { CatchUps++; return Task.FromResult(new ListChanges([], [], true)); }
        var changed = new List<string>();
        var removed = new List<string>();
        lock (waiting) { changed.AddRange(waiting); waiting.Clear(); }
        foreach (var change in events)
        {
            var named = (change.Ids ?? []).Where(_ => change.Kind is RealtimeKind.ChatChanged or RealtimeKind.ChatDeleted).Append(change.ChatId).OfType<string>();
            if (change.Kind == RealtimeKind.ChatDeleted) removed.AddRange(named);
            else if (change.Kind is RealtimeKind.ChatChanged or RealtimeKind.MessageChanged or RealtimeKind.MessageDeleted) changed.AddRange(named);
        }
        return Task.FromResult(new ListChanges([.. changed.Distinct(StringComparer.Ordinal).Except(removed)], [.. removed.Distinct(StringComparer.Ordinal)], false));
    }

    public Task ReadNewestAsync(CancellationToken cancellationToken)
    {
        Newest++;
        return Task.CompletedTask;
    }

    // The check's reader answers the list's reads itself.
    public IDisposable Held() => new Nothing();

    public void Forget(Func<string, bool> matches) { }

    private sealed class Nothing : IDisposable { public void Dispose() { } }
}
