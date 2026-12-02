using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    private bool startingChat;
    private sealed record NewChatAccount(ChatAccount Account)
    { public string Label => $"{Account.Network} · {Account.DisplayName}"; }
    private static DataTemplate NewChatContactTemplate() => (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                      xmlns:views="using:MessageLink.App.Views">
            <Grid MinHeight="50" Padding="4,3" ColumnSpacing="12" AutomationProperties.Name="{Binding Label}">
                <Grid.ColumnDefinitions><ColumnDefinition Width="42"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
                <views:ChatAvatar Width="36" Height="36" HorizontalAlignment="Center" VerticalAlignment="Center"
                                  DisplayName="{Binding Name}" SourceUrl="{Binding AvatarUrl}"/>
                <StackPanel Grid.Column="1" VerticalAlignment="Center">
                    <TextBlock Text="{Binding Name}" TextTrimming="CharacterEllipsis"/>
                    <TextBlock Text="{Binding SecondaryLabel}" FontSize="12" Foreground="{ThemeResource TextFillColorSecondaryBrush}"
                               TextTrimming="CharacterEllipsis"/>
                </StackPanel>
            </Grid>
        </DataTemplate>
        """);
    private async void NewChat_Click(object sender, RoutedEventArgs e)
        => await ShowNewChatAsync(false);
    private async void NewGroup_Click(object sender, RoutedEventArgs e)
        => await ShowNewChatAsync(true);
    private async Task ShowNewChatAsync(bool group, ContactPerson? initialContact = null)
    {
        if (!group) { await ShowNewChatPaneAsync(initialContact); return; }
        if (dialogOpen) return;
        // As New chat's own refusal: said where the person is looking, never nothing (FirstUse.NoticeGoes).
        if (MessagingAccounts().Count == 0) { Services.AppLog.Write("new group refused reason=no_account"); ShowActionNotice(NoAccountForNewChat, needsAccount: true); return; }
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        using var model = new NewChatViewModel(App.Ports.ContactBackend, accessTokens, group ? App.Ports.GroupBackend : null);
        ChatSummary? created = null;
        CancellationTokenSource? searchDelay = null;
        var lookupOpen = true;
        try
        {
            var accounts = new ComboBox { Header = "Messaging account", DisplayMemberPath = "Label", HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = MessagingAccounts().Select(a => new NewChatAccount(a)).ToArray() };
            var query = new AutoSuggestBox { PlaceholderText = "Name, phone number, email or username", QueryIcon = new SymbolIcon { Symbol = Symbol.Find }, IsEnabled = false };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(query, "Contact lookup");
            var people = new ListView { ItemsSource = model.Contacts, ItemTemplate = NewChatContactTemplate(), Height = 220,
                SelectionMode = ListViewSelectionMode.Single, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = model.Status };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            var invite = new CheckBox { Content = "Allow an invitation if this network requires one" };
            var name = new TextBox { Header = "Group name", MaxLength = 1000, Visibility = Visibility.Collapsed };
            var selected = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var selectedHeading = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            var selectedScroll = new ScrollViewer { Content = selected, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxWidth = 440 };
            var panel = new StackPanel { Spacing = 12, MinWidth = 320, MaxWidth = 440 };
            panel.Children.Add(accounts);
            if (group) { panel.Children.Add(name); panel.Children.Add(selectedHeading); panel.Children.Add(selectedScroll); people.SelectionMode = ListViewSelectionMode.None; people.IsItemClickEnabled = true; }
            panel.Children.Add(query); panel.Children.Add(status); panel.Children.Add(people);
            if (group) { query.PlaceholderText = "Find people to add"; people.Height = 240; }
            else panel.Children.Add(invite);
            panel.Children.Add(new TextBlock { Text = group ? "Everyone selected will see the group in their conversations right away, and it can't be undone from here. No first message is sent." : "Start chat opens or creates a conversation with the selected recipient. Type your message in the composer afterward.", TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = group ? "New group" : "New direct chat", Content = new ScrollViewer { Content = panel, MaxHeight = 560 }, PrimaryButtonText = group ? "Create group" : "Start chat", CloseButtonText = "Cancel", IsPrimaryButtonEnabled = false, DefaultButton = ContentDialogButton.Close };
            void Update()
            {
                status.Text = model.Status; query.IsEnabled = model.CanSearch && !model.IsStarting;
                accounts.IsEnabled = !model.IsStarting; people.IsEnabled = !model.IsStarting; invite.IsEnabled = !model.IsStarting;
                name.Visibility = group && model.GroupOptions.NameAllowed ? Visibility.Visible : Visibility.Collapsed;
                name.IsEnabled = !model.IsStarting;
                selectedHeading.Text = model.Participants.Count == 0 ? "Add people" : $"Members · {model.Participants.Count}";
                selectedScroll.Visibility = model.Participants.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                selectedScroll.IsHitTestVisible = !model.IsStarting;
                if (group && model.Status.Contains("contacts. Select")) status.Text = "Click a person to add them. Search again to find more.";
                dialog.IsPrimaryButtonEnabled = group ? model.CanCreateGroup(name.Text) : model.CanStart(people.SelectedItem as ContactPerson);
            }
            model.PropertyChanged += (_, _) => Update();
            accounts.SelectionChanged += async (_, _) =>
            {
                searchDelay?.Cancel(); name.Text = ""; query.Text = "";
                await model.SelectAccountAsync((accounts.SelectedItem as NewChatAccount)?.Account.Id);
                if (!lookupOpen) return;
                if (initialContact is { } contact && (accounts.SelectedItem as NewChatAccount)?.Account.Id == contact.AccountId)
                { model.Contacts.Add(contact); people.SelectedItem = contact; initialContact = null; }
                Update();
            };
            name.TextChanged += (_, _) => Update();
            model.Participants.CollectionChanged += (_, _) =>
            {
                selected.Children.Clear();
                foreach (var person in model.Participants)
                {
                    var chip = new Button { Content = person.Name + "  ×", CornerRadius = new CornerRadius(16), Padding = new Thickness(10,5,10,5) };
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chip, "Remove " + person.Name);
                    chip.Click += (_, _) => { if (!model.IsStarting) model.RemoveRecipient(person); };
                    selected.Children.Add(chip);
                }
                Update();
            };
            people.ItemClick += (_, args) => { if (group && args.ClickedItem is ContactPerson person) { model.AddParticipant(person); Update(); } };
            query.TextChanged += async (_, args) =>
            {
                if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
                searchDelay?.Cancel(); searchDelay?.Dispose(); searchDelay = new();
                var token = searchDelay.Token; var text = query.Text;
                model.ClearLookup(); Update();
                if (string.IsNullOrWhiteSpace(text)) return;
                try { await Task.Delay(350, token); if (lookupOpen) await model.SearchAsync(text); if (lookupOpen) Update(); }
                catch (OperationCanceledException) { }
            };
            query.QuerySubmitted += async (_, args) => { searchDelay?.Cancel(); await model.SearchAsync(args.QueryText); if (lookupOpen) Update(); };
            people.SelectionChanged += (_, _) => Update();
            dialog.Closing += (_, args) => { if (model.IsStarting) args.Cancel = true; };
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                var contact = people.SelectedItem as ContactPerson;
                if (group ? !model.CanCreateGroup(name.Text) : !model.CanStart(contact)) { args.Cancel = true; return; }
                var deferral = args.GetDeferral(); startingChat = true;
                try { created = group ? await model.CreateGroupAsync(name.Text) : await model.StartAsync(contact!, invite.IsChecked == true); args.Cancel = created is null; }
                finally { startingChat = false; Update(); deferral.Complete(); }
            };
            var choices = ((IEnumerable<NewChatAccount>)accounts.ItemsSource).ToArray();
            var preferred = initialContact?.AccountId ?? Chats.SelectedFilter?.AccountId;
            accounts.SelectedItem = choices.FirstOrDefault(a => a.Account.Id == preferred) ?? (choices.Length == 1 ? choices[0] : null);
            await dialog.ShowAsync();
            lookupOpen = false; searchDelay?.Cancel();
            if (created is not null && !closed)
            {
                ShowSettings(false); showingConversation = true; UpdateLayoutMode();
                await History.OpenAsync(created);
                await Chats.RefreshCommand.ExecuteAsync(null);
            }
        }
        catch (Exception) { ShowActionNotice(created is null ? "Could not open New chat. Check the connection and try again." : "Chat was created but could not be opened. Find it in the list instead of creating it again."); }
        finally { lookupOpen = false; searchDelay?.Cancel(); searchDelay?.Dispose(); startingChat = false; lease.Dispose(); }
    }
}

