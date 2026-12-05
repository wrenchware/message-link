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

    public void Read(string chatId, IEnumerable<string>? messageIds)
    {
        if (string.IsNullOrEmpty(chatId)) return;
        var ids = messageIds?.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToArray();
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
        Deliver(chatId, ids);
    }

    /// <summary>Whether any of these messages had been handed out by the time a read that took <paramref name="before"/>
    /// began. A name that came while the read was under way does not count: the helper may have answered first.</summary>
    public bool NamedBefore(string chatId, IEnumerable<string> messageIds, long before)
    {
        lock (gate)
            return messageIds.Any(id => named.TryGetValue(Key(chatId, id), out var at) && at <= before);
    }

    /// <summary>A helper that connected again knows nothing it was told before: what it handed out under these
    /// conversations (all of them for null) no longer counts.</summary>
    public void Forget(string? chatPrefix = null)
    {
        lock (gate)
        {
            sequence++;
            if (string.IsNullOrEmpty(chatPrefix)) { named.Clear(); order.Clear(); return; }
            foreach (var key in named.Keys.Where(key => key.StartsWith(chatPrefix, StringComparison.Ordinal)).ToArray()) named.Remove(key);
            var kept = order.Where(named.ContainsKey).ToArray();
            order.Clear();
            foreach (var key in kept) order.Enqueue(key);
        }
    }

    /// <summary>
    /// Follows the server's word that a service connected (<see cref="ConnectionHealth.Connected"/>, raised as the event
    /// arrives, ahead of the batch it is applied in). The helper behind it runs on the server, so its new session is heard
    /// of only that way: what the last one handed out stops counting at once, before the connection's resync is applied
    /// and while a picture may already be reading.
    /// </summary>
    public void Follow(ConnectionHealth health) => health.Connected += scope => Forget(scope);

    /// <summary>
    /// The messages an applied batch announces as handed out. Instagram's announcements come from polling, and one it
    /// could not read whole in time goes out with the list's words alone (InstagramBackend.CatchUp), so they only prompt a
    /// waiting picture to ask again and never count towards calling one gone. A connection in the batch ends what came
    /// before it from that service: those names were the last session's. Once per conversation per batch: every name
    /// wakes every waiting picture, and a resync's batch names a hundred messages.
    /// </summary>
    public void Applied(AppliedBatch batch)
    {
        var heard = new Dictionary<string, List<string>?>(StringComparer.Ordinal);
        foreach (var change in batch.Events)
        {
            if (change.Kind == RealtimeKind.Connected && ServiceScopes.Scope(change.ChatId ?? change.Scope) is { } scope)
            {
                foreach (var chat in heard.Keys.Where(chat => chat.StartsWith(scope, StringComparison.Ordinal)).ToArray()) heard.Remove(chat);
                continue;
            }
            if (change is not { Kind: RealtimeKind.MessageChanged, ReceiptOnly: false, ChatId: { } chatId, Ids: { Count: > 0 } ids }) continue;
            if (ServiceTags.Instagram.Owns(chatId)) { heard.TryAdd(chatId, null); continue; }
            if (!heard.TryGetValue(chatId, out var list) || list is null) heard[chatId] = list = [];
            list.AddRange(ids);
        }
        foreach (var (chat, ids) in heard) Read(chat, ids);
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
