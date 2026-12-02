using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using MessageLink.App.Views;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

// The launch's still-loading dot (Views.StartupDot) in the conversation list's header, laid out as MainWindow.xaml lays the
// header out: the filters in the Auto column, the dot in the star column, the two 32 px buttons in the last Auto column,
// wrapped onto a second row as MainWindow.FilterHeader_SizeChanged wraps them. Showing it and hiding it, still and
// animated, must not move the filters, the buttons or the header's height by any amount; the dot must be 6 px, at the
// header's right end of the gap, 12 px from the first button and level with it, and never over the filters. Its tooltip
// and name say what is pending. Light and dark, a wide list, a narrow one, one with no gap at all, and a wrapped one.
// Synthetic, no account.
internal static class StartupDotProbeChecks
{
    private sealed record Header(Border Surface, Grid Pills, Border Filters, StackPanel Actions, Button First, StartupDot Dot);

    // Widths of the conversation list: wide, narrow with a small gap, no gap at all (the filters and the buttons fill it
    // exactly), and narrower still, which wraps the buttons onto their own row.
    private static readonly (double Width, string Case)[] Widths = [(340, "wide"), (260, "narrow"), (236, "no_gap"), (200, "wrapped")];

    internal static async Task RunAsync(Grid root, System.Text.StringBuilder report)
    {
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        foreach (var (width, label) in Widths)
        {
            var header = Build(width, theme);
            root.Children.Clear(); root.Children.Add(header.Surface);
            await Task.Delay(120); root.UpdateLayout();
            var wrap = Wrap(header);
            await Task.Delay(60); root.UpdateLayout();
            Check(wrap == (label == "wrapped"), $"The {label} header did not lay out as expected (wrap={wrap}).");
            var before = Positions(header);

            // Still, as with Windows' animation effects off.
            header.Dot.SetPending(["Connecting · Instagram", "Catching up · Google Messages"]);
            header.Dot.Show(animate: false);
            await Task.Delay(60); root.UpdateLayout();
            Unmoved(header, before, $"showing it still ({label})");
            Check(header.Dot.IsShowing && header.Dot.Visibility == Visibility.Visible, "The dot did not show.");
            Check(ElementCompositionPreview.GetElementVisual(header.Dot.Mark).Opacity is var resting && Math.Abs(resting - .6f) < .001,
                "A still dot does not rest at 0.6.");
            Check(header.Dot.PendingText == "Connecting · Instagram\nCatching up · Google Messages" && ToolTipService.GetToolTip(header.Dot) is not null &&
                AutomationProperties.GetName(header.Dot) == "Still loading: Connecting · Instagram; Catching up · Google Messages",
                "The dot's tooltip or name does not say what is pending.");
            var mark = (Ellipse)header.Dot.Mark;
            Check(mark.ActualWidth == 6 && mark.ActualHeight == 6 && mark.Fill is SolidColorBrush { Color.A: 255 }, "The dot is not a 6 px accent circle.");
            if (label == "no_gap")
                Check(LayoutInformation.GetLayoutSlot(header.Dot).Width < .5, "With no gap the dot was given room it could only take from the filters or the buttons.");
            else
            {
                var dot = Bounds(mark, header.Surface);
                var button = Bounds(header.First, header.Surface);
                var filters = Bounds(header.Filters, header.Surface);
                Check(Math.Abs(button.Left - dot.Right - 12) < .5, FormattableString.Invariant($"The dot is {button.Left - dot.Right:0.#} px from the buttons, not 12 ({label})."));
                Check(Math.Abs((dot.Top + dot.Bottom) / 2 - (button.Top + button.Bottom) / 2) < .5, $"The dot is not level with the buttons ({label}).");
                Check(wrap || dot.Left >= filters.Right, $"The dot overlaps the filters ({label}).");
            }
            await SaveAsync(header.Surface, $"startup-dot-{theme.ToString().ToLowerInvariant()}-{label}.png");
            var hidden = 0;
            header.Dot.Hide(animate: false, () => hidden++);
            await Task.Delay(60); root.UpdateLayout();
            Check(hidden == 1 && header.Dot.Visibility == Visibility.Collapsed && !header.Dot.IsShowing, "A still dot did not hide at once.");
            Unmoved(header, before, $"hiding it still ({label})");

            // Animated: fades in, breathes, fades out, collapses once; nothing moves at any point.
            header.Dot.Show(animate: true);
            await Task.Delay(400); root.UpdateLayout();
            Check(header.Dot.IsShowing, "An animated dot did not show.");
            Unmoved(header, before, $"while it breathes ({label})");
            header.Dot.Hide(animate: true, () => hidden++);
            header.Dot.Hide(animate: true, () => hidden += 10);
            await Task.Delay(150); root.UpdateLayout();
            Check(header.Dot.Visibility == Visibility.Visible && hidden == 1, "An animated dot vanished before its fade.");
            for (var waited = 0; waited < 40 && hidden == 1; waited++) await Task.Delay(50);
            root.UpdateLayout();
            Check(hidden == 2 && header.Dot.Visibility == Visibility.Collapsed, "An animated dot did not collapse once after its fade.");
            Unmoved(header, before, $"after its fade ({label})");
            report.AppendLine($"PASS native startup dot moves nothing shown or hidden, still or animated, sits 12 px from the buttons and level with them theme={theme} case={label}");
        }
        root.Children.Clear();
    }

    // MainWindow.xaml's header: ExpandedChatHeader's margin, ScopePills' spacing and margin, the filter group, the buttons.
    private static Header Build(double width, ElementTheme theme)
    {
        var dark = theme == ElementTheme.Dark;
        var surface = new Border { Width = width, Padding = new Thickness(12, 20, 0, 12), RequestedTheme = theme,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(255, 0x20, 0x20, 0x20) : Windows.UI.Color.FromArgb(255, 0xF5, 0xF5, 0xF5)) };
        var pills = new Grid { ColumnSpacing = 4, RowSpacing = 0, Margin = new Thickness(-6, 0, 0, 0) };
        pills.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        pills.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        pills.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        pills.RowDefinitions.Add(new() { Height = GridLength.Auto });
        pills.RowDefinitions.Add(new() { Height = GridLength.Auto });
        // The filter group at its natural width for "Messages" and "Services (All)".
        var filters = new Border { Width = 150, Height = 28, CornerRadius = new CornerRadius(14), VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(255, 0x33, 0x33, 0x33) : Windows.UI.Color.FromArgb(255, 0xE5, 0xE5, 0xE5)) };
        pills.Children.Add(filters);
        var dot = new StartupDot();
        Grid.SetColumn(dot, 1);
        pills.Children.Add(dot);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(6, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var first = new Button { Width = 32, Height = 32, Padding = new Thickness(6), Content = new FontIcon { Glyph = ((char)0xE712).ToString(), FontSize = 16 } };
        actions.Children.Add(first);
        actions.Children.Add(new Button { Width = 32, Height = 32, Padding = new Thickness(6), Content = new FontIcon { Glyph = ((char)0xE932).ToString(), FontSize = 16 } });
        Grid.SetColumn(actions, 2);
        pills.Children.Add(actions);
        surface.Child = pills;
        return new(surface, pills, filters, actions, first, dot);
    }

    // MainWindow.FilterHeader_SizeChanged's wrap, for a filter group that fits.
    private static bool Wrap(Header header)
    {
        var available = Math.Max(1, header.Surface.ActualWidth - header.Surface.Padding.Left - header.Pills.Margin.Left);
        var required = header.Filters.ActualWidth + header.Actions.DesiredSize.Width + header.Pills.ColumnSpacing * (header.Pills.ColumnDefinitions.Count - 1);
        var wrap = required > available;
        header.Pills.RowSpacing = wrap ? 4 : 0;
        Grid.SetRow(header.Actions, wrap ? 1 : 0); Grid.SetColumn(header.Actions, wrap ? 0 : 2);
        Grid.SetColumnSpan(header.Actions, wrap ? 3 : 1);
        StartupDot.Place(header.Dot, wrap, header.Actions.DesiredSize.Width, header.Pills.ColumnSpacing);
        return wrap;
    }

    private static (Windows.Foundation.Rect Filters, Windows.Foundation.Rect Actions, double Height) Positions(Header header) =>
        (Bounds(header.Filters, header.Surface), Bounds(header.Actions, header.Surface), header.Pills.ActualHeight);

    private static void Unmoved(Header header, (Windows.Foundation.Rect Filters, Windows.Foundation.Rect Actions, double Height) before, string when)
    {
        var now = Positions(header);
        Check(Same(now.Filters, before.Filters) && Same(now.Actions, before.Actions) && Math.Abs(now.Height - before.Height) < .01,
            $"The header moved {when}.");
    }

    private static bool Same(Windows.Foundation.Rect a, Windows.Foundation.Rect b) =>
        Math.Abs(a.X - b.X) < .01 && Math.Abs(a.Y - b.Y) < .01 && Math.Abs(a.Width - b.Width) < .01 && Math.Abs(a.Height - b.Height) < .01;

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
