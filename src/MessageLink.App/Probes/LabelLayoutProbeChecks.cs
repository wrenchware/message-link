using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Views;
using MessageLink.Presentation.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

// The preview line of a conversation row laid out as MainWindow.xaml lays it out: the preview, then the label pills at
// its right end, in the real ChatPreviewRow with the real pills. Pinned alone, beside a coloured label, two coloured
// labels, "+N", and two labels too long for the row; on the list's own surface and on a selected card, and at a width
// where the preview has to give way — there Pinned must still be whole. Synthetic text, no account.
internal static class LabelLayoutProbeChecks
{
    private sealed record Line(Border Row, ChatPreviewRow PreviewRow, ChatRowPreviewLine Preview, LabelPill[] Pills);

    private const string LongPreview = "Can you send the photos from Saturday when you get a chance?";
    private static readonly Label Work = new("work", "Work", "blue"), Family = new("family", "Family", "green"), Travel = new("travel", "Travel", "orange"),
        LongOne = new("long-one", "Quarterly planning with the team", "purple"), LongTwo = new("long-two", "Neighbourhood book club friends", "pink");

    internal static async Task RunAsync(Grid root, System.Text.StringBuilder report)
    {
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        foreach (var width in new[] { 200d, 340d })
        {
            var dark = theme == ElementTheme.Dark;
            var surface = new StackPanel { Width = width, Padding = new Thickness(6, 8, 11, 8), Spacing = 4, RequestedTheme = theme,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(255, 0x20, 0x20, 0x20) : Windows.UI.Color.FromArgb(255, 0xF5, 0xF5, 0xF5)) };
            // The selected card's fill (MainWindow.xaml, ChatRowSelectedBrush).
            var selected = new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(0x13, 255, 255, 255) : Windows.UI.Color.FromArgb(255, 255, 255, 255));
            var plain = Add(surface, LongPreview, false, [], null);
            var pinned = Add(surface, LongPreview, true, [], null);
            var short_ = Add(surface, "Lake trail next?", true, [], selected);
            var coloured = Add(surface, LongPreview, true, [Work], null);
            var two = Add(surface, "Sounds good", false, [Family, Travel], selected);
            var overflow = Add(surface, LongPreview, true, [Work, Family, Travel], null);
            var crowded = Add(surface, LongPreview, false, [LongOne, LongTwo], selected);
            root.Children.Clear(); root.Children.Add(surface);
            await Task.Delay(150); root.UpdateLayout();

            foreach (var line in new[] { pinned, short_, coloured, two, overflow, crowded })
            {
                // A label too narrow to read is given no width and shows nothing (LabelPills.MinPill).
                var shown = line.Pills.Where(pill => pill.Visibility == Visibility.Visible && Given(pill) > 0).ToArray();
                var preview = Bounds(line.Preview, line.Row);
                Check(shown.Length <= LabelPills.MaxPills, "A row showed more than two pills.");
                // Wide, nothing is left out; narrow, Pinned never is.
                if (width > 300) Check(shown.Length == line.Pills.Count(pill => pill.Visibility == Visibility.Visible), "A label was left out of a wide row.");
                if (LabelPills.KeepsWidth(line.Pills[0].Chip))
                    Check(shown.Contains(line.Pills[0]) && !Text(line.Pills[0]).IsTextTrimmed, "Pinned was cut short or left out.");
                Check(Math.Abs(line.PreviewRow.ActualHeight - plain.PreviewRow.ActualHeight) < .5, "A label made the preview line taller.");
                if (shown.Length > 0)
                {
                    Check(Bounds(shown[0], line.Row).Left >= preview.Right - .5, "A label overlaps the preview.");
                    Check(Math.Abs(Bounds(shown[^1], line.Row).Right - (line.Row.ActualWidth - line.Row.Padding.Right)) < .5, "The labels do not end at the row's right edge.");
                }
                for (var i = 1; i < shown.Length; i++)
                    Check(Math.Abs(Bounds(shown[i], line.Row).Left - Bounds(shown[i - 1], line.Row).Right - 4) < .5, "Two labels are not 4 apart.");
                // The preview gives way first, but never below a dozen characters or so (ChatPreviewRow.PreviewFloor).
                var natural = new TextBlock { FontSize = 12, Text = PreviewText(line.Preview) };
                natural.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                Check(line.Preview.ActualWidth >= Math.Min(natural.DesiredSize.Width, ChatPreviewRow.PreviewFloor) - 1,
                    $"Labels took the preview below its floor: {line.Preview.ActualWidth:0.#} of {natural.DesiredSize.Width:0.#}.");
                foreach (var pill in shown)
                {
                    var bounds = Bounds(pill, line.Row);
                    Check(Math.Abs((bounds.Top + bounds.Bottom) / 2 - (preview.Top + preview.Bottom) / 2) < 1, "A label is not centred on the preview.");
                    if (!Text(pill).IsTextTrimmed) continue;
                    // The preview gives way first: a label is cut short only once the preview is down to its floor, or when the
                    // label alone is wider than a pill ever grows; hovering it shows the whole name.
                    // A label cut short at its cap ends on a glyph, a little inside MaxWidth, so its whole width is measured instead.
                    var label = Text(pill);
                    var whole = new TextBlock { Text = label.Text, FontSize = label.FontSize, FontWeight = label.FontWeight, FontFamily = label.FontFamily,
                        CharacterSpacing = label.CharacterSpacing };
                    whole.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                    Check(line.Preview.ActualWidth <= ChatPreviewRow.PreviewFloor + 8 || whole.DesiredSize.Width > label.MaxWidth,
                        $"A label was cut short before the preview gave way: width={width} preview={line.Preview.ActualWidth:0.#} label={Text(pill).Text} {Text(pill).ActualWidth:0.#}/{Text(pill).MaxWidth:0.#}.");
                    Check(pill.Chip?.ToolTip is not null || ToolTipService.GetToolTip(pill) as string == pill.Chip?.Text, "A shortened label has no tooltip naming it.");
                }
                if (width > 300 && line != crowded) Check(shown.All(pill => !Text(pill).IsTextTrimmed), "A short label was cut short on a wide row.");
            }
            // Each label wears a tint of its own colour's ink for the theme; Pinned and "+N" stay grey.
            CheckColour(coloured.Pills[1], Work.Color, dark);
            CheckColour(two.Pills[0], Family.Color, dark);
            CheckColour(two.Pills[1], Travel.Color, dark);
            Check(overflow.Pills[1].Chip?.Color is null && Text(overflow.Pills[1]).Text == "+3" &&
                ToolTipService.GetToolTip(overflow.Pills[1]) as string == "Work, Family, Travel", "The +N label does not name the rest.");
            // Two labels too long for the row ellipsize, or on a row too narrow to read them go, rather than squeeze the preview out.
            Check(crowded.Pills.Any(pill => Given(pill) == 0 || Text(pill).IsTextTrimmed), "Two long labels were not shortened.");
            // Narrow: the long preview ellipsizes before anything else.
            if (width < 300) Check(PreviewTrimmed(pinned.Preview) && PreviewTrimmed(coloured.Preview), "At a narrow width the preview did not give way first.");
            await SaveAsync(surface, $"chat-label-{theme.ToString().ToLowerInvariant()}-{width:0}.png");
            report.AppendLine($"PASS native label pills after the preview (Pinned, colours, +N, long), same line height, preview gives way first theme={theme} width={width:0}");
        }
        root.Children.Clear();
    }

    private static Line Add(StackPanel surface, string text, bool pinned, Label[] labels, Brush? fill)
    {
        var row = new ChatPreviewRow();
        var preview = new ChatRowPreviewLine { Line = new(MessageLink.Presentation.Services.RowSummary.Kind.Message, text, null) };
        row.Children.Add(preview);
        var chips = LabelPills.Layout(pinned, labels);
        var pills = new LabelPill[LabelPills.MaxPills];
        for (var i = 0; i < pills.Length; i++)
        {
            pills[i] = new LabelPill { Tint = true, Margin = new Thickness(i == 0 ? 8 : 4, 0, 0, 0), Visibility = Visibility.Collapsed, Chip = i < chips.Length ? chips[i] : null };
            row.Children.Add(pills[i]);
        }
        var card = new Border { Padding = new Thickness(6, 10, 10, 10), CornerRadius = new CornerRadius(8), Background = fill ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent), Child = row };
        surface.Children.Add(card);
        return new(card, row, preview, pills);
    }

    private static void CheckColour(LabelPill pill, string key, bool dark)
    {
        var colour = LabelColors.Get(key);
        var (ink, alpha) = dark ? (colour.DarkInk, (byte)0x24) : (colour.LightInk, (byte)0x1A);
        var surface = (Border)pill.FindName("Surface");
        Check(surface.Background is SolidColorBrush { Color: var shownFill } && shownFill.A == alpha && shownFill.R == ink.R && shownFill.G == ink.G && shownFill.B == ink.B,
            "A label is not tinted with its colour.");
        Check(Text(pill).Foreground is SolidColorBrush { Color: var shownInk } && shownInk.R == ink.R && shownInk.G == ink.G && shownInk.B == ink.B,
            "A label's text is not in its colour's ink.");
    }

    private static TextBlock Text(LabelPill pill) => (TextBlock)pill.FindName("Label");
    private static string PreviewText(ChatRowPreviewLine line) => ((TextBlock)line.FindName("PreviewText")).Text;
    private static bool PreviewTrimmed(ChatRowPreviewLine line) => ((TextBlock)line.FindName("PreviewText")).IsTextTrimmed;
    // The width ChatPreviewRow arranged a pill in: none for one it left out.
    private static double Given(LabelPill pill) => Microsoft.UI.Xaml.Controls.Primitives.LayoutInformation.GetLayoutSlot(pill).Width;
    private static Windows.Foundation.Rect Bounds(FrameworkElement element, FrameworkElement relativeTo) =>
        element.TransformToVisual(relativeTo).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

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
