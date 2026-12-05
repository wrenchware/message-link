using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.Presentation.ViewModels;

// How much of the history held is drawn. A thread copy can hold 1,000 messages per service, and every render derives each
// row it draws while the list refines its height over all of them, so an open draws only the newest DrawnRows of what
// it holds, reaching down to the first unread message and never through a photo set. The rest stays in memory. Load
// earlier lowers the floor a page at a time before anything is read, so the earlier-messages header, scrolling to the
// top, the media viewer's earlier photos, a quote and a search result reach held rows at once, and a read starts only
// once every held row is drawn. New messages arrive above the floor and never move it, so no arrival pushes a drawn row
// out. A window of older history draws its own rows and ignores the floor.
public sealed partial class ConversationViewModel
{
    /// <summary>The rows an open draws: about two screens of a tall window, the view and the list's one-screen cache.</summary>
    public const int DrawnRows = 40;

    // The oldest message drawn; null draws everything held. Placed by the open's first render that holds more than
    // DrawnRows rows (floorPending); until then every row is drawn, and pendingOldest is the oldest of them.
    private ChatMessage? drawnFloor;
    private bool floorPending;
    private ChatMessage? pendingOldest;

    // A new conversation on screen: a render holding more than DrawnRows rows places the floor.
    private void ResetFloor() { drawnFloor = null; floorPending = true; pendingOldest = null; }

    // Every row held is drawn from now on: Load earlier past the floor, a search result read back to, a window joined.
    private void DrawEverything() { drawnFloor = null; floorPending = false; }

    // The rows a render may draw: the floor's row and every row after it. A send of this device's that the history does not
    // hold yet (waiting, failed, scheduled) is drawn wherever it falls, so one older than the floor keeps its row and its
    // actions; Load earlier could not bring it back, since it is not held.
    private IEnumerable<ChatMessage> AboveFloor(IReadOnlyList<ChatMessage> history, IEnumerable<ChatMessage> projected)
    {
        if (drawnFloor is not { } floor) return projected;
        var all = projected as IReadOnlyList<ChatMessage> ?? [.. projected];
        var at = FloorIndex(all, floor);
        if (at == 0) return all;
        var held = history.Select(MessageIdentity.Key).ToHashSet(StringComparer.Ordinal);
        return all.Where((message, index) => index >= at || !held.Contains(MessageIdentity.Key(message)));
    }

    // Whether a held row lies below the floor, one Load earlier draws with no read.
    private bool HeldBelowFloor(HistorySnapshot snapshot) =>
        drawnFloor is { } floor && snapshot.Messages.Take(FloorIndex(snapshot.Messages, floor)).Any(m => !m.IsHidden);

    // The open's first render holding more than DrawnRows rows places the floor at the newest DrawnRows, or lower to keep
    // every row an earlier render of this open drew (a copy holding few rows, then the read that filled it). Every render
    // then keeps it at or below the first message unread at the open, which a read can bring after a stale copy was drawn.
    private void KeepFloor(HistorySnapshot snapshot)
    {
        if (window is not null || snapshot.Messages.Count == 0 || !floorPending && drawnFloor is null) return;
        var rows = Drawable(snapshot);
        if (floorPending)
        {
            if (rows.Count <= DrawnRows) { pendingOldest = rows.FirstOrDefault(); return; }
            floorPending = false;
            var cut = rows.Count - DrawnRows;
            if (pendingOldest is { } oldest) cut = Math.Min(cut, FloorIndex(rows, oldest));
            drawnFloor = FloorAt(rows, cut);
        }
        if (drawnFloor is { } floor && UnreadDivider.Anchor(rows, unreadAtOpen, openedAt) is { } unread &&
            rows.FindIndex(m => MessageIdentity.Key(m) == unread) is var at and >= 0 && at < FloorIndex(rows, floor))
            drawnFloor = FloorAt(rows, at);
    }

    // One service shown on its own (SourceFilter) draws the newest DrawnRows of its own rows: the floor is lowered to
    // reach them, never raised, so what was drawn stays drawn when the filter ends.
    private void FloorForFilter()
    {
        if (drawnFloor is not { } floor || current is not { } snapshot || ShownChatIds() is not { } shown) return;
        var rows = Drawable(snapshot);
        var cut = PageBelow(rows, rows.Count, shown);
        if (cut < FloorIndex(rows, floor)) drawnFloor = FloorAt(rows, cut);
    }

    /// <summary>
    /// Draws the next page of held rows below the floor, under a service filter a page of its own rows; false when every
    /// held row is drawn already, and a read is next. Every row then stays drawn, the older ones a read brings with it.
    /// </summary>
    private bool LowerFloor()
    {
        if (drawnFloor is not { } floor || current is not { } snapshot) { DrawEverything(); return false; }
        var rows = Drawable(snapshot);
        var at = FloorIndex(rows, floor);
        if (at <= 0) { DrawEverything(); return false; }
        drawnFloor = FloorAt(rows, PageBelow(rows, at, ShownChatIds()));
        return true;
    }

    /// <summary>
    /// Draws every held row, with nothing read, before a search that reads older pages (a quote's original): the pages it
    /// may read are for what is not held. False when every held row was drawn already.
    /// </summary>
    public bool DrawEveryHeldRow()
    {
        if (window is not null || current is not { } snapshot || !HeldBelowFloor(snapshot)) return false;
        DrawEverything();
        Render(true, needsRecovery);
        return true;
    }

    /// <summary>
    /// Draws a held message below the floor, with a page of what led up to it, without reading anything: what a quote, a
    /// reminder and a search result go to first. False when it is drawn already or not held.
    /// </summary>
    public bool Reach(string chatId, string messageId)
    {
        if (!LowerFloorTo(m => m.ChatId == chatId && m.Id == messageId)) return false;
        Render(true, needsRecovery);
        Timed?.Invoke(this, $"history reached held rows={Messages.Count}");
        return true;
    }

    /// <summary>Whether the message is held below the floor, so Reach would draw it.</summary>
    public bool IsHeld(string chatId, string messageId) => HeldBelow(m => m.ChatId == chatId && m.Id == messageId) is not null;

    // Lowers the floor to a page below the held row that matches, when that row lies below it; false otherwise.
    private bool LowerFloorTo(Predicate<ChatMessage> match)
    {
        if (HeldBelow(match) is not var (rows, at)) return false;
        drawnFloor = FloorAt(rows, Math.Max(0, at - DrawnRows));
        return true;
    }

    // The drawable rows and where the held row that matches is among them, when it lies below the floor.
    private (List<ChatMessage> Rows, int At)? HeldBelow(Predicate<ChatMessage> match)
    {
        if (window is not null || drawnFloor is not { } floor || current is not { } snapshot) return null;
        var rows = Drawable(snapshot);
        var at = rows.FindIndex(match);
        return at >= 0 && at < FloorIndex(rows, floor) ? (rows, at) : null;
    }

    // What the floor counts: the rows a render can draw, oldest first.
    private static List<ChatMessage> Drawable(HistorySnapshot snapshot) => [.. snapshot.Messages.Where(m => !m.IsHidden)];

    // Where the floor is in these rows, in the history's own order: its message's place, or, once that message has left
    // (deleted, or let go of at the 1,000-message bound), the first row that sorts at or after it.
    private static int FloorIndex(IReadOnlyList<ChatMessage> rows, ChatMessage floor)
    {
        var key = MessageIdentity.Key(floor);
        for (var index = 0; index < rows.Count; index++) if (MessageIdentity.Key(rows[index]) == key) return index;
        for (var index = 0; index < rows.Count; index++) if (Order(rows[index], floor) >= 0) return index;
        return rows.Count;
    }

    // DrawnRows rows below rows[from], counting only those a service filter shows.
    private static int PageBelow(List<ChatMessage> rows, int from, HashSet<string>? shown)
    {
        var cut = from;
        for (var counted = 0; cut > 0 && counted < DrawnRows;)
        {
            cut--;
            if (shown is null || shown.Contains(rows[cut].ChatId)) counted++;
        }
        return cut;
    }

    // The floor at rows[cut], moved down past any photo set the cut would split among the rows the service filter shows;
    // null when that is every row.
    private ChatMessage? FloorAt(IReadOnlyList<ChatMessage> rows, int cut)
    {
        var shown = ShownChatIds();
        while (cut > 0 && cut < rows.Count)
        {
            var before = cut - 1;
            while (before >= 0 && shown is not null && !shown.Contains(rows[before].ChatId)) before--;
            if (before < 0 || !PhotoGroups.MayJoin(rows[before], rows[cut], exactPhotoBatches)) break;
            cut = before;
        }
        return cut <= 0 ? null : rows[Math.Min(cut, rows.Count - 1)];
    }
}
