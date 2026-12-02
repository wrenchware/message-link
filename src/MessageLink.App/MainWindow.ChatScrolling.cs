using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    private VisualStateGroup? chatScrollIndicators;
    private ScrollViewer? chatScroller;
    private bool chatListHovered;
    private bool updatingChatIndicator;
    private DispatcherTimer? chatTimeTimer;
    private bool threadInteraction;
    private void InitializeThreadFollowing()
    {
        Root.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(ThreadFocusPointer), true);
        ChatList.AddHandler(UIElement.PointerWheelChangedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => threadInteraction = true), true);
        Root.GotFocus += (_, _) =>
        {
            if (Root.XamlRoot is not null && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(Root.XamlRoot) is Control { FocusState: FocusState.Keyboard } control)
                threadInteraction = IsWithin(control, ChatPane);
        };
        Chats.NewMessagesReceived += NewThreadMessage;
        Closed += (_, _) => Chats.NewMessagesReceived -= NewThreadMessage;
    }
    private static bool IsWithin(DependencyObject? element, DependencyObject parent)
    {
        for (; element is not null; element = VisualTreeHelper.GetParent(element)) if (element == parent) return true;
        return false;
    }
    private void ThreadFocusPointer(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
        => threadInteraction = IsWithin(args.OriginalSource as DependencyObject, ChatPane);
    private void NewThreadMessage(object? sender, EventArgs args)
    {
        if (threadInteraction && notificationPreferences.WindowFocused) return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (closed || (threadInteraction && notificationPreferences.WindowFocused) || chatScroller is null) return;
            ChatList.UpdateLayout();
            chatScroller.ChangeView(null, 0, null, true);
            UpdateChatAnchoring();
        });
    }

    private void ChatList_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
    { chatListHovered = true; ShowChatScrollbar(); }

    private void ChatList_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
    { chatListHovered = false; ShowChatScrollbar(); }

    private void ChatList_BringIntoViewRequested(UIElement sender, BringIntoViewRequestedEventArgs args)
    {
        // Pointer context menus can restore focus without scrolling the list to that row.
        if (ChatList.XamlRoot is not null && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(ChatList.XamlRoot) is Control { FocusState: not FocusState.Keyboard }) args.Handled = true;
    }

    private void ChatList_Loaded(object sender, RoutedEventArgs args)
    {
        if (chatTimeTimer is null)
        {
            chatTimeTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            // One clock reading for the whole sweep, and each row raises a change only if its own text moved on.
            chatTimeTimer.Tick += (_, _) => { var now = DateTimeOffset.Now; foreach (var row in Chats.Chats) row.RefreshTime(now); };
            chatTimeTimer.Start();
            Closed += (_, _) => chatTimeTimer.Stop();
        }
        if (chatScrollIndicators is not null) chatScrollIndicators.CurrentStateChanged -= ChatScrollIndicatorChanged;
        if (chatScroller is not null) chatScroller.ViewChanged -= ChatScrollPositionChanged;
        chatScroller = FindScrollViewer(ChatList);
        chatScroller?.ApplyTemplate();
        if (chatScroller is not null) chatScroller.ViewChanged += ChatScrollPositionChanged;
        UpdateChatAnchoring();
        chatScrollIndicators = chatScroller is null ? null : FindIndicatorStates(chatScroller);
        if (chatScrollIndicators is not null) chatScrollIndicators.CurrentStateChanged += ChatScrollIndicatorChanged;
        ShowChatScrollbar();
    }

    private void ChatScrollPositionChanged(object? sender, ScrollViewerViewChangedEventArgs args) => UpdateChatAnchoring();

    private void UpdateChatAnchoring()
    {
        // At the top, new/reordered rows must stay visible instead of being anchored
        // above the viewport. Further down, preserve the user's current reading place.
        if (ChatList.ItemsPanelRoot is ItemsStackPanel panel && chatScroller is not null)
            panel.ItemsUpdatingScrollMode = chatScroller.VerticalOffset <= 2
                ? ItemsUpdatingScrollMode.KeepScrollOffset : ItemsUpdatingScrollMode.KeepItemsInView;
    }

    private static VisualStateGroup? FindIndicatorStates(DependencyObject root)
    {
        if (root is FrameworkElement element)
            foreach (var group in VisualStateManager.GetVisualStateGroups(element))
                if (group.Name == "ScrollingIndicatorStates") return group;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindIndicatorStates(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    private void ChatScrollIndicatorChanged(object? sender, VisualStateChangedEventArgs args)
    {
        if (!updatingChatIndicator && args.NewState?.Name != (chatListHovered ? "MouseIndicator" : "NoIndicator")) ShowChatScrollbar();
    }

    private void ShowChatScrollbar()
    {
        if (chatScroller is null || updatingChatIndicator) return;
        updatingChatIndicator = true;
        try { VisualStateManager.GoToState(chatScroller, chatListHovered ? "MouseIndicator" : "NoIndicator", false); }
        finally { updatingChatIndicator = false; }
    }
}
