using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// Chat list header (the view dropdown, which carries the labels, the service dropdown and the ⋯ menu) and the per-conversation
// menu (⋯ button and right-click), in ConversationMenu's order and groups. Pin, Mute, Mark unread and Remind me later are ConversationPreferences' (local; MainWindow.TimedMute.cs
// has the Mute item); Archive, Delete, Block and Not spam are ConversationActions' (what is offered, its words and how it runs), with this
// window's side of each in WindowActionSides.
public sealed partial class MainWindow
{
    private static readonly string PinGlyph = ((char)0xE718).ToString(), MuteGlyph = ((char)0xE74F).ToString(),
        ArchiveGlyph = ((char)0xE7B8).ToString(), DeleteGlyph = ((char)0xE74D).ToString(), SpamGlyph = ((char)0xE7BA).ToString(),
        SettingsGlyph = ((char)0xE713).ToString(),
        KeyboardGlyph = ((char)0xE765).ToString(), NewWindowGlyph = ((char)0xE8A7).ToString(), MainWindowGlyph = ((char)0xE73F).ToString();
    private static readonly string PhotoGlyph = ((char)0xEB9F).ToString(), ResetPhotoGlyph = ((char)0xE777).ToString(),
        UnreadGlyph = ((char)0xE715).ToString(), ReadGlyph = ((char)0xE8C3).ToString(), RemindGlyph = ((char)0xE121).ToString(),
        DraftsGlyph = ((char)0xE70F).ToString(), ExportGlyph = ((char)0xEDE1).ToString(), RemoveGlyph = ((char)0xE738).ToString(),
        ContactGlyph = ((char)0xE77B).ToString(), NameGlyph = ((char)0xE8AC).ToString(), RemoveNameGlyph = ((char)0xE7A7).ToString();
    private bool chatActionBusy;

    private void InitializeChatMenu()
    {
        void MergesChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() => { if (!closed) Chats.Inbox.Publish(); });
        var merges = Merges;
        merges.Changed += MergesChanged;
        void CallsSettled(object? sender, IReadOnlyList<ChatSummary> calls) => DispatcherQueue.TryEnqueue(() => { if (!closed) _ = TellSettledCallsAsync(calls); });
        merges.CallRecordsSettled += CallsSettled;
        // A read its service took and then did not keep: shown unread again once the grace ended (InboxState.ReadTrustGrace).
        // The service's word only, never which conversation.
        Chats.Inbox.ReadNotKept += (_, chatId) => Services.AppLog.Write($"read not kept service={chatId[..Math.Max(0, chatId.IndexOf(':'))]}");
        // The instance subscribed to: at a Windows restart the app's services end before this window's Closed runs.
        Closed += (_, _) => { merges.Changed -= MergesChanged; merges.CallRecordsSettled -= CallsSettled; };
        Chats.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Chats.Scope) or nameof(Chats.SelectedFilter) or nameof(Chats.HasMultipleSources) or
                nameof(Chats.Kind) or nameof(Chats.LabelFilter) or nameof(Chats.HasLabels) or nameof(Chats.LabelFilterName)) UpdateScopePills();
        };
        // The label dots in the view menu's button take the ink of the theme.
        Root.ActualThemeChanged += (_, _) => UpdateScopePills();
        // Closed notices take no space, so the gap below the pills matches the gap above them.
        // ActionNotice lives in the same panel: without it here, a failure or a Muted/Pinned confirmation
        // opened on its own would stay inside a collapsed panel and never be seen.
        void SyncNotices() => UpdateCompactNotices();
        ChatListNotice.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (_, _) => SyncNotices());
        ConnectionNotice.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (_, _) => SyncNotices());
        ActionNotice.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (_, _) => SyncNotices());
        JoinNotice.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (_, _) => SyncNotices());
        SyncNotices();
        UpdateScopePills();
    }

    private void UpdateScopePills()
    {
        // The list can still report a change as the app shuts down, after the services (Labels among them) are gone.
        if (closed || App.Ports.ServicesEnded) return;
        // Which conversations are shown: the whole inbox, only unread ones, the archive or spam, and any labels chosen
        // in the same menu. A label takes the place of "Messages" and follows any other view: "Work", "Unread · Work",
        // "2 labels", each after the labels' colour dots.
        var view = ViewName(Chats.Scope);
        var chosen = Chats.LabelFilters.Select(Labels.Find).OfType<Label>().ToArray();
        var inbox = Chats.Scope == InboxScope.Inbox;
        ViewPillScope.Text = chosen.Length > 0 && !inbox ? view + " ·" : "";
        ViewPillScope.Visibility = ViewPillScope.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ViewPillText.Text = chosen.Length switch { 0 => view, 1 => chosen[0].Name, var count => $"{count} labels" };
        ViewPillDots.Children.Clear();
        foreach (var label in chosen.Take(3))
            ViewPillDots.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 8, Height = 8, Fill = LabelInk(label.Color, Root.XamlRoot) ?? ViewPill.Foreground });
        ViewPillDots.Visibility = chosen.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ViewPill.Style = (Style)Root.Resources[inbox && chosen.Length == 0 ? "HeaderDropdown" : "HeaderDropdownActive"];
        var showing = chosen.Length == 0 ? view : $"{view}, labeled {string.Join(" or ", chosen.Select(label => label.Name))}";
        ToolTipService.SetToolTip(ViewPill, $"{showing}. Choose which conversations to show");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ViewPill, $"Showing {showing}. Choose which conversations to show");
        CompactLabelDot.Fill = chosen.Length > 0 ? LabelInk(chosen[0].Color, Root.XamlRoot) ?? CompactHeaderMore.Foreground : null;
        CompactLabelDot.Visibility = chosen.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        // Counts keep the header steady; full choices remain in the menus and tooltips.
        var held = new[] { Chats.HasAccountFilter ? Chats.AccountFilterLabel : null, Chats.Kind == ChatKind.All ? null : Chats.Kind.ToString() }
            .OfType<string>().ToArray();
        var service = held.Length > 0 ? string.Join(" · ", held) : "All services";
        SourcePillText.Text = FilterCount("Services", Chats.SelectedFilters.Count);
        SetFilterCount(SourceSelectionCount, Chats.SelectedFilters.Count + (Chats.Kind == ChatKind.All ? 0 : 1));
        SourcePill.Style = (Style)Root.Resources[held.Length > 0 ? "HeaderDropdownActive" : "HeaderDropdown"];
        ToolTipService.SetToolTip(SourcePill, $"{SourcePillText.Text}. {service}");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SourcePill, $"{SourcePillText.Text}. {service}. Choose services");
    }

    private static string FilterCount(string name, int count) => $"{name} ({(count == 0 ? "All" : count.ToString(System.Globalization.CultureInfo.CurrentCulture))})";

    private static void SetFilterCount(TextBlock badge, int count)
    {
        badge.Text = count > 0 ? $"({count.ToString(System.Globalization.CultureInfo.CurrentCulture)})" : "";
        badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FilterHeader_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (ScopePills is null || FilterGroupBorder is null || FilterSegments is null || ChatHeaderActions is null || ChatPane.ActualWidth <= 0) return;
        var available = Math.Max(1, ChatPane.ActualWidth - ExpandedChatHeader.Margin.Left - ExpandedChatHeader.Margin.Right - ScopePills.Margin.Left);
        // Measure the natural text group before constraining a very narrow saved sidebar. Captions can trim,
        // while counts, chevrons and each segment's height remain intact.
        FilterGroupBorder.Width = double.NaN;
        foreach (var column in new[] { 0, 2 }) FilterSegments.ColumnDefinitions[column].Width = GridLength.Auto;
        FilterGroupBorder.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var naturalWidth = FilterGroupBorder.DesiredSize.Width;
        if (naturalWidth > available)
        {
            FilterGroupBorder.Width = available;
            foreach (var (column, button) in new[] { (0, ViewPill), (2, SourcePill) })
                if (button.Visibility == Visibility.Visible)
                    FilterSegments.ColumnDefinitions[column].Width = new GridLength(Math.Max(1, button.DesiredSize.Width), GridUnitType.Star);
        }
        var required = Math.Min(naturalWidth, available) + ChatHeaderActions.DesiredSize.Width +
            ScopePills.ColumnSpacing * (ScopePills.ColumnDefinitions.Count - 1);
        var wrap = required > available;
        ScopePills.RowSpacing = wrap ? 4 : 0;
        Grid.SetRow(ChatHeaderActions, wrap ? 1 : 0); Grid.SetColumn(ChatHeaderActions, wrap ? 0 : 2);
        Grid.SetColumnSpan(ChatHeaderActions, wrap ? 3 : 1);
        // The launch's still-loading dot stays beside the buttons, on whichever row they are.
        if (StartupDot is not null) Views.StartupDot.Place(StartupDot, wrap, ChatHeaderActions.DesiredSize.Width, ScopePills.ColumnSpacing);
    }

    private static string ViewName(InboxScope scope) => scope switch
    {
        InboxScope.Unread => "Unread", InboxScope.Archived => "Archive", InboxScope.Spam => "Spam", InboxScope.Drafts => "Drafts", _ => "Messages",
    };

    private string[] ActiveFilters() => new[]
    {
        Chats.Scope == InboxScope.Unread ? "Unread" : null, Chats.HasAccountFilter ? Chats.AccountFilterLabel : null,
        Chats.Kind == ChatKind.All ? null : Chats.Kind.ToString(), Chats.LabelFilterName,
    }.OfType<string>().ToArray();

    // The view dropdown: every conversation, only unread ones (also Ctrl+U), the archive, what a network filed as spam, or
    // the conversations with unsent text in them, then the saved-message dialog.
    private void ViewPill_Click(object sender, RoutedEventArgs args) => BuildViewMenu().ShowAt((FrameworkElement)sender);

    private MenuFlyout BuildViewMenu()
    {
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        foreach (var (scope, glyph, shortcut) in new[]
        {
            (InboxScope.Inbox, "\uE8BD", ""), (InboxScope.Unread, UnreadGlyph, "Ctrl+U"), (InboxScope.Archived, ArchiveGlyph, ""), (InboxScope.Spam, SpamGlyph, ""),
            (InboxScope.Drafts, DraftsGlyph, ""),
        })
        {
            var choice = new RadioMenuFlyoutItem { GroupName = "ConversationView", Text = ViewName(scope), IsChecked = Chats.Scope == scope,
                Icon = new FontIcon { Glyph = glyph }, KeyboardAcceleratorTextOverride = shortcut };
            choice.Click += (_, _) =>
            {
                SetScope(scope);
                // How many conversations the view listed as it was chosen: a count, never which ones.
                if (scope == InboxScope.Drafts) Services.AppLog.Write($"filter drafts shown={Chats.Chats.Count}");
            };
            menu.Items.Add(choice);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        // Labels follow the views in the same menu: a view is one choice, labels are ticked, any number. A long list
        // folds into a submenu so the views stay in reach.
        var labels = LabelChoices(Root.XamlRoot);
        if (labels.Count > 0)
        {
            if (Labels.Count > MaxInlineLabels)
            {
                var folded = new MenuFlyoutSubItem { Text = "Labels", Icon = new FontIcon { Glyph = LabelGlyph } };
                foreach (var item in labels) folded.Items.Add(item);
                menu.Items.Add(folded);
            }
            else foreach (var item in labels) menu.Items.Add(item);
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        var saved = new MenuFlyoutItem { Text = "Saved", Icon = new FontIcon { Glyph = "\uE734" } };
        saved.Click += async (_, _) => await ShowSavedMessagesAsync();
        menu.Items.Add(saved);
        return menu;
    }

    private const int MaxInlineLabels = 8;

    // All labels, a tick per label (a conversation with any ticked one shows) and Manage labels. None until there is a
    // label, or while a filter still names one, so it can be cleared.
    private List<MenuFlyoutItemBase> LabelChoices(XamlRoot root)
    {
        var items = new List<MenuFlyoutItemBase>();
        if (!(Labels.IsAvailable && Labels.Count > 0) && !Chats.HasLabelFilter) return items;
        var everything = new ToggleMenuFlyoutItem { Text = "All labels", Icon = new FontIcon { Glyph = LabelGlyph }, IsChecked = !Chats.HasLabelFilter };
        everything.Click += (_, _) => SetLabelFilter(null);
        items.Add(everything);
        foreach (var label in Labels.Labels)
        {
            var choice = new ToggleMenuFlyoutItem { Text = label.Name, Icon = LabelDot(label.Color, root), IsChecked = Chats.LabelFilters.Contains(label.Id) };
            choice.Click += (_, _) =>
            {
                Chats.ToggleLabelFilter(label.Id);
                Services.AppLog.Write($"chat list label filter on={Chats.HasLabelFilter} definitions={Labels.Count}");
            };
            items.Add(choice);
        }
        if (Labels.Count > 0)
        {
            var manage = new MenuFlyoutItem { Text = "Manage labels\u2026" };
            manage.Click += async (_, _) => await ManageLabelsAsync(root);
            items.Add(manage);
        }
        return items;
    }

    // Ctrl+U, and the menu's first item: every conversation, or only those with something unread. From Archived or Spam
    // it goes to the unread inbox.
    private void ToggleUnread()
    {
        var unread = Chats.Scope != InboxScope.Unread;
        SetScope(unread ? InboxScope.Unread : InboxScope.Inbox);
        Services.AppLog.Write($"filter unread shown={unread}");
    }

    private void HeaderMore_Click(object sender, RoutedEventArgs args) => BuildHeaderMenu().ShowAt((FrameworkElement)sender, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });

    private MenuFlyout BuildHeaderMenu()
    {
        // Archived and Spam are in the view dropdown beside the filter icon. Refresh conversations is in Commands: the
        // list follows each service's events and re-reads itself after a reconnect or a failed pass, so it is a
        // fallback rather than something to reach for.
        var menu = new MenuFlyout();
        var settings = new MenuFlyoutItem { Text = "Settings", Icon = new FontIcon { Glyph = SettingsGlyph } };
        settings.Click += (_, _) => ShowSettings(true);
        var shortcuts = new MenuFlyoutItem { Text = "Keyboard shortcuts", Icon = new FontIcon { Glyph = KeyboardGlyph }, KeyboardAcceleratorTextOverride = "Ctrl+/" };
        shortcuts.Click += async (_, _) => await ShowShortcutsAsync();
        var commands = new MenuFlyoutItem { Text = "Commands", Icon = new FontIcon { Glyph = "\uE945" }, KeyboardAcceleratorTextOverride = "Ctrl+K" };
        commands.Click += async (_, _) => await ShowCommandPaletteAsync();
        var search = new MenuFlyoutItem { Text = "Search messages…", Icon = new FontIcon { Glyph = "\uE721" } };
        search.Click += async (_, _) => await OpenSearchAsync();
        menu.Items.Add(search);
        menu.Items.Add(commands);
        menu.Items.Add(new MenuFlyoutSeparator());
        var help = new MenuFlyoutItem { Text = "Help guide", Icon = new FontIcon { Glyph = "" }, KeyboardAcceleratorTextOverride = "F1" };
        help.Click += (_, _) => OpenHelp(null, "menu");
        var tour = new MenuFlyoutItem { Text = "Quick tour", Icon = new FontIcon { Glyph = "" } };
        tour.Click += (_, _) => StartTour("menu");
        menu.Items.Add(help);
        menu.Items.Add(tour);
        menu.Items.Add(shortcuts);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(settings);
        return menu;
    }

    private void ChatRow_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: ChatItemViewModel { IsRealChat: true } row } element) return;
        args.Handled = true;
        var options = new FlyoutShowOptions();
        if (args.TryGetPosition(element, out var point)) options.Position = point;
        BuildChatMenu(row.Chat, Root.XamlRoot).ShowAt(element, options);
    }

    // window: the conversation window this menu belongs to, or null in the main window. Dialogs open on dialogRoot. The order and groups are
    // ConversationMenu's; each item's own rules are where they were (ConversationPreferences, ConversationActions and this window's parts).
    private MenuFlyout BuildChatMenu(ChatSummary chat, XamlRoot dialogRoot, ConversationWindow? window = null)
    {
        var menu = new MenuFlyout();
        MenuFlyoutItem Item(string text, string glyph, Func<Task> action)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, IsEnabled = !ChatBusy };
            item.Click += async (_, _) => await action();
            return item;
        }
        var merged = MergedConversations.IsMerged(chat.Id);
        var presenter = window?.AppWindow.Presenter as Microsoft.UI.Windowing.OverlappedPresenter;
        // Facebook's own page for the conversation, with what this app cannot do there (a Marketplace chat's Mark as sold and Rate buyer).
        var messengerPage = MessageLink.Presentation.Services.MessengerWebLink.For(chat);
        // Mark unread in the main window only: a conversation shown in its own window is being read there.
        var preferences = ConversationPreferences.Offers(chat, Merges, markUnreadHere: window is null, DateTimeOffset.Now);
        // Private reading kept a read of this conversation on this PC; this is how the service is told after all.
        var receipt = SendReadReceiptItem(chat, Item);
        var labels = LabelsMenuItem(chat, dialogRoot);
        // Archive, delete, block and spam: what ConversationActions offers for this conversation (none for Hermes or an id no service owns).
        var offers = ConversationActions.Offers(chat);
        var addContactAt = 0;
        foreach (var entry in ConversationMenu.Layout(item => item switch
        {
            ConversationMenuItem.KeepOnTop => presenter is not null,
            ConversationMenuItem.Details => (window?.View.History ?? History).ActiveChatId == chat.Id,
            ConversationMenuItem.MessengerPage => messengerPage is not null,
            ConversationMenuItem.NewHermesConversation => MessageLink.Presentation.Services.HermesThreads.Is(chat),
            ConversationMenuItem.MarkUnread => preferences.MarkUnread is not null,
            ConversationMenuItem.SendReadReceipt => receipt is not null,
            ConversationMenuItem.Labels => labels is not null,
            ConversationMenuItem.Archive => offers.Archive != ArchivePlace.None,
            ConversationMenuItem.Merge => merged || MergedConversations.CanMerge(chat),
            // From the server's copy, on any conversation. A server below 33 leaves only what this window has loaded, so then only
            // while it shows this conversation and has something to write.
            ConversationMenuItem.Export => CanExport(chat, window),
            ConversationMenuItem.Block => offers.Block,
            ConversationMenuItem.NotSpam => offers.NotSpam,
            ConversationMenuItem.Delete => offers.Delete,
            _ => true,
        }))
        {
            if (entry is not { } kind) { menu.Items.Add(new MenuFlyoutSeparator()); continue; }
            // Add to contacts… comes as the menu opens (below); this is its place.
            if (kind == ConversationMenuItem.AddContact) { addContactAt = menu.Items.Count; continue; }
            menu.Items.Add(kind switch
            {
                // In the main window too, a conversation that has a window of its own offers to come back to this one.
                ConversationMenuItem.Window => window is null && !conversationWindows.IsOpen(chat.Id)
                    ? Item("Open in new window", NewWindowGlyph, () => OpenInNewWindowAsync(chat))
                    : Item("Move to main window", MainWindowGlyph, () => MoveToMainWindowAsync(chat.Id)),
                ConversationMenuItem.KeepOnTop => KeepOnTopItem(presenter!),
                ConversationMenuItem.Details => Item("Details", "\uE946", () => { (window?.View ?? Conversation).ToggleDetails(); return Task.CompletedTask; }),
                ConversationMenuItem.SharedContent => Item("Shared content", PhotoGlyph, () => ShowPhotoGalleryAsync(chat, dialogRoot, window)),
                ConversationMenuItem.MessengerPage => Item(MessageLink.Presentation.Services.MessengerWebLink.Title, NewWindowGlyph,
                    async () => { await Windows.System.Launcher.LaunchUriAsync(messengerPage!); }),
                // A Hermes thread starts over on a fresh session; what is already in it stays.
                ConversationMenuItem.NewHermesConversation => Item("New conversation", "\uE710", () => NewHermesConversationAsync(chat.Id)),
                ConversationMenuItem.Pin => Item(preferences.Pin.Label, PinGlyph, () => SetPreferenceAsync(chat, ChatSetting.Pinned, preferences.Pin.TurnsOn)),
                ConversationMenuItem.MarkUnread => Item(preferences.MarkUnread!.Label, preferences.MarkUnread.TurnsOn ? UnreadGlyph : ReadGlyph,
                    () => SetMarkedUnreadAsync(chat, preferences.MarkUnread.TurnsOn)),
                ConversationMenuItem.SendReadReceipt => receipt!,
                ConversationMenuItem.Mute => MuteItem(chat, preferences.Mute),
                ConversationMenuItem.RemindMe => RemindMeItem(chat, preferences.Remind),
                ConversationMenuItem.Labels => labels!,
                ConversationMenuItem.Archive => ArchiveItem(chat, Item),
                ConversationMenuItem.NameAndPhoto => NameAndPhotoItem(chat, menu, dialogRoot, window, Item),
                ConversationMenuItem.Merge => MergeItem(chat, dialogRoot, Item),
                ConversationMenuItem.Export => Item("Export conversation…", ExportGlyph, () => ExportConversationAsync(chat, window)),
                ConversationMenuItem.Block => Item(ConversationActions.BlockItem, SpamGlyph, () => BlockAndReportAsync(chat, dialogRoot)),
                ConversationMenuItem.NotSpam => Item(ConversationActions.NotSpamItem, SpamGlyph, () => SetSpamAsync(chat, false)),
                ConversationMenuItem.Delete => Item(ConversationActions.DeleteItem, DeleteGlyph, () => DeleteChatAsync(chat, dialogRoot)),
                _ => throw new InvalidOperationException("A conversation menu item with nothing to show: " + kind),
            });
        }
        // Saved by the paired phone to its Google contacts, as the conversation header's menu offers it (Views.AddContactDialog says which numbers): found as the
        // menu opens, since it reads the names given in Message Link, and put in here once.
        MenuFlyoutItemBase? addContact = null;
        var lookedForContact = false;
        menu.Opening += async (_, _) =>
        {
            // Once per menu: an opening while the first lookup is still out would otherwise put the item in twice.
            if (lookedForContact) return;
            lookedForContact = true;
            try
            {
                var sources = merged ? App.Ports.Merges.Members(chat.Id) : [chat];
                var contactOffers = await Views.AddContactDialog.OffersAsync(chat, sources);
                if (addContact is not null || closed) return;
                addContact = Views.AddContactDialog.MenuItem(contactOffers, stillThere: () => !closed, root: () => dialogRoot, DispatcherQueue,
                    message => { ConnectionNotice.Message = message; ConnectionNotice.IsOpen = true; });
                if (addContact is not null) menu.Items.Insert(Math.Min(addContactAt, menu.Items.Count), addContact);
            }
            catch (Exception) { /* Not offered this time; the menu is otherwise whole. */ }
        };
        return menu;
    }

    // Held above other windows while it stays open; a new window starts without it. Nothing is saved.
    private static ToggleMenuFlyoutItem KeepOnTopItem(Microsoft.UI.Windowing.OverlappedPresenter presenter)
    {
        var onTop = new ToggleMenuFlyoutItem { Text = "Keep on top", Icon = new FontIcon { Glyph = PinGlyph }, IsChecked = presenter.IsAlwaysOnTop };
        onTop.Click += (_, _) =>
        {
            presenter.IsAlwaysOnTop = onTop.IsChecked;
            Services.AppLog.Write($"conversation window on_top={presenter.IsAlwaysOnTop}");
        };
        return onTop;
    }

    private MenuFlyoutItem ArchiveItem(ChatSummary chat, Func<string, string, Func<Task>, MenuFlyoutItem> item)
    {
        var archive = item(ConversationActions.ArchiveItem(chat), ArchiveGlyph, () => SetArchivedAsync(chat, !chat.IsArchived));
        if (ConversationActions.ArchiveTip(chat) is { } tip) ToolTipService.SetToolTip(archive, tip);
        return archive;
    }

    private MenuFlyoutItemBase MergeItem(ChatSummary chat, XamlRoot dialogRoot, Func<string, string, Func<Task>, MenuFlyoutItem> item)
    {
        if (!MergedConversations.IsMerged(chat.Id))
            return item("Merge with another conversation…", "\uE71B", () => MergeConversationAsync(chat, dialogRoot));
        var merged = new MenuFlyoutSubItem { Text = "Merged conversations", Icon = new FontIcon { Glyph = "\uE71B" }, IsEnabled = !ChatBusy };
        var add = item("Add a conversation…", "\uE710", () => AddToMergeAsync(chat, dialogRoot));
        add.IsEnabled &= Merges.Find(chat.Id)?.Members.Length < MergedConversations.MaxMembers;
        merged.Items.Add(add);
        // Two have to stay, so a merge of two offers Unmerge alone.
        if (Merges.Find(chat.Id)?.Members.Length >= 3)
            merged.Items.Add(item("Remove a conversation…", RemoveGlyph, () => RemoveFromMergeAsync(chat, dialogRoot)));
        merged.Items.Add(item("Unmerge conversations…", "\uE71B", () => UnmergeConversationAsync(chat, dialogRoot)));
        return merged;
    }

    // Set or Change custom name…, the photo, and Remove custom name and Remove custom photo where there is one to remove. Whether there is is a
    // file read each, so the items are built for none and the menu corrects them as it opens rather than holding itself shut while it looks; the
    // submenu is a hover away, by which time they are right.
    private MenuFlyoutSubItem NameAndPhotoItem(ChatSummary chat, MenuFlyout menu, XamlRoot dialogRoot, ConversationWindow? window,
        Func<string, string, Func<Task>, MenuFlyoutItem> item)
    {
        var owner = window?.AppWindow.Id ?? AppWindow.Id;
        var merged = MergedConversations.IsMerged(chat.Id);
        // Said in the window the menu was opened in: the main window's action notice, which the list's own status never overwrites.
        Action<string> notice = window is null ? message => ShowActionNotice(message) : window.View.ShowNameNotice;
        var submenu = new MenuFlyoutSubItem { Text = ConversationMenu.NameAndPhoto, Icon = new FontIcon { Glyph = ContactGlyph }, IsEnabled = !ChatBusy };
        var name = item(ConversationMenu.Name(chat, named: false).Label, NameGlyph, () => NameConversationAsync(chat, dialogRoot, notice));
        var overrideId = AvatarOverrideIdentity.ForChat(chat);
        // A merged conversation offers its own conversations' photos first (MainWindow.MergedPhoto).
        var photo = item(overrideId.StartsWith("contact:", StringComparison.Ordinal) ? "Choose contact photo…" : "Choose conversation photo…", PhotoGlyph,
            () => merged ? ChooseMergedPhotoAsync(chat, owner, dialogRoot) : SetChatPhotoAsync(chat, false, owner, dialogRoot));
        var removeName = item(ConversationMenu.RemoveName, RemoveNameGlyph, () => RemoveCustomNameAsync(chat, notice));
        var removePhoto = item("Remove custom photo", ResetPhotoGlyph, () => SetChatPhotoAsync(chat, true, owner, dialogRoot));
        removeName.Visibility = removePhoto.Visibility = Visibility.Collapsed;
        foreach (var each in new[] { name, photo, removeName, removePhoto }) submenu.Items.Add(each);
        menu.Opening += async (_, _) =>
        {
            // Unreadable is not the same as set: each stays as built rather than offer an undo that fails.
            try
            {
                var offer = ConversationMenu.Name(chat, await CustomNameAsync(chat) is not null);
                name.Text = offer.Label;
                removeName.Visibility = offer.Remove ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception) { }
            try
            {
                removePhoto.Visibility = await App.Ports.Avatars.ReadAsync(overrideId, chat.Id) is not null ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception) { }
        };
        return submenu;
    }

    private void ShowChatListNotice(string message)
    {
        ChatListNotice.Severity = InfoBarSeverity.Warning;
        ChatListNotice.Message = message;
        ChatListNotice.IsOpen = true;
    }

    private async Task<bool> SetMarkedUnreadAsync(ChatSummary chat, bool unread)
    {
        // Leave the conversation first: while it is open and visible, reading it would undo the mark at once.
        if (unread && History.ActiveChatId is { } active && (active == chat.Id || chat.MemberChatIds.Contains(active)))
        { History.Deselect(); notificationPreferences.ActiveChatId = null; Back(); }
        return await SetPreferenceAsync(chat, ChatSetting.MarkedUnread, unread);
    }

    // Reading a conversation marked unread clears the mark; the saved preference follows.
    private async void MarkedUnread_Cleared(object? sender, string chatId)
    {
        try
        {
            if (await NotificationIdentity.ProfileAsync(accessTokens) is { } profile)
                await App.Ports.LocalChatPreferences.SetAsync(profile, chatId, ChatSetting.MarkedUnread, false);
        }
        catch { /* The row is already read here; a failed write only means the mark may return after a restart. */ }
    }

    /// <summary>The conversation-menu half of Snooze, for a notification that was missed rather than answered.</summary>
    /// <remarks>
    /// Named for what it does instead of borrowing Mute's word one row above it: Mute is silence with nothing at the
    /// end of it, while this is silence that comes back. Already snoozed, the item becomes the way to call it off.
    /// </remarks>
    private MenuFlyoutItemBase RemindMeItem(ChatSummary chat, PreferenceOffer offer)
    {
        if (!offer.TurnsOn)
        {
            var cancel = new MenuFlyoutItem { Text = offer.Label, Icon = new FontIcon { Glyph = RemindGlyph }, IsEnabled = !ChatBusy };
            cancel.Click += async (_, _) => await SetSnoozeAsync(chat, null);
            return cancel;
        }
        var remind = new MenuFlyoutSubItem { Text = offer.Label, Icon = new FontIcon { Glyph = RemindGlyph }, IsEnabled = !ChatBusy };
        foreach (var (text, moment) in SnoozeOptions.For(DateTimeOffset.Now))
        {
            var choice = new MenuFlyoutItem { Text = text };
            choice.Click += async (_, _) => await SetSnoozeAsync(chat, moment);
            remind.Items.Add(choice);
        }
        return remind;
    }

    // Local to this PC, like Pin and Mute: nothing is sent, read or changed on the account. A null moment calls it off.
    private Task<bool> SetSnoozeAsync(ChatSummary chat, DateTimeOffset? until) => PreferenceShownAsync(preferences => preferences.SnoozeAsync(chat, until));

    // Reading a snoozed conversation is the answer its reminder was waiting for, so the saved snooze goes too.
    private async void Snooze_Cleared(object? sender, string chatId)
    {
        try
        {
            if (await NotificationIdentity.ProfileAsync(accessTokens) is { } profile)
                await App.Ports.ChatSnoozes.SetAsync(profile, chatId, null);
        }
        catch { /* The row is awake here either way; a failed write only means the reminder may still arrive. */ }
    }

    // Snoozed from the notification itself rather than this menu, so the row is told what the file now says.
    private void Snooze_FromNotification(object? sender, ChatSnooze snooze)
        => DispatcherQueue.TryEnqueue(() => { if (!closed) Chats.Inbox.ApplySnooze(snooze.ChatId, snooze.Until); });

    // The reminder loop has delivered a snooze and cleared it, on its own thread.
    private void Snooze_Expired(object? sender, string chatId)
        => DispatcherQueue.TryEnqueue(() => { if (!closed) Chats.Inbox.ApplySnooze(chatId, null); });

    // Pin, mute, marked unread, remind me later and an archive kept here, by ConversationPreferences' rules over this window's list. Given up
    // once the window has closed.
    private ConversationPreferences Preferences
    {
        get
        {
            return new(App.Ports.LocalChatPreferences, App.Ports.ChatSnoozes, Merges, Chats.Inbox, accessTokens, Services.AppLog.Write, () => !closed);
        }
    }

    private Task<bool> SetPreferenceAsync(ChatSummary chat, ChatSetting setting, bool on) => PreferenceShownAsync(preferences => preferences.SetAsync(chat, setting, on));

    // True once the preference is saved and shown; false when it could not be (said in the list's notice) or was given up without a word.
    private async Task<bool> PreferenceShownAsync(Func<ConversationPreferences, Task<ConsoleActionResult>> change) =>
        await WithPreferencesAsync(change) is { } result && PreferenceShown(result);

    // A click queued as the app shuts down can run after its services have ended: then there is nothing to write, and nothing is said.
    private async Task<T?> WithPreferencesAsync<T>(Func<ConversationPreferences, Task<T>> change) where T : class
    {
        ConversationPreferences preferences;
        try { preferences = Preferences; }
        catch (Exception) { return null; }
        return await change(preferences);
    }

    private bool PreferenceShown(ConsoleActionResult result)
    {
        if (result is { Outcome: not ConsoleActionOutcome.Done, Message: { } notice } && !closed) ShowChatListNotice(notice);
        return result.Outcome == ConsoleActionOutcome.Done;
    }

    // The menu's Archive, Not spam, Block and Delete, run by ConversationActions; the window supplies its side of each (WindowActionSides).
    private ConversationActions? conversationActions;
    private ConversationActions ConversationActionRunner => conversationActions ??=
        new(App.Ports.ChatSettingsBackend, App.Ports.ChatDeletion, new WindowActionSides(this), Preferences);

    // A change to a conversation under way, the window's own (private reading's read receipt) or ConversationActions': the menu's items wait.
    private bool ChatBusy => chatActionBusy || (conversationActions?.IsBusy ?? false);

    private sealed class WindowActionSides(MainWindow window) : IConversationActionSides
    {
        public bool Closed => window.closed;
        public bool Busy => window.chatActionBusy;
        // An archive kept here is Instagram's alone, so its line goes to Instagram's log, never the application's.
        public void Log(string line)
        {
            if (line.StartsWith("instagram ", StringComparison.Ordinal)) Services.Instagram.InstagramLog.Write(line);
            else Services.AppLog.Write(line);
        }
        public void Show(string chatId, ChatSetting setting, bool value) => window.Chats.Inbox.ApplyLocalSetting(chatId, setting, value);

        public async Task SetMergedArchivedAsync(string mergedId, bool archived)
        {
            await window.Merges.SetAsync(mergedId, group => group with { Archived = archived });
            window.Chats.Inbox.Publish();
        }

        public async Task DeletedAsync(ChatSummary chat)
        {
            window.Chats.Inbox.RemoveChat(chat.Id);
            window.Recent.Forget(chat.Id);
            window.TransferLabels(() => window.Labels.Forget(chat.Id), "forget");
            // A deleted conversation's own window has nothing left to show.
            await window.conversationWindows.CloseAsync(chat.Id);
        }
    }

    private async Task SetArchivedAsync(ChatSummary chat, bool archived)
    {
        if (ChatBusy) return;
        if (await ConversationActionRunner.ArchiveAsync(chat, archived) is { Outcome: not ConsoleActionOutcome.Done, Message: { } notice } && !closed) ShowChatListNotice(notice);
    }

    private async Task SetSpamAsync(ChatSummary chat, bool spam)
    {
        if (ChatBusy) return;
        if (await ConversationActionRunner.SetSpamAsync(chat, spam) is { Outcome: not ConsoleActionOutcome.Done, Message: { } notice }) ShowChatListNotice(notice);
    }

    private async Task BlockAndReportAsync(ChatSummary chat, XamlRoot dialogRoot)
    {
        if (ChatBusy || dialogOpen) return;
        if (await AskAsync(dialogRoot, ConversationActions.BlockTitle, ConversationActions.BlockQuestion, ConversationActions.BlockButton) && !closed)
            await SetSpamAsync(chat, true);
    }

    private async Task DeleteChatAsync(ChatSummary chat, XamlRoot dialogRoot)
    {
        if (ChatBusy || dialogOpen || ConversationActions.DeleteQuestion(chat) is not { } question) return;
        if (!await AskAsync(dialogRoot, ConversationActions.DeleteTitle, question, ConversationActions.DeleteButton) || closed) return;
        if (await ConversationActionRunner.DeleteAsync(chat) is { Outcome: not ConsoleActionOutcome.Done, Message: { } notice }) ShowChatListNotice(notice);
    }

    // A yes or no in a dialog whose default is Cancel. No, too, while another dialog is open.
    private async Task<bool> AskAsync(XamlRoot dialogRoot, string title, string question, string yes)
    {
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return false;
        var dialog = new ContentDialog
        {
            XamlRoot = dialogRoot, Title = title,
            Content = new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = yes, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    // A missed call or voicemail its merged conversation has been read past (MergedConversations.CallRecordsSettled) is told to Voice
    // through the read gate, so private reading still holds, and once per call activity in this run. Nothing is retried: a call
    // that fails stays as Voice lists it, and the next new activity on it is told again.
    private async Task TellSettledCallsAsync(IReadOnlyList<ChatSummary> calls)
    {
        var reads = App.Ports.ReadStateWriter;
        int told = 0, refused = 0, failed = 0;
        foreach (var call in calls)
        {
            if (call.Preview is not { } newest || newest.Id.StartsWith("local:", StringComparison.Ordinal)) { refused++; continue; }
            try
            {
                if (!await reads.CanMarkReadAsync(call.Id)) { refused++; continue; }
                await reads.MarkReadAsync(call.Id, newest.Id);
                told++;
            }
            catch (Exception) { failed++; }
        }
        Services.AppLog.Write($"merged call settled told={told} refused={refused} failed={failed}");
    }
}
