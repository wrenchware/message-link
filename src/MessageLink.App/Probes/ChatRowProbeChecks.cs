using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Views;
using MessageLink.Presentation.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

// A conversation row's second line laid out as MainWindow.xaml lays out the row: avatar box, name line, then the real
// ChatRowPreviewLine — with the last message, with "Draft:" and unsent text, with someone typing, unread, and a draft with
// someone typing. Beside them, a reference row: a lone preview TextBlock. Every variant must be
// exactly as tall as that row, with its visible text on the same baseline, and a row with no draft must put the preview
// exactly where the lone TextBlock is. Light and dark, at 200 and 340 px. Synthetic text, no account.
internal static class ChatRowProbeChecks
{
    private sealed record Row(Grid Root, StackPanel Lines, FrameworkElement Second, TextBlock Visible);

    private const string Message = "See you at the station at six, I'll bring the tickets";
    private const string Draft = "Running ten minutes late, save me a seat";

    internal static async Task RunAsync(Grid root, System.Text.StringBuilder report)
    {
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        foreach (var width in new[] { 200d, 340d })
        {
            var dark = theme == ElementTheme.Dark;
            var surface = new StackPanel { Width = width, RequestedTheme = theme, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(255, 0x29, 0x29, 0x29) : Windows.UI.Color.FromArgb(255, 0xF5, 0xF5, 0xF5)) };
            var before = Old(surface, Message, unread: false);
            var plain = Add(surface, Message, null, "", unread: false);
            var drafted = Add(surface, Message, Draft, "", unread: false);
            var typing = Add(surface, Message, null, "typing…", unread: false);
            var unread = Add(surface, Message, null, "", unread: true);
            var both = Add(surface, Message, Draft, "Sam is typing…", unread: true);
            var unreadBefore = Old(surface, Message, unread: true);
            root.Children.Clear(); root.Children.Add(surface);
            await Task.Delay(150); root.UpdateLayout();

            foreach (var row in new[] { plain, drafted, typing, unread, both })
            {
                Check(Math.Abs(row.Root.ActualHeight - before.Root.ActualHeight) < .5, "A preview line changed the row's height.");
                Check(Math.Abs(row.Second.ActualHeight - before.Second.ActualHeight) < .5, "The second line is not one 12 px line.");
                Check(Math.Abs(Baseline(row) - Baseline(before)) < .5, "The second line's text moved off the preview's baseline.");
                Check(row.Visible.IsTextTrimmed || row.Visible.ActualWidth <= row.Second.ActualWidth + .5, "The second line ran past the row.");
            }
            Check(Math.Abs(Baseline(unread) - Baseline(unreadBefore)) < .5 && Math.Abs(unread.Root.ActualHeight - unreadBefore.Root.ActualHeight) < .5,
                "SemiBold (unread) moved the preview.");
            // No draft: the preview is exactly where the lone TextBlock is, at no offset in its cell.
            foreach (var (row, old) in new[] { (plain, before), (unread, unreadBefore) })
            {
                var shown = Bounds(row.Visible, row.Root);
                Check(Math.Abs(shown.Left - Bounds(old.Visible, old.Root).Left) < .5 && Math.Abs(Bounds(row.Visible, row.Second).Left) < .5,
                    "A row with no draft moved its preview.");
            }
            // A draft: "Draft:" then 4 px, then the text, on one line.
            var label = (TextBlock)((ChatRowPreviewLine)drafted.Second).FindName("DraftLabel");
            Check(label.Visibility == Visibility.Visible && label.Text == "Draft:" && drafted.Visible.Text == Draft, "The draft line does not read Draft: and the text.");
            Check(Math.Abs(Bounds(drafted.Visible, drafted.Second).Left - label.ActualWidth - 4) < .5, "The draft text is not 4 px after its label.");
            // Typing covers the whole line, from the left edge, and the preview beneath it is not drawn.
            foreach (var row in new[] { typing, both })
            {
                var line = (ChatRowPreviewLine)row.Second;
                Check(Math.Abs(Bounds(row.Visible, row.Second).Left) < .5, "Typing does not start at the line's left edge.");
                Check(((TextBlock)line.FindName("PreviewText")).Opacity == 0 && ((TextBlock)line.FindName("DraftLabel")).Opacity == 0, "The preview shows through typing.");
            }
            await SaveAsync(surface, $"chat-row-{theme.ToString().ToLowerInvariant()}-{width:0}.png");
            report.AppendLine($"PASS native row second line (preview, Draft:, typing, unread) same height and baseline as before, preview unmoved theme={theme} width={width:0}");
        }
        root.Children.Clear();
        await ChangingAsync(root, report);
    }

    // The same row's line becoming another (a new message, typing, a draft) cross-fades: its old words stay a moment in
    // LeavingLine over the new and are gone once the fade ends. A recycled container now drawing another conversation, and
    // a draft's keystrokes, change it at once with nothing left over.
    private static async Task ChangingAsync(Grid root, System.Text.StringBuilder report)
    {
        var surface = new StackPanel { Width = 340, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var row = new object();
        var line = new ChatRowPreviewLine { DataContext = row, Line = Said(Message) };
        surface.Children.Add(line);
        root.Children.Clear(); root.Children.Add(surface);
        await Task.Delay(150); root.UpdateLayout();
        var leaving = (TextBlock)line.FindName("LeavingLine");
        var animated = Views.Motion.Enabled;
        line.Line = Said("Running late");
        Check(!animated || leaving.Visibility == Visibility.Visible && leaving.Text == Message, "A new message did not leave the old words fading over it.");
        await Task.Delay(400);
        Check(leaving.Visibility == Visibility.Collapsed, "The old words stayed after the fade.");
        line.Covered = line.Line;
        line.Line = new(RowSummary.Kind.Typing, "typing…", null);
        Check(!animated || leaving.Visibility == Visibility.Visible && leaving.Text == "Running late", "Typing did not fade in over the message.");
        line.Line = line.Covered;
        await Task.Delay(400);
        line.Line = new(RowSummary.Kind.Draft, "Draft words", null);
        await Task.Delay(400);
        line.Line = new(RowSummary.Kind.Draft, "Draft words, longer", null);
        Check(leaving.Visibility == Visibility.Collapsed, "A draft's keystroke faded the line.");
        line.Line = Said("Running late");
        await Task.Delay(400);
        line.DataContext = new object();
        line.Line = Said("Another conversation");
        Check(leaving.Visibility == Visibility.Collapsed, "A recycled row faded in another conversation's words.");
        root.Children.Clear();
        report.AppendLine($"PASS a row's line cross-fades only when the same row's line changes (animations {(animated ? "on" : "off")})");
    }

    private static RowSummary.Line Said(string words) => new(RowSummary.Kind.Message, words, null);

    // The row template's frame around the second line (MainWindow.xaml): padding, avatar column, name line, spacing.
    private static (Grid Root, StackPanel Lines) Frame(StackPanel surface)
    {
        var grid = new Grid { Padding = new Thickness(12, 8, 12, 8), ColumnSpacing = 12, Margin = new Thickness(0, 1, 0, 1) };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(42) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new Border { Width = 42, Height = 42, CornerRadius = new CornerRadius(21), VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x5B, 0x7F, 0xD6)) });
        var lines = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(lines, 1);
        var name = new ChatNameLine { Spacing = 6 };
        name.Children.Add(new TextBlock { Text = "Alex Morgan", TextTrimming = TextTrimming.CharacterEllipsis });
        name.Children.Add(Secondary<TextBlock>("<TextBlock FontSize=\"11\" Text=\"Yesterday\" Foreground=\"{ThemeResource TextFillColorSecondaryBrush}\"/>"));
        lines.Children.Add(name);
        grid.Children.Add(lines);
        surface.Children.Add(grid);
        return (grid, lines);
    }

    private static Row Add(StackPanel surface, string preview, string? draft, string typing, bool unread)
    {
        var (grid, lines) = Frame(surface);
        RowSummary.Line covered = draft is null ? Said(preview) : new(RowSummary.Kind.Draft, draft, null);
        var line = new ChatRowPreviewLine { Line = typing.Length > 0 ? new(RowSummary.Kind.Typing, typing, null) : covered, Covered = covered, IsUnread = unread };
        lines.Children.Add(line);
        var visible = (TextBlock)line.FindName(typing.Length > 0 ? "TypingLine" : "PreviewText");
        return new(grid, lines, line, visible);
    }

    // The reference row: one TextBlock with the preview's properties, weight from unread.
    private static Row Old(StackPanel surface, string preview, bool unread)
    {
        var (grid, lines) = Frame(surface);
        var text = Secondary<TextBlock>("<TextBlock TextTrimming=\"CharacterEllipsis\" MaxLines=\"1\" FontSize=\"12\" Foreground=\"{ThemeResource TextFillColorSecondaryBrush}\"/>");
        text.Text = preview;
        text.FontWeight = unread ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        lines.Children.Add(text);
        return new(grid, lines, text, text);
    }

    private static double Baseline(Row row) => Bounds(row.Visible, row.Root).Top + row.Visible.BaselineOffset;

    private static T Secondary<T>(string element) =>
        (T)Microsoft.UI.Xaml.Markup.XamlReader.Load(element.Insert(element.IndexOf(' '), " xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\""));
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
