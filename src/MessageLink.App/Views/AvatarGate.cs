using Microsoft.UI.Dispatching;

namespace MessageLink.App.Views;

// At launch the first rows' avatars are pictures already on this PC, and decoding them costs the interface thread about
// a hundred milliseconds (one 103 ms stall for 16 avatars, measured). Waited for, that would hold the window back; not
// waited for, the pictures would appear one row at a time. So a launch shows the window as soon as its list is drawn,
// with every avatar the same blank circle, decodes the kept pictures once the window is on screen, and then shows every
// avatar at once. Pictures that have to come from a service still arrive when they arrive. Open outside a launch, so an
// avatar drawn at any other time is not held.
internal static class AvatarGate
{
    // After the window is shown, the longest the blank circles are held for pictures that are slow to decode.
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(700);
    private static bool closed, started;
    private static int pending;
    private static TaskCompletionSource? shown;
    private static DispatcherQueue? queue;
    private static readonly System.Diagnostics.Stopwatch clock = new();
    internal static event Action? Opened;
    internal static bool IsClosed => closed;
    // What decoding waits on: complete except during a launch, until the window is on screen.
    internal static Task WindowShown => shown?.Task ?? Task.CompletedTask;

    // Only when the window really will be revealed (MainWindow's cloak took), or decoding would wait for ever.
    internal static void CloseForLaunch(DispatcherQueue dispatcher)
    {
        if (closed || shown is not null) return;
        closed = true;
        queue = dispatcher;
        shown = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static void MarkShown()
    {
        if (shown is null || shown.Task.IsCompleted) return;
        clock.Restart();
        shown.TrySetResult();
        if (!closed || queue is null) return;
        var limit = queue.CreateTimer();
        limit.IsRepeating = false;
        limit.Interval = Limit;
        limit.Tick += (timer, _) => { timer.Stop(); Open("limit"); };
        limit.Start();
        CheckSoon();
    }

    internal static void ReadStarted() { if (closed) { pending++; started = true; } }
    internal static void ReadFinished()
    {
        if (!closed) return;
        pending--;
        if (pending <= 0) CheckSoon();
    }

    // Behind the rest of the queue, so the gap between one kept read finishing and the next one starting (a group's
    // member faces are read one after another) is not taken for the end.
    private static void CheckSoon() => queue?.TryEnqueue(DispatcherQueuePriority.Low, () =>
    {
        if (closed && started && pending <= 0 && shown?.Task.IsCompleted == true) Open("decoded");
    });

    private static void Open(string reason)
    {
        if (!closed) return;
        closed = false;
        var handlers = Opened;
        Opened = null;
        handlers?.Invoke();
        MessageLink.App.Services.AppLog.Write($"avatar gate opened reason={reason} after_shown_ms={clock.ElapsedMilliseconds}");
    }
}
