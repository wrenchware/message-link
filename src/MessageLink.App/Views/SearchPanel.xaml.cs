using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Core.Services;
using MessageLink.Presentation.ViewModels;
using Windows.System;

namespace MessageLink.App.Views;

public sealed partial class SearchPanel : UserControl
{
    // Narrower than this, the results would be squeezed beside the filters, so they go underneath instead.
    internal const double SideBySideWidth = 640;
    public SearchViewModel Model { get; }
    private readonly string? chatId;
    private bool? sideBySide;
    public SearchResultViewModel? Selected => ResultsList.SelectedItem as SearchResultViewModel;
    public event EventHandler? SelectionChanged;
    internal bool IsSideBySide => sideBySide == true;
    public SearchPanel(SearchViewModel model, string? chatId, string? initialQuery = null, bool inConversation = false)
    {
        Model = model; this.chatId = chatId;
        InitializeComponent();
        CurrentChatOption.IsEnabled = chatId is not null;
        ScopeBox.SelectedIndex = inConversation && chatId is not null ? 3 : 2;
        var initialized = false;
        Loaded += async (_, _) =>
        {
            QueryBox.Focus(FocusState.Programmatic);
            if (initialized) return;
            initialized = true;
            if (!string.IsNullOrWhiteSpace(initialQuery))
            {
                QueryBox.Text = initialQuery;
                await SearchAsync();
            }
        };
    }

    internal void FocusQuery() => QueryBox.Focus(FocusState.Programmatic);

    private void Panel_SizeChanged(object sender, SizeChangedEventArgs args) => Arrange(args.NewSize);
    private void Arrange(Windows.Foundation.Size size)
    {
        var wide = size.Width >= SideBySideWidth;
        // Stacked, the filters may take a little over half the height and scroll within it, so results stay in view.
        FilterScroller.MaxHeight = wide ? double.PositiveInfinity : Math.Max(160, size.Height * .55);
        if (sideBySide == wide) return;
        // The first arrangement also decides whether the filters start open: there is room for them beside the
        // results, and not above them. After that the Expander is the user's.
        if (sideBySide is null) FiltersExpander.IsExpanded = wide;
        sideBySide = wide;
        FilterColumn.Width = wide ? new GridLength(280) : new GridLength(1, GridUnitType.Star);
        ResultsColumn.Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        FilterRow.Height = wide ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        ResultsRow.Height = wide ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        LayoutRoot.ColumnSpacing = wide ? 16 : 0;
        LayoutRoot.RowSpacing = wide ? 0 : 12;
        Grid.SetColumn(ResultsPane, wide ? 1 : 0);
        Grid.SetRow(ResultsPane, wide ? 0 : 1);
        ShowSelectedText();
    }
    // Beside the filters there is room to read a whole result; stacked under them there is not, and the rows already
    // show three lines, so the box is left out rather than squeezing the list to nothing.
    private void ShowSelectedText()
    {
        SelectedText.Text = Selected?.Text ?? "";
        SelectedText.Visibility = Selected is not null && IsSideBySide ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Query_Submitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        await SearchAsync();
    }
    private Task SearchAsync()
    {
        // Stacked, the open filters take the room the results need, so a search folds them away; beside the results
        // they stay open for the next change.
        if (!IsSideBySide) FiltersExpander.IsExpanded = false;
        var kind = ScopeBox.SelectedIndex switch { 0 => SearchKind.Conversations, 1 => SearchKind.Participants, _ => SearchKind.Messages };
        var filters = new SearchFilters(PersonBox.Text.Trim(), (ServiceBox.SelectedItem as ComboBoxItem)?.Content as string is { } service && ServiceBox.SelectedIndex > 0 ? service : null,
            FromDate.Date is { } from ? DateOnly.FromDateTime(from.Date) : null,
            ThroughDate.Date is { } through ? DateOnly.FromDateTime(through.Date) : null,
            (SearchContent)Math.Max(0, ContentBox.SelectedIndex));
        return Model.SearchAsync(new(QueryBox.Text, kind, ScopeBox.SelectedIndex == 3 ? chatId : null, kind == SearchKind.Messages ? filters : null));
    }
    private async void Search_Click(object sender, RoutedEventArgs args) => await SearchAsync();
    private async void PersonBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter) return;
        args.Handled = true;
        await SearchAsync();
    }
    private void FilterText_Changed(object sender, TextChangedEventArgs args) => Model.Clear();
    private void Filter_Changed(object sender, SelectionChangedEventArgs args) => Model.Clear();
    private void Date_Changed(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args) => Model.Clear();
    private void ClearFilters_Click(object sender, RoutedEventArgs args)
    { PersonBox.Text = ""; ServiceBox.SelectedIndex = 0; FromDate.Date = null; ThroughDate.Date = null; ContentBox.SelectedIndex = 0; Model.Clear(); }
    private void Query_Changed(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    { if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) Model.Clear(); }
    private void Scope_Changed(object sender, SelectionChangedEventArgs args)
    {
        Model.Clear();
        if (FiltersExpander is not null) FiltersExpander.IsEnabled = ScopeBox.SelectedIndex >= 2;
    }
    private void Result_Changed(object sender, SelectionChangedEventArgs args)
    {
        ShowSelectedText();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }
}
