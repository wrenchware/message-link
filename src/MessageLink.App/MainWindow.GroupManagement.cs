using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// Changing an existing group from its details pane: Rename group…, Add people… and a person's Remove.
// Offered only where the conversation's capabilities say the service takes the change from this account (Messenger's
// ordinary groups). Every change is seen by everybody in the group, so each is made only from a dialog that says so,
// once: a double click cannot send it twice, nothing retries it, and an unknown outcome is reported, never resent.
public sealed partial class MainWindow
{
    private bool groupChangeBusy;

    // The details pane's group actions; true when the action was one of them.
    private async Task<bool> GroupDetailsActionAsync(ChatSummary chat, string action, XamlRoot root)
    {
        if (action == Views.ConversationDetailsPane.RenameGroupAction) { await RenameGroupAsync(chat, root); return true; }
        if (action == Views.ConversationDetailsPane.AddMembersAction) { await AddGroupMembersAsync(chat, root); return true; }
        if (action.StartsWith(Views.ConversationDetailsPane.RemoveMemberAction, StringComparison.Ordinal))
        {
            await RemoveGroupMemberAsync(chat, action[Views.ConversationDetailsPane.RemoveMemberAction.Length..], root);
            return true;
        }
        return false;
    }

    private IGroupManagement GroupManagement => App.Ports.GroupManagement;

    private async Task RenameGroupAsync(ChatSummary chat, XamlRoot root)
    {
        if (chat.Capabilities.RenameGroup != true || groupChangeBusy || dialogOpen || closed) return;
        var maximum = GroupManagement.GroupNameMaximum;
        var name = new TextBox { Header = "Group name", Text = chat.Title, MaxLength = maximum, SelectionStart = 0, SelectionLength = chat.Title.Length };
        var panel = new StackPanel { Spacing = 12, MinWidth = 320, MaxWidth = 440 };
        panel.Children.Add(name);
        panel.Children.Add(new TextBlock { Text = GroupChangeWording.RenameExplanation, TextWrapping = TextWrapping.Wrap });
        var dialog = new ContentDialog { XamlRoot = root, Title = GroupChangeWording.RenameTitle, Content = panel,
            PrimaryButtonText = GroupChangeWording.RenameButton, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
        void Update() => dialog.IsPrimaryButtonEnabled = name.Text.Trim() is { Length: > 0 } text && text.Length <= maximum && text != chat.Title.Trim();
        name.TextChanged += (_, _) => Update();
        Update();
        ContentDialogResult choice;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        try { choice = await dialog.ShowAsync(); }
        finally { lease.Dispose(); }
        var title = name.Text.Trim();
        if (choice != ContentDialogResult.Primary || closed || title.Length == 0) return;
        await ChangeGroupAsync("rename", () => GroupManagement.RenameGroupAsync(chat.Id, title), GroupChangeWording.Renamed(title));
    }

    private async Task AddGroupMembersAsync(ChatSummary chat, XamlRoot root)
    {
        if (chat.Capabilities.AddMembers != true || groupChangeBusy || dialogOpen || closed) return;
        // The New chat picker's own model and search rules: the provider is asked only after typing stops, for three
        // characters or more, never twice for the same words, and never faster than its interval (RemoteSearchRules).
        using var model = new NewChatViewModel(App.Ports.ContactBackend, accessTokens, App.Ports.GroupBackend);
        var lookupOpen = true;
        CancellationTokenSource? searchDelay = null;
        IReadOnlyList<ContactPerson> chosen = [];
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        try
        {
            var query = new AutoSuggestBox { PlaceholderText = "Find people to add", QueryIcon = new SymbolIcon { Symbol = Symbol.Find }, IsEnabled = false };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(query, "Find people to add");
            var people = new ListView { ItemsSource = model.Contacts, ItemTemplate = NewChatContactTemplate(), Height = 240,
                SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = GroupChangeWording.AddExplanation };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            var selected = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var selectedScroll = new ScrollViewer { Content = selected, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxWidth = 440, Visibility = Visibility.Collapsed };
            var panel = new StackPanel { Spacing = 12, MinWidth = 320, MaxWidth = 440 };
            panel.Children.Add(selectedScroll); panel.Children.Add(query); panel.Children.Add(status); panel.Children.Add(people);
            var dialog = new ContentDialog { XamlRoot = root, Title = GroupChangeWording.AddTitle + " · " + chat.Title, Content = new ScrollViewer { Content = panel, MaxHeight = 560 },
                PrimaryButtonText = GroupChangeWording.AddPickButton, CloseButtonText = "Cancel", IsPrimaryButtonEnabled = false, DefaultButton = ContentDialogButton.Close };
            var refused = "";
            void Update()
            {
                query.IsEnabled = model.CanSearch;
                status.Text = refused.Length > 0 ? refused : model.IsSearchingRemote ? "Searching Messenger…" : GroupChangeWording.AddExplanation;
                selectedScroll.Visibility = model.Participants.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = model.Participants.Count is > 0 && model.Participants.Count <= GroupManagement.AddMaximum;
            }
            model.PropertyChanged += (_, _) => { if (lookupOpen) Update(); };
            model.Participants.CollectionChanged += (_, _) =>
            {
                selected.Children.Clear();
                foreach (var person in model.Participants)
                {
                    var chip = new Button { Content = person.Name + "  ×", CornerRadius = new CornerRadius(16), Padding = new Thickness(10, 5, 10, 5) };
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chip, "Remove " + person.Name);
                    chip.Click += (_, _) => model.RemoveRecipient(person);
                    selected.Children.Add(chip);
                }
                Update();
            };
            people.ItemClick += (_, args) =>
            {
                if (args.ClickedItem is not ContactPerson person) return;
                // Somebody already in the group is said to be, rather than the click doing nothing.
                refused = GroupManagement.IsMember(chat, person) ? GroupChangeWording.AlreadyMember(person.Name) : "";
                if (refused.Length == 0) model.AddParticipant(person);
                Update();
            };
            query.TextChanged += async (_, args) =>
            {
                if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
                searchDelay?.Cancel(); searchDelay?.Dispose(); searchDelay = new();
                var token = searchDelay.Token; var text = query.Text; refused = "";
                try
                {
                    await Task.Delay(120, token);
                    if (!lookupOpen) return;
                    await model.SearchLocalAsync(text);
                    if (lookupOpen) Update();
                    await Task.Delay(RemoteSearchRules.Idle, token);
                    if (!lookupOpen) return;
                    await model.SearchRemoteAsync(text);
                    if (lookupOpen) Update();
                }
                catch (OperationCanceledException) { }
            };
            query.QuerySubmitted += async (_, args) =>
            {
                searchDelay?.Cancel();
                if (string.IsNullOrWhiteSpace(args.QueryText) || !lookupOpen) return;
                await model.SearchLocalAsync(args.QueryText);
                if (lookupOpen) await model.SearchRemoteAsync(args.QueryText);
                if (lookupOpen) Update();
            };
            await model.SelectAccountAsync(chat.AccountId);
            Update();
            var choice = await dialog.ShowAsync();
            lookupOpen = false; searchDelay?.Cancel();
            if (choice != ContentDialogResult.Primary || closed) return;
            chosen = [.. model.Participants.Where(person => !GroupManagement.IsMember(chat, person))];
            if (chosen.Count == 0) return;
            // The step that says who sees it, with the change named on its button. Nothing has been sent yet.
            var confirm = new ContentDialog { XamlRoot = root, Title = GroupChangeWording.AddConfirmTitle(chosen.Count),
                Content = new TextBlock { Text = GroupChangeWording.AddConfirm([.. chosen.Select(person => person.Name)], chat.Title), TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = GroupChangeWording.AddButton, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary || closed) return;
        }
        catch (Exception) { ShowActionNotice("Could not open Add people. Check the connection and try again."); return; }
        finally { lookupOpen = false; searchDelay?.Cancel(); searchDelay?.Dispose(); lease.Dispose(); }
        await ChangeGroupAsync("add", () => GroupManagement.AddGroupMembersAsync(chat.Id, chosen), GroupChangeWording.Added(chosen.Count));
    }

    private async Task RemoveGroupMemberAsync(ChatSummary chat, string personId, XamlRoot root)
    {
        if (chat.Capabilities.RemoveMembers != true || groupChangeBusy || dialogOpen || closed) return;
        if (chat.Participants.FirstOrDefault(person => person.Id == personId && person.IsSelf != true) is not { } person) return;
        var dialog = new ContentDialog { XamlRoot = root, Title = GroupChangeWording.RemoveConfirmTitle(person.DisplayName),
            Content = new TextBlock { Text = GroupChangeWording.RemoveConfirm(person.DisplayName, chat.Title), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = GroupChangeWording.RemoveButton, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
        ContentDialogResult choice;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        try { choice = await dialog.ShowAsync(); }
        finally { lease.Dispose(); }
        if (choice != ContentDialogResult.Primary || closed) return;
        await ChangeGroupAsync("remove", () => GroupManagement.RemoveGroupMemberAsync(chat.Id, person.Id), GroupChangeWording.Removed(person.DisplayName));
    }

    // One change, sent once. The log has the kind and the outcome in fixed words; never the group, a name or a person.
    private async Task ChangeGroupAsync(string kind, Func<Task<ChatSummary>> change, string done)
    {
        if (groupChangeBusy) return;
        groupChangeBusy = true;
        var outcome = "ok";
        try
        {
            await change();
            if (!closed) ShowActionNotice(done);
        }
        catch (SendException ex) { outcome = ex.OutcomeUnknown ? "unknown" : "refused"; ShowActionNotice(ex.Message); }
        catch (BackendException ex) { outcome = "refused"; ShowActionNotice(ex.Message); }
        catch (Exception) { outcome = "unknown"; ShowActionNotice("Message Link didn't hear whether that change was made. Check the group before trying again."); }
        finally { groupChangeBusy = false; }
        Services.AppLog.Write($"group change kind={kind} outcome={outcome}");
        if (outcome != "refused" && !closed)
        {
            try { await Chats.RefreshCommand.ExecuteAsync(null); }
            catch (Exception) { /* The list catches up with the helper's own change event. */ }
        }
    }
}
