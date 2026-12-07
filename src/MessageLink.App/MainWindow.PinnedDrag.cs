using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Views;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace MessageLink.App;

// Dragging a pin to reorder it: Windows carries a see-through copy of the card under the pointer, the card's own slot
// empties, and the other pins slide aside to open the slot it would land in (PinnedSlide). Letting go
// moves it there; leaving the list or Esc slides everything back.
public sealed partial class MainWindow
{
    private string? draggedPinnedChatId;
    private Windows.Foundation.Point? pinnedDragPointer;
    private ListViewItem? draggedPinContainer;
    // Each card slid aside and by how much, so a layout pass that changes nothing doesn't restart its movement.
    private readonly Dictionary<ListViewItem, float> pinShifts = [];
    // Set while a dropped pin's move lands: the cards are already where layout puts them, so the list's reorder motion
    // (MainWindow.Motion) would slide them away and back.
    private bool pinMoveLanding;
    // Positions are taken over both lists (ChatLists), so the slots are right whether the pins are frozen above the
    // list or lead it; the pinned rows are read from whichever list shows them.
    private ListViewBase PinnedRowsList => Chats.FrozenChats.Count > 0 ? PinnedList : ChatList;

    private void ChatList_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        EndPinnedDrag(landed: false);
        var item = e.Items.OfType<ChatItemViewModel>().SingleOrDefault();
        if (item is not { IsRealChat: true, Chat.IsPinned: true }) { e.Cancel = true; return; }
        draggedPinnedChatId = item.Chat.Id;
        e.Data.RequestedOperation = DataPackageOperation.Move;
        e.Data.SetText("Pinned conversation");
    }

    // After a drop, Drop has already ended the drag; otherwise (Esc, let go outside the list) the cards slide back.
    private void ChatList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) => EndPinnedDrag(landed: false);

    private void EndPinnedDrag(bool landed)
    {
        draggedPinnedChatId = null;
        pinnedDragPointer = null;
        foreach (var card in pinShifts.Keys)
            if (landed) Motion.ClearShift(card); else Motion.ShiftTo(card, 0);
        pinShifts.Clear();
        if (draggedPinContainer is { } dragged) { Motion.ResetOpacity(dragged); Motion.FadeIn(dragged, 120); }
        draggedPinContainer = null;
        PinMoveStatus.Clear();
    }

    private (PinnedSlide Slide, List<ListViewItem> Cards, double Height)? PinnedSlideNow()
    {
        if (draggedPinnedChatId is not { } dragged || pinnedDragPointer is not { } pointer ||
            pointer.X < 0 || pointer.X > ChatLists.ActualWidth) return null;
        var list = PinnedRowsList;
        if (list.ItemsPanelRoot is not Panel panel) return null;
        // Frozen pins past the half-height cap scroll inside their own list: a row scrolled out of it would otherwise
        // be measured over the rows below and take the drop there.
        var frozen = list == PinnedList;
        var listTop = list.TransformToVisual(ChatLists).TransformPoint(new(0, 0)).Y;
        // Where layout put each card, not where it is drawn: a card mid-slide must not move
        // its own slot.
        var panelTop = panel.TransformToVisual(ChatLists).TransformPoint(new(0, 0)).Y;
        var found = new List<(PinnedDropRow Row, ListViewItem Card)>();
        foreach (var card in RealizedRows.Of(list))
        {
            if (card is not { ActualHeight: > 0, Content: ChatItemViewModel { IsRealChat: true, Chat.IsPinned: true } item }) continue;
            var top = panelTop + Microsoft.UI.Xaml.Controls.Primitives.LayoutInformation.GetLayoutSlot(card).Y;
            if (frozen && (top + card.ActualHeight <= listTop || top >= listTop + list.ActualHeight)) continue;
            found.Add((new(item.Chat.Id, top, top + card.ActualHeight), card));
        }
        found.Sort((left, right) => left.Row.Top.CompareTo(right.Row.Top));
        var rows = found.Select(entry => entry.Row).ToArray();
        if (PinnedSlide.Find(rows, dragged, pointer.Y, ChatLists.ActualHeight) is not { } slide) return null;
        return (slide, found.Select(entry => entry.Card).ToList(), rows[slide.From].Bottom - rows[slide.From].Top);
    }

    // Only from drag events, never from a layout pass: Windows repeats DragOver while the pointer rests and while the list
    // auto-scrolls, so the slots still follow the rows, and nothing here can start another layout inside one.
    private PinnedSlide? UpdatePinnedSlide()
    {
        var now = PinnedSlideNow();
        var shifts = new Dictionary<ListViewItem, float>();
        if (now is { } found)
        {
            // Hidden once the drag is under way, after Windows has taken its picture of the card to carry.
            var dragged = found.Cards[found.Slide.From];
            if (draggedPinContainer != dragged)
            {
                if (draggedPinContainer is { } previous) Motion.ResetOpacity(previous);
                draggedPinContainer = dragged;
                Motion.SetOpacity(dragged, 0);
            }
            for (var i = 0; i < found.Cards.Count; i++)
                if (found.Slide.Offset(i, found.Height) is var offset and not 0) shifts[found.Cards[i]] = (float)offset;
        }
        // Cards no longer in the slide go home; recycled ones too, which would otherwise carry the offset to another row.
        foreach (var (card, _) in pinShifts.Where(entry => !shifts.ContainsKey(entry.Key)).ToArray())
        {
            Motion.ShiftTo(card, 0);
            pinShifts.Remove(card);
        }
        foreach (var (card, offset) in shifts)
        {
            if (pinShifts.TryGetValue(card, out var current) && current == offset) continue;
            Motion.ShiftTo(card, offset);
            pinShifts[card] = offset;
        }
        if (now is { Slide.TargetId: { } targetId } target && Chats.Chats.FirstOrDefault(row => row.Chat.Id == targetId) is { } item)
            PinMoveStatus.Announce($"Move {(target.Slide.After ? "after" : "before")} {item.Title}");
        else PinMoveStatus.Clear();
        return now?.Slide;
    }

    private void ChatList_DragOver(object sender, DragEventArgs e)
    {
        if (draggedPinnedChatId is null) return;
        pinnedDragPointer = e.GetPosition(ChatLists);
        e.AcceptedOperation = UpdatePinnedSlide() is null ? DataPackageOperation.None : DataPackageOperation.Move;
        e.DragUIOverride.IsCaptionVisible = false;
        e.DragUIOverride.IsGlyphVisible = false;
        e.DragUIOverride.IsContentVisible = true;
        e.Handled = true;
    }

    private void ChatList_DragLeave(object sender, DragEventArgs e)
    {
        var point = e.GetPosition(ChatLists);
        if (point.X >= 0 && point.X <= ChatLists.ActualWidth && point.Y >= 0 && point.Y <= ChatLists.ActualHeight) return;
        pinnedDragPointer = null;
        UpdatePinnedSlide();
    }

    private void ChatList_Drop(object sender, DragEventArgs e)
    {
        if (draggedPinnedChatId is not { } dragged) return;
        pinnedDragPointer = e.GetPosition(ChatLists);
        var list = PinnedRowsList;
        // Where the list was scrolled: the move is a remove and an insert, which can leave the list scrolled by a row with the
        // top pin out of view, and the reorder motion that scrolls it back is off while the pin lands.
        var scroller = list == ChatList ? chatScroller : FindScrollViewer(list);
        var offset = scroller?.VerticalOffset;
        var moved = false;
        if (PinnedSlideNow() is { Slide.TargetId: { } targetId } found)
        {
            pinMoveLanding = true;
            try { moved = Chats.Inbox.MovePinnedChat(dragged, targetId, found.Slide.After); }
            finally { pinMoveLanding = false; }
        }
        // Laid out in the new order before the offsets go, so the cards don't jump back for a frame first.
        if (moved)
        {
            list.UpdateLayout();
            if (scroller is not null && offset is { } kept && Math.Abs(scroller.VerticalOffset - kept) > 0.5) scroller.ChangeView(null, kept, null, true);
        }
        EndPinnedDrag(landed: moved);
        if (moved) e.AcceptedOperation = DataPackageOperation.Move;
        e.Handled = true;
    }
}
