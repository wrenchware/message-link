using System.Collections.Specialized;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Views;

namespace MessageLink.App;

// Motion for the shell: panels, overlays and chat list reordering. Conversation switches live in
// ConversationView.Motion; message entrances are in MessageBubble.
public sealed partial class MainWindow
{
    private bool reorderQueued, reorderRose;
    private int reorderRemovals;

    private void InitializeMotion()
    {
        // A chat moving up (new message) or a new chat arriving near the top slides the rows into place, and a deleted
        // or archived chat lets the rows below it slide up. Bulk changes (loading, switching views) don't animate.
        Chats.Chats.CollectionChanged += (_, args) =>
        {
            MessageLink.Presentation.Services.UiActivity.ChatRow();
            if (closed || pinMoveLanding) return;
            var rose = args.Action == NotifyCollectionChangedAction.Move || args is { Action: NotifyCollectionChangedAction.Add, NewStartingIndex: < 3 };
            // With animations off nothing slides, but a row that rose near the top must still be scrolled back into view:
            // otherwise, with Windows' animations off (often over Remote Desktop), the list stays a row down with its top
            // row out of sight.
            if (!Motion.Enabled) { if (rose) KeepRisenRowInView(); return; }
            if (args.Action == NotifyCollectionChangedAction.Remove) { reorderRemovals++; AnimateChatReorder(); }
            else if (rose) { reorderRose = true; AnimateChatReorder(); }
        };
        Motion.AnimateVisibility(NewChatHost, rise: 12);
    }

    // Remember where each visible row sits before the list reorders; after layout, slide every row from its old position
    // to its new one. Rows that weren't visible before fade in. Positions are relative to the items panel, so the scroll
    // position doesn't matter.
    private void AnimateChatReorder()
    {
        if (reorderQueued) return;
        if (ChatList.ItemsPanelRoot is not Panel panel) { reorderRose = false; reorderRemovals = 0; return; }
        // Near the top, the list keeps the row that was in view, which pushes a chat that rose above it out of sight.
        var nearTop = chatScroller is { VerticalOffset: < 80 };
        var before = new Dictionary<object, double>();
        foreach (var row in RealizedRows.Of(ChatList))
            if (row.Content is { } item && row.ActualHeight > 0) before[item] = row.TransformToVisual(panel).TransformPoint(default).Y;
        // No rows on screen means the list is being filled (the cached inbox at startup), not reordered. There is
        // nothing to slide from, and this pass runs at low priority: at startup it would run a quarter-second after the rows
        // had painted, behind avatar decoding, and fade every visible row back in from nothing: a dim flash
        // across the whole list.
        if (before.Count == 0)
        {
            // Only the first three inserts of a fill reach here; the first one names it.
            if (Chats.Chats.Count == 1) MessageLink.App.Services.AppLog.Write("chat list filling without reorder motion");
            reorderRose = false; reorderRemovals = 0;
            return;
        }
        reorderQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            // Several removals at once means the view changed (scope or filter), which swaps rather than slides.
            var bulk = reorderRemovals > 1;
            var rose = reorderRose;
            reorderQueued = false; reorderRose = false; reorderRemovals = 0;
            if (closed || bulk) return;
            ChatList.UpdateLayout();
            foreach (var row in RealizedRows.Of(ChatList))
            {
                if (row.Content is not { } item || row.ActualHeight <= 0) continue;
                if (!before.TryGetValue(item, out var oldY)) { Motion.FadeIn(row, 220); continue; }
                var delta = oldY - row.TransformToVisual(panel).TransformPoint(default).Y;
                if (Math.Abs(delta) > 1) Motion.SlideFrom(row, (float)delta);
            }
            if (rose && nearTop && chatScroller is { VerticalOffset: > 0.5 } scroller) scroller.ChangeView(null, 0, null, false);
        });
    }

    // The same correction as the motion's last step, for a list that does not animate: near the top, the list keeps the row that
    // was in view, which pushes a conversation that rose above it out of sight.
    private bool risenRowQueued;
    private void KeepRisenRowInView()
    {
        if (risenRowQueued || chatScroller is not { VerticalOffset: < 80 }) return;
        risenRowQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            risenRowQueued = false;
            if (closed) return;
            ChatList.UpdateLayout();
            if (chatScroller is { VerticalOffset: > 0.5 } scroller) scroller.ChangeView(null, 0, null, true);
        });
    }
}
