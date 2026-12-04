using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>
/// What a conversation view drew last of each conversation, held in memory and shared by every window, for a view with no
/// thread copies to draw from (the sample conversations, the probes, the checks): reopening one draws it at once with no
/// read. A server's client draws from its thread copies instead (IThreadCopies), which follow the server's changes
/// themselves; nothing here is saved.
/// </summary>
/// <param name="merges">The merged conversations, so a batch naming a member drops its merge's copy too.</param>
public sealed class ConversationCache(MergedConversations? merges = null)
{
    private readonly Dictionary<string, HistorySnapshot> snapshots = [];
    private readonly LinkedList<string> recency = [];
    public const int MaxMessages = 1000;
    // Conversations held, drawn at once on opening; one past these is read again.
    public const int Held = 32;
    public int SnapshotCount => snapshots.Count;
    public HistorySnapshot? Get(string chatId)
    {
        if (!snapshots.TryGetValue(chatId, out var value)) return null;
        recency.Remove(chatId); recency.AddLast(chatId);
        return value;
    }
    public void Put(HistorySnapshot snapshot)
    {
        snapshots[snapshot.Chat.Id] = snapshot;
        recency.Remove(snapshot.Chat.Id); recency.AddLast(snapshot.Chat.Id);
        while (recency.Count > Held) { snapshots.Remove(recency.First!.Value); recency.RemoveFirst(); }
    }
    public void Remove(string chatId) { if (snapshots.Remove(chatId)) recency.Remove(chatId); }
    // Looked at without counting as a use of it.
    public HistorySnapshot? Peek(string chatId) => snapshots.GetValueOrDefault(chatId);
    // Replaced only while the copy read is still the one held, without counting as a use of it.
    public bool Replace(HistorySnapshot read, HistorySnapshot next)
    {
        if (!snapshots.TryGetValue(read.Chat.Id, out var held) || !ReferenceEquals(held, read)) return false;
        snapshots[read.Chat.Id] = next;
        return true;
    }
    public void Clear() { snapshots.Clear(); recency.Clear(); }

    /// <summary>
    /// Drops the copies a batch names, before any window applies it, so none is drawn as current again without a read: a
    /// window whose conversation it names puts its own back once it has taken the batch. A batch that may have moved
    /// anything (<see cref="HistoryEvents.Sweeps"/>) drops them all.
    /// </summary>
    public void Invalidate(IReadOnlyList<RealtimeEvent> events, bool full)
    {
        if (HistoryEvents.Sweeps(events, full)) { Clear(); return; }
        foreach (var change in events)
            foreach (var named in HistoryEvents.Names(change))
            {
                Remove(named);
                if (merges?.DisplayId(named) is { } display && display != named) Remove(display);
            }
    }
}

/// <summary>What a realtime batch names, by the rules every conversation view and the copies they keep go by.</summary>
public static class HistoryEvents
{
    /// <summary>The batch may have moved anything, not only what it names: a resync, a connection, or an event that names no conversation.</summary>
    public static bool Sweeps(IReadOnlyList<RealtimeEvent> events, bool full) =>
        full || events.Any(e => e.Kind is not (RealtimeKind.ChatChanged or RealtimeKind.ChatDeleted or RealtimeKind.MessageChanged or RealtimeKind.MessageDeleted)
            || e.ChatId is null && (e.Kind is RealtimeKind.MessageChanged or RealtimeKind.MessageDeleted || e.Ids is null));

    /// <summary>A receipt changes who has read rows a copy already holds, not what it holds.</summary>
    public static bool IsReceipt(RealtimeEvent change) =>
        change is { ReceiptOnly: true, Kind: RealtimeKind.MessageChanged, ChatId: not null, Ids: not null };

    /// <summary>The conversations an event names, as their own ids: a chat event's ids, and the event's conversation. A message event's ids are messages.</summary>
    public static IEnumerable<string> Names(RealtimeEvent change) =>
        (change.Kind is RealtimeKind.ChatChanged or RealtimeKind.ChatDeleted ? change.Ids ?? [] : []).Concat(change.ChatId is null ? [] : [change.ChatId]);
}

public sealed record HistorySnapshot(ChatSummary Chat, IReadOnlyList<ChatMessage> Messages, string? Cursor,
    bool HasMore, IReadOnlySet<string> SeenCursors, bool AtLimit = false, bool PaginationStalled = false,
    // Transient provider state. It belongs in the in-memory cache so switching away and back cannot make an
    // unfinished refresh look complete.
    bool IsRefreshing = false, IReadOnlyList<string>? UnavailableSources = null, string? Warning = null);
