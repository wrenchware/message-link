using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace MessageLink.App.Views;

// A streaming Hermes reply written out at an even pace, a frame at a time.
//
// The server changes the reply about every 300 ms (HermesBackend.FillEvery), and its pieces arrive unevenly. Each change is laid out
// whole (MessageBubble.Markdown), but nothing here moves in steps of a change. The reveal trails what has arrived by about the time
// between changes and writes the new words out at the speed they have been coming, easing to a new speed rather than jumping to it:
// each word fades in over FadeLength as the reveal reaches it. The words not reached yet are laid out but clear, and the bubble is held
// to the bottom of the line the reveal is on, growing to the next line over a few frames as the reveal reaches it. So the history,
// which follows the bottom (HistoryBottomAnchor), slides up a line at a time instead of jumping by every line a change brought.
// Once the reveal has caught up the bubble takes its own height again. With animation effects off nothing here runs.
public sealed partial class MessageBubble
{
    private StreamReveal? reveal;

    // Ends the reveal under way, if any: every word shown and the bubble its own height.
    private void FinishReveal()
    {
        var running = reveal;
        reveal = null;
        running?.Finish();
    }

    private readonly record struct RevealPiece(SolidColorBrush Brush, int Start, TextElement Element, double Pad);

    private sealed class StreamReveal
    {
        private static readonly TimeSpan FadeLength = TimeSpan.FromMilliseconds(220);
        // How far behind the arrivals the reveal runs, learned from the time between changes, and its bounds.
        private const double LeadShortest = 0.12, LeadLongest = 0.6, LeadFirst = 0.3;
        // How quickly the speed eases to a new one, and the bubble to a new line.
        private const double SpeedEase = 0.3, HeightEase = 0.07;
        // The slowest the last words of a change come out, in characters a second, so the end of one never crawls.
        private const double SlowestRate = 40;

        private readonly MessageBubble bubble;
        private readonly StackPanel body;
        private readonly RectangleGeometry clip = new();
        private List<RevealPiece> pieces = [];
        // When each piece reached so far began to fade in, by its first character; read again for a change drawn mid-fade.
        private readonly Dictionary<int, long> begun = [];
        private int next, fadingFrom;
        private double position, rate, lead = LeadFirst, height;
        private int end;
        private long lastFrame, lastChange;
        private bool subscribed;
        // For the line that says how it went.
        private long startedAt;
        private int changes, frames, steps;
        private double largestStep;

        public StreamReveal(MessageBubble bubble, StackPanel body, int shown, double height)
        {
            this.bubble = bubble; this.body = body;
            position = shown; end = shown; this.height = height;
            startedAt = lastChange = lastFrame = Stopwatch.GetTimestamp();
        }

        // Characters before this are fully drawn; from it on each piece needs its own brush (MarkdownPainter).
        public int SolidBefore
        {
            get
            {
                for (var i = fadingFrom; i < next; i++)
                    if (begun.ContainsKey(pieces[i].Start)) return pieces[i].Start;
                return (int)position;
            }
        }

        // A change drawn: its pieces from SolidBefore on, and how many characters it has in all.
        public void Changed(List<RevealPiece> drawn, int total, long now)
        {
            Advance(now);
            var interval = Stopwatch.GetElapsedTime(lastChange, now).TotalSeconds;
            if (changes > 0) lead = Math.Clamp(lead * 0.7 + interval * 0.3, LeadShortest, LeadLongest);
            lastChange = now;
            if (changes++ == 0) rate = Math.Max(SlowestRate, (total - position) / lead);
            end = total;
            pieces = drawn;
            next = fadingFrom = 0;
            var stillFading = new Dictionary<int, long>();
            foreach (var piece in pieces)
            {
                if (piece.Start >= position) break;
                if (begun.TryGetValue(piece.Start, out var at)) stillFading[piece.Start] = at;
                else piece.Brush.Opacity = 1;
                next++;
            }
            begun.Clear();
            foreach (var (start, at) in stillFading) begun[start] = at;
            Hold();
            if (!subscribed) { CompositionTarget.Rendering += Frame; subscribed = true; }
            Frame(null, null);
        }

        private void Hold()
        {
            body.Height = height;
            clip.Rect = new Windows.Foundation.Rect(-4000, -4000, 16000, height + 4000);
            body.Clip = clip;
        }

        private void Advance(long now)
        {
            var seconds = Math.Min(0.1, Stopwatch.GetElapsedTime(lastFrame, now).TotalSeconds);
            lastFrame = now;
            var wanted = end > position ? Math.Max(SlowestRate, (end - position) / lead) : 0;
            rate += (wanted - rate) * (1 - Math.Exp(-seconds / SpeedEase));
            if (end > position) rate = Math.Max(rate, SlowestRate);
            position = Math.Min(end, position + rate * seconds);
        }

        private void Frame(object? sender, object? args)
        {
            var now = Stopwatch.GetTimestamp();
            var seconds = Math.Min(0.1, Stopwatch.GetElapsedTime(lastFrame, now).TotalSeconds);
            Advance(now);
            frames++;
            while (next < pieces.Count && pieces[next].Start <= position) begun[pieces[next++].Start] = now;
            for (var i = fadingFrom; i < next; i++)
            {
                var piece = pieces[i];
                if (!begun.TryGetValue(piece.Start, out var at)) continue;
                var shown = Stopwatch.GetElapsedTime(at, now) / FadeLength;
                if (shown >= 1) { piece.Brush.Opacity = 1; begun.Remove(piece.Start); }
                else piece.Brush.Opacity = shown;
            }
            while (fadingFrom < next && !begun.ContainsKey(pieces[fadingFrom].Start)) fadingFrom++;

            var natural = Natural();
            var caughtUp = position >= end && next == pieces.Count;
            var target = caughtUp ? natural : next > 0 && LineBottom(pieces[next - 1]) is { } bottom ? Math.Min(natural, bottom) : height;
            var step = (target - height) * (1 - Math.Exp(-seconds / HeightEase));
            var grown = Math.Abs(target - height) < 0.5 ? target : height + step;
            if (Math.Abs(grown - height) > 0.01)
            {
                largestStep = Math.Max(largestStep, Math.Abs(grown - height));
                steps++;
                height = grown;
                Hold();
            }
            if (caughtUp && begun.Count == 0 && Math.Abs(height - natural) < 0.5)
            {
                Release();
                if (ReferenceEquals(bubble.reveal, this)) bubble.reveal = null;
            }
        }

        // The height the reply's blocks would take on their own.
        private double Natural()
        {
            double sum = 0;
            foreach (var child in body.Children) sum += child.DesiredSize.Height;
            return sum;
        }

        // The bottom of the line a piece is on, in the reply's own space; null while its text is not yet laid out.
        private double? LineBottom(RevealPiece piece)
        {
            var start = piece.Element.ContentStart;
            if (start.VisualParent is not FrameworkElement text || text.ActualHeight <= 0) return null;
            var rect = start.GetCharacterRect(LogicalDirection.Forward);
            try { return text.TransformToVisual(body).TransformPoint(new Windows.Foundation.Point(0, rect.Bottom)).Y + piece.Pad; }
            catch (ArgumentException) { return null; }
        }

        public void Finish()
        {
            foreach (var piece in pieces) piece.Brush.Opacity = 1;
            begun.Clear();
            Release();
        }

        private void Release()
        {
            if (subscribed) { CompositionTarget.Rendering -= Frame; subscribed = false; }
            body.ClearValue(FrameworkElement.HeightProperty);
            body.Clip = null;
            if (changes > 0)
                MessageLink.App.Services.AppLog.Write($"hermes reveal ended ms={(long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds} changes={changes} " +
                    $"frames={frames} grew_frames={steps} largest_step_px={largestStep:0.#} lead_ms={(long)(lead * 1000)}");
            changes = 0;
        }
    }
}
