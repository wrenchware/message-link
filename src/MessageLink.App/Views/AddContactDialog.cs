using MessageLink.Core.Messaging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.App.Views;

/// <summary>
/// Add to contacts…: a contact saved by a joined phone into its Google account (PhoneContacts, protocol 29), which names the person in Google Messages and
/// Google Voice on every device once Google syncs it. Offered in the conversation header's menu and the conversation list's, for one person with a number,
/// while a phone with "Save contacts from your PC" on is joined to the server this PC uses.
/// </summary>
internal static class AddContactDialog
{
    /// <summary>A number that can be added: its label in a submenu, the number, and the name it was given in Message Link to fill the form with.</summary>
    public sealed record Offer(string Label, string Number, string? Name);

    /// <summary>
    /// The numbers of <paramref name="chat"/> (each of <paramref name="sources"/>, its own conversation or a merge's) that no contact has. A person the
    /// service shows by name is already a contact (Google Messages and Voice take names from Google Contacts), so only one shown by a bare number is
    /// offered, or one named in Message Link (Set custom name…), which hides the number the same way while Google still doesn't know
    /// the person; that name fills the form. Each source's own name is looked up, so a named person inside a merge is offered too. Empty while no phone
    /// saves contacts.
    /// </summary>
    public static async Task<IReadOnlyList<Offer>> OffersAsync(ChatSummary chat, IReadOnlyList<ChatSummary> sources)
    {
        if (chat.Type != "single" || await App.Ports.PhoneContacts.PhoneAsync() is null) return [];
        var profile = await App.Ports.ProfileAsync();
        var offers = new List<Offer>();
        foreach (var source in sources.Where(source => source.MemberChatIds.Count == 0))
        {
            string? local = null;
            if (profile is not null)
                try { local = await App.Ports.ContactNames.GetAsync(profile, AvatarOverrideIdentity.ForChat(source)); }
                catch (Exception) { /* Without the name, the person counts as the service shows them. */ }
            var rows = ConversationAccounts.Collect([source]);
            IReadOnlyList<ConversationAccount> eligible = local is not null ? rows : [.. rows.Where(row => !(row.DisplayName ?? "").Any(char.IsLetter))];
            foreach (var phone in ConversationAccounts.Phones(eligible))
                if (!offers.Any(offer => Key(offer.Number) == Key(phone.Value))) offers.Add(new Offer(phone.Label, phone.Value, local));
        }
        return offers;

        // One number however it is written: its international form, or its digits when it has none.
        static string Key(string number) => PhoneContacts.Canonical(number) ?? new string(number.Where(char.IsAsciiDigit).ToArray());
    }

    /// <summary>
    /// The menu item for <paramref name="offers"/>: one item for one number, a submenu naming each when there are several, or null when there is none.
    /// <paramref name="stillThere"/> is asked on the click, so a menu left open never adds a number from a conversation since left.
    /// </summary>
    public static MenuFlyoutItemBase? MenuItem(IReadOnlyList<Offer> offers, Func<bool> stillThere, Func<XamlRoot?> root, DispatcherQueue dispatcher, Action<string> notice)
    {
        if (offers.Count == 0) return null;
        if (offers.Count == 1) return Item("Add to contacts…", offers[0], icon: true);
        var submenu = new MenuFlyoutSubItem { Text = "Add to contacts", Icon = new FontIcon { Glyph = "" } };
        foreach (var offer in offers) submenu.Items.Add(Item(offer.Label, offer, icon: false));
        return submenu;

        MenuFlyoutItem Item(string label, Offer offer, bool icon)
        {
            var item = new MenuFlyoutItem { Text = label, Icon = icon ? new FontIcon { Glyph = "" } : null };
            item.Click += async (_, _) => { if (stillThere() && root() is { } xamlRoot) await RunAsync(xamlRoot, offer.Name, offer.Number, dispatcher, notice); };
            return item;
        }
    }

    public static async Task RunAsync(XamlRoot root, string? title, string number, DispatcherQueue dispatcher, Action<string> notice)
    {
        // The app's one dialog gate, which every other dialog takes: two dialogs open at once on one window throw out of their click.
        using var lease = App.Ports.MessageActions.Dialogs.TryTake(typeof(AddContactDialog));
        if (lease is null) return;
        // Let go once the dialog closes: the phone's answer can take seconds more, and nothing else should wait on it.
        try { await ShowAsync(root, title, number, dispatcher, notice, lease.Dispose); }
        catch (Exception error)
        {
            // Reached from async void click handlers: anything that escaped would end the app.
            AppLog.Write($"phone contacts dialog outcome=error error={error.GetType().Name}");
            notice("The contact couldn't be saved.");
        }
    }

    /// <summary>The line the account takes in this dialog and the photo's: the phone's Google account, and the phone that saves into it.</summary>
    public static string AccountLine(ContactsPhone phone) => $"{phone.Account} on {phone.Name}";

    /// <summary>
    /// What the person is told of a request's <paramref name="state"/>, for a new contact, a number added to <paramref name="existing"/> (its name), or a photo
    /// (<paramref name="photo"/>, set or <paramref name="removed"/>). Null while the phone hasn't answered yet: the outcome is told once it does.
    /// </summary>
    public static string? Said(PhoneContactState state, string phoneName, string? existing = null, bool photo = false, bool removed = false) => state.State switch
    {
        PhoneContactStates.Saved when photo => removed ? "Removed the contact's photo." : "Saved the contact's photo.",
        PhoneContactStates.Saved when existing is not null => $"Added to {state.Name ?? existing}.",
        PhoneContactStates.Saved => "Saved to your contacts.",
        PhoneContactStates.Already => state.Name is { Length: > 0 } name ? $"Already in your contacts as {name}." : "Already in your contacts.",
        PhoneContactStates.Waiting => null,
        PhoneContactStates.NotFound when photo => "This number isn't in your contacts. Add it to your contacts first.",
        PhoneContactStates.NotFound => "That contact is no longer on your phone.",
        PhoneContactStates.Several => "Several contacts have this number. Change the photo on your phone.",
        PhoneContactStates.Refused => $"{phoneName} can't save contacts now. Check Save contacts from your PC in Message Link on your phone.",
        PhoneContactStates.Full => "Too many contacts are waiting for your phone. Try again once it connects.",
        PhoneContactStates.Unknown => "Message Link couldn't tell whether your phone saved it. Check your contacts before trying again.",
        _ => photo ? "Your phone couldn't change the contact." : "Your phone couldn't save the contact.",
    };

    private static async Task ShowAsync(XamlRoot root, string? title, string number, DispatcherQueue dispatcher, Action<string> notice, Action closed)
    {
        var contacts = App.Ports.PhoneContacts;
        if (await contacts.PhoneAsync() is not { } phoneOn)
        {
            notice("Turn on Save contacts from your PC in Message Link on your phone.");
            return;
        }
        // The service's name for the person, when it has one rather than the bare number: two plain words read as first and last, anything else
        // (a business, a name with a title) stays whole in First name for the person to split.
        var named = title is { } t && t.Any(char.IsLetter) ? t.Trim() : "";
        var words = named.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var (given, family) = words is [var first, var last] && words.All(word => word.All(char.IsLetter)) ? (first, last) : (named, "");
        TextBox Field(string label, string text, int limit) => new()
        {
            Header = label, Text = text, MaxLength = limit, SelectionStart = text.Length,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var givenBox = Field("First name", given, PhoneContactLimits.Name);
        var familyBox = Field("Last name", family, PhoneContactLimits.Name);
        var companyBox = Field("Company", "", PhoneContactLimits.Name);
        var phoneBox = Field("Phone", number, PhoneContactLimits.Phone);
        string[] typeWords = ["Mobile", "Home", "Work", "Main", "Other"];
        var typeBox = new ComboBox { Header = "Type", ItemsSource = typeWords, SelectedIndex = 0, MinWidth = 120 };
        foreach (var (box, label) in new (Control, string)[] { (givenBox, "First name"), (familyBox, "Last name"), (companyBox, "Company"), (phoneBox, "Phone"), (typeBox, "Phone type") })
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, label);
        var secondary = ThemeResources.Brush("TextFillColorSecondaryBrush");
        var names = new Grid { ColumnSpacing = 12, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition() } };
        names.Children.Add(givenBox);
        names.Children.Add(familyBox);
        Grid.SetColumn(familyBox, 1);
        var phone = new Grid { ColumnSpacing = 12, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
        phone.Children.Add(phoneBox);
        phone.Children.Add(typeBox);
        Grid.SetColumn(typeBox, 1);

        // A new contact, or this number added to one the phone already has (a second number for someone): found by name on the phone as it is typed. Reads
        // only, at most one search per 400 ms of quiet; the conversation's name is the first search.
        var mode = new RadioButtons { Header = "Save to", Items = { "New contact", "Existing contact" }, SelectedIndex = 0, MaxColumns = 2 };
        var contactBox = new AutoSuggestBox { Header = "Contact", PlaceholderText = "Search your contacts", Text = named, QueryIcon = new SymbolIcon(Symbol.Find) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(contactBox, "Contact");
        var searchLine = new TextBlock { Foreground = secondary, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(searchLine, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var existing = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed, Children = { contactBox, searchLine } };
        PhoneContactMatch? chosen = null;
        var newOnly = new StackPanel { Spacing = 12, Children = { names } };
        CancellationTokenSource? searching = null;
        async Task SearchAsync(string text)
        {
            searching?.Cancel();
            var mine = searching = new CancellationTokenSource();
            if (text.Trim().Length < 2) { contactBox.ItemsSource = null; searchLine.Visibility = Visibility.Collapsed; return; }
            try { await Task.Delay(400, mine.Token); } catch (OperationCanceledException) { return; }
            searchLine.Text = "Searching your phone…";
            searchLine.Visibility = Visibility.Visible;
            PhoneContactSearch found;
            try { found = await contacts.SearchAsync(text.Trim(), mine.Token); }
            catch (OperationCanceledException) { return; }
            if (mine.IsCancellationRequested) return;
            var matches = found.Matches ?? [];
            searchLine.Text = found.State switch
            {
                PhoneContactSearchStates.Answered when matches.Count == 0 => "No contacts with that name.",
                PhoneContactSearchStates.Answered => "",
                PhoneContactSearchStates.Refused => $"{phoneOn.Name} can't read contacts now. Check Save contacts from your PC in Message Link on your phone.",
                PhoneContactSearchStates.NoPhone => "Turn on Save contacts from your PC in Message Link on your phone.",
                _ => "Your phone didn't answer. Check that it's on and connected, then search again.",
            };
            searchLine.Visibility = searchLine.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            contactBox.ItemsSource = matches.Select(match => new ContactChoice(match)).ToList();
            contactBox.IsSuggestionListOpen = matches.Count > 0;
        }
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "Add to contacts",
            Content = new StackPanel
            {
                Spacing = 12,
                MinWidth = 360,
                Children =
                {
                    mode,
                    newOnly,
                    existing,
                    phone,
                    companyBox,
                    new StackPanel
                    {
                        Spacing = 2,
                        Children =
                        {
                            new TextBlock { Text = "Google account" },
                            new TextBlock { Text = AccountLine(phoneOn), Foreground = secondary, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap },
                        },
                    },
                },
            },
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        void Update() => dialog.IsPrimaryButtonEnabled = phoneBox.Text.Trim().Length > 0
            && (mode.SelectedIndex == 1 ? chosen is not null : givenBox.Text.Trim().Length > 0 || familyBox.Text.Trim().Length > 0);
        givenBox.TextChanged += (_, _) => Update();
        familyBox.TextChanged += (_, _) => Update();
        phoneBox.TextChanged += (_, _) => Update();
        contactBox.TextChanged += async (box, args) =>
        {
            if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            chosen = null;
            Update();
            await SearchAsync(box.Text);
        };
        // A contact is chosen only when picked (clicked, or Enter on it): moving through the list with the arrows previews one, and Esc puts the typed
        // name back without saying so to TextChanged, so a highlight alone must never become the contact the number goes to.
        contactBox.QuerySubmitted += (_, args) =>
        {
            chosen = (args.ChosenSuggestion as ContactChoice)?.Match;
            Update();
        };
        mode.SelectionChanged += async (_, _) =>
        {
            var toExisting = mode.SelectedIndex == 1;
            newOnly.Visibility = companyBox.Visibility = toExisting ? Visibility.Collapsed : Visibility.Visible;
            existing.Visibility = toExisting ? Visibility.Visible : Visibility.Collapsed;
            Update();
            if (toExisting && chosen is null) await SearchAsync(contactBox.Text);
        };
        Update();
        var answer = await dialog.ShowAsync();
        searching?.Cancel();
        closed();
        if (answer != ContentDialogResult.Primary) return;
        var type = PhoneContactKinds.PhoneTypes[Math.Max(0, typeBox.SelectedIndex)];
        var toContact = mode.SelectedIndex == 1 && chosen is { } person ? person : null;
        var request = toContact is not null
            ? new PhoneContactRequest(PhoneContacts.NewId(), PhoneContactKinds.AddNumber, Phone: phoneBox.Text.Trim(), PhoneType: type, Contact: toContact.Contact)
            : new PhoneContactRequest(PhoneContacts.NewId(), PhoneContactKinds.New, Blank(givenBox.Text), Blank(familyBox.Text), phoneBox.Text.Trim(), type, Blank(companyBox.Text));
        if (!PhoneContactRules.Submittable(request, out var why))
        {
            notice(why);
            return;
        }
        var state = await contacts.SubmitAsync(request,
            later: answered => dispatcher.TryEnqueue(() => { if (Said(answered, phoneOn.Name, toContact?.Name) is { } said) notice(said); }));
        if (Said(state, phoneOn.Name, toContact?.Name) is { } told) notice(told);

        static string? Blank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    // A contact in the search's list: its name, and how many numbers it has so two of the same name can be told apart.
    private sealed record ContactChoice(PhoneContactMatch Match)
    {
        public override string ToString() => Match.Numbers switch { 0 => Match.Name, 1 => Match.Name + " · 1 number", var n => $"{Match.Name} · {n} numbers" };
    }
}
