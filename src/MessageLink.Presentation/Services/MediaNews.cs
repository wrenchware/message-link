using MessageLink.Core.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.Presentation.Services;

/// <summary>
/// Which messages a provider's helper has handed out in its current session, as far as this window has heard from its
/// server: a message that came live, a conversation a catch-up read. The Instagram, Google Messages and Messenger helpers
/// resolve a picture's id only once its message has been handed out that way, and answer "unavailable" for anything
/// else, so the same answer means "not yet" before and "gone" after. A reel card in the conversation opened at launch,
/// asked while Instagram is still reconnecting, is told "unavailable" in 32 ms; taken for gone, its picture would stay
/// hidden for the whole session. A gallery's sixty-six older pictures were all "unavailable" in 1-2 ms.
/// A picture is only called gone when its own message had been named here before its read began
/// (<see cref="NamedBefore"/>). The window owns one for its run and hands it to every tile; a check builds its own.
/// Thread-safe.
/// </summary>
public sealed class MediaNews
{
    // Enough for a long session's arrivals and every page read in it; the oldest names go first.
    private const int Limit = 4096;
    private readonly object gate = new();
    private readonly Dictionary<string, long> named = new(StringComparer.Ordinal);
    private readonly Queue<string> order = new();
    private long sequence;

    /// <summary>Taken when a picture's read begins, and given back to <see cref="NamedBefore"/> when it fails.</summary>
    public long Sequence { get { lock (gate) return sequence; } }

    /// <summary>A conversation's messages handed out (a catch-up read), counted and heard at once.</summary>
    public void Read(string chatId, IEnumerable<string>? messageIds)
    {
        if (string.IsNullOrEmpty(chatId)) return;
        var ids = messageIds?.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToArray();
        Record(chatId, ids);
        Deliver(chatId, ids);
    }

    private void Record(string chatId, IReadOnlyList<string>? ids)
    {
        lock (gate)
        {
            sequence++;
            foreach (var id in ids ?? [])
            {
                var key = Key(chatId, id);
                if (!named.ContainsKey(key)) order.Enqueue(key);
                named[key] = sequence;
            }
            while (named.Count > Limit && order.TryDequeue(out var oldest)) named.Remove(oldest);
        }
    }

    /// <summary>Whether any of these messages had been handed out by the time a read that took <paramref name="before"/>
    /// began. A name that came while the read was under way does not count: the helper may have answered first.</summary>
    public bool NamedBefore(string chatId, IEnumerable<string> messageIds, long before)
    {
        lock (gate)
            return messageIds.Any(id => named.TryGetValue(Key(chatId, id), out var at) && at <= before);
    }

    /// <summary>Nothing handed out so far counts any more.</summary>
    public void Forget()
    {
        lock (gate)
        {
            sequence++;
            named.Clear();
            order.Clear();
        }
    }

    // What one account's helper handed out no longer counts. By account: an added account's helper is a process of its
    // own, and its restart says nothing about the first account's.
    private void Forget(ConnectionScope scope)
    {
        lock (gate)
        {
            sequence++;
            foreach (var key in named.Keys.Where(key => ConnectionScope.Of(key[..key.IndexOf('\n')]) == scope).ToArray()) named.Remove(key);
            var kept = order.Where(named.ContainsKey).ToArray();
            order.Clear();
            foreach (var key in kept) order.Enqueue(key);
        }
    }

    /// <summary>The server's feed, followed as each event arrives (<see cref="Observe"/>), ahead of the batch it is
    /// applied in.</summary>
    public IRealtimeFeed Watching(IRealtimeFeed feed) => new Watched(feed, this);

    private sealed class Watched(IRealtimeFeed inner, MediaNews news) : IRealtimeFeed
    {
        public Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken) =>
            inner.RunAsync((change, token) => { news.Observe(change); return receive(change, token); }, cancellationToken);
    }

    /// <summary>
    /// One event of the server's feed, as it arrives. The helpers run on the server, so a helper session's start and end
    /// are heard only in this feed, and in its order: a message counts as handed out from its own event, never from the
    /// batch it is later applied in, which can come after its helper has gone. Its account's helper disconnecting,
    /// connecting, being refused its sign-in (every way back replaces the helper) or asking for a resync ends what it
    /// handed out, and so does a resync of the whole feed (the window resubscribed and may have missed any of those, as
    /// after a server restart). The window losing its server is not one: the server's helpers ran on, and a feed that
    /// cannot resume says so with a resync. Instagram's announcements come from polling, and one it could not read whole
    /// in time goes out with the list's words alone (InstagramBackend.CatchUp), so they never count towards calling a
    /// picture gone.
    /// </summary>
    public void Observe(RealtimeEvent change)
    {
        if (change.Kind is RealtimeKind.Connected or RealtimeKind.Disconnected or RealtimeKind.AuthenticationRequired or RealtimeKind.ResyncRequired
            && !change.LostServer())
        {
            if (change.Scope is null) Forget();
            else if (ConnectionScope.Parse(change.Scope) is { } scope) Forget(scope);
        }
        else if (Announced(change) is { } named && !ServiceTags.Instagram.Owns(named.Chat)) Record(named.Chat, named.Ids);
    }

    // The messages a change says were handed out: not a receipt, which only moves who has read them.
    private static (string Chat, string[] Ids)? Announced(RealtimeEvent change) =>
        change is { Kind: RealtimeKind.MessageChanged, ReceiptOnly: false, ChatId: { Length: > 0 } chat, Ids: { Count: > 0 } ids }
            ? (chat, ids.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToArray())
            : null;

    /// <summary>
    /// Wakes the pictures waiting on an applied batch's messages (<see cref="Observe"/> counted them as they arrived), once
    /// per conversation per batch: every name wakes every waiting picture, and a resync's batch names a hundred messages.
    /// Instagram's announcements wake its conversation's pictures without naming a message.
    /// </summary>
    public void Applied(AppliedBatch batch)
    {
        var heard = new Dictionary<string, List<string>?>(StringComparer.Ordinal);
        foreach (var change in batch.Events)
        {
            if (Announced(change) is not { } named) continue;
            var (chat, ids) = named;
            if (ServiceTags.Instagram.Owns(chat)) { heard.TryAdd(chat, null); continue; }
            if (!heard.TryGetValue(chat, out var list) || list is null) heard[chat] = list = [];
            list.AddRange(ids);
        }
        foreach (var (chat, ids) in heard) Deliver(chat, ids?.Distinct(StringComparer.Ordinal).ToArray());
    }

    /// <summary>How many messages are remembered as handed out; for the offline checks.</summary>
    public int Count { get { lock (gate) return named.Count; } }

    // Listeners held weakly, each with the context it listened from: a tile that is never drawn again is not kept alive by a
    // list of tiles it once was in, and hears each arrival on its own (interface) thread.
    private readonly List<(WeakReference<IMediaNewsListener> Listener, SynchronizationContext? Context)> listeners = [];

    /// <summary>Hears each arrival, posted to the context this is called from (inline when there is none). Holds the listener
    /// weakly.</summary>
    public void Listen(IMediaNewsListener listener) => Listen(listener, SynchronizationContext.Current);

    /// <summary>Hears each arrival, posted to <paramref name="context"/> (inline when null). Holds the listener weakly.</summary>
    public void Listen(IMediaNewsListener listener, SynchronizationContext? context)
    {
        lock (listeners)
        {
            listeners.RemoveAll(entry => !entry.Listener.TryGetTarget(out _));
            listeners.Add((new(listener), context));
        }
    }

    public void Unlisten(IMediaNewsListener listener)
    {
        lock (listeners) listeners.RemoveAll(entry => !entry.Listener.TryGetTarget(out var held) || ReferenceEquals(held, listener));
    }

    /// <summary>How many listeners are still alive; for the offline checks.</summary>
    public int Listeners
    {
        get { lock (listeners) return listeners.Count(entry => entry.Listener.TryGetTarget(out _)); }
    }

    private void Deliver(string chatId, IReadOnlyList<string>? ids)
    {
        List<(IMediaNewsListener Listener, SynchronizationContext? Context)> heard = [];
        lock (listeners)
        {
            listeners.RemoveAll(entry => !entry.Listener.TryGetTarget(out _));
            foreach (var entry in listeners) if (entry.Listener.TryGetTarget(out var listener)) heard.Add((listener, entry.Context));
        }
        foreach (var (listener, context) in heard)
            if (context is null) listener.Heard(chatId, ids);
            else context.Post(_ => listener.Heard(chatId, ids), null);
    }

    private static string Key(string chat, string message) => chat + "\n" + message;
}

/// <summary>Something that hears when a conversation's messages are handed out (<see cref="MediaNews.Listen"/>).</summary>
public interface IMediaNewsListener
{
    void Heard(string chatId, IReadOnlyList<string>? messageIds);
}
