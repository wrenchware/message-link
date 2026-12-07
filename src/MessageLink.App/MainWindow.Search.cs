using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Views;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    // The same clearing as opening a conversation from outside the list, so a filter added later is cleared by both.
    private void ClearAllFilters_Click(object sender, RoutedEventArgs args)
    { Chats.ClearFilters(InboxScope.Inbox); showingConversation = false; UpdateLayoutMode(); }
    // The Services dropdown's menu: the services (and accounts, where a service has more than one, under a small heading),
    // then what a conversation is as a submenu, then Clear filters and the service badges. Which conversations are shown
    // (all, unread, archived, spam) and the label have their own dropdowns beside it.
    private void FilterAccounts_Click(object sender, RoutedEventArgs args) => BuildServiceMenu().ShowAt((FrameworkElement)sender);

    private MenuFlyout BuildServiceMenu()
    {
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var accountSection = false;
        int services = 0, unreadServices = 0;
        var choices = new List<(ChatFilter Filter, ToggleMenuFlyoutItem Item)>();
        foreach (var filter in Chats.Filters)
        {
            // How many conversations wait there, by the badge's own test, at the row's end where a shortcut would sit.
            // The menu is built as it opens, so the number is already final when it is first shown.
            var count = Chats.Inbox.UnreadCountFor(filter.AccountId, filter.Network);
            if (filter.AccountId is not null || filter.Network is not null) { services++; if (count > 0) unreadServices++; }
            if (filter.AccountId is not null && !accountSection)
            {
                menu.Items.Add(FilterHeading("Accounts"));
                accountSection = true;
            }
            var choice = new ToggleMenuFlyoutItem { Text = filter.Label,
                IsChecked = filter.AccountId is null && filter.Network is null ? !Chats.HasAccountFilter : Chats.SelectedFilters.Contains(filter),
                KeyboardAcceleratorTextOverride = count > 99 ? "99+" : count > 0 ? count.ToString(CultureInfo.CurrentCulture) : "" };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(choice, count > 0 ? $"{filter.Label}, {count} unread" : filter.Label);
            choices.Add((filter, choice));
            choice.Click += (_, _) =>
            {
                Chats.ToggleServiceFilter(filter);
                foreach (var (selected, item) in choices)
                    item.IsChecked = selected.AccountId is null && selected.Network is null ? !Chats.HasAccountFilter : Chats.SelectedFilters.Contains(selected);
            };
            menu.Items.Add(choice);
        }
        // A second choice beside the services, in its own group so the two combine: a service says where a conversation
        // came from and this says what it is. Google Voice threads every call and voicemail like a conversation, so
        // without this they are scattered through the inbox with no way to see only one sort. Only Voice has calls and
        // voicemails, so the submenu shows where Voice is connected, or while one of its kinds is chosen.
        if (Chats.Filters.Any(filter => filter.Network == Services.GoogleVoice.GoogleVoiceModels.Network) || Chats.Kind != ChatKind.All)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var types = new MenuFlyoutSubItem { Text = Chats.Kind == ChatKind.All ? "Type" : $"Type · {Chats.Kind}" };
            foreach (var (kind, label) in new[]
            {
                (ChatKind.All, "All types"), (ChatKind.Messages, "Messages"), (ChatKind.Calls, "Calls"), (ChatKind.Voicemails, "Voicemails"),
            })
            {
                var choice = new RadioMenuFlyoutItem { GroupName = "ConversationKind", Text = label, IsChecked = Chats.Kind == kind };
                choice.Click += (_, _) => Chats.Kind = kind;
                types.Items.Add(choice);
            }
            menu.Items.Add(types);
        }
        // Everything above back to the whole inbox at once, offered only while something narrows it: the same test as the
        // empty list's link, so Archive, Spam and Drafts count too, since Clear filters leaves them as well.
        if (Chats.HasActiveFilters)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var clear = new MenuFlyoutItem { Text = "Clear filters", Icon = new FontIcon { Glyph = ((char)0xE894).ToString() } };
            clear.Click += (_, _) => { ClearAllFilters_Click(clear, new RoutedEventArgs()); Services.AppLog.Write("filter cleared"); };
            menu.Items.Add(clear);
        }
        // The same switch as in Settings, kept here beside the services it marks.
        menu.Items.Add(new MenuFlyoutSeparator());
        var badges = new ToggleMenuFlyoutItem { Text = "Show service badges", IsChecked = Chats.ShowServiceBadges, KeyboardAcceleratorTextOverride = "Ctrl+Shift+I" };
        badges.Click += (_, _) => SetServiceBadges(badges.IsChecked);
        menu.Items.Add(badges);
        Services.AppLog.Write($"filter menu opened services={services} unread_services={unreadServices}");
        return menu;
    }
    // A section's name in the filter menu: small, and not a command, so neither the pointer nor a screen reader stops on it.
    private static MenuFlyoutItem FilterHeading(string text)
    {
        var heading = new MenuFlyoutItem { Text = text, IsEnabled = false, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Padding = new Thickness(11, 8, 11, 2) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(heading, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        return heading;
    }
    private async void Search_Click(object sender, RoutedEventArgs e) => await OpenSearchAsync();

    private CancellationTokenSource? unifiedSearchRequest;
    private MessageLink.Presentation.Services.ProfileEpoch? unifiedSearchEpoch;
    // Messenger and Instagram answers and call times, kept across keystrokes (each builds a new model) so the header is held
    // to the same rate rules as New chat. Another profile's answers are not this one's.
    private readonly MessageLink.Presentation.Services.RemoteContactCache headerContactCache = new();
    private string? headerContactCacheProfile;
    private async void TitleSearch_Changed(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) await SearchHeaderAsync(true);
    }
    private async Task SearchHeaderAsync(bool debounce)
    {
        unifiedSearchRequest?.Cancel(); unifiedSearchRequest?.Dispose(); unifiedSearchRequest = new();
        var token = unifiedSearchRequest.Token;
        var query = TitleSearch.Text;
        TitleSearch.ItemsSource = null;
        if (string.IsNullOrWhiteSpace(query) || query.Length > 1000) return;
        // The first keystroke starts reading Messenger's kept history and hurries Google's archive, while the pause for the
        // next one runs.
        App.Ports.WarmSearchArchives();
        try
        {
            if (debounce) await Task.Delay(350, token);
            var at = await MessageLink.Presentation.Services.ProfileEpochs.ReadAsync(accessTokens);
            var profile = at.Profile;
            token.ThrowIfCancellationRequested();
            if (closed) return;
            // Nothing signed in anywhere, so nothing to search: said under the box rather than nothing at all, and Enter opens Accounts.
            if (profile is null)
            {
                if (!NoServiceSetUp()) return;
                TitleSearch.ItemsSource = new[] { new UnifiedSearchRow(Services.FirstUse.NeedsAccount("search") + " Press Enter to open Settings → Connections.") };
                TitleSearch.IsSuggestionListOpen = true;
                return;
            }
            if (headerContactCacheProfile != profile) { headerContactCache.Clear(); headerContactCacheProfile = profile; }
            var model = new UnifiedSearchViewModel(App.Ports.SearchBackend, App.Ports.ContactBackend, headerContactCache);
            var displayed = new System.Collections.ObjectModel.ObservableCollection<UnifiedSearchRow> { new("Searching…") };
            TitleSearch.ItemsSource = displayed;
            TitleSearch.IsSuggestionListOpen = true;
            await model.SearchAsync(query, Connection.Accounts.ToArray(), token, async rows =>
            {
                if (!await at.StillAsync(token)) return;
                token.ThrowIfCancellationRequested();
                if (closed) return;
                unifiedSearchEpoch = at;
                // Keep existing message result instances and selection while slower sections append.
                var common = 0;
                while (common < displayed.Count && common < rows.Count && displayed[common] == rows[common]) common++;
                while (displayed.Count > common) displayed.RemoveAt(displayed.Count - 1);
                foreach (var row in rows.Skip(common)) displayed.Add(row);
            });
        }
        catch (OperationCanceledException) { }
        catch { if (!token.IsCancellationRequested && !closed) TitleSearch.ItemsSource = new[] { new UnifiedSearchRow("Search unavailable — check connection") }; }
    }
    private async void TitleSearch_Submitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (args.ChosenSuggestion is not UnifiedSearchRow { IsSelectable: true } row)
        {
            // With nothing to search, Enter goes where an account is connected, and says why there.
            if (await MessageLink.Presentation.Services.NotificationIdentity.ProfileAsync(accessTokens) is null && NoServiceSetUp() && !closed)
            {
                Services.AppLog.Write("search refused reason=no_account");
                ClearHeaderSearch();
                ShowSettings(true, SettingsPage.Accounts);
                ShowActionNotice(Services.FirstUse.NeedsAccount("search"), needsAccount: true);
                return;
            }
            await SearchHeaderAsync(false);
            return;
        }
        if (dialogOpen || closed) return;
        unifiedSearchRequest?.Cancel(); TitleSearch.IsSuggestionListOpen = false;
        try
        {
            if (unifiedSearchEpoch is not { } at || !await at.StillAsync()) return;
            if (row.Contact is { } person) { ClearHeaderSearch(); await ShowNewChatAsync(false, person); return; }
            if (row.Hit is { } hit)
            {
                var chat = await chatReader.GetChatAsync(hit.Chat.Id);
                if (closed || !await at.StillAsync()) return;
                ClearHeaderSearch();
                await OpenSearchHitAsync(hit with { Chat = chat });
            }
        }
        catch { ShowActionNotice("Could not open this search result. Try again."); }
    }

    // Leaving the search box (click or Tab elsewhere in the app) without choosing a result clears the query.
    private void InitializeSearchDismiss()
    {
        void DismissIfOutside(object? element)
        {
            if (element is not DependencyObject target || !IsOutsideSearch(target)) return;
            if (TitleSearch.Text.Length > 0 || TitleSearch.IsSuggestionListOpen) ClearHeaderSearch();
            CloseTitleSearch();
        }
        TitleSearch.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        { if (!closed && Root.XamlRoot is { } root) DismissIfOutside(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root)); });
        Root.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, args) => DismissIfOutside(args.OriginalSource)), true);
    }
    private bool IsOutsideSearch(DependencyObject element)
    {
        for (var current = element; current is not null; current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current))
        {
            if (current == TitleSearch) return false;
            if (current == Root) return true;
        }
        return false; // Popups, including the suggestion list and dialogs, are not under Root.
    }

    private void ClearHeaderSearch()
    {
        unifiedSearchRequest?.Cancel();
        TitleSearch.IsSuggestionListOpen = false; TitleSearch.ItemsSource = null; TitleSearch.Text = "";
        unifiedSearchEpoch = null;
    }
    // A window that starts at a high scale has WinUI's TitleBar reserve the caption buttons' inset in physical pixels as if
    // they were layout units (measured at 225%: 288 where the buttons take 128). The content column left over is then
    // too narrow at 250%, and it cuts off the search box at its own right edge. The inset is restored to layout units here.
    private void CorrectTitleBarPadding()
    {
        if (TitleContentColumn() is not { } content ||
            Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(content) is not Grid { ColumnDefinitions.Count: 12 } bar ||
            Root.XamlRoot is not { RasterizationScale: > 0 } root) return;
        var inset = AppWindow.TitleBar.RightInset / root.RasterizationScale;
        // GridLength throws on a negative or non-finite width, and this runs in LayoutUpdated, so a bad reading while the
        // window changes display or scale would end the app. Leave the padding for the next pass.
        if (!double.IsFinite(inset) || inset < 0) return;
        var padding = bar.ColumnDefinitions[11];
        if (Math.Abs(padding.ActualWidth - inset) > .5) padding.Width = new GridLength(inset);
    }
    private FrameworkElement? TitleContentColumn() =>
        Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(TitleSearchGroup) is FrameworkElement presenter &&
        Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(presenter) is FrameworkElement { Name: "PART_ContentPresenterGrid" } content ? content : null;

    // Below this width the box has no useful room beside the list toggle and the caption buttons, so it becomes a
    // magnifier that opens it across the title bar until the person leaves it.
    private const double TitleSearchIconBelow = 640;
    private bool titleSearchOpened;
    private bool TitleSearchCompact => Root.ActualWidth is > 0 and < TitleSearchIconBelow;
    private void UpdateTitleSearchLayout()
    {
        var compact = TitleSearchCompact;
        if (!compact) titleSearchOpened = false;
        var showBox = !compact || titleSearchOpened;
        TitleSearch.Visibility = showBox ? Visibility.Visible : Visibility.Collapsed;
        TitleSearchIcon.Visibility = showBox ? Visibility.Collapsed : Visibility.Visible;
        NavigationBack.Visibility = NavigationForward.Visibility = titleSearchOpened ? Visibility.Collapsed : Visibility.Visible;
        TitleSearch.Width = Math.Clamp(compact ? TitleContentColumn()?.ActualWidth ?? 0 : Root.ActualWidth - 484, 120, 560);
    }
    private void OpenTitleSearch()
    {
        if (TitleSearchCompact && !titleSearchOpened)
        {
            titleSearchOpened = true;
            UpdateTitleSearchLayout();
            Root.UpdateLayout();
        }
        // A box that has been collapsed since launch gets its template in that layout pass and may take focus a moment later.
        if (!TitleSearch.Focus(FocusState.Keyboard))
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => TitleSearch.Focus(FocusState.Keyboard));
    }
    private void CloseTitleSearch()
    {
        if (!titleSearchOpened) return;
        titleSearchOpened = false;
        UpdateTitleSearchLayout();
    }
    private void TitleSearchIcon_Click(object sender, RoutedEventArgs args) => OpenTitleSearch();

    private void TitleSearch_LayoutUpdated(object? sender, object args)
    {
        if (Root.ActualWidth <= 0) return;
        CorrectTitleBarPadding();
        if (TitleSearchCompact)
        {
            // Too narrow to centre on the window: the group stays where the title bar puts it, between the toggle and the caption buttons.
            if (TitleSearchGroup.RenderTransform is Microsoft.UI.Xaml.Media.TranslateTransform { X: not 0 } placed) { placed.X = 0; ThreadPaneToggle.InvalidateArrange(); }
            return;
        }
        if (TitleSearch.ActualWidth <= 0) return;
        var center = TitleSearch.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point(TitleSearch.ActualWidth / 2, 0)).X;
        var shift = Root.ActualWidth / 2 - center;
        if (Math.Abs(shift) < .5) return;
        var transform = TitleSearchGroup.RenderTransform as Microsoft.UI.Xaml.Media.TranslateTransform ?? new Microsoft.UI.Xaml.Media.TranslateTransform();
        transform.X += shift; TitleSearchGroup.RenderTransform = transform;
        // A render transform starts no layout pass, and the list toggle's room depends on where Back now is.
        ThreadPaneToggle.InvalidateArrange();
    }

    private void SearchAccelerator_Invoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender,
        Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        OpenTitleSearch();
        args.Handled = true;
    }

    private async Task OpenSearchAsync(string? query = null, string? chatId = null, XamlRoot? dialogRoot = null)
    {
        if (dialogOpen) return;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        // Reading Messenger's kept history the first time, and Google's archive after a launch, takes a moment; begun while
        // the dialog opens, it is usually done by the time the first words are typed.
        App.Ports.WarmSearchArchives();
        using var model = new SearchViewModel(App.Ports.SearchBackend);
        try
        {
            var at = await MessageLink.Presentation.Services.ProfileEpochs.ReadAsync(accessTokens);
            var panel = new SearchPanel(model, chatId ?? History.ActiveChatId, query, inConversation: chatId is not null);
            var dialog = new ContentDialog
            {
                XamlRoot = dialogRoot ?? Root.XamlRoot, Title = "Search messages", Content = panel,
                PrimaryButtonText = "Open result", CloseButtonText = "Close",
                IsPrimaryButtonEnabled = false
            };
            dialog.Resources["ContentDialogMaxWidth"] = 900d;
            dialog.Resources["ContentDialogMaxHeight"] = 900d;
            var root = dialog.XamlRoot;
            void ResizeSearch()
            {
                // Reserve the dialog title, commands, padding and window-edge margins.
                panel.Width = Math.Max(0, Math.Min(852, root.Size.Width - 96));
                panel.Height = Math.Max(0, Math.Min(684, root.Size.Height - 216));
            }
            void SearchRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => ResizeSearch();
            ResizeSearch();
            // The dialog puts focus on its first control (the scope box) once it has opened, after the panel's own
            // Loaded focus; take it back to the words box so Ctrl+F, or a click on Search, can be followed by typing.
            dialog.Opened += (_, _) => { root.Changed += SearchRootChanged; panel.FocusQuery(); };
            dialog.Closed += (_, _) => root.Changed -= SearchRootChanged;
            panel.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = panel.Selected is not null;
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && panel.Selected is { } selected &&
                await at.StillAsync() && !closed)
            {
                var chat = await chatReader.GetChatAsync(selected.Hit.Chat.Id);
                await OpenSearchHitAsync(selected.Hit with { Chat = chat });
            }
        }
        catch (Exception) { ShowActionNotice("Could not open search or its conversation. Check the connection and try again."); }
        finally { lease.Dispose(); }
    }

    private async Task OpenSearchHitAsync(MessageLink.Core.Services.SearchHit hit)
    {
        await Merges.EnsureLoadedAsync();
        var displayId = Merges.DisplayId(hit.Chat.Id);
        if (displayId != hit.Chat.Id) hit = hit with { Chat = await chatReader.GetChatAsync(displayId) };
        // A conversation with its own window shows the result there.
        if (conversationWindows.IsOpen(hit.Chat.Id)) { await conversationWindows.OpenSearchHitAsync(hit); return; }
        ShowSettings(false); showingConversation = true; UpdateLayoutMode();
        if (!await Conversation.OpenSearchHitAsync(hit) || closed) return;
        // Keep the list selection on the opened chat; otherwise clicking the previously selected chat is not a
        // selection change and does nothing.
        ChatList.SelectedItem = Chats.Chats.FirstOrDefault(row => row.Chat.Id == hit.Chat.Id);
    }
}
