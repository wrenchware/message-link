using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

// Every bubble colour as a conversation draws it: one real bubble per family on the history surface, an incoming grey
// one, a link inside a coloured bubble, linked-conversation rows, and a link card whose header is the bubble. What each
// bubble drew is read back and compared with the palette, so the picture and the assertion describe the same thing.
// Choices come from the preferences in the probe's data root; nothing here saves one.
internal static class BubbleColourProbeChecks
{
    private const string Link = "https://example.com/garden/plan";
    // Each outgoing row names the family its service and route should give it, written out here rather than asked of the
    // palette, so a row whose network or route reached the resolver wrongly fails instead of agreeing with itself. A
    // linked row takes the neutral family instead when service colours are off in linked conversations.
    private static readonly (string Network, string? Transport, string Text, BubbleFamily? Family, bool Linked, bool Card)[] Rows =
    [
        ("Google Messages", null, "Incoming stays grey, with a link " + Link, null, false, false),
        ("Google Messages", "RCS", "Google Messages · RCS", BubbleFamily.GoogleRcs, false, false),
        ("Google Messages", "SMS", "Google Messages · SMS and MMS", BubbleFamily.GoogleSms, false, false),
        ("Google Messages", null, "Google Messages · route unknown", BubbleFamily.GoogleUnknown, false, false),
        ("Messenger", null, "Messenger, with a link " + Link, BubbleFamily.Messenger, false, false),
        ("Instagram", null, "Instagram", BubbleFamily.Instagram, false, false),
        ("Hermes", null, "Hermes", BubbleFamily.Hermes, false, false),
        ("Google Voice", "SMS", "Google Voice · Details:i.cvs.com/synthetic", BubbleFamily.GoogleVoice, false, false),
        ("Messenger", null, "Linked · Messenger", BubbleFamily.Messenger, true, false),
        ("Google Messages", "RCS", "Linked · Google Messages RCS", BubbleFamily.GoogleRcs, true, false),
        ("Instagram", null, Link, BubbleFamily.Instagram, false, true),
    ];

    internal static async Task RunAsync(Grid root, System.Text.StringBuilder report)
    {
        var highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        {
            var dark = theme == ElementTheme.Dark;
            var column = new StackPanel { Width = 560, Padding = new Thickness(0, 12, 0, 12), RequestedTheme = theme,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(255, 0x19, 0x19, 0x19) : Windows.UI.Color.FromArgb(255, 0xE5, 0xE5, 0xE5)) };
            var at = new DateTimeOffset(2026, 9, 21, 16, 0, 0, TimeSpan.Zero);
            var drawn = new List<(MessageBubble Bubble, MessageItemViewModel Row, BubbleFamily? Family)>();
            ChatMessage? previous = null;
            for (var i = 0; i < Rows.Length; i++)
            {
                var (network, transport, text, own, linked, card) = Rows[i];
                var outgoing = own is not null;
                var family = linked && outgoing && !MessageLink.App.Services.AppPreferences.MergedServiceColours ? BubbleFamily.Neutral : own;
                MessageAttachment[] attachments = card ? [new("A synthetic garden plan", "img", null, null, false, false, false, Link: Link, Description: "A link card whose header is the bubble.")] : [];
                var message = new ChatMessage("colour-" + i, "synthetic:colour:" + i, outgoing ? "self" : "person", outgoing ? null : "Alex",
                    at.AddMinutes(i * 10), i.ToString("00"), text, "text", outgoing, false, false, null, null, attachments, [],
                    new(null, null, null, null, new Dictionary<string, bool?>()), transport);
                var chat = new ChatSummary(message.ChatId, "synthetic", "Alex Morgan", network, "single", at, 0, false, false, false, false, null,
                    message, [], null, null, ChatCapabilities.Unknown, [], 1);
                var row = new MessageItemViewModel(message, previous, chat, new Dictionary<string, ChatMessage>(), showService: linked);
                var bubble = new MessageBubble { DataContext = row };
                column.Children.Add(bubble);
                drawn.Add((bubble, row, family));
                previous = message;
            }
            root.Children.Clear(); root.Children.Add(column);
            await Task.Delay(120); root.UpdateLayout();

            // Which family each row resolves to does not depend on how it is drawn, so it is checked under high contrast too.
            foreach (var (_, row, family) in drawn)
                Check(row.IsOutgoing ? family == BubblePalette.Family(row) : family is null, "A row reached the wrong bubble family for its service, route or link.");
            var families = new HashSet<BubbleFamily>();
            if (!highContrast)
                foreach (var (bubble, row, family) in drawn)
                {
                    var (fill, words, bubbleTheme, links, underlined, selection) = bubble.ProbeColours();
                    Windows.UI.Color expected;
                    if (family is { } outgoing)
                    {
                        families.Add(outgoing);
                        expected = BubblePalette.Outgoing(outgoing, dark);
                        Check(bubbleTheme == BubblePalette.ContentTheme(expected), "A coloured bubble's text did not follow its fill's ink.");
                        // The words themselves, not only the theme asked for: a dark window can draw white words on the light SMS bubble.
                        Check(words == BubblePalette.Ink(expected), $"A coloured bubble's words were not in its fill's ink: family={outgoing}.");
                        Check(selection == BubblePalette.SelectionHighlight(expected), "A coloured bubble kept the accent selection highlight.");
                    }
                    else
                    {
                        expected = BubblePalette.Incoming(dark);
                        // WinUI reports a TextBlock's own default highlight as a set value, so compare with a fresh one's.
                        Check(bubbleTheme == ElementTheme.Default && (selection is null || selection == new TextBlock().SelectionHighlightColor?.Color),
                            "An incoming bubble changed its theme text or selection.");
                    }
                    Check(BubblePalette.Paints(fill, expected, family is { } painted ? BubblePalette.Gradient(painted, dark) : null),
                        $"A bubble was not drawn in its family's colour: family={family?.ToString() ?? "incoming"} brush={fill?.GetType().Name ?? "none"}.");
                    Check(links.All(link => link == BubblePalette.Ink(expected)) && underlined, "A link inside a bubble did not take the bubble's ink, underlined.");
                    Check(!row.Body.Contains(Link) || links.Length == 1, "A link in a bubble was not drawn as a link.");
                    Check(!row.Body.Contains("i.cvs.com/synthetic") || links.Length == 1, "A bare Google Voice address was not drawn as a native link.");
                }
            // Right-click on the words shows the message's menu, with Copy link only over a link. Each row is one
            // line, so a row ending in the address has it under its last pixels, and one starting with words does not.
            foreach (var (bubble, row, _) in drawn.Where(item => item.Row.Message.Attachments.Count == 0))
            {
                var (start, end, removed) = bubble.ProbeLinkHits();
                Check(removed, "The words kept the text's own Select All menu instead of the message's.");
                if (!row.Body.EndsWith(Link, StringComparison.Ordinal)) continue;
                Check(end?.AbsoluteUri == Link && start is null, $"Right-click did not find the link at the end of the words, or found one over plain words: start={start} end={end}.");
            }
            report.AppendLine($"PASS right-click on the words: message menu instead of Select All, link found under the pointer and not over words theme={theme}");
            // Linked rows follow the saved switch; the unlinked rows alone cover every family a person can colour.
            var cover = drawn.Where(item => item.Family is not null && !item.Row.IsMergedSource).Select(item => item.Family!.Value).ToHashSet();
            Check(cover.SetEquals(BubbleColours.Families), "The probe did not draw one bubble for every family.");
            await SaveAsync(column, $"bubble-colours-{theme.ToString().ToLowerInvariant()}.png");
            report.AppendLine(highContrast
                ? $"SKIP bubble colour assertions under high contrast; image saved theme={theme}"
                : $"PASS native bubble colours for {families.Count} families, links in bubble ink and selection on the fill " +
                  $"linked-service-colours={MessageLink.App.Services.AppPreferences.MergedServiceColours} theme={theme}");

            // The Settings dialog's content as it opens: each row's preview must be the colour a conversation would use.
            var view = new BubbleColoursView();
            var dialogSurface = new Border { Width = 500, Padding = new Thickness(24), Child = view, RequestedTheme = theme,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(255, 0x2B, 0x2B, 0x2B) : Windows.UI.Color.FromArgb(255, 0xF9, 0xF9, 0xF9)) };
            root.Children.Clear(); root.Children.Add(dialogSurface);
            await Task.Delay(120); root.UpdateLayout();
            var previews = view.ProbeRows();
            // The rows are in the services' usual order, which is not the families' own.
            Check(previews[0].Family is null && previews.Skip(1).Select(item => item.Family!.Value).Order().SequenceEqual(BubbleColours.Families.Order()),
                "The dialog did not preview the incoming grey and every family once.");
            // The fill, and text in the fill's own ink, hold under high contrast too, which ignores a requested theme.
            foreach (var (family, fill, previewTheme, ink) in previews)
            {
                var expected = family is { } own ? BubblePalette.Outgoing(own, dark) : BubblePalette.Incoming(dark);
                Check(BubblePalette.Paints(fill, expected, family is { } painted ? BubblePalette.Gradient(painted, dark) : null) && ink == BubblePalette.Ink(expected),
                    "The dialog previewed a colour or text the conversation would not use.");
                Check(family is null || previewTheme == BubblePalette.ContentTheme(expected), "A dialog preview's theme did not follow its fill's ink.");
            }
            Check(view.ActualHeight > 200 && view.ActualWidth <= 452 + .5, "The bubble colour dialog did not lay out inside a dialog's width.");
            await SaveAsync(dialogSurface, $"bubble-colours-dialog-{theme.ToString().ToLowerInvariant()}.png");
            // A dialog at its narrowest, 320 wide less its padding, as in a narrow window: every colour button still shows.
            dialogSurface.Width = 320; root.UpdateLayout();
            Check(view.ActualWidth <= 272 + .5 && view.ProbeFits(), "The bubble colour dialog cut off its colour buttons at a dialog's minimum width.");
            report.AppendLine($"PASS native bubble colour dialog previews every family in its conversation colour, text in each fill's ink, fits a 272-wide dialog high-contrast={highContrast} theme={theme}");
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
