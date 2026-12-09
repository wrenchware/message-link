using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>
/// The server's conversation list as a client follows it (MessageLink.Client's ListFollower, shared by the window and mlink): which rows changed, so the
/// list reads only those, from what the follower holds (<see cref="Held"/>), through the reader stack it was given. A list with no server (the sample
/// conversations, the probes) has none and reads its reader's pages.
/// </summary>
public interface IListFollower
{
    /// <summary>
    /// Takes what reached the follower since it was last asked (the server's row changes and deletions, in the server's order), caught up first from the
    /// position saved with the rows when <paramref name="catchUp"/> is set or the server could not resume the feed, and with the reads the server's rows do
    /// not make for <paramref name="events"/>. Says which rows changed, or that the whole list was replaced.
    /// </summary>
    Task<ListChanges> FollowAsync(IReadOnlyList<RealtimeEvent> events, bool catchUp, CancellationToken cancellationToken);

    /// <summary>The server's newest page of the list read now; what it says reaches the list as <see cref="Waiting"/> rows.</summary>
    Task ReadNewestAsync(CancellationToken cancellationToken);

    /// <summary>While this is held, the list's reader answers the list and its rows from what the follower holds, with no call.</summary>
    IDisposable Held();

    /// <summary>The rows <paramref name="matches"/> names let go of here too, as the list lets go of them (an account's local data reset).</summary>
    void Forget(Func<string, bool> matches);

    /// <summary>Begins recalling the rows and feed position saved on disk so they are ready before the first read.</summary>
    Task WarmAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Raised on any thread when rows wait to be taken with <see cref="FollowAsync"/>.</summary>
    event EventHandler? Waiting;
}

/// <summary>
/// Which rows a follow changed and which left; <paramref name="Whole"/> says the list was replaced and is read again whole. <paramref name="Warning"/> is
/// what the server's newest page said of a service it could not read.
/// </summary>
public sealed record ListChanges(IReadOnlyCollection<string> Changed, IReadOnlyCollection<string> Removed, bool Whole, string? Warning = null, int? HeldCount = null)
{
    public static ListChanges None { get; } = new([], [], false);
    public bool Any => Whole || Changed.Count > 0 || Removed.Count > 0;
}
