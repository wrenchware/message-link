using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Presentation.ViewModels;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

// The floating date pill over a generated three-day history, in both themes and at a compact width: it names the day being
// read after the reader's own scroll, never moves or resizes a row, keeps off a day divider near the top, never appears for
// a scroll the app makes, and fades once scrolling stops.
internal sealed partial class HistoryLayoutProbe
{
    private async Task CheckDatePillAsync(Grid root, System.Text.StringBuilder report)
    {
        foreach (var (theme, width) in new[] { (ElementTheme.Light, 620.0), (ElementTheme.Dark, 620.0), (ElementTheme.Light, 440.0), (ElementTheme.Dark, 440.0) })
        {
            var name = $"{(theme == ElementTheme.Dark ? "dark" : "light")} {width:0} px";
            ProbeStep("date pill " + name);
            var backend = new PolishBackend();
            var id = $"synthetic:date-pill-{(int)theme}-{width:0}";
            // Thirty rows on each of the last three days, oldest first.
            var chat = backend.Add(id, "Messenger", PolishRows(id, 90, at: i => new DateTimeOffset(DateTime.Today.AddDays(i / 30 - 2).AddHours(9).AddMinutes(i % 30 * 10))));
            using var rig = CreatePolishRig(root, backend, width, theme);
            try
            {
                await rig.OpenAsync(chat);
                var pill = rig.View.ProbeDatePill;
                Check(!rig.View.ProbeDatePillShown && rig.View.ProbeDatePillShows == 0, "Opening and settling at the end showed the date pill.");
                Check(Math.Abs(pill.Margin.Right - (width < 520 ? 4 : 12)) < .1 && pill.Margin.Top == 8, $"The pill's margin is {pill.Margin} at {width:0} px.");

                // The app's own scroll to a few rows below today's divider: not the reader's, so no pill.
                var yesterday = rig.Row("row-45");
                var today = rig.Row("row-60");
                Check(today.ShowDivider && yesterday.DateLabel != today.DateLabel, "The generated history has no day boundary at row 60.");
                rig.View.ProbeStopFollowing();
                // Three rows, so today's divider stays inside the half screen the panel keeps realized above the view
                // (CacheLength 1.0).
                rig.List.ScrollIntoView(rig.Row("row-63"), ScrollIntoViewAlignment.Leading);
                await Task.Delay(300); rig.View.UpdateLayout();
                Check(!rig.View.ProbeDatePillShown, "A scroll the app made showed the date pill.");
                await Task.Delay(1100);

                // The reader wheels up past today's divider (above the view now) into yesterday: the divider ends 250 px down,
                // clear of the band where the pill keeps away from it, with yesterday's rows above it at the top.
                var boundary = Container(rig, today);
                Check(Top(rig, boundary) < 0, "Today's first row was not above the view before scrolling back.");
                rig.View.ProbeUserScrollTo(Math.Max(0, rig.Viewer.VerticalOffset + Top(rig, boundary) - 250));
                await Task.Delay(120); rig.View.UpdateLayout();
                var count = rig.History.Messages.Count;
                var shapes = RowShapes(rig.List);
                var offset = rig.Viewer.VerticalOffset;
                var first = FirstDrawn(rig);
                Check(rig.View.ProbeDatePillShown, "Scrolling back past a day did not show the date pill.");
                Check(rig.View.ProbeDatePillText == first.DateLabel && first.DateLabel == yesterday.DateLabel,
                    "The date pill did not name the day of the first row in view.");
                var scrolled = Stopwatch.StartNew();
                await Task.Delay(220); rig.View.UpdateLayout();
                var centre = pill.TransformToVisual(rig.View).TransformPoint(default).X + pill.ActualWidth / 2;
                var listCentre = rig.List.TransformToVisual(rig.View).TransformPoint(default).X + rig.List.ActualWidth / 2;
                Check(Math.Abs(centre - listCentre) < 1, $"The pill's centre is {centre - listCentre:0.0} px off the history's.");
                Check(Math.Abs(pill.ActualHeight - 28) < .5, $"The pill is {pill.ActualHeight:0} px tall.");
                await RenderPillAsync(rig.View, $"date-pill-{(theme == ElementTheme.Dark ? "dark" : "light")}-{width:0}.png");
                var sameShapes = SameShapes(shapes, RowShapes(rig.List));
                Check(sameShapes && rig.History.Messages.Count == count,
                    $"Showing the date pill moved, resized, added or removed a row (shapes={sameShapes} rows={count}->{rig.History.Messages.Count} offset={offset:0.#}->{rig.Viewer.VerticalOffset:0.#}).");

                // It fades once scrolling stops, and taking it away moves nothing either.
                while (rig.View.ProbeDatePillShown && scrolled.ElapsedMilliseconds < 2000) await Task.Delay(20);
                Check(!rig.View.ProbeDatePillShown && scrolled.ElapsedMilliseconds <= 1400, $"The date pill was still shown {scrolled.ElapsedMilliseconds} ms after scrolling stopped.");
                await Task.Delay(200); rig.View.UpdateLayout();
                Check(SameShapes(shapes, RowShapes(rig.List)), "Hiding the date pill moved or resized a row.");

                // Today's divider scrolled up under where the pill sits: the pill keeps out of its way.
                boundary = Container(rig, today);
                rig.View.ProbeUserScrollTo(rig.Viewer.VerticalOffset + Top(rig, boundary) - 10);
                await Task.Delay(120); rig.View.UpdateLayout();
                var dividerTop = Top(rig, Container(rig, today));
                Check(dividerTop >= -30 && dividerTop <= 44 && !rig.View.ProbeDatePillShown, $"The date pill covered a day divider {dividerTop:0} px from the top.");
                rig.View.ProbeUserScrollTo(rig.Viewer.VerticalOffset - 160);
                await Task.Delay(120); rig.View.UpdateLayout();
                Check(rig.View.ProbeDatePillShown && rig.View.ProbeDatePillText == FirstDrawn(rig).DateLabel, "The date pill did not come back once the divider moved away.");

                // Jump to latest straight after the reader's own scroll: back at the end, no pill.
                rig.View.ProbeJumpToLatest();
                await Task.Delay(300); rig.View.UpdateLayout();
                Check(!rig.View.ProbeDatePillShown && rig.Viewer.ScrollableHeight - rig.Viewer.VerticalOffset < 1, "Jump to latest left the date pill shown.");
                await Task.Delay(1100);
                rig.View.ProbeJumpToLatest();
                await Task.Delay(300);
                Check(!rig.View.ProbeDatePillShown, "Jump to latest showed the date pill.");
                CheckUnexplained(rig, report, "the date pill in " + name);
                report.AppendLine($"PASS the date pill names the day scrolled back to, keeps off a divider, fades within 1.4 s, never appears for the app's own scrolls and moves no row ({name})");
            }
            finally { rig.Close(root); }
        }

        static FrameworkElement Container(PolishRig rig, MessageItemViewModel row) =>
            rig.List.ContainerFromItem(row) as FrameworkElement ?? throw new InvalidOperationException("A generated row near the day boundary was not realized.");
        static double Top(PolishRig rig, FrameworkElement container) => container.TransformToVisual(rig.Viewer).TransformPoint(default).Y;
        static MessageItemViewModel FirstDrawn(PolishRig rig)
        {
            var panel = (ItemsStackPanel)rig.List.ItemsPanelRoot;
            return rig.History.Messages.Skip(panel.FirstVisibleIndex).First(row => !row.IsPhotoGroupMember);
        }
    }

    // The top of the conversation with the pill on it, to look at: both themes, full and compact width.
    private static async Task RenderPillAsync(FrameworkElement view, string file)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(view, (int)view.ActualWidth, (int)Math.Min(view.ActualHeight, 240));
        var pixels = await bitmap.GetPixelsAsync();
        using var reader = DataReader.FromBuffer(pixels);
        var bytes = new byte[pixels.Length]; reader.ReadBytes(bytes);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, bytes);
        await encoder.FlushAsync(); output.Seek(0);
        using var result = new DataReader(output.GetInputStreamAt(0));
        await result.LoadAsync((uint)output.Size);
        var png = new byte[output.Size]; result.ReadBytes(png);
        System.IO.File.WriteAllBytes(System.IO.Path.Combine(AppContext.BaseDirectory, file), png);
    }
}
