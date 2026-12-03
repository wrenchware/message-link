using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.ViewModels;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

// The search dialog sized as OpenSearchAsync sizes it, in a real ContentDialog: filters beside the results in a wide
// window and above them in a narrow one. Then the list of what each service can't do. Synthetic results, no account.
internal static class SearchLayoutProbeChecks
{
    internal static async Task RunAsync(Grid root, System.Text.StringBuilder report)
    {
        root.Children.Clear();
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        foreach (var window in new[] { (Width: 360d, Height: 620d), (Width: 948d, Height: 900d) })
        {
            using var model = new SearchViewModel(new SyntheticSearch());
            var panel = new SearchPanel(model, "synthetic:search")
            {
                Width = Math.Max(0, Math.Min(852, window.Width - 96)), Height = Math.Max(0, Math.Min(684, window.Height - 216))
            };
            var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = "Search messages", Content = panel, RequestedTheme = theme,
                PrimaryButtonText = "Open result", CloseButtonText = "Close", IsPrimaryButtonEnabled = false };
            dialog.Resources["ContentDialogMaxWidth"] = 900d;
            dialog.Resources["ContentDialogMaxHeight"] = 900d;
            panel.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = panel.Selected is not null;
            var shown = dialog.ShowAsync();
            try
            {
                await Task.Delay(200); panel.UpdateLayout();
                var surface = Descendants(dialog).OfType<Border>().FirstOrDefault(b => b.Name == "BackgroundElement")
                    ?? throw new InvalidOperationException("Search did not show its native dialog surface.");
                var wide = panel.Width >= SearchPanel.SideBySideWidth;
                var filters = (Expander)panel.FindName("FiltersExpander");
                Check(panel.IsSideBySide == wide, "The search panes did not take the arrangement for this width.");
                Check(filters.IsExpanded == wide, "Filters did not start open beside the results, or closed above them.");
                // Open is the cramped case: every filter showing, and the results still have to be visible.
                filters.IsExpanded = true;
                ((AutoSuggestBox)panel.FindName("QueryBox")).Text = "garden";
                await Task.Delay(120); panel.UpdateLayout();
                var search = Descendants(panel).OfType<Button>().First(button => button.Content as string == "Search");
                Invoke(new ButtonAutomationPeer(search));
                await Task.Delay(200); panel.UpdateLayout();
                Check(model.Results.Count == 3, "The Search button did not run the search.");

                var scroller = (ScrollViewer)panel.FindName("FilterScroller");
                var pane = (Border)panel.FindName("ResultsPane");
                var paneAt = pane.TransformToVisual(panel).TransformPoint(new(0, 0));
                var filtersAt = scroller.TransformToVisual(panel).TransformPoint(new(0, 0));
                if (wide)
                    Check(paneAt.X >= filtersAt.X + scroller.ActualWidth + 8 && Math.Abs(paneAt.Y - filtersAt.Y) < 1 && pane.ActualHeight >= panel.Height - 1
                        && filters.IsExpanded, "The results did not sit beside the open filters at full height.");
                else
                    Check(paneAt.Y >= filtersAt.Y + scroller.ActualHeight + 8 && !filters.IsExpanded,
                        "Searching in the stacked layout did not fold the filters away above the results.");
                // Stacked, the open filters scroll inside their own pane, so the Search button may sit below its fold;
                // it is only required on screen beside the results.
                foreach (var (label, element) in new (string, FrameworkElement)[] { ("panel", panel), ("results", pane), ("filters", scroller) }
                    .Concat(wide ? [("Search button", search)] : []))
                {
                    var bounds = element.TransformToVisual(surface).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
                    Check(bounds.X >= -1 && bounds.Y >= -1 && bounds.Right <= surface.ActualWidth + 1 && bounds.Bottom <= surface.ActualHeight + 1,
                        $"The search dialog's {label} was clipped: {bounds.X:0},{bounds.Y:0} to {bounds.Right:0},{bounds.Bottom:0} in {surface.ActualWidth:0}x{surface.ActualHeight:0}.");
                }

                var status = (TextBlock)panel.FindName("StatusText");
                Check(status.Inlines.Count == 2 && status.Inlines[0] is Run { Text: "3 results" } count && count.FontWeight.Weight == FontWeights.SemiBold.Weight &&
                    status.Inlines[1] is Run { Text: var rest } && rest.StartsWith(" · Google Messages: saved history", StringComparison.Ordinal),
                    $"The result count did not lead the status in semibold. Model: \"{model.Status}\". Drawn: " +
                    string.Join(" | ", status.Inlines.Select(inline => inline is Run run ? $"\"{run.Text}\"@{run.FontWeight.Weight}" : inline.GetType().Name)));
                var list = (ListView)panel.FindName("ResultsList");
                var row = list.ContainerFromIndex(0) as ListViewItem ?? throw new InvalidOperationException("No result row was drawn.");
                Check(Descendants(row).OfType<ChatAvatar>().Any(avatar => avatar.ActualWidth >= 39), "A result row drew no avatar.");
                Check(Descendants(row).OfType<TextBlock>().Any(text => text.Inlines.OfType<Run>().Any(run =>
                    run.FontWeight.Weight == FontWeights.SemiBold.Weight && run.Text.Equals("garden", StringComparison.OrdinalIgnoreCase))),
                    "A result did not mark the word that matched.");
                list.SelectedIndex = 1;
                await Task.Delay(80); panel.UpdateLayout();
                Check(dialog.IsPrimaryButtonEnabled && ((TextBox)panel.FindName("SelectedText")).Visibility == (wide ? Visibility.Visible : Visibility.Collapsed),
                    "Selecting a result did not enable Open result, or showed its text where there is no room.");
                // What the list has left once a result is selected: at least a whole row of it.
                var rowHeight = row.ActualHeight;
                Check(list.ActualHeight >= rowHeight && rowHeight >= 60, $"The results list kept {list.ActualHeight:0} px for rows of {rowHeight:0} px.");
                await SaveAsync(surface, $"search-dialog-{theme.ToString().ToLowerInvariant()}-{window.Width:0}.png");
                report.AppendLine($"PASS native search dialog {(wide ? "side by side" : "stacked")}, open filters, avatars, matched words and selection theme={theme} width={window.Width:0}");
            }
            finally { dialog.Hide(); await shown; }
        }
    }

    private sealed class SyntheticSearch : ISearchBackend, ISearchScopeInfo
    {
        public string SearchScopeDescription =>
            "Google Messages: saved history on this PC. Messenger, Instagram and Voice: messages loaded this session and available call records.";
        public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default)
        {
            var at = new DateTimeOffset(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);
            SearchHit Hit(int index, string title, string network, string type, string sender, string text)
            {
                var chatId = "synthetic:search-" + index;
                var message = new ChatMessage("synthetic-" + index, chatId, "person-" + index, sender, at.AddDays(-index), index.ToString(), text, "text", false,
                    false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
                var chat = new ChatSummary(chatId, "synthetic", title, network, type, message.Timestamp, 0, false, false, false,
                    false, null, message, [], null, null, ChatCapabilities.Unknown, [], type == "group" ? 3 : 1);
                return new(chat, message);
            }
            return Task.FromResult(new Page<SearchHit>(
            [
                Hit(1, "Alex Morgan", "Google Messages", "single", "Alex Morgan", "The garden photos are ready for tomorrow."),
                Hit(2, "Weekend plans", "Messenger", "group", "Sam Rivera", "Meet at the community garden at noon? " +
                    string.Join(" ", Enumerable.Repeat("A longer message wraps onto a second and third line before it trims.", 4))),
                Hit(3, "Jordan Lee", "Google Voice", "single", "Jordan Lee", "Garden center closes at six."),
            ], false, null, null));
        }
    }

    private static void Invoke(AutomationPeer peer) => ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    private static IEnumerable<DependencyObject> Descendants(DependencyObject item)
    {
        yield return item;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
            foreach (var descendant in Descendants(VisualTreeHelper.GetChild(item, i))) yield return descendant;
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task SaveAsync(FrameworkElement sample, string name)
    {
        var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(sample);
        var pixels = await bitmap.GetPixelsAsync(); using var reader = DataReader.FromBuffer(pixels);
        var bytes = new byte[pixels.Length]; reader.ReadBytes(bytes);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, bytes);
        await encoder.FlushAsync(); output.Seek(0);
        using var result = new DataReader(output.GetInputStreamAt(0)); await result.LoadAsync((uint)output.Size);
        var png = new byte[output.Size]; result.ReadBytes(png);
        System.IO.File.WriteAllBytes(System.IO.Path.Combine(AppContext.BaseDirectory, name), png);
    }
}
