using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using Windows.System;

namespace MessageLink.App;

// Window-wide keyboard shortcuts, the taskbar jump list, and launch commands (jump list tasks and chats) that
// arrive on first launch or are redirected from a second launch.
public sealed partial class MainWindow
{
    private bool chatsReady;
    private LaunchCommand? pendingLaunch;
    private string pendingLaunchFrom = "jumplist";

    private void InitializeShortcuts()
    {
        // inbox: the key works on the conversation list, so on the welcome, which stands in its place, it says an account comes first
        // (FirstUse.NeedsAccount, with that word) instead of changing a list nobody can see.
        void Add(VirtualKey key, VirtualKeyModifiers modifiers, Action action, string? inbox = null)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) =>
            {
                if (!CanRunCommand()) return;
                args.Handled = true;
                if (inbox is not null && WelcomeShown)
                {
                    AppLog.Write($"welcome request from=shortcut action={inbox}");
                    ShowActionNotice(FirstUse.NeedsAccount(inbox), needsAccount: true);
                    return;
                }
                action();
            };
            Root.KeyboardAccelerators.Add(accelerator);
        }
        Root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        Add(VirtualKey.N, VirtualKeyModifiers.Control, () => _ = ShowNewChatAsync(false));
        Add(VirtualKey.K, VirtualKeyModifiers.Control, () => _ = ShowCommandPaletteAsync());
        Add(VirtualKey.F1, VirtualKeyModifiers.None, () => OpenHelp(null, "shortcut"));
        Add(VirtualKey.N, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, () => _ = OpenCurrentInNewWindowAsync(), "inbox");
        Add(VirtualKey.Up, VirtualKeyModifiers.Menu, () => MoveChatSelection(-1), "inbox");
        Add(VirtualKey.Down, VirtualKeyModifiers.Menu, () => MoveChatSelection(1), "inbox");
        Add(VirtualKey.Left, VirtualKeyModifiers.Menu, () => _ = NavigateConversationAsync(-1), "inbox");
        Add(VirtualKey.Right, VirtualKeyModifiers.Menu, () => _ = NavigateConversationAsync(1), "inbox");
        for (var number = 0; number < 9; number++)
        {
            var index = number;
            Add(VirtualKey.Number1 + index, VirtualKeyModifiers.Control, () => OpenPinnedChat(index), "inbox");
        }
        Add((VirtualKey)0xBC /* comma */, VirtualKeyModifiers.Control, () => ShowSettings(true));
        Add((VirtualKey)0xBF /* slash */, VirtualKeyModifiers.Control, () => _ = ShowShortcutsAsync());
        Add(VirtualKey.I, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, ToggleServiceBadges);
        Add(VirtualKey.U, VirtualKeyModifiers.Control, ToggleUnread, "inbox");
        Add(VirtualKey.F, VirtualKeyModifiers.Control, SearchThisConversation, "search");
        // The search box has its own Ctrl+E, which a hidden box does not hear (FocusHeaderSearch).
        Add(VirtualKey.E, VirtualKeyModifiers.Control, FocusHeaderSearch);
        Add(VirtualKey.M, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, () => _ = ToggleChatSettingAsync(ChatSetting.Muted), "inbox");
        Add(VirtualKey.P, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, () => _ = ToggleChatSettingAsync(ChatSetting.Pinned), "inbox");
        // Alt+Shift+Up and Down, Ctrl+Tab and Ctrl+` are read from the window's PreviewKeyDown rather than added here: the
        // composer's own PreviewKeyDown takes Alt+Down in a linked conversation (it opens the service choices) before any
        // accelerator is asked, and it does not look at Shift, so an accelerator would never see Alt+Shift+Down there.
        // Ctrl+` as an accelerator never fires at all (ConsoleShortcut).
        InitializeRecentSwitcher();

        InitializeJumpList();
    }

    private void MoveChatSelection(int delta)
    {
        var rows = Chats.Chats.Where(row => !row.IsDraft).ToList();
        if (rows.Count == 0) return;
        ShowSettings(false);
        var index = ChatList.SelectedItem is ChatItemViewModel selected ? rows.IndexOf(selected) : -1;
        var next = index < 0 ? (delta > 0 ? 0 : rows.Count - 1) : Math.Clamp(index + delta, 0, rows.Count - 1);
        if (next == index) return;
        ChatList.SelectedItem = rows[next];
        ScrollChatIntoView(rows[next]);
    }

    // Whether a window-wide command may run now: nothing modal is up. The accelerators, Ctrl+Tab and the palette share it.
    private bool CanRunCommand() => !closed && !dialogOpen && photoWindow is null && !TourActive;

    // Alt+Shift+Down and Up: the next conversation in this view with something waiting (UnreadNavigation), opened the
    // way Alt+Down opens the next row. It stops at the end of the list and says so rather than wrapping.
    private void MoveUnreadSelection(int direction)
    {
        var rows = Chats.Chats.Where(row => !row.IsDraft).ToList();
        var current = ChatList.SelectedItem is ChatItemViewModel { IsDraft: false } selected ? selected.Chat.Id : null;
        var next = UnreadNavigation.Next(rows.Select(row => (row.Chat.Id, row.Chat.UnreadCount, row.Chat.IsMarkedUnread)).ToArray(), current, direction);
        var target = next is null ? null : rows.FirstOrDefault(row => row.Chat.Id == next);
        AppLog.Write($"shortcut unread moved={target is not null} direction={(direction > 0 ? "next" : "previous")}");
        // Reaching the end is news, not a problem: a confirmation that closes by itself, like Mute's, not a warning to dismiss.
        if (target is null) { ShowActionConfirmation("No more unread conversations in this view."); return; }
        ShowSettings(false);
        ChatList.SelectedItem = target;
        ScrollChatIntoView(target);
    }

    // Ctrl+F: search inside the open conversation; with none open, the search box at the top.
    private void SearchThisConversation()
    {
        var chat = SelectedChat();
        AppLog.Write($"shortcut search scope={(chat is null ? "all" : "conversation")}");
        if (chat is null) FocusHeaderSearch();
        else _ = OpenSearchAsync(chatId: chat.Id);
    }

    // Ctrl+Shift+M and Ctrl+Shift+P: the conversation menu's Mute and Pin, on the open conversation. Local to this PC.
    private async Task ToggleChatSettingAsync(ChatSetting setting)
    {
        if (SelectedChat() is not { } chat) return;
        if (await WithPreferencesAsync(preferences => preferences.ToggleAsync(chat, setting)) is not { } toggled) return;
        if (!PreferenceShown(toggled.Result) || closed) return;
        ShowActionConfirmation(toggled.Word);
    }

    // A confirmation in the action bar, which otherwise carries failures: informational rather than a warning, and gone
    // after a few seconds unless something else has been said there since. Any other message puts the warning back.
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? confirmationTimer;
    private bool confirming, confirmationHooked;
    private void ShowActionConfirmation(string message)
    {
        if (closed) return;
        if (!confirmationHooked)
        {
            confirmationHooked = true;
            ActionNotice.RegisterPropertyChangedCallback(InfoBar.MessageProperty, (_, _) => { if (!confirming) ActionNotice.Severity = InfoBarSeverity.Warning; });
            confirmationTimer = DispatcherQueue.CreateTimer();
            confirmationTimer.Interval = TimeSpan.FromSeconds(4);
            confirmationTimer.IsRepeating = false;
            confirmationTimer.Tick += (_, _) => { if (!closed && ActionNotice.Severity == InfoBarSeverity.Informational) ActionNotice.IsOpen = false; };
            Closed += (_, _) => confirmationTimer.Stop();
        }
        confirming = true;
        try { ActionNotice.Severity = InfoBarSeverity.Informational; ShowActionNotice(message); }
        finally { confirming = false; }
        confirmationTimer!.Stop(); confirmationTimer.Start();
    }

    // Through the one writer, so Settings and the service menu show the change too.
    private void ToggleServiceBadges()
    {
        var show = !Chats.ShowServiceBadges;
        SetServiceBadges(show);
        AppLog.Write($"shortcut service icons shown={show}");
    }

    private void OpenPinnedChat(int index)
    {
        if (index < Chats.Inbox.PinnedChats.Count) _ = OpenChatByIdAsync(Chats.Inbox.PinnedChats[index].Id, "pinned");
    }

    public void BringToFront()
    {
        if (closed) return;
        // Still being drawn for its launch: not shown at all until it has drawn, so that its first show, the one Windows
        // plays its open animation for, has the finished window in it. The reveal shows it (MainWindow.StartupReveal).
        if (HeldForLaunch) { RequestShowAfterLaunch(); return; }
        var wasHidden = !AppWindow.IsVisible;
        if (maximizeOnShow) { maximizeOnShow = false; if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter) presenter.Maximize(); }
        WindowActivation.BringToFront(this);
        // A window coming back from the tray gets a new taskbar button; set its unread overlay again.
        if (wasHidden) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => UnreadChats_Changed(this, EventArgs.Empty));
    }

    // Commands wait until the connection and conversation list are ready. from names who asked, for the log line.
    public void RunLaunchCommand(LaunchCommand? command, string from = "jumplist")
    {
        if (command is null || closed) return;
        startupConversation.Cancel();
        if (!chatsReady) { pendingLaunch = command; pendingLaunchFrom = from; return; }
        _ = RunLaunchCommandAsync(command, from);
    }

    private void RunPendingLaunch()
    {
        chatsReady = true;
        if (pendingLaunch is not { } launch || closed) return;
        pendingLaunch = null;
        _ = RunLaunchCommandAsync(launch, pendingLaunchFrom);
    }

    private async Task RunLaunchCommandAsync(LaunchCommand command, string from)
    {
        if (dialogOpen || closed) return;
        // Nothing set up yet: the welcome answers, saying what to do next (MainWindow.Welcome).
        if (AnswerWhileWelcome(command, from)) return;
        switch (command.Action)
        {
            case LaunchAction.NewChat: await ShowNewChatAsync(false); break;
            case LaunchAction.Search: OpenTitleSearch(); break;
            case LaunchAction.OpenChat when command.ChatId is { } id: await OpenChatByIdAsync(id, from); break;
        }
    }

    // The one way a conversation is opened by its id, wherever the request came from: the pinned keys, the palette, the
    // jump list, Ctrl+Tab, the tray and the rest. from is a fixed word naming that place, for the log line at the end.
    private async Task OpenChatByIdAsync(string chatId, string from = "list")
    {
        if (dialogOpen || closed || startingChat) return;
        await Merges.EnsureLoadedAsync();
        chatId = Merges.DisplayId(chatId);
        // A conversation with its own window comes to the front there.
        if (conversationWindows.Show(chatId)) { navigation.Visit(chatId); UpdateNavigationButtons(); LogChatOpen(from, ownWindow: true, revealed: false); return; }
        ShowSettings(false);
        var row = Chats.Chats.FirstOrDefault(c => c.Chat.Id == chatId);
        var revealed = false;
        if (row is null)
        {
            var chat = Chats.Inbox.FindLoaded(chatId);
            if (chat is null)
            {
                try { chat = await chatReader.GetChatAsync(chatId); }
                catch (Exception) { ShowChatListNotice("Could not open that conversation. Check the connection; it may also have been deleted."); return; }
                if (closed) return;
            }
            row = RevealChat(chat, "open");
            if (row is null) return;
            revealed = true;
        }
        showingConversation = true; UpdateLayoutMode();
        ChatList.SelectedItem = row;
        ScrollChatIntoView(row);
        LogChatOpen(from, ownWindow: false, revealed);
    }
    private static void LogChatOpen(string from, bool ownWindow, bool revealed) =>
        AppLog.Write($"chat open from={from} own_window={ownWindow} revealed={revealed}");

    // Opening a conversation from outside the list clears whatever filter would hide its row; see
    // ChatListViewModel.RevealChat. The line says which filters that took and whether the row could then be listed.
    private ChatItemViewModel? RevealChat(ChatSummary chat, string from)
    {
        var (row, cleared) = Chats.RevealChat(chat);
        LogReveal(from, cleared, row is not null);
        return row;
    }
    private static void LogReveal(string from, ChatListFilters cleared, bool listed) =>
        AppLog.Write($"chat list reveal from={from} cleared={cleared.ToString().Replace(", ", "+")} listed={listed}");

    private async Task ShowShortcutsAsync()
    {
        if (dialogOpen || closed) return;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        try
        {
            var grid = new Grid { ColumnSpacing = 24, RowSpacing = 10 };
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            void AddRow(string keys, string action)
            {
                grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
                var key = new TextBlock { Text = keys, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, MaxWidth = 220 };
                var label = new TextBlock { Text = action, Opacity = .78, TextWrapping = TextWrapping.Wrap };
                Grid.SetRow(key, grid.RowDefinitions.Count - 1);
                Grid.SetRow(label, grid.RowDefinitions.Count - 1); Grid.SetColumn(label, 1);
                grid.Children.Add(key); grid.Children.Add(label);
            }
            void AddHeading(string text)
            {
                grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
                var heading = new TextBlock { Text = text, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0) };
                Grid.SetRow(heading, grid.RowDefinitions.Count - 1); Grid.SetColumnSpan(heading, 2);
                grid.Children.Add(heading);
            }
            foreach (var (keys, action) in MessageLink.Presentation.Help.AppShortcuts.Main) AddRow(keys, action);
            AddHeading("Photo viewer");
            foreach (var (keys, action) in MessageLink.Presentation.Help.AppShortcuts.Photo) AddRow(keys, action);
            AddHeading("Tips");
            foreach (var (gesture, action) in MessageLink.Presentation.Help.AppShortcuts.Tips) AddRow(gesture, action);
            var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = "Keyboard shortcuts", Content = grid, CloseButtonText = "Close", DefaultButton = ContentDialogButton.Close };
            await dialog.ShowAsync();
        }
        finally { lease.Dispose(); }
    }
}
