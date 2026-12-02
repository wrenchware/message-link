using System.Diagnostics;

namespace MessageLink.App;

// How freely the UI thread ran during each step. The probe's smoothness and settle checks are timed, and a run starved of
// UI-thread time fails them for reasons that are not the list's. A 10 ms timer that only counts its own ticks shows it: a
// free thread ticks about 60 times a second (the timer's real resolution), a busy one far fewer, with long gaps. It
// requests no frames, so it does not change what it measures.
internal sealed partial class HistoryLayoutProbe
{
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? heartbeat;
    private long paceSince, lastBeat;
    private int beats, gen0Since, gen2Since;
    private TimeSpan pausedSince;
    private double longestGap;
    private string? pacedStep;

    // Closes the previous step's line and starts counting the next.
    private void PaceStep(string? step)
    {
        var now = Stopwatch.GetTimestamp();
        if (pacedStep is not null)
        {
            var seconds = Stopwatch.GetElapsedTime(paceSince, now).TotalSeconds;
            var front = window is not null && GetForegroundWindow() == WinRT.Interop.WindowNative.GetWindowHandle(window);
            report.AppendLine($"PACE {pacedStep}: {seconds:0.0} s, {beats / Math.Max(seconds, .001):0} beats/s, longest gap {longestGap:0} ms, " +
                $"gc0 {GC.CollectionCount(0) - gen0Since} gc2 {GC.CollectionCount(2) - gen2Since} paused {(GC.GetTotalPauseDuration() - pausedSince).TotalMilliseconds:0} ms, " +
                $"heap {GC.GetGCMemoryInfo().HeapSizeBytes / 1048576} MB, foreground {(front ? "yes" : "no")}" + GcStepSummary());
            if (Environment.GetEnvironmentVariable("MESSAGELINK_PROBE_COLLECT") == "1")
            {
                var clock = Stopwatch.StartNew();
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                var alive = ConversationView.ProbeInstances.Count(view => view.TryGetTarget(out _));
                report.AppendLine($"COLLECT {clock.ElapsedMilliseconds} ms, heap {GC.GetGCMemoryInfo().HeapSizeBytes / 1048576} MB, views alive {alive} of {ConversationView.ProbeInstances.Count}");
            }
        }
        pacedStep = step;
        paceSince = lastBeat = now;
        beats = 0; longestGap = 0;
        gen0Since = GC.CollectionCount(0); gen2Since = GC.CollectionCount(2); pausedSince = GC.GetTotalPauseDuration();
        StartGcWatch();
        if (step is null) { heartbeat?.Stop(); return; }
        if (heartbeat is null)
        {
            heartbeat = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
            heartbeat.Interval = TimeSpan.FromMilliseconds(10);
            heartbeat.IsRepeating = true;
            heartbeat.Tick += (_, _) =>
            {
                var at = Stopwatch.GetTimestamp();
                longestGap = Math.Max(longestGap, Stopwatch.GetElapsedTime(lastBeat, at).TotalMilliseconds);
                lastBeat = at; beats++;
            };
        }
        if (!heartbeat.IsRunning) heartbeat.Start();
    }
}
