using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

public sealed partial class ConversationDetailsPane : UserControl
{
    public event EventHandler? CloseRequested;
    public event EventHandler<string>? ActionRequested;
    public event EventHandler<string>? CopyRequested;
    private ConversationAccount[] accounts = [];
    private readonly Dictionary<SharedContentKind, (Button Button, TextBlock Count)> contentRows = [];
    private readonly Button mute;
    private readonly TextBlock muteLabel;
    private readonly FontIcon muteIcon;

    public ConversationDetailsPane()
    {
        InitializeComponent();
        FullTextToolTip.Attach(ChatTitle);
        foreach (var (kind, glyph) in new[] { (SharedContentKind.Media, "\uEB9F"), (SharedContentKind.Links, "\uE71B"),
                     (SharedContentKind.Files, "\uE8A5"), (SharedContentKind.Audio, "\uE8D6") })
        {
            var row = CreateRow(kind.ToString(), kind.ToString(), glyph, true);
            ContentRows.Children.Add(row.Button);
            contentRows.Add(kind, (row.Button, row.Count));
        }
        ActionRows.Children.Add(CreateRow("Search conversation", "Search", "\uE721").Button);
        ActionRows.Children.Add(CreateRow("Saved messages", "Saved", "\uE734").Button);
        var muteRow = CreateRow("Mute notifications", "Mute", "\uE7ED");
        mute = muteRow.Button; muteLabel = muteRow.Label; muteIcon = muteRow.Icon;
        ActionRows.Children.Add(mute);
    }

    /// <summary>The prefix of the action an "Also on" row asks for; the conversation's id follows it.</summary>
    internal const string AlsoOnAction = "AlsoOn:";
    /// <summary>One "Also on" row: the conversation offered, the service it is on, and why it was suggested.</summary>
    internal sealed record AlsoOnRow(string ChatId, string Service, string Detail);
    private AlsoOnRow[] alsoOn = [];

    internal void Update(ChatSummary chat, IReadOnlyList<ConversationAccount> identities, IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<AlsoOnRow>? suggestions = null)
    {
        UpdateAlsoOn(suggestions ?? []);
        UpdateIdentity(chat, identities);
        foreach (var (kind, row) in contentRows)
        {
            var count = SharedContent.Collect(messages, kind).Count;
            row.Count.Text = count.ToString();
            AutomationProperties.SetName(row.Button, $"{kind}, {count}");
        }
    }

    internal void UpdateIdentity(ChatSummary chat, IReadOnlyList<ConversationAccount> identities)
    {
        ChatTitle.Text = chat.Title;
        var services = identities.Select(a => a.Service).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToArray();
        Services.Text = string.Join(" · ", services);
        Avatar.DisplayName = chat.Title; Avatar.ChatId = chat.Id;
        Avatar.OverrideId = AvatarOverrideIdentity.ForChat(chat);
        Avatar.SourceUrl = chat.AvatarUrl; Avatar.AvatarColor = chat.AvatarColor;
        Avatar.IsGroup = chat.Type == "group"; Avatar.Members = chat.Participants;
        UpdateAccounts(identities);
        // A mute set in the service itself (on the phone) says where it came from; unmuting here leaves the phone muted.
        muteLabel.Text = !chat.IsMuted ? "Mute notifications"
            : chat.ServiceMute?.HoldsAt(DateTimeOffset.UtcNow) == true ? $"Unmute notifications in Message Link (muted in {chat.Network})" : "Unmute notifications";
        muteIcon.Glyph = chat.IsMuted ? "\uEA8F" : "\uE7ED";
        AutomationProperties.SetName(mute, muteLabel.Text);
        UpdateGroup(chat);
        // A group's rows are its people; a merged or direct conversation's are one person's accounts. Where the group's
        // own people list (with Remove) shows, it is the one list of them.
        AccountsHeading.Text = chat.Type == "group" && !MergedConversations.IsMerged(chat.Id) ? "People" : "Accounts";
        AccountsSection.Visibility = identities.Count == 0 || MembersSection.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>The actions an existing group's rows ask for; RemoveMemberAction is followed by the person's id.</summary>
    internal const string RenameGroupAction = "RenameGroup", AddMembersAction = "AddMembers", RemoveMemberAction = "RemoveMember:";
    private string groupShown = "";

    // Rename, Add people and each person's Remove, only where the conversation's capabilities say the service takes them
    // from this account; unknown is none, so no other conversation's pane offers them. Each only asks: the dialogs
    // that confirm and send are the window's. Rebuilt only when what is offered changes, to keep keyboard focus.
    private void UpdateGroup(ChatSummary chat)
    {
        var caps = chat.Capabilities;
        var group = chat.Type == "group" && !MergedConversations.IsMerged(chat.Id);
        var rename = group && caps.RenameGroup == true;
        var add = group && caps.AddMembers == true;
        var remove = group && caps.RemoveMembers == true;
        var people = group && (rename || add || remove) ? chat.Participants.Where(person => person.IsSelf != true).ToArray() : [];
        var shown = $"{rename}|{add}|{remove}|" + string.Join("\n", people.Select(person => person.Id + "\t" + person.DisplayName));
        if (shown == groupShown) return;
        groupShown = shown;
        GroupRows.Children.Clear();
        if (rename) GroupRows.Children.Add(CreateRow("Rename group\u2026", RenameGroupAction, "\uE8AC").Button);
        if (add) GroupRows.Children.Add(CreateRow("Add people\u2026", AddMembersAction, "\uE8FA").Button);
        GroupRows.Visibility = GroupRows.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MemberRows.Children.Clear();
        MembersSection.Visibility = people.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        MembersHeading.Text = $"People \u00B7 {people.Length + 1}";
        foreach (var person in people)
        {
            var row = new Grid { ColumnSpacing = 8, MinHeight = 32 };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = person.DisplayName, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis });
            if (remove)
            {
                var button = new Button { Content = "Remove", FontSize = 12, Padding = new Thickness(10, 3, 10, 4), VerticalAlignment = VerticalAlignment.Center };
                AutomationProperties.SetName(button, "Remove " + person.DisplayName + " from the group");
                var id = person.Id;
                button.Click += (_, _) => ActionRequested?.Invoke(this, RemoveMemberAction + id);
                Grid.SetColumn(button, 1); row.Children.Add(button);
            }
            MemberRows.Children.Add(row);
        }
    }

    private void UpdateAccounts(IReadOnlyList<ConversationAccount> identities)
    {
        // History arrivals update counts too; keep identity controls and keyboard focus when their data is equal.
        if (accounts.SequenceEqual(identities)) return;
        accounts = [.. identities];
        AccountRows.Children.Clear();
        // The service is named once under the title. Each row repeats it only where the rows are on different ones.
        var mixed = accounts.Select(a => a.Service).Distinct(StringComparer.Ordinal).Skip(1).Any();
        AccountRows.Spacing = mixed ? 10 : 6;
        foreach (var identity in accounts)
        {
            var row = new Grid { ColumnSpacing = mixed ? 10 : 0, Tag = identity };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(mixed ? 20 : 0) });
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            if (mixed)
                row.Children.Add(new ServiceBadge { Network = identity.Network, Width = 20, Height = 20,
                    ShowAvatarHalo = false, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) });
            var values = new StackPanel();
            Grid.SetColumn(values, 1); row.Children.Add(values);
            if (mixed) values.Children.Add(new TextBlock { Text = identity.Service, FontSize = 12, Opacity = .75, TextWrapping = TextWrapping.Wrap });
            var buttons = new List<Button>();
            // The first value is the person; the rest (handle, number) sit under it, smaller and dimmer.
            var lead = true;
            if (identity.DisplayName is { } name) AddValue(name, "account name");
            if (identity.Username is { } handle) AddValue(handle, "username");
            if (identity.Phone is { } phone) AddValue(phone, "phone number");
            var hovering = false;
            void Reveal()
            {
                var show = hovering || buttons.Any(b => b.FocusState != FocusState.Unfocused);
                foreach (var button in buttons) button.Opacity = show ? 1 : 0;
            }
            row.PointerEntered += (_, _) => { hovering = true; Reveal(); };
            row.PointerExited += (_, _) => { hovering = false; Reveal(); };
            row.GotFocus += (_, _) => Reveal();
            row.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(Reveal);
            AccountRows.Children.Add(row);

            void AddValue(string value, string kind)
            {
                var line = new Grid { ColumnSpacing = 4 };
                line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                var text = new TextBlock { Text = value, FontSize = lead ? 13 : 12, TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center };
                if (!lead) text.Opacity = .75;
                lead = false;
                var copy = (Button)XamlReader.Load("""
                    <Button xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                            Width="24" Height="22" MinWidth="0" MinHeight="0" Padding="0" BorderThickness="0"
                            Background="{ThemeResource SubtleFillColorTransparentBrush}" CornerRadius="4" Opacity="0">
                        <FontIcon Glyph="&#xE8C8;" FontSize="12"/>
                    </Button>
                    """);
                copy.Tag = value;
                AutomationProperties.SetName(copy, "Copy " + kind + " for " + identity.Service);
                ToolTipService.SetToolTip(copy, "Copy " + kind);
                copy.Click += (_, _) => CopyRequested?.Invoke(this, value);
                buttons.Add(copy);
                line.Children.Add(text); Grid.SetColumn(copy, 1); line.Children.Add(copy);
                values.Children.Add(line);
            }
        }
    }

    // Rebuilt only when what is offered changes: the pane is refreshed as messages arrive, and a rebuilt row would take the
    // keyboard focus off a row being tabbed to.
    private void UpdateAlsoOn(IReadOnlyList<AlsoOnRow> suggestions)
    {
        if (alsoOn.SequenceEqual(suggestions)) return;
        alsoOn = [.. suggestions];
        AlsoOnRows.Children.Clear();
        foreach (var suggestion in alsoOn)
        {
            var words = $"Also on {suggestion.Service}: add to this conversation";
            var row = CreateRow(words, AlsoOnAction + suggestion.ChatId, ((char)0xE710).ToString());
            // Why it was suggested, and whose conversation it is, under the offer. Nothing is added until the Add dialog's
            // own Add is chosen.
            if (row.Label.Parent is Grid grid)
            {
                var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                grid.Children.Remove(row.Label);
                text.Children.Add(row.Label);
                text.Children.Add(new TextBlock { Text = suggestion.Detail, FontSize = 12, Opacity = .75, TextWrapping = TextWrapping.Wrap });
                Grid.SetColumn(text, 1); grid.Children.Add(text);
            }
            AutomationProperties.SetName(row.Button, words + ", " + suggestion.Detail);
            AlsoOnRows.Children.Add(row.Button);
        }
        AlsoOnRows.Visibility = alsoOn.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
#if DEBUG
    internal IReadOnlyList<Button> ProbeAlsoOn => [.. AlsoOnRows.Children.OfType<Button>()];
#endif

    private (Button Button, TextBlock Label, FontIcon Icon, TextBlock Count) CreateRow(string label, string action, string glyph, bool counted = false)
    {
        // Keep native focus, hover, pressed and high-contrast states, with theme-aware card fill.
        var button = (Button)XamlReader.Load("""
            <Button xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    HorizontalAlignment="Stretch" HorizontalContentAlignment="Stretch"
                    Padding="14,12" MinHeight="46" CornerRadius="6"
                    Background="{ThemeResource SubtleFillColorSecondaryBrush}" BorderThickness="0"/>
            """);
        var grid = new Grid { ColumnSpacing = 12 };
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
            grid.ColumnDefinitions.Add(new() { Width = width });
        var icon = new FontIcon { Glyph = glyph, FontSize = 18, Width = 20, VerticalAlignment = VerticalAlignment.Center };
        var text = new TextBlock { Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var count = new TextBlock { FontSize = 12, Opacity = .75, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(action == "Saved" ? (PathIcon)XamlReader.Load("""
            <PathIcon xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                      Width="20" Height="18" VerticalAlignment="Center"
                      Data="F0 M4,2 L16,2 L16,20 L10,16 L4,20 Z M5.5,3.5 L5.5,17.2 L10,14.2 L14.5,17.2 L14.5,3.5 Z"/>
            """) : icon);
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        if (counted)
        {
            Grid.SetColumn(count, 2); grid.Children.Add(count);
            var chevron = new FontIcon { Glyph = "\uE76C", FontSize = 10, Opacity = .75, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(chevron, 3); grid.Children.Add(chevron);
        }
        button.Content = grid;
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => ActionRequested?.Invoke(this, action);
        return (button, text, icon, count);
    }

    private void Close_Click(object sender, RoutedEventArgs args) => CloseRequested?.Invoke(this, EventArgs.Empty);
}
