using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// Frozen pins (Settings, "Freeze pinned conversations"): in the main inbox the pinned rows sit in
// PinnedList above the list that scrolls, and scroll on their own past half the height. ChatList keeps every row, the
// frozen ones collapsed, so its selection stays the one the rest of the window reads; PinnedList only mirrors it.
public sealed partial class MainWindow
{
    private bool syncingPinnedSelection;

    private void InitializeFrozenPins()
    {
        PinnedList.ItemContainerStyle = ChatList.ItemContainerStyle;
        PinnedList.ItemTemplate = ChatList.ItemTemplate;
        Chats.FreezePinned = AppPreferences.FreezePinned;
        Chats.FrozenChats.CollectionChanged += (_, _) => FrozenRowsChanged();
        FrozenRowsChanged();
    }

    private void FrozenRowsChanged()
    {
        PinnedList.Visibility = Chats.FrozenChats.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var container in Views.RealizedRows.Of(ChatList))
            if (container.Content is ChatItemViewModel row) ShowInChatList(container, row);
        MirrorPinnedSelection();
    }

    private static void ShowInChatList(ListViewItem container, ChatItemViewModel row) =>
        container.Visibility = row.IsFrozen ? Visibility.Collapsed : Visibility.Visible;

    // Recycled containers carry the last row's visibility, so each one is set as it is given a row.
    private void ChatList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.ItemContainer is ListViewItem container && args.Item is ChatItemViewModel row)
            ShowInChatList(container, row);
    }

    private void ChatLists_SizeChanged(object sender, SizeChangedEventArgs args) =>
        PinnedList.MaxHeight = Math.Max(0, args.NewSize.Height / 2);

    private void PinnedList_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (syncingPinnedSelection || PinnedList.SelectedItem is not ChatItemViewModel row || ChatList.SelectedItem == row) return;
        ChatList.SelectedItem = row;
    }

    private void MirrorPinnedSelection()
    {
        var selected = ChatList.SelectedItem is ChatItemViewModel { IsFrozen: true } row && Chats.FrozenChats.Contains(row) ? row : null;
        if (PinnedList.SelectedItem == selected) return;
        syncingPinnedSelection = true;
        try { PinnedList.SelectedItem = selected; }
        finally { syncingPinnedSelection = false; }
    }

    // Up and Down cross between the two lists as they would within one: Down from the last frozen pin goes to the first
    // row below, Up from that row back to the last pin. Other keys and positions are each list's own.
    private void ChatLists_PreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (Chats.FrozenChats.Count == 0 || args.Key is not (Windows.System.VirtualKey.Down or Windows.System.VirtualKey.Up)) return;
        var down = args.Key == Windows.System.VirtualKey.Down;
        var rows = Chats.Chats.Where(row => !row.IsDraft).ToList();
        var focused = (sender as ListViewBase)?.XamlRoot is { } root &&
            Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is ListViewItem { Content: ChatItemViewModel row } ? row : null;
        if (focused is null) return;
        var crossing = ReferenceEquals(sender, PinnedList)
            ? down && focused == Chats.FrozenChats[^1]
            : !down && rows.FirstOrDefault(row => !row.IsFrozen) == focused;
        if (!crossing) return;
        var index = rows.IndexOf(focused) + (down ? 1 : -1);
        if (index < 0 || index >= rows.Count) return;
        args.Handled = true;
        var target = rows[index];
        var list = target.IsFrozen ? PinnedList : ChatList;
        ChatList.SelectedItem = target;
        list.ScrollIntoView(target);
        list.UpdateLayout();
        (list.ContainerFromItem(target) as ListViewItem)?.Focus(FocusState.Keyboard);
    }

    // A frozen row's container in ChatList is collapsed at the top, so scrolling ChatList to it would jump to the top.
    private void ScrollChatIntoView(object row)
    {
        if (row is ChatItemViewModel { IsFrozen: true }) PinnedList.ScrollIntoView(row);
        else ChatList.ScrollIntoView(row);
    }
}
