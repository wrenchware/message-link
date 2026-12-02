using Microsoft.UI.Xaml.Media;

namespace MessageLink.App;

public sealed partial class ConversationView
{
    private long historyFramesUntil;
    private bool historyFramesWatching;

    // A short request after a history batch covers both its entrance and the row check's 250 + 300 ms grace.
    // Like typing's request, this asks WinUI to present its work; it does not force layout or poll any service.
    private void NoteHistoryFrames()
    {
        if (closed) return;
        historyFramesUntil = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(.8 * System.Diagnostics.Stopwatch.Frequency);
        if (historyFramesWatching) return;
        historyFramesWatching = true;
        CompositionTarget.Rendering += HistoryFrame;
    }

    private void HistoryFrame(object? sender, object args)
    {
        if (closed || System.Diagnostics.Stopwatch.GetTimestamp() >= historyFramesUntil) StopHistoryFrames();
    }

    private void StopHistoryFrames()
    {
        if (!historyFramesWatching) return;
        historyFramesWatching = false;
        CompositionTarget.Rendering -= HistoryFrame;
    }
}
