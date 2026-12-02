using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Keeping the window producing frames while someone is typing into it. See TypingFrames for why this is needed at all;
// in short, the interface thread is not what holds a keystroke up, the frame carrying it is.
//
// This treats the symptom. It does not explain why a composer text change does not reliably produce a frame on its own,
// which is a question about the framework rather than about this app.
public sealed partial class ConversationView
{
    private readonly TypingFrames typingFrames = new();
    private static double NowMs() => (double)System.Diagnostics.Stopwatch.GetTimestamp() / System.Diagnostics.Stopwatch.Frequency * 1000;

    private void InitializeTypingFrames()
    {
        // Key down rather than the text change, so the request is already standing when the character lands. It covers
        // the keys that move the caret or delete without producing text, which need a frame just as much.
        ComposeBox.PreviewKeyDown += (_, _) => NoteTypingFrame();
        ComposeBox.TextChanged += (_, _) => NoteTypingFrame();
        ComposeBox.Paste += (_, _) => NoteTypingFrame();
        ComposeBox.LostFocus += (_, _) => { if (typingFrames.Stop()) CompositionTarget.Rendering -= TypingFrame; };
        OnClose(() => { if (typingFrames.Stop()) CompositionTarget.Rendering -= TypingFrame; });
    }

    private void NoteTypingFrame()
    {
        if (closed) return;
        if (typingFrames.Note(NowMs())) CompositionTarget.Rendering += TypingFrame;
    }

    private void TypingFrame(object? sender, object e)
    {
        if (closed || typingFrames.Settled(NowMs())) CompositionTarget.Rendering -= TypingFrame;
    }
}
