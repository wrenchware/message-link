using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.ViewModels;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

// A message under another from the same side has no header, so its time comes with the hover toolbar, on the side away
// from the bubble. It must stand as far from the buttons on an outgoing row as on an incoming one: an outgoing time with
// its margin inside Reply touches the arrow.
internal static class HoverTimeProbeChecks
{
    internal static async Task RunAsync(Grid root, System.Text.StringBuilder report)
    {
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        {
            var dark = theme == ElementTheme.Dark;
            var column = new StackPanel { Width = 560, Padding = new Thickness(0, 12, 0, 12), RequestedTheme = theme,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(255, 0x19, 0x19, 0x19) : Windows.UI.Color.FromArgb(255, 0xE5, 0xE5, 0xE5)) };
            var at = new DateTimeOffset(2026, 9, 21, 9, 28, 0, TimeSpan.Zero);
            var continuing = new List<MessageBubble>();
            foreach (var outgoing in new[] { false, true })
            {
                var chatId = "synthetic:hover-time:" + (outgoing ? "out" : "in");
                ChatMessage? previous = null;
                // Four minutes apart: close enough that the second continues the first.
                foreach (var minutes in new[] { 0, 4 })
                {
                    var message = new ChatMessage($"hover-time-{(outgoing ? "out" : "in")}-{minutes}", chatId, outgoing ? "self" : "person", outgoing ? null : "Alex",
                        at.AddMinutes(minutes), minutes.ToString("00"),
                        (outgoing ? "Sent a moment later" : "Another line from Alex") + ", long enough to fill the row so the time has to fit beside it",
                        "text", outgoing, false, false, null, null, [], [],
                        new(null, null, null, null, new Dictionary<string, bool?>()), "RCS");
                    var chat = new ChatSummary(chatId, "synthetic", "Alex Morgan", "Google Messages", "single", at, 0, false, false, false, false, null,
                        message, [], null, null, ChatCapabilities.Unknown, [], 1);
                    var row = new MessageItemViewModel(message, previous, chat, new Dictionary<string, ChatMessage>(), showService: false);
                    var bubble = new MessageBubble { DataContext = row };
                    column.Children.Add(bubble);
                    if (previous is not null)
                    {
                        Check(!row.ShowHeader, "The fixture's second message did not continue its group.");
                        continuing.Add(bubble);
                    }
                    previous = message;
                }
            }
            root.Children.Clear(); root.Children.Add(column);
            await Task.Delay(120); root.UpdateLayout();
            foreach (var bubble in continuing) bubble.ProbeShowToolbar(true);
            root.UpdateLayout(); await Task.Delay(60); root.UpdateLayout();
            var (inShown, inGap, inOff) = continuing[0].ProbeHoverStamp();
            var (outShown, outGap, outOff) = continuing[1].ProbeHoverStamp();
            var inFits = continuing[0].ProbeHoverTimeFits();
            var outFits = continuing[1].ProbeHoverTimeFits();
            await SaveAsync(column, $"hover-time-{theme.ToString().ToLowerInvariant()}.png");
            // A very narrow conversation gives the time's room back to the message.
            column.Width = 360; root.UpdateLayout(); await Task.Delay(60); root.UpdateLayout();
            var narrow = continuing.Select(bubble => bubble.ProbeHoverTimeFits()).ToArray();
            column.Width = 560; root.UpdateLayout();
            foreach (var bubble in continuing) bubble.ProbeShowToolbar(false);
            Check(inShown && outShown, "A message continuing its group did not show its time with the toolbar.");
            Check(inFits is (true, true) && outFits is (true, true),
                $"Beside a long message the hover time runs past the row's edge: incoming {inFits}, outgoing {outFits}.");
            Check(narrow.All(fit => !fit.Held), "A very narrow conversation still holds room for the hover time.");
            Check(inGap >= 4 && outGap >= 4 && Math.Abs(inGap - outGap) < .5,
                $"The hover time does not stand clear of the buttons the same on both sides: incoming {inGap:0.#} px, outgoing {outGap:0.#} px.");
            Check(Math.Abs(inOff) <= 1 && Math.Abs(outOff) <= 1, $"The hover time is not centred on the buttons: incoming {inOff:0.#} px, outgoing {outOff:0.#} px.");
            report.AppendLine($"PASS hover time stands {inGap:0.#} px clear of an incoming row's buttons and {outGap:0.#} px of an outgoing row's, centred on them theme={theme}");
        }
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
