using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using CommunityToolkit.Mvvm.Input;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

// The body of the merge dialog, for merging a conversation and for adding to a merged one: which loaded conversations to
// link, the likeliest first. A suggestion is only a hint, so nothing starts checked and the dialog's button stays off
// until the user checks one. The merged layout probe draws it without a dialog. Merging a plain conversation also lists the
// merged conversations it could join (MergeJoins), each as one row: choosing one adds it there, and the merge keeps its
// name, so the name box is off while one is chosen.
internal sealed class MergePickerContent : StackPanel, IDisposable
{
    private static readonly string[] Numbers = ["one", "two", "three", "four", "five", "six", "seven"];
    private const double HintOpacity = .75;
    private readonly List<(ChatSummary Chat, CheckBox Box, bool Suggested)> rows = [];
    private TextBlock? suggestedHeading, mergedHeading, allHeading;
    private readonly Dictionary<string, MergeJoins.Target> joins = new(StringComparer.Ordinal);
    private readonly IReadOnlyList<MergeJoins.Target> joinOrder;
    private readonly IReadOnlyCollection<ChatSummary> anchors;
    private readonly TextBlock hint, cautionText;
    private readonly Grid caution;
    private readonly StackPanel choices = new() { Spacing = 4 };
    private readonly Func<ChatSummary, string> serviceLabel, routeLabel;
    internal TextBox Filter { get; }
    internal Button OlderButton { get; } = new() { Content = "Load older conversations", Visibility = Visibility.Collapsed };
    private readonly TextBlock loadStatus = new() { FontSize = 12, Opacity = HintOpacity, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private IAsyncRelayCommand? loadOlder;
    private Func<(IReadOnlyList<ChatSummary> Candidates, IReadOnlyList<MergeSuggestion> Suggestions, string? Warning)>? readChoices;
    private bool loadingOlder, disposed;

    public MergePickerContent(string intro, string anchor, IReadOnlyCollection<ChatSummary> anchors, IReadOnlyList<ChatSummary> candidates,
        IReadOnlyList<MergeSuggestion> suggestions, Func<ChatSummary, string> serviceLabel, Func<ChatSummary, string> routeLabel, int maxChoices, string? title,
        IReadOnlySet<string>? preselected = null, IReadOnlyList<MergeJoins.Target>? joinable = null)
    {
        Spacing = 8; MinWidth = 300; MaxWidth = 440;
        MaxChoices = maxChoices;
        this.anchors = anchors;
        joinOrder = joinable ?? [];
        foreach (var target in joinOrder) joins[target.Row.Id] = target;
        JoinRooms = joinOrder.ToDictionary(t => t.Row.Id, t => t.Room, StringComparer.Ordinal);
        this.serviceLabel = serviceLabel; this.routeLabel = routeLabel;
        Children.Add(new TextBlock { Text = intro, TextWrapping = TextWrapping.Wrap });
        Children.Add(new TextBlock { Text = anchor, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        if (title is not null)
        {
            TitleBox = new TextBox { Header = "Conversation name", Text = title, MaxLength = 100 };
            TitleBox.TextChanged += (_, _) => SelectionChanged?.Invoke(this, EventArgs.Empty);
            Children.Add(TitleBox);
        }
        Filter = new TextBox { PlaceholderText = "Find a conversation", Margin = new Thickness(0, 10, 0, 6) };
        AutomationProperties.SetName(Filter, title is null ? "Find a conversation to add" : "Find a conversation to merge");
        Children.Add(Filter);
        Children.Add(List = new ScrollViewer { Content = choices, MaxHeight = 300, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Children.Add(OlderButton); Children.Add(loadStatus);
        // The hint and the caution share one slot, both laid out and only one seen, so the dialog keeps its height when the
        // caution takes the hint's place: the slot is as tall as the taller of the two, which is the hint.
        hint = new TextBlock { Text = (maxChoices == 1 ? "Choose one more chat." : $"Choose up to {Number(maxChoices)} more chats.") +
            " Matching Google Voice calls and voicemail are included. Older Google Messages conversations Message Link has saved are also listed." +
            (joinOrder.Count > 0 ? " Choose a merged conversation to add this chat to it." : ""),
            FontSize = 12, Opacity = HintOpacity, TextWrapping = TextWrapping.Wrap };
        var glyph = (FontIcon)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<FontIcon xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" FontSize=\"12\" VerticalAlignment=\"Top\" " +
            "Margin=\"0,2,0,0\" Foreground=\"{ThemeResource SystemFillColorCautionBrush}\"/>");
        glyph.Glyph = ((char)0xE7BA).ToString();
        AutomationProperties.SetAccessibilityView(glyph, AccessibilityView.Raw);
        cautionText = new TextBlock { FontSize = 12, Opacity = HintOpacity, TextWrapping = TextWrapping.Wrap,
            Text = title is null ? "These conversations use different phone numbers. Add it only if it's the same person."
                : "These conversations use different phone numbers. Merge them only if they're the same person." };
        AutomationProperties.SetLiveSetting(cautionText, AutomationLiveSetting.Polite);
        AutomationProperties.SetAccessibilityView(cautionText, AccessibilityView.Raw);
        caution = new Grid { ColumnSpacing = 6, Opacity = 0, IsHitTestVisible = false };
        caution.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        caution.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(cautionText, 1);
        caution.Children.Add(glyph); caution.Children.Add(cautionText);
        Footer = new Grid();
        Footer.Children.Add(hint); Footer.Children.Add(caution);
        Children.Add(Footer);
        Filter.TextChanged += (_, _) => ApplyFilter();
        OlderButton.Click += async (_, _) => await LoadOlderAsync();
        SetCandidates(candidates, suggestions);
        // Details' "Also on" names the conversation it offered, so the dialog opens with that one checked; the user still
        // chooses Add, and can uncheck it. Only what is offered here, and no more than there is room for. Older loads keep it
        // checked, as they keep every choice (SetCandidates).
        if (preselected is not null)
            foreach (var (_, box, _) in rows.Where(r => preselected.Contains(r.Chat.Id)).Take(maxChoices).ToArray())
                box.IsChecked = true;
    }

    internal void SetCandidates(IReadOnlyList<ChatSummary> candidates, IReadOnlyList<MergeSuggestion> suggestions)
    {
        var selected = Selected.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        choices.Children.Clear(); rows.Clear(); suggestedHeading = mergedHeading = allHeading = null;
        // A merged conversation the starting one looks like goes first: joining the history already made is likelier what
        // the user wants than making a second one beside it.
        var joinSuggestions = MergeJoins.Suggest(anchors, joinOrder);
        if (suggestions.Count > 0 || joinSuggestions.Count > 0)
        {
            choices.Children.Add(suggestedHeading = Heading("Suggested"));
            foreach (var suggestion in joinSuggestions)
                Add(choices, suggestion.Chat, Reason(suggestion.Kind) + " · " + MergeJoins.Detail(joins[suggestion.Chat.Id]), Reason(suggestion.Kind), true);
            foreach (var suggestion in suggestions)
                Add(choices, suggestion.Chat, Reason(suggestion.Kind) + " · " + routeLabel(suggestion.Chat) + Calls(suggestion.Chat), Reason(suggestion.Kind), true);
        }
        var suggestedJoins = joinSuggestions.Select(s => s.Chat.Id).ToHashSet(StringComparer.Ordinal);
        if (joinOrder.Any(t => !suggestedJoins.Contains(t.Row.Id)))
        {
            choices.Children.Add(mergedHeading = Heading("Merged conversations"));
            foreach (var target in joinOrder.Where(t => !suggestedJoins.Contains(t.Row.Id)))
                Add(choices, target.Row, MergeJoins.Detail(target), null, false);
        }
        if (suggestedHeading is not null || mergedHeading is not null) choices.Children.Add(allHeading = Heading("All conversations"));
        var offered = suggestions.Select(s => s.Chat.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var candidate in candidates.Where(c => !offered.Contains(c.Id)))
            Add(choices, candidate, serviceLabel(candidate) + Calls(candidate), null, false);
        foreach (var row in rows) if (selected.Contains(row.Chat.Id)) row.Box.IsChecked = true;
        ApplyFilter(); Changed();
    }

    private void ApplyFilter()
    {
        // A merged conversation is found by any of its members' names too: the conversation the user is looking for may be
        // in it, and is never listed on its own.
        foreach (var (chat, box, _) in rows)
            box.Visibility = (joins.TryGetValue(chat.Id, out var target) ? MergeJoins.SearchText(target) : chat.Title + " " + chat.Network)
                .Contains(Filter.Text, StringComparison.CurrentCultureIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        if (suggestedHeading is not null) suggestedHeading.Visibility = rows.Any(r => r.Suggested && r.Box.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
        if (mergedHeading is not null) mergedHeading.Visibility = rows.Any(r => !r.Suggested && joins.ContainsKey(r.Chat.Id) && r.Box.Visibility == Visibility.Visible)
            ? Visibility.Visible : Visibility.Collapsed;
        if (allHeading is not null) allHeading.Visibility = rows.Any(r => !r.Suggested && !joins.ContainsKey(r.Chat.Id) && r.Box.Visibility == Visibility.Visible)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void EnableOlderLoading(IAsyncRelayCommand command,
        Func<(IReadOnlyList<ChatSummary> Candidates, IReadOnlyList<MergeSuggestion> Suggestions, string? Warning)> current)
    {
        if (loadOlder is not null) loadOlder.CanExecuteChanged -= OlderAvailabilityChanged;
        loadOlder = command; readChoices = current;
        OlderButton.Visibility = Visibility.Visible;
        command.CanExecuteChanged += OlderAvailabilityChanged;
        OlderAvailabilityChanged(null, EventArgs.Empty);
    }

    private void OlderAvailabilityChanged(object? sender, EventArgs args) => OlderButton.IsEnabled =
        !disposed && !loadingOlder && loadOlder?.CanExecute(null) == true;

    internal async Task LoadOlderAsync()
    {
        if (disposed || loadingOlder || loadOlder?.CanExecute(null) != true || readChoices is null) return;
        loadingOlder = true; OlderButton.IsEnabled = false; OlderButton.Content = "Loading older conversations…";
        loadStatus.Visibility = Visibility.Collapsed;
        try
        {
            await loadOlder.ExecuteAsync(null);
            if (disposed) return;
            var next = readChoices();
            SetCandidates(next.Candidates, next.Suggestions);
            if (next.Warning is { } warning) ShowLoadStatus(warning);
            else if (!loadOlder.CanExecute(null)) ShowLoadStatus("All available conversations are listed.");
        }
        catch (Exception) { if (!disposed) ShowLoadStatus("Could not load older conversations. Try again."); }
        finally
        {
            loadingOlder = false;
            if (!disposed) { OlderButton.Content = "Load older conversations"; OlderAvailabilityChanged(null, EventArgs.Empty); }
        }
    }

    private void ShowLoadStatus(string text) { loadStatus.Text = text; loadStatus.Visibility = Visibility.Visible; }

    public void Dispose()
    {
        disposed = true;
        if (loadOlder is not null) loadOlder.CanExecuteChanged -= OlderAvailabilityChanged;
        readChoices = null;
    }

    public TextBox? TitleBox { get; }
    public int MaxChoices { get; }
    public event EventHandler? SelectionChanged;
    public IReadOnlyList<ChatSummary> Selected => [.. rows.Where(r => r.Box.IsChecked == true).Select(r => r.Chat)];
    public int SuggestedChosen => rows.Count(r => r.Suggested && r.Box.IsChecked == true);
    public int OtherChosen => rows.Count(r => !r.Suggested && r.Box.IsChecked == true);
    // A join keeps the merged conversation's name, so the name box only counts for a new merge.
    public bool IsValid => Choice is { } choice && (choice.JoinId is not null || TitleBox is null || !string.IsNullOrWhiteSpace(TitleBox.Text));
    /// <summary>What the checked rows mean (MergeJoins.Choose); null when they mean nothing that can be done.</summary>
    public MergeJoins.Choice? Choice => MergeJoins.Choose(anchors, Selected, JoinRooms, MaxChoices);
    /// <summary>Whether a merged conversation is among the checked rows, valid or not: the dialog says Add, not Merge.</summary>
    public bool JoinChosen => rows.Any(r => r.Box.IsChecked == true && joins.ContainsKey(r.Chat.Id));
    /// <summary>The room each merged conversation offered here has left.</summary>
    public IReadOnlyDictionary<string, int> JoinRooms { get; }
    internal int JoinCount => rows.Count(r => joins.ContainsKey(r.Chat.Id));
    /// <summary>Whether the different-phone caution is showing in the hint's place.</summary>
    internal bool CautionShown { get; private set; }
    internal IReadOnlyList<CheckBox> Boxes => [.. rows.Select(r => r.Box)];
    internal int SuggestedCount => rows.Count(r => r.Suggested);
    internal ScrollViewer List { get; }
    internal Grid Footer { get; }

    private void Add(Panel choices, ChatSummary chat, string detail, string? reason, bool suggested)
    {
        var label = new StackPanel { Spacing = 2 };
        label.Children.Add(new TextBlock { Text = chat.Title, TextTrimming = TextTrimming.CharacterEllipsis });
        label.Children.Add(new TextBlock { Text = detail, FontSize = 12, Opacity = .7, TextTrimming = TextTrimming.CharacterEllipsis });
        var box = new CheckBox { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(box, chat.Title + " · " + chat.Network + (reason is null ? "" : " · " + reason));
        box.Checked += (_, _) => Changed();
        box.Unchecked += (_, _) => Changed();
        choices.Children.Add(box); rows.Add((chat, box, suggested));
    }
    private void Changed()
    {
        UpdateCaution();
        if (TitleBox is not null) TitleBox.IsEnabled = !JoinChosen;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }
    // Something chosen carries a number another conversation here does not share. Only a choice raises it, so nothing
    // shows before a box is checked, and a merged conversation the user already made across two numbers does not caution
    // against every addition, a Messenger chat with no number among them. Joining a merged conversation, what is new to it
    // is the starting conversation and any plain ones chosen, held against its members.
    private void UpdateCaution()
    {
        var selected = Selected;
        var plain = selected.Where(c => !joins.ContainsKey(c.Id)).ToArray();
        var joining = plain.Length != selected.Count;
        var expanded = selected.SelectMany(c => joins.TryGetValue(c.Id, out var target) ? target.Members : (IEnumerable<ChatSummary>)new[] { c });
        var newcomers = joining ? anchors.Concat(plain).DistinctBy(c => c.Id).ToArray() : plain;
        var all = anchors.Concat(expanded).DistinctBy(c => c.Id).ToArray();
        var shown = newcomers.Any(chosen => all.Any(other => other.Id != chosen.Id && MergeSuggestions.PhonesDiffer([chosen, other])));
        if (shown == CautionShown) return;
        CautionShown = shown;
        hint.Opacity = shown ? 0 : HintOpacity;
        caution.Opacity = shown ? 1 : 0;
        AutomationProperties.SetAccessibilityView(hint, shown ? AccessibilityView.Raw : AccessibilityView.Content);
        AutomationProperties.SetAccessibilityView(cautionText, shown ? AccessibilityView.Content : AccessibilityView.Raw);
        if (shown) FrameworkElementAutomationPeer.FromElement(cautionText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
    private static TextBlock Heading(string text) => new() { Text = text, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
    private static string Reason(MergeMatchKind kind) => MergeSuggestions.Reason(kind);
    private static string Calls(ChatSummary chat) => MergedConversations.IsCall(chat) ? " · Calls and voicemail" : "";
    private static string Number(int count) => count >= 1 && count <= Numbers.Length ? Numbers[count - 1] : count.ToString();
}
