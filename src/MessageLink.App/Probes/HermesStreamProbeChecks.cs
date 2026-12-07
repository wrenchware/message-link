using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// A Hermes reply streaming into a real bubble as the server sends it: the same message changed every 300 ms with all of it so far.
// The bubble's height is read every frame. It grows a little each frame, never by a change's lines at once, which in a history that
// follows the bottom moved everything above it up in one jump; and once the stream ends it is the height of the reply drawn whole.
internal static class HermesStreamProbeChecks
{
    // A change can bring a line or more; a line is about 19 px. Easing a 40 px heading and its gap in at 60 frames a second moves about
    // 9 px in the first frame.
    private const double MostPerFrame = 12;

    private const string Reply = "## Keeping a fern happy\n\nFerns come from shady forest floors, so they want **steady moisture**, soft light and air " +
        "that isn't too dry. Most trouble indoors comes from one of those three being off for a few weeks.\n\n### Light\n\nBright, indirect light is " +
        "best. A north or east window works well; a south or west window is fine if a sheer curtain softens it.\n\n- Keep the soil evenly damp.\n" +
        "- Water when the top half inch feels dry.\n- Never let the pot sit in standing water.\n\n> Misting raises humidity for only a few minutes.\n\n" +
        "```\nwater: weekly\nfeed: monthly, spring to late summer\n```\n\nI can set a monthly reminder to feed it, starting next spring.";

    internal static async Task RunAsync(Grid root, System.Text.StringBuilder report)
    {
        if (!Motion.Enabled) { report.AppendLine("SKIP hermes stream: animation effects are off, so a reply is drawn as it comes"); return; }
        var chatId = HermesIds.Chat("probe");
        var at = new DateTimeOffset(2026, 9, 21, 16, 0, 0, TimeSpan.Zero);
        ChatMessage Message(string text) => new(chatId + ":reply", chatId, chatId + ":agent", "Hermes", at, "01", text, "text", false, false, false, null, null, [], [],
            new(null, null, null, null, new Dictionary<string, bool?>()), null);
        var chat = new ChatSummary(chatId, "synthetic", "Hermes", HermesIds.Network, "single", at, 0, false, false, false, false, null,
            Message(Reply), [], null, null, ChatCapabilities.Unknown, [], 1);
        MessageRow Row(string text) => MessageRow.Derive(Message(text), null, chat, new Dictionary<string, ChatMessage>());

        var column = new StackPanel { Width = 560, Padding = new Thickness(0, 12, 0, 12), HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x19, 0x19, 0x19)), RequestedTheme = ElementTheme.Dark };
        var shown = 40;
        var row = new MessageItemViewModel(Row(Reply[..shown]));
        var bubble = new MessageBubble { DataContext = row };
        column.Children.Add(bubble);
        root.Children.Clear(); root.Children.Add(column);
        await Task.Delay(150); root.UpdateLayout();

        var heights = new List<double>();
        EventHandler<object> sample = (_, _) => heights.Add(bubble.ActualHeight);
        CompositionTarget.Rendering += sample;
        var changes = 0;
        try
        {
            while (shown < Reply.Length)
            {
                shown = Math.Min(Reply.Length, shown + 90);
                row.UpdateFrom(Row(Reply[..shown]));
                changes++;
                await Task.Delay(300);
            }
            // The reveal runs a little behind the last change; done once the height has held for a while.
            var clock = Stopwatch.StartNew();
            var held = Stopwatch.StartNew();
            var last = bubble.ActualHeight;
            while (clock.ElapsedMilliseconds < 4000 && held.ElapsedMilliseconds < 400)
            {
                await Task.Delay(30);
                if (Math.Abs(bubble.ActualHeight - last) > .01) { last = bubble.ActualHeight; held.Restart(); }
            }
        }
        finally { CompositionTarget.Rendering -= sample; }

        double largest = 0;
        for (var i = 1; i < heights.Count; i++) largest = Math.Max(largest, Math.Abs(heights[i] - heights[i - 1]));
        var grew = heights.Count > 0 ? heights[^1] - heights[0] : 0;
        Check(grew > 150, $"The streamed reply did not grow the bubble: grew={grew:0.#} frames={heights.Count}.");
        Check(largest <= MostPerFrame, $"A streamed change grew the bubble by {largest:0.#} px in one frame (most {MostPerFrame}); the history above it jumps.");

        var whole = new MessageBubble { DataContext = new MessageItemViewModel(Row(Reply)) };
        column.Children.Add(whole);
        await Task.Delay(150); root.UpdateLayout();
        Check(Math.Abs(bubble.ActualHeight - whole.ActualHeight) <= 1,
            $"The streamed reply did not end at the height of the reply drawn whole: streamed={bubble.ActualHeight:0.#} whole={whole.ActualHeight:0.#}.");
        report.AppendLine($"PASS hermes stream grows the bubble a little each frame changes={changes} frames={heights.Count} grew_px={grew:0.#} largest_frame_px={largest:0.#}");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
