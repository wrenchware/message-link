using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MessageLink.Presentation.Services;
using Windows.System;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    private bool threadListCollapsed;
    private DataTemplate? expandedChatTemplate;
    private bool? appliedThreadListCollapsed;
    private readonly ConversationNavigation navigation = new();
    private bool navigatingConversation;
    private bool navigationUpdateQueued;
    private Task selectedConversationOpen = Task.CompletedTask;

    private void InitializeConversationNavigation()
    {
        expandedChatTemplate = ChatList.ItemTemplate;
        Chats.Chats.CollectionChanged += NavigationRowsChanged;
        Chats.PropertyChanged += NavigationStateChanged;
        Closed += (_, _) =>
        {
            Chats.Chats.CollectionChanged -= NavigationRowsChanged;
            Chats.PropertyChanged -= NavigationStateChanged;
            navigation.Clear();
        };
    }
    private void NavigationRowsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
    {
        // A refresh can replace thousands of rows; inspect retained targets once after that batch.
        if (navigationUpdateQueued) return;
        navigationUpdateQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        { navigationUpdateQueued = false; if (!closed) UpdateNavigationButtons(); });
    }
    private void NavigationStateChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(Chats.HasMore) or nameof(Chats.Scope) or nameof(Chats.SelectedFilter) or nameof(Chats.LabelFilter))
            ApplyThreadPaneMode();
    }

    private void ThreadPaneToggle_Click(object sender, RoutedEventArgs args) => _ = ToggleThreadPaneAsync();
    private async Task ToggleThreadPaneAsync()
    {
        if (togglingThreadPane) return;
        togglingThreadPane = true;
        try
        {
            // Beside a conversation only: in a narrow window the full list takes the whole width instead.
            var animate = Views.Motion.Enabled && Root.ActualWidth >= 800;
            var before = ChatColumn.ActualWidth;
            var snapshot = animate && !threadListCollapsed ? await SnapshotThreadListAsync() : null;
            threadListCollapsed = !threadListCollapsed;
            glideThreadPaneToggle = true;
            if (!threadListCollapsed && Root.ActualWidth < 800) showingConversation = false;
            UpdateLayoutMode(); SaveLayout();
            if (ChatList.SelectedItem is { } selected) ScrollChatIntoView(selected);
            if (animate) GlideThreadPane(before, snapshot);
        }
        finally { togglingThreadPane = false; }
    }

    // Layout changes once and at once; only drawing moves. The conversation side starts where it was and glides to its
    // new place. Opening, the list is uncovered behind its edge. Closing, the full rows have already become avatars, so
    // a picture of them taken first is covered by the same edge and fades, over the rail that is already there.
    private const double ThreadPaneGlideMilliseconds = 300;
    private bool togglingThreadPane;
    private int threadPaneGlide;
    private async Task<Image?> SnapshotThreadListAsync()
    {
        try
        {
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
            await bitmap.RenderAsync(ChatPane);
            var image = new Image { Source = bitmap, Width = ChatPane.ActualWidth, Height = ChatPane.ActualHeight, Stretch = Stretch.Fill,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = ChatPane.Margin, IsHitTestVisible = false };
            Grid.SetColumnSpan(image, 2);
            return image;
        }
        catch (Exception) { return null; }
    }
    private void GlideThreadPane(double before, Image? snapshot)
    {
        Root.UpdateLayout();
        var shift = (float)(ChatColumn.ActualWidth - before);
        if (Math.Abs(shift) < 1) return;
        var glide = ++threadPaneGlide;
        foreach (var element in new UIElement[] { ConversationSurface, ConversationPane, ThreadDivider })
            Views.Motion.SlideFromX(element, -shift, ThreadPaneGlideMilliseconds);
        if (snapshot is not null)
        {
            Messenger.Children.Insert(Messenger.Children.IndexOf(ChatPane) + 1, snapshot);
            Views.Motion.ClipRight(snapshot, 0, -shift, ThreadPaneGlideMilliseconds, fade: true, () => Messenger.Children.Remove(snapshot));
        }
        else if (shift > 0)
            Views.Motion.ClipRight(ChatPane, shift, 0, ThreadPaneGlideMilliseconds, fade: false, () => { if (glide == threadPaneGlide) Views.Motion.ClearClip(ChatPane); });
    }
    private void ApplyThreadPaneMode()
    {
        if (expandedChatTemplate is null) return;
        ExpandedChatHeader.Visibility = threadListCollapsed ? Visibility.Collapsed : Visibility.Visible;
        CompactHeaderMore.Visibility = threadListCollapsed ? Visibility.Visible : Visibility.Collapsed;
        var template = threadListCollapsed ? (DataTemplate)Root.Resources["CompactChatTemplate"] : expandedChatTemplate;
        if (ChatList.ItemTemplate != template) ChatList.ItemTemplate = PinnedList.ItemTemplate = template;
        if (appliedThreadListCollapsed != threadListCollapsed)
            ThreadPaneToggle.Content = new PathIcon { Width = 20, Height = 20,
                Data = (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), Root.Resources[threadListCollapsed ? "PaneExpand" : "PaneContract"]) };
        var name = threadListCollapsed ? "Expand conversation list" : "Collapse conversation list";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ThreadPaneToggle, name);
        ToolTipService.SetToolTip(ThreadPaneToggle, name);
        ToolTipService.SetToolTip(CompactHeaderMore, string.Join(" · ", new[] { ViewName(Chats.Scope) }.Concat(ActiveFilters())));
        if (appliedThreadListCollapsed != threadListCollapsed)
            ThreadLoadMore.Content = threadListCollapsed ? new FontIcon { Glyph = "\uE70D", FontSize = 14 } : "Load more conversations";
        appliedThreadListCollapsed = threadListCollapsed;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ThreadLoadMore, "Load more conversations");
        // Named on hover only while collapsed, when it is an arrow: expanded, it says so itself.
        ToolTipService.SetToolTip(ThreadLoadMore, threadListCollapsed ? "Load more conversations" : null);
        EmptyChatView.Visibility = !threadListCollapsed && initialized && Chats.Chats.Count == 0 && !Chats.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        UpdateCompactNotices();
    }
    // Where the toggle's 20 DIP icon starts: in line with the filter text over the full list, and centred over the
    // rail's 42 DIP avatars (centre 12 + 12 + 21 = 45) when collapsed, unless that would crowd Back in a narrow window.
    private const double ExpandedToggleIconLeft = 23, CompactToggleIconLeft = 35;
    private bool glideThreadPaneToggle;
    private double ThreadPaneToggleIconLeft()
    {
        if (!threadListCollapsed) return ExpandedToggleIconLeft;
        var back = NavigationBack.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point()).X;
        var room = back - 4 - ThreadPaneToggle.Padding.Right - 20;
        return Math.Clamp(room, ExpandedToggleIconLeft, CompactToggleIconLeft);
    }
    private void ThreadPaneToggle_LayoutUpdated(object? sender, object args)
    {
        // Layout holds the resting place; a toggle glides the icon there with a composition translation, which never
        // reaches layout, so hit testing and this measurement always see where it is going rather than where it is drawn.
        // The margin is set outright from the parent, which it does not move, rather than nudged by how far the icon is
        // off: the title bar re-arranges a pass late, so a nudge read twice before then would be added twice.
        if (ThreadPaneToggle.Content is not PathIcon { ActualWidth: > 0 } icon || Root.ActualWidth <= 0 ||
            VisualTreeHelper.GetParent(ThreadPaneToggle) is not UIElement parent) return;
        var start = parent.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point()).X
            + icon.TransformToVisual(ThreadPaneToggle).TransformPoint(new Windows.Foundation.Point()).X;
        var margin = ThreadPaneToggleIconLeft() - start;
        var shift = margin - ThreadPaneToggle.Margin.Left;
        if (Math.Abs(shift) <= .5) return;
        ThreadPaneToggle.Margin = new Thickness(margin, 0, 0, 0);
        if (glideThreadPaneToggle) Views.Motion.SlideFromX(ThreadPaneToggle, (float)-shift, ThreadPaneGlideMilliseconds);
        glideThreadPaneToggle = false;
    }

    // The window buttons in the title bar's icon color, as the toggle beside them, active or not (CaptionButtons).
    private void MatchCaptionButtons()
    {
        Services.CaptionButtons.Match(AppWindow, ThreadPaneToggle.Foreground, Root.Background);
    }

    private IEnumerable<InfoBar> OpenListNotices() => new[] { CrashNotice, ChatListNotice, ConnectionNotice, ActionNotice, JoinNotice }.Where(bar => bar is { IsOpen: true });
    private void UpdateCompactNotices()
    {
        var notices = OpenListNotices().ToArray();
        ChatNotices.Visibility = !threadListCollapsed && notices.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CompactNotice.Visibility = threadListCollapsed && notices.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(CompactNotice, string.Join("\n", notices.Select(bar => bar.Message)));
    }
    private async void CompactNotice_Click(object sender, RoutedEventArgs args)
    {
        if (!CanRunCommand()) return;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        try
        {
            await new ContentDialog { XamlRoot = Root.XamlRoot, Title = "Conversation list", CloseButtonText = "Close",
                Content = new TextBlock { Text = string.Join("\n\n", OpenListNotices().Select(bar => bar.Message)), TextWrapping = TextWrapping.Wrap } }.ShowAsync();
        }
        finally { lease.Dispose(); }
    }

    private MenuFlyout BuildCompactHeaderMenu()
    {
        var menu = new MenuFlyout();
        var create = new MenuFlyoutItem { Text = "New chat", Icon = new FontIcon { Glyph = "\uE932" }, KeyboardAcceleratorTextOverride = "Ctrl+N" };
        create.Click += NewChat_Click;
        menu.Items.Add(create);
        menu.Items.Add(new MenuFlyoutSeparator());
        // The view menu carries the labels, and its name says which are chosen, as its button does.
        menu.Items.Add(Submenu(string.Join(" ", ViewPillScope.Text, ViewPillText.Text).Trim(), BuildViewMenu()));
        menu.Items.Add(Submenu(SourcePillText.Text, BuildServiceMenu()));
        if (Chats.HasMore)
        {
            var more = new MenuFlyoutItem { Text = "Load more conversations", Command = Chats.LoadMoreCommand };
            menu.Items.Add(more);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var actions = BuildHeaderMenu();
        while (actions.Items.Count > 0) { var item = actions.Items[0]; actions.Items.RemoveAt(0); menu.Items.Add(item); }
        return menu;
    }
    private static MenuFlyoutSubItem Submenu(string title, MenuFlyout source)
    {
        var submenu = new MenuFlyoutSubItem { Text = title };
        while (source.Items.Count > 0) { var item = source.Items[0]; source.Items.RemoveAt(0); submenu.Items.Add(item); }
        return submenu;
    }
    private void CompactHeaderMore_Click(object sender, RoutedEventArgs args) => BuildCompactHeaderMenu().ShowAt((FrameworkElement)sender);

    private HashSet<string> NavigationTargets() => Chats.Inbox.AllLoadedChats.Select(chat => Merges.DisplayId(chat.Id))
        .Concat(Chats.Chats.Where(row => row.IsRealChat).Select(row => row.Chat.Id)).ToHashSet(StringComparer.Ordinal);
    private void UpdateNavigationButtons()
    {
        if (NavigationBack is null) return;
        if (navigation.Visits.Count < 2) { NavigationBack.IsEnabled = NavigationForward.IsEnabled = false; return; }
        var available = NavigationTargets();
        NavigationBack.IsEnabled = !navigatingConversation && navigation.Peek(-1, available.Contains) is not null;
        NavigationForward.IsEnabled = !navigatingConversation && navigation.Peek(1, available.Contains) is not null;
    }
    private async void NavigationBack_Click(object sender, RoutedEventArgs args) => await NavigateConversationAsync(-1);
    private async void NavigationForward_Click(object sender, RoutedEventArgs args) => await NavigateConversationAsync(1);
    private async Task NavigateConversationAsync(int direction)
    {
        if (navigatingConversation || !CanRunCommand()) return;
        var step = navigation.Move(direction, NavigationTargets().Contains);
        if (step is null) return;
        navigatingConversation = true; UpdateNavigationButtons();
        try
        {
            selectedConversationOpen = Task.CompletedTask;
            await OpenChatByIdAsync(step.ChatId, "navigation");
            await selectedConversationOpen;
            if (!conversationWindows.IsOpen(step.ChatId) && (History.ActiveChatId is not { } current || Merges.DisplayId(current) != step.ChatId)) navigation.RollBack(step);
        }
        catch (Exception)
        {
            navigation.RollBack(step);
            ShowActionNotice("Could not open this conversation. Try again.");
        }
        finally { navigatingConversation = false; UpdateNavigationButtons(); }
    }
}
