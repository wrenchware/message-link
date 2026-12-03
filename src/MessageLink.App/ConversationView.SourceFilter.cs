using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace MessageLink.App;

// A merged conversation's "Show": all its services, or one on its own (ConversationViewModel.SourceFilter.cs). The header
// button opens a menu of radio items, reached by Tab and worked with the arrow keys, Enter and Esc. Switching is drawn as a
// history that follows its newest message, like opening one, so the newest row shown sits where the newest row was: no
// scroll, no slide and no cover. Nothing about sending or reading changes; the composer keeps its route.
public sealed partial class ConversationView
{
    private void InitializeSourceFilter()
    {
        History.PropertyChanged += SourceFilter_PropertyChanged;
        OnClose(() => History.PropertyChanged -= SourceFilter_PropertyChanged);
        UpdateSourceFilterButton();
    }

    private void SourceFilter_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (closed) return;
        if (args.PropertyName is nameof(History.HasSourceChoices) or nameof(History.SourceFilter) or nameof(History.SourceFilterLabel) or nameof(History.IsMerged))
            UpdateSourceFilterButton();
    }

    // The button keeps its size whatever is chosen: a filter in force is shown by colour and by the header's own words
    // ("Instagram only · 3 linked conversations"), never by a wider button that would move the title.
    private void UpdateSourceFilterButton()
    {
        SourceFilterButton.Visibility = History.IsMerged && History.HasSourceChoices ? Visibility.Visible : Visibility.Collapsed;
        var filtered = History.SourceFilter is not null;
        // Two glyphs in one place, the accent one shown while a filter is in force: the theme picks each one's colour.
        SourceFilterGlyph.Opacity = filtered ? 0 : 1;
        SourceFilterActiveGlyph.Opacity = filtered ? 1 : 0;
        var name = "Show messages from: " + History.SourceFilterLabel;
        AutomationProperties.SetName(SourceFilterButton, name);
        ToolTipService.SetToolTip(SourceFilterButton, filtered ? name : "Show one service");
    }

    private void SourceFilter_Click(object sender, RoutedEventArgs args)
    {
        if (closed || !History.HasSourceChoices) return;
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        RadioMenuFlyoutItem Item(string text, string? key)
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "MergedSource", IsChecked = History.SourceFilter == key };
            item.Click += (_, _) => ChooseSource(key);
            return item;
        }
        menu.Items.Add(Item("All services", null));
        menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var choice in History.SourceChoices) menu.Items.Add(Item(choice.Label, choice.Key));
        menu.ShowAt(SourceFilterButton);
    }

    // What choosing in the menu does. The history is told to follow its newest message before it is redrawn, so the list
    // keeps its last row in view through the change (HistoryBottomAnchor) instead of keeping an older row where it was.
    internal void ChooseSource(string? key)
    {
        if (closed || key == History.SourceFilter) return;
        followLatest = true; scrollRevision++;
        StopLatestReveal();
        if (!History.SetSourceFilter(key)) return;
        MessageLink.App.Services.AppLog.Write($"merged source filter shown={(key is null ? "all" : "one")} rows={History.Messages.Count}");
    }
}
