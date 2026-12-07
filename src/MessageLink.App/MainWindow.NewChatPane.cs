using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.ViewModels;
using Windows.System;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    private NewChatViewModel? newChatModel;
    private CancellationTokenSource? newChatSearchDelay;
    // Rebuilds the open pane's service cards when the connected accounts change.
    private Func<Task>? refreshNewChatServices;

    // A service's own mark where one has been shipped (New chat's cards, Send using's rows). A network with no asset falls
    // back to its initial in the app's own restrained palette rather than borrowing another service's logo, which would
    // name the wrong company.
    private static string? ServiceAsset(string network) =>
        network.Contains("Voice", StringComparison.OrdinalIgnoreCase) ? "ServiceGoogleVoice.png"
        : string.Equals(network, "Messenger", StringComparison.OrdinalIgnoreCase) ? "ServiceMessenger.png"
        : string.Equals(network, "Google Messages", StringComparison.OrdinalIgnoreCase) ? "ServiceGoogleMessages.png"
        : string.Equals(network, "Instagram", StringComparison.OrdinalIgnoreCase) ? "ServiceInstagram.png"
        : null;

    internal static UIElement ServiceIcon(string network, double size = 36)
    {
        if (ServiceAsset(network) is not { } asset)
            return new MessageLink.App.Views.ChatAvatar { Width = size, Height = size, DisplayName = network };
        var icon = new Grid { Width = size, Height = size };
        var bitmap = new BitmapImage(new Uri($"ms-appx:///Assets/{asset}")) { DecodePixelWidth = (int)(size * 2), DecodePixelHeight = (int)(size * 2) };
        icon.Children.Add(new Image { Source = bitmap, Width = size, Height = size, Stretch = Stretch.Uniform });
        return icon;
    }

    // A destination row: who, how they are identified on that service, and which service it is. The service is drawn
    // on every row because the same person on two services is two different places to write to.
    private static DataTemplate NewChatDestinationTemplate() => (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                      xmlns:views="using:MessageLink.App.Views">
            <Grid MinHeight="52" Padding="4,4" ColumnSpacing="12" AutomationProperties.Name="{Binding Destination.Announcement}">
                <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="42"/><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/>
                </Grid.ColumnDefinitions>
                <views:ChatAvatar Width="36" Height="36" HorizontalAlignment="Center" VerticalAlignment="Center"
                                  DisplayName="{Binding Destination.Name}" SourceUrl="{Binding Destination.AvatarUrl}"/>
                <StackPanel Grid.Column="1" VerticalAlignment="Center">
                    <TextBlock Text="{Binding Destination.Name}" TextTrimming="CharacterEllipsis"/>
                    <TextBlock Text="{Binding Destination.Detail}" FontSize="12" Foreground="{ThemeResource TextFillColorSecondaryBrush}"
                               TextTrimming="CharacterEllipsis"/>
                </StackPanel>
                <TextBlock Grid.Column="2" Text="{Binding Destination.Network}" VerticalAlignment="Center" Margin="8,0,4,0"
                           FontSize="12" Foreground="{ThemeResource TextFillColorSecondaryBrush}"/>
            </Grid>
        </DataTemplate>
        """);

    private static DataTemplate NewChatHeaderTemplate() => (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
            <TextBlock Text="{Binding Header}" FontSize="12" FontWeight="SemiBold" Margin="4,10,0,2"
                       Foreground="{ThemeResource TextFillColorSecondaryBrush}"/>
        </DataTemplate>
        """);

    private sealed class NewChatRowTemplates : DataTemplateSelector
    {
        public DataTemplate? Header { get; init; }
        public DataTemplate? Destination { get; init; }
        protected override DataTemplate? SelectTemplateCore(object item) =>
            item is MessageLink.Presentation.ViewModels.NewChatRow { IsHeader: true } ? Header : Destination;
        protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
    }

    private void CloseNewChatPane()
    {
        if (startingChat) return;
        newChatSearchDelay?.Cancel(); newChatSearchDelay?.Dispose(); newChatSearchDelay = null;
        var model = newChatModel; var layout = NewChatHost.Child;
        var fading = NewChatHost.Visibility == Visibility.Visible && !closed && Motion.Enabled;
        newChatModel = null; refreshNewChatServices = null;
        NewChatHost.Visibility = Visibility.Collapsed; Chats.EndNewChat();
        notificationPreferences.ActiveChatId = History.ActiveChatId;
        ReleaseNewChatPane(model, layout, fading);
    }
    // The pane fades out with what it showed: disposing the model clears its list of people, so that and the layout
    // wait for the hide. A pane opened again meanwhile has its own layout, which stays; a window closed meanwhile is left
    // as it is.
    private async void ReleaseNewChatPane(NewChatViewModel? model, UIElement? layout, bool fading)
    {
        if (fading) await Task.Delay(TimeSpan.FromMilliseconds(Motion.HideMilliseconds));
        model?.Dispose();
        if (fading && closed) return;
        if (layout is not null && ReferenceEquals(NewChatHost.Child, layout) && NewChatHost.Visibility == Visibility.Collapsed) NewChatHost.Child = null;
    }
    // A started or found chat is selected at the top of the inbox without reloading the whole conversation list;
    // the backend's chat-changed event refreshes that one row.
    internal void OpenStartedChat(ChatSummary chat)
    {
        if (closed) return;
        ShowSettings(false);
        if (Chats.Scope != InboxScope.Inbox) Chats.Scope = InboxScope.Inbox;
        Chats.PromoteChat(chat);
        if (Merges.DisplayId(chat.Id) is { } displayId && displayId != chat.Id) chat = Merges.Summary(displayId);
        showingConversation = true; UpdateLayoutMode();
        var row = Chats.Chats.FirstOrDefault(c => c.Chat.Id == chat.Id);
        if (row is null)
        {
            // A service, kind or label filter can hide it, and a new conversation has no label yet: those are cleared
            // as they are for a notification, in the inbox the promoted row heads. A filter that hides nothing stays.
            var cleared = Chats.ClearFilters(InboxScope.Inbox);
            row = Chats.Chats.FirstOrDefault(c => c.Chat.Id == chat.Id);
            LogReveal("new-chat", cleared, row is not null);
        }
        if (row is not null) { ChatList.SelectedItem = row; ScrollChatIntoView(row); }
        else _ = History.OpenAsync(chat);
    }
    // Clicking a person turns them into a pill on the To line. One person starts a chat, several create a group;
    // nothing starts until Start chat / Create group (or Enter).
    // A group is in every member's list the moment it is made and can't be undone from here, so it asks first, as the phone does.
    private async Task<bool> ConfirmNewGroupAsync(IReadOnlyCollection<ContactPerson> people)
    {
        if (dialogOpen || Root.XamlRoot is null) return false;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return false;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot, Title = "Create this group?",
                Content = new TextBlock { Text = MessageLink.Presentation.Services.NewGroupWords.Confirm(people.Select(person => person.Name)), TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = "Create group", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { lease.Dispose(); }
    }
    internal bool CanStartChats => MessagingAccounts().Count > 0;
    internal static readonly string NoAccountForNewChat = Services.FirstUse.NeedsAccount("new_chat");

    // A number found somewhere else in the app, such as a shared contact card. New chat opens already looking it up,
    // and the user picks the service and writes the message; nothing is sent from here.
    internal async Task StartChatWithNumberAsync(string number)
    {
        if (closed) return;
        Services.WindowActivation.BringToFront(this);
        await ShowNewChatPaneAsync(initialQuery: number);
    }

    private async Task ShowNewChatPaneAsync(ContactPerson? initialContact = null, string? initialQuery = null)
    {
        // Any connected service that can start conversations is enough; Google Messages need not be paired.
        if (dialogOpen || startingChat) return;
        // With none, it says where to go rather than doing nothing, which makes the button and Ctrl+N look broken on a
        // first run. Said in front of the person: on the welcome or in Settings when either hides the list (ShowActionNotice).
        if (MessagingAccounts().Count == 0)
        {
            Services.AppLog.Write($"new chat refused reason=no_account set_up={Services.ServiceSetup.Any}");
            ShowActionNotice(NoAccountForNewChat, needsAccount: true);
            return;
        }
        if (newChatModel is not null && initialContact is null && initialQuery is null)
        { ShowSettings(false); showingConversation = true; UpdateLayoutMode(); NewChatHost.Visibility = Visibility.Visible; ChatList.SelectedItem = Chats.BeginNewChat(); return; }
        CloseNewChatPane();
        var model = new NewChatViewModel(App.Ports.ContactBackend, accessTokens, App.Ports.GroupBackend, () => Chats.Inbox.AllLoadedChats)
            { TextingPreference = Services.AppPreferences.TextingAccount };
        newChatModel = model;
        NewChatAccount[] accountChoices = [];
        string? selectedAccountId = null;
        var serviceButtons = new Dictionary<ToggleButton, NewChatAccount?>();
        var servicePicker = new WrapPanel { Spacing = 10 };
        var serviceSection = new StackPanel { Spacing = 8, Margin = new Thickness(0,2,0,2), Visibility = Visibility.Collapsed };
        serviceSection.Children.Add(new TextBlock { Text = "Choose a service", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        serviceSection.Children.Add(servicePicker);
        var query = new AutoSuggestBox { PlaceholderText = "Search people, phone numbers, or handles", QueryIcon = new SymbolIcon(Symbol.Find), IsEnabled = false, MinWidth = 180 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(query, "New chat recipient");
        // Pills and the lookup box share wrapping lines, so a group's names flow onto more lines.
        var recipients = new WrapPanel { Spacing = 6 };
        recipients.Children.Add(query);
        var groupName = new TextBox { PlaceholderText = "Group name (optional)", MaxLength = 100, Visibility = Visibility.Collapsed };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(groupName, "Group name");
        ToolTipService.SetToolTip(groupName, "Used when your phone creates an RCS group. SMS and MMS groups don't have names.");
        var people = new ListView { ItemsSource = model.Rows,
            ItemTemplateSelector = new NewChatRowTemplates { Header = NewChatHeaderTemplate(), Destination = NewChatDestinationTemplate() },
            SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(people, "People and conversations");
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var start = new Button { Content = "Start chat", IsEnabled = false };
        var accent = ThemeResources.FindStyle("AccentButtonStyle");
        if (accent is not null) start.Style = accent;
        // The other half of a split Start button: with a phone number on the To line and Google Messages and Voice both
        // connected, the button names the service the text goes through and this arrow offers the other. The choice is
        // the new default for new texts (Settings → Messaging → New texts).
        var switchService = new Button { Content = new FontIcon { Glyph = ((char)0xE70D).ToString(), FontSize = 12 }, Padding = new Thickness(8,0,8,0),
            VerticalAlignment = VerticalAlignment.Stretch, Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(0,4,4,0) };
        if (accent is not null) switchService.Style = accent;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(switchService, "Choose the service for this text");
        ToolTipService.SetToolTip(switchService, "Choose the service for this text. Message Link uses it for new texts from now on.");
        var startGroup = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1 };
        startGroup.Children.Add(start); startGroup.Children.Add(switchService);
        var cancel = new Button { Content = "Cancel" };
        var header = new Grid { Padding = new Thickness(20,8,20,8), MinHeight = 48 };
        header.Children.Add(new TextBlock { Text = "New chat", FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var content = new StackPanel { Spacing = 12, Padding = new Thickness(20,8,20,10), HorizontalAlignment = HorizontalAlignment.Stretch };
        // Start chat and Cancel sit at the end of the To line, where the eye already is once somebody is picked, rather
        // than below a list that can be long.
        var recipient = new Grid { ColumnSpacing = 8 };
        recipient.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        recipient.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        recipient.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        recipient.Children.Add(new TextBlock { Text = "To:", VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0,6,0,0) });
        Grid.SetColumn(recipients, 1); recipient.Children.Add(recipients);
        // Shown only when the provider cannot open the conversation without one. Instagram is the case: it has no
        // call that creates an empty conversation, so the first message is what brings it into being.
        var firstMessage = new TextBox { PlaceholderText = "Write the first message", AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, MinHeight = 68, MaxHeight = 140, Visibility = Visibility.Collapsed };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(firstMessage, "First message");
        content.Children.Add(serviceSection); content.Children.Add(recipient); content.Children.Add(groupName);
        content.Children.Add(firstMessage);
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Top };
        commands.Children.Add(startGroup); commands.Children.Add(cancel);
        Grid.SetColumn(commands, 2); recipient.Children.Add(commands);
        // While a first message is asked for, its Send button goes under the box being typed in.
        void PlaceCommands(bool underMessage)
        {
            if (underMessage == (commands.Parent == content)) return;
            if (commands.Parent is Panel holder) holder.Children.Remove(commands);
            if (underMessage) content.Children.Insert(content.Children.IndexOf(firstMessage) + 1, commands);
            else recipient.Children.Add(commands);
        }
        // Shown while the phone creates or finds a conversation the app doesn't know yet.
        var startingRing = new ProgressRing { IsActive = false, Width = 18, Height = 18 };
        var startingText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var startingPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Visibility = Visibility.Collapsed };
        startingPanel.Children.Add(startingRing); startingPanel.Children.Add(startingText);
        content.Children.Insert(0, startingPanel);
        void ShowStarting(string? message)
        {
            var starting = message is not null;
            startingText.Text = message ?? "";
            startingRing.IsActive = starting;
            startingPanel.Visibility = starting ? Visibility.Visible : Visibility.Collapsed;
            foreach (var part in new UIElement[] { recipient, people, commands }) part.Visibility = starting ? Visibility.Collapsed : Visibility.Visible;
            if (starting) groupName.Visibility = Visibility.Collapsed;
            serviceSection.Visibility = !starting && accountChoices.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        // The pane fills its side of the window, so the list is what grows into the space rather than everything
        // bunching at the top under a fixed cap. The controls above it and the buttons below keep their own height;
        // only the people take what is left, which is the part worth having more of.
        var layout = new Grid();
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });                       // title
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });                       // service, recipients, first message
        layout.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });  // the people
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });                       // status and buttons
        layout.Children.Add(header);
        // The controls above the list scroll on their own, so a long list of recipient pills cannot push the list
        // off the bottom of a short window.
        var topScroll = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 320 };
        Grid.SetRow(topScroll, 1); layout.Children.Add(topScroll);
        people.Margin = new Thickness(20, 0, 20, 0);
        people.VerticalAlignment = VerticalAlignment.Stretch;
        Grid.SetRow(people, 2); layout.Children.Add(people);
        var footer = new StackPanel { Spacing = 10, Padding = new Thickness(20, 10, 20, 18) };
        footer.Children.Add(status);
        Grid.SetRow(footer, 3); layout.Children.Add(footer);
        NewChatHost.Child = layout;
        void Update()
        {
            if (!ReferenceEquals(newChatModel, model)) return;
            status.Text = model.Status; query.IsEnabled = model.CanSearch && !model.IsStarting;
            foreach (var button in serviceButtons.Keys) button.IsEnabled = !model.IsStarting;
            people.IsEnabled = !model.IsStarting; cancel.IsEnabled = !model.IsStarting; groupName.IsEnabled = !model.IsStarting;
            var group = model.Participants.Count > 1;
            query.PlaceholderText = model.Participants.Count == 0 ? "Search people, phone numbers, or handles"
                : model.LockedNetwork is { Length: > 0 } locked ? $"Add another person on {locked}" : "Add another person";
            groupName.Visibility = group && model.GroupOptions.NameAllowed && startingPanel.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
            // The recipient is already chosen by the time a first message is asked for, so the lookup results step
            // aside rather than sitting under a box the person is now typing in.
            var pending = model.NeedsFirstMessage;
            var askFirst = pending is not null && startingPanel.Visibility != Visibility.Visible;
            firstMessage.Visibility = askFirst ? Visibility.Visible : Visibility.Collapsed;
            firstMessage.IsEnabled = !model.IsStarting && !model.Sent;
            if (askFirst && firstMessage.MaxLength != model.MaxFirstMessageLength) firstMessage.MaxLength = model.MaxFirstMessageLength;
            people.Visibility = askFirst ? Visibility.Collapsed : Visibility.Visible;
            PlaceCommands(askFirst);
            var switchable = !askFirst && model.CanSwitchTexting;
            switchService.Visibility = switchable ? Visibility.Visible : Visibility.Collapsed;
            start.CornerRadius = switchable ? new CornerRadius(4,0,0,4) : new CornerRadius(4);
            // With both texting services connected, the button says which one this text goes through.
            start.Content = askFirst ? "Send and open" : group ? "Create group"
                : model.TextingRecipientAccount is { } texting ? "Text with " + texting.Network : "Start chat";
            if (askFirst && string.IsNullOrEmpty(model.Status) && model.FirstMessageTooLong(pending, firstMessage.Text) is { } tooLong) status.Text = tooLong;
            start.IsEnabled = askFirst ? model.CanSendFirstMessage(pending, firstMessage.Text)
                : group ? model.CanCreateGroup(groupName.Text.Trim())
                : model.Participants.Count == 1 && model.CanStart(model.Participants[0]);
        }
        async Task ChooseAsync(ContactPerson person)
        {
            if (!model.AddRecipient(person)) { Update(); return; }
            newChatSearchDelay?.Cancel(); query.Text = "";
            // The lookup is done with, and the default sections come back. Both together: clearing the lookup on its
            // own leaves those rows listed while nobody on them can be picked, so the next one clicked does nothing.
            model.ResetToDefaults(); Update();
            // A service that cannot make a group has nothing left to decide once one person is chosen, so choosing
            // them is the whole instruction. Google Voice is the case: it can only ever be a chat with one person.
            // Unless the service itself is still to be decided: then the button naming it waits to be pressed.
            if (model.Participants.Count == 1 && !model.GroupsAllowedOn(person.AccountId) && !model.CanSwitchTexting) { await StartChatAsync(); return; }
            query.Focus(FocusState.Programmatic);
        }
        void Choose(ContactPerson person) => _ = ChooseAsync(person);
        // A destination already carrying a conversation is opened, not started: it exists, so there is nothing to
        // ask a provider and nothing that can fail. Only somebody a provider named needs starting.
        // Every row does the same thing: it puts that person on the To line. Nothing opens until Start chat or
        // Enter. A row with a conversation behind it opening straight away would mean anybody the account already
        // talks to could only ever be opened, never picked, so a group could not include them. Opening is still immediate once they are picked, because the conversation is already here.
        void ChooseDestination(MessageLink.Presentation.Services.ChatDestination destination)
        {
            if (destination.Contact is { } person) { Choose(person); return; }
            Update();
        }
        async Task SelectServiceAsync(NewChatAccount? choice)
        {
            if (model.IsStarting) return;
            selectedAccountId = choice?.Account.Id;
            foreach (var pair in serviceButtons) pair.Key.IsChecked = pair.Value?.Account.Id == selectedAccountId;
            newChatSearchDelay?.Cancel(); query.Text = ""; groupName.Text = "";
            // A first message was asked for on behalf of one person on one service. Changing either makes it a
            // message to nobody, so it is put away rather than left on screen aimed at the wrong conversation.
            model.ClearFirstMessage(); firstMessage.Text = "";
            // No card chosen means every service at once, which is what the pane opens in. With only one connected
            // service there is nothing to combine, so that one is selected outright.
            if (choice is null && accountChoices.Length > 1) await model.SelectAllServicesAsync();
            else await model.SelectAccountAsync(choice?.Account.Id);
            if (!ReferenceEquals(newChatModel, model)) return;
            if (initialContact is { } contact && contact.AccountId == choice?.Account.Id)
            { model.Contacts.Add(contact); initialContact = null; Choose(contact); }
            Update();
            if (choice is not null) query.Focus(FocusState.Programmatic);
        }
        async Task RunStartAsync(string message, Func<Task<ChatSummary?>> begin)
        {
            startingChat = true; ShowStarting(message);
            try
            {
                var created = await begin();
                if (created is null || closed) return;
                startingChat = false; CloseNewChatPane();
                OpenStartedChat(created);
            }
            catch { status.Text = "Could not display the conversation. Check the inbox before starting it again."; }
            finally { startingChat = false; if (ReferenceEquals(newChatModel, model)) { ShowStarting(null); Update(); } }
        }
        async Task StartChatAsync()
        {
            // A provider that cannot open a conversation without sending has already said so, and the person has
            // written the message it asked for. Sending it is what opens the conversation.
            if (model.NeedsFirstMessage is { } awaiting)
            {
                var text = firstMessage.Text;
                if (!model.CanSendFirstMessage(awaiting, text)) return;
                await RunStartAsync($"Sending your first message to {awaiting.Name}…", () => model.SendFirstMessageAsync(awaiting, text));
                return;
            }
            if (model.Participants.Count > 1)
            {
                var name = groupName.Text.Trim();
                if (model.CanCreateGroup(name) && await ConfirmNewGroupAsync(model.Participants)) await RunStartAsync("Creating your group…", () => model.CreateGroupAsync(name));
                return;
            }
            if (model.Participants.Count != 1 || !model.CanStart(model.Participants[0])) return;
            var contact = model.Participants[0];
            // A conversation the app already knows opens at once; saved history shows while newer messages load. The
            // row that was picked usually carries its own conversation, which is exact; asking the backend to find
            // one by number is the fallback for somebody who arrived from a provider search instead.
            if ((model.ConversationFor(contact) ?? model.FindExistingChat(contact)) is { } existing)
            { CloseNewChatPane(); OpenStartedChat(existing); return; }
            await RunStartAsync($"Starting your conversation with {contact.Name}…", () => model.StartAsync(contact, false));
            // The provider asked for a first message instead of opening the conversation, so the box it just
            // revealed is where the person is going to type.
            if (ReferenceEquals(newChatModel, model) && model.NeedsFirstMessage is not null)
                firstMessage.Focus(FocusState.Programmatic);
        }
        // Service cards follow the connected accounts while the pane is open: Messenger usually finishes connecting a few
        // seconds after launch, and a pane opened before then must gain its card rather than need reopening.
        void BuildServiceCards()
        {
            accountChoices = MessagingAccounts().Select(a => new NewChatAccount(a)).ToArray();
            model.SetAvailableAccounts([.. accountChoices.Select(choice => choice.Account)]);
            serviceButtons.Clear(); servicePicker.Children.Clear();
            // Every service at once, which is what the pane opens in. Only worth offering when there is more than one.
            if (accountChoices.Length > 1)
            {
                var allLabel = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                allLabel.Children.Add(new TextBlock { Text = "All services", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                allLabel.Children.Add(new TextBlock { Text = $"{accountChoices.Length} connected", FontSize = 12, Opacity = 0.72, TextTrimming = TextTrimming.CharacterEllipsis });
                var allCard = new Grid { ColumnSpacing = 11 };
                allCard.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                allCard.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                allCard.Children.Add(new FontIcon { Glyph = ((char)0xE716).ToString(), FontSize = 20, VerticalAlignment = VerticalAlignment.Center });
                Grid.SetColumn(allLabel, 1); allCard.Children.Add(allLabel);
                var allButton = new ToggleButton { Content = allCard, Width = 202, MinHeight = 64, Padding = new Thickness(12,9,14,9), CornerRadius = new CornerRadius(7),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch, IsChecked = selectedAccountId is null, IsEnabled = !model.IsStarting };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(allButton, "Search all services");
                allButton.Click += async (_, _) => await SelectServiceAsync(null);
                serviceButtons.Add(allButton, null); servicePicker.Children.Add(allButton);
            }
            foreach (var choice in accountChoices)
            {
                var label = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                label.Children.Add(new TextBlock { Text = choice.Account.DisplayName, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                label.Children.Add(new TextBlock { Text = choice.Account.Status, FontSize = 12, Opacity = 0.72, TextTrimming = TextTrimming.CharacterEllipsis });
                var card = new Grid { ColumnSpacing = 11 };
                card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                card.Children.Add(ServiceIcon(choice.Account.Network));
                Grid.SetColumn(label, 1); card.Children.Add(label);
                var button = new ToggleButton { Content = card, Width = 202, MinHeight = 64, Padding = new Thickness(12,9,14,9), CornerRadius = new CornerRadius(7),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch, IsChecked = choice.Account.Id == selectedAccountId, IsEnabled = !model.IsStarting };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, $"Use {choice.Account.DisplayName}");
                button.Click += async (_, _) => await SelectServiceAsync(choice);
                serviceButtons.Add(button, choice); servicePicker.Children.Add(button);
            }
            serviceSection.Visibility = startingPanel.Visibility != Visibility.Visible && accountChoices.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        BuildServiceCards();
        // The arrow lists every texting service with the current one ticked. Choosing another moves the person on the To
        // line to it and makes it the default; the list below is drawn again on it.
        switchService.Click += (_, _) =>
        {
            if (!model.CanSwitchTexting) return;
            var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
            foreach (var account in model.TextingAccounts)
            {
                var item = new RadioMenuFlyoutItem { Text = "Text with " + account.DisplayName, GroupName = "texting", IsChecked = account.Id == model.Participants[0].AccountId };
                var id = account.Id;
                item.Click += (_, _) =>
                {
                    if (!ReferenceEquals(newChatModel, model) || !model.SwitchTexting(id)) return;
                    Services.AppPreferences.TextingAccount = id;
                    Services.AppLog.Write($"new chat texting service={account.Network}");
                    newChatSearchDelay?.Cancel(); query.Text = "";
                    model.ResetToDefaults(); Update();
                    start.Focus(FocusState.Programmatic);
                };
                menu.Items.Add(item);
            }
            menu.ShowAt(startGroup);
        };
        // The service a new pane starts with: the contact's, the inbox filter's, or the only one there is.
        NewChatAccount? DefaultService()
        {
            var preferred = initialContact?.AccountId ?? Chats.SelectedFilter?.AccountId;
            return accountChoices.FirstOrDefault(a => a.Account.Id == preferred)
                ?? accountChoices.FirstOrDefault(a => Chats.SelectedFilter?.Network is { } network && string.Equals(a.Account.Network, network, StringComparison.OrdinalIgnoreCase))
                ?? (accountChoices.Length == 1 ? accountChoices[0] : null);
        }
        refreshNewChatServices = async () =>
        {
            if (!ReferenceEquals(newChatModel, model)) return;
            var before = accountChoices.Select(a => a.Account).ToArray();
            BuildServiceCards();
            if (before.SequenceEqual(accountChoices.Select(a => a.Account))) return;
            // The chosen service keeps its search and recipients. If it went away, or only one service was offered and
            // chosen for the user, the choice starts over the same way it does when the pane opens.
            var kept = accountChoices.FirstOrDefault(a => a.Account.Id == selectedAccountId);
            if (kept is null) await SelectServiceAsync(DefaultService());
            else if (before.Length == 1 && accountChoices.Length > 1 && model.Participants.Count == 0 && query.Text.Length == 0 &&
                DefaultService()?.Account.Id != selectedAccountId) await SelectServiceAsync(DefaultService());
        };
        model.PropertyChanged += (_, _) => Update();
        model.Participants.CollectionChanged += (_, _) =>
        {
            while (recipients.Children.Count > 1) recipients.Children.RemoveAt(0);
            var index = 0;
            foreach (var person in model.Participants)
            {
                var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                label.Children.Add(new TextBlock { Text = person.Name, MaxWidth = 180, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
                label.Children.Add(new FontIcon { Glyph = ((char)0xE711).ToString(), FontSize = 10 });
                var pill = new Button { Content = label, CornerRadius = new CornerRadius(14), Padding = new Thickness(10,3,8,4), MinHeight = 28 };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(pill, "Remove " + person.Name);
                ToolTipService.SetToolTip(pill, "Remove");
                pill.Click += (_, _) => { if (!model.IsStarting) { model.RemoveRecipient(person); query.Focus(FocusState.Programmatic); } };
                recipients.Children.Insert(index++, pill);
            }
            // The message was for whoever was on the To line. If that changed, it is no longer that message.
            if (model.NeedsFirstMessage is { } awaiting && !model.Participants.Contains(awaiting))
            { model.ClearFirstMessage(); firstMessage.Text = ""; }
            Update();
        };
        firstMessage.TextChanged += (_, _) => Update();
        groupName.TextChanged += (_, _) => Update();
        // Two clocks, because the two kinds of search cost different things. What is already on this PC is matched
        // almost at once; Messenger and Instagram answer over the network against the user's own account, so they
        // wait for typing to actually stop and for the query to be worth spending a call on.
        query.TextChanged += async (_, args) =>
        {
            if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            newChatSearchDelay?.Cancel(); newChatSearchDelay?.Dispose(); newChatSearchDelay = new();
            var token = newChatSearchDelay.Token; var text = query.Text;
            try
            {
                await Task.Delay(120, token);
                if (!ReferenceEquals(newChatModel, model)) return;
                await model.SearchLocalAsync(text);
                if (!ReferenceEquals(newChatModel, model)) return;
                Update();
                await Task.Delay(MessageLink.Presentation.Services.RemoteSearchRules.Idle, token);
                if (!ReferenceEquals(newChatModel, model)) return;
                await model.SearchRemoteAsync(text);
                if (ReferenceEquals(newChatModel, model)) Update();
            }
            catch (OperationCanceledException) { }
        };
        query.QuerySubmitted += async (_, args) =>
        {
            newChatSearchDelay?.Cancel();
            // Enter with nothing typed starts the chat or group; a lookup with one match picks that person.
            if (string.IsNullOrWhiteSpace(args.QueryText)) { if (start.IsEnabled) await StartChatAsync(); return; }
            // Enter is an explicit ask, so the remote providers are worth it now rather than after the idle wait.
            await model.SearchLocalAsync(args.QueryText);
            if (!ReferenceEquals(newChatModel, model)) return;
            await model.SearchRemoteAsync(args.QueryText);
            if (!ReferenceEquals(newChatModel, model)) return;
            Update();
            if (model.Rows.Count(row => !row.IsHeader) == 1 &&
                model.Rows.FirstOrDefault(row => !row.IsHeader)?.Destination is { } only) ChooseDestination(only);
        };
        // Backspace in an empty box removes the last pill (checked before the text box handles the key).
        query.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == VirtualKey.Back && query.Text.Length == 0 && model.Participants.Count > 0 && !model.IsStarting)
            { model.RemoveLastRecipient(); args.Handled = true; }
        };
        // A heading is not somewhere to write to, so clicking one does nothing.
        people.ItemClick += (_, args) =>
        {
            if (args.ClickedItem is MessageLink.Presentation.ViewModels.NewChatRow { Destination: { } destination }) ChooseDestination(destination);
        };
        cancel.Click += (_, _) => { CloseNewChatPane(); ReturnedToConversation(); };
        start.Click += async (_, _) => await StartChatAsync();
        ShowSettings(false); showingConversation = true; UpdateLayoutMode(); NewChatHost.Visibility = Visibility.Visible;
        ChatList.SelectedItem = Chats.BeginNewChat(); notificationPreferences.ActiveChatId = null;
        var selected = DefaultService();
        await SelectServiceAsync(selected);
        Update();
        if (selected is null && serviceButtons.Keys.FirstOrDefault() is { } firstService) firstService.Focus(FocusState.Programmatic);
        // Looked up in what is already on this PC, as typing it would. The services that answer over the network are
        // asked only when the user presses Enter, the same as for anything typed.
        if (string.IsNullOrWhiteSpace(initialQuery) || !ReferenceEquals(newChatModel, model)) return;
        query.Text = initialQuery;
        await model.SearchLocalAsync(initialQuery);
        if (!ReferenceEquals(newChatModel, model)) return;
        Update();
        query.Focus(FocusState.Programmatic);
    }
}
