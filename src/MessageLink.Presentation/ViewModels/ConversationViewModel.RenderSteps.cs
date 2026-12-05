using System.Diagnostics;

namespace MessageLink.Presentation.ViewModels;

// How long each step of a render took, so a slow render names its step in the log instead of being guessed at. Each step's
// time includes the property change handlers it raises, which run inside it. Counts and times only.
public sealed partial class ConversationViewModel
{
    // Quiet on a fast PC and on a single conversation, which render in a few milliseconds.
    internal const int SlowRenderMs = 50;

    private enum RenderStep { Floor, Routes, Header, Marks, Encryption, Rows, Photos, Divider, Draw, Previews, Notice }

    private sealed class RenderSteps
    {
        private static readonly string[] Names = [.. Enum.GetNames<RenderStep>().Select(name => name.ToLowerInvariant())];
        private readonly long started = Stopwatch.GetTimestamp();
        private readonly long[] spent = new long[Names.Length];
        private long last;

        public RenderSteps() => last = started;

        // The step that just ended: the time since the last one ended goes to it.
        public void Ended(RenderStep step)
        {
            var now = Stopwatch.GetTimestamp();
            spent[(int)step] += now - last;
            last = now;
        }

        // The "history render" line for a render of SlowRenderMs or more, or null for a faster one.
        public string? Line(int held, int derived, int drawn, int members)
        {
            var total = Ms(Stopwatch.GetTimestamp() - started);
            if (total < SlowRenderMs) return null;
            var steps = string.Join(" ", Names.Select((name, index) => $"{name}={Ms(spent[index])}"));
            return $"history render ms={total} {steps} held={held} derived={derived} drawn={drawn} members={members}";
        }

        private static long Ms(long ticks) => (long)Stopwatch.GetElapsedTime(0, ticks).TotalMilliseconds;
    }
}
