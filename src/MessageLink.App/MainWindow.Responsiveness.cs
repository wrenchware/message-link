using Microsoft.UI.Dispatching;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Whether the interface thread is keeping up. A timer on that thread expects to run every interval; anything longer is
// time the thread spent unable to draw or accept a keystroke, which is what a person feels as lag while typing. A stall
// long enough to notice on its own is written as it happens; everything else is summarized over a window, because the
// lag being chased here is tens of milliseconds at a time and only a total shows it. Durations and counts only: see
// AppLog.
public sealed partial class MainWindow
{
    private const int ResponsivenessIntervalMs = 25;
    // Anything under two intervals is ordinary scheduling. Above it, the thread was busy with something. The lag being
    // chased here is a hiccup of 50 to 100 ms, so the threshold has to sit below one: at 110 ms the log stays empty
    // through a session that hiccups throughout.
    private const int StallMs = 60;
    // A single block long enough to notice is not the only way to feel behind. Typing at speed, or holding backspace,
    // delivers input about thirty times a second; if every turn of the thread takes forty milliseconds, nothing here
    // ever reaches the stall threshold and yet characters arrive in visible groups rather than one at a time. Ticks
    // above this are counted and totalled so a run of merely-late turns stops reading as a clean window.
    private const int LateMs = 35;
    private const int WindowMs = 2000;
    private DispatcherQueueTimer? responsiveness;
    private long lastTick, windowStart;
    private int stalls, windowStalls;
    // Collections since the last sample. A pause with nothing else to account for it is usually the runtime collecting,
    // and a count says so instead of it being assumed.
    private int lastGen0, lastGen1, lastGen2, windowGen0, windowGen1, windowGen2;
    // How much of a stall the runtime itself accounts for, and how hard it is being made to work. A collection landing
    // in the same sample as a stall is a coincidence until the pause is measured against it.
    private TimeSpan lastPause, windowPause;
    private long lastAllocated, windowAllocated;
    private long worstStall, windowStalled;
    private int windowTicks, windowLate;
    private long windowWorstTick;
    // How much processor time this process actually got over the window. A thread that is late while the process is
    // using almost no processor was not busy — it was not being run.
    private TimeSpan lastCpu;
    private UiActivity.Counts window;

    private void InitializeResponsiveness()
    {
        // The instrument answers to the same switch as the logs it writes to, so "is measuring it causing it?" can be
        // settled by turning it off rather than argued about.
        responsiveness = DispatcherQueue.CreateTimer();
        responsiveness.Interval = TimeSpan.FromMilliseconds(ResponsivenessIntervalMs);
        responsiveness.IsRepeating = true;
        responsiveness.Tick += (_, _) => Sample();
        AppPreferences.Changed += ResponsivenessPreferenceChanged;
        AppWindow.Changed += ResponsivenessWindowChanged;
        UpdateResponsiveness();
        Closed += (_, _) =>
        {
            AppPreferences.Changed -= ResponsivenessPreferenceChanged;
            AppWindow.Changed -= ResponsivenessWindowChanged;
            responsiveness?.Stop();
            responsiveness = null;
            AppLog.Write($"ui responsiveness stalls={stalls} worst_ms={worstStall}");
        };
    }

    private void ResponsivenessPreferenceChanged() => UpdateResponsiveness();
    private void ResponsivenessWindowChanged(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args) => UpdateResponsiveness();

    private void UpdateResponsiveness()
    {
        if (responsiveness is null) return;
        var active = !closed && AppPreferences.RecordDiagnostics && AppWindow.IsVisible &&
            AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };
        if (!active) { responsiveness.Stop(); return; }
        if (responsiveness.IsRunning) return;
        lastTick = windowStart = System.Diagnostics.Stopwatch.GetTimestamp();
        lastCpu = Environment.CpuUsage.TotalTime;
        lastGen0 = GC.CollectionCount(0); lastGen1 = GC.CollectionCount(1); lastGen2 = GC.CollectionCount(2);
        lastPause = GC.GetTotalPauseDuration(); lastAllocated = GC.GetTotalAllocatedBytes(precise: false);
        window = default; windowStalls = windowTicks = windowLate = windowGen0 = windowGen1 = windowGen2 = 0;
        windowStalled = windowWorstTick = windowAllocated = 0; windowPause = TimeSpan.Zero;
        UiActivity.Take();
        responsiveness.Start();
    }

    private void Sample()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var elapsed = (long)System.Diagnostics.Stopwatch.GetElapsedTime(lastTick, now).TotalMilliseconds;
        lastTick = now;
        var counts = UiActivity.Take();
        window = window.Plus(counts);
        windowTicks++;
        if (elapsed >= LateMs) windowLate++;
        if (elapsed > windowWorstTick) windowWorstTick = elapsed;
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        int collected0 = gen0 - lastGen0, collected1 = gen1 - lastGen1, collected2 = gen2 - lastGen2;
        lastGen0 = gen0; lastGen1 = gen1; lastGen2 = gen2;
        windowGen0 += collected0; windowGen1 += collected1; windowGen2 += collected2;
        var pause = GC.GetTotalPauseDuration();
        var sincePause = pause - lastPause;
        lastPause = pause;
        windowPause += sincePause;
        var paused = (long)sincePause.TotalMilliseconds;
        var allocated = GC.GetTotalAllocatedBytes(precise: false);
        var allocatedSince = allocated - lastAllocated;
        windowAllocated += allocatedSince;
        lastAllocated = allocated;
        if (elapsed >= StallMs)
        {
            stalls++; windowStalls++;
            windowStalled += elapsed - ResponsivenessIntervalMs;
            if (elapsed > worstStall) worstStall = elapsed;
            // Every stall gets its own line, with what the thread was asked to do over the same sample: a hiccup is
            // only attributable if the counts beside it are from the moment it happened, not from the whole window.
            // It prints the same counters the window line does: a stall line that leaves one out can hide the very work
            // (an emoji warm-up, a list rebuild) that caused it.
            AppLog.Write($"ui stalled ms={elapsed} {counts.Report} " +
                $"gc={collected0}/{collected1}/{collected2} gc_pause_ms={paused} " +
                $"alloc_kb={allocatedSince / 1024}");
        }
        if (System.Diagnostics.Stopwatch.GetElapsedTime(windowStart, now).TotalMilliseconds < WindowMs) return;
        windowStart = now;
        var summary = window;
        var stalledMs = windowStalled;
        var count = windowStalls;
        var collections = $"{windowGen0}/{windowGen1}/{windowGen2}";
        var pausedMs = (long)windowPause.TotalMilliseconds;
        var allocatedKb = windowAllocated / 1024;
        var ticks = windowTicks; var late = windowLate; var worstTick = windowWorstTick;
        window = default; windowStalls = 0; windowStalled = 0; windowGen0 = windowGen1 = windowGen2 = 0;
        windowPause = TimeSpan.Zero; windowAllocated = 0;
        windowTicks = 0; windowLate = 0; windowWorstTick = 0;
        // A window with typing in it is worth a line whether or not it stalled: knowing that a hundred keystrokes went
        // through cleanly is as much of an answer as knowing that one did not. A window that stalled is always worth a
        // line, even when every counter is zero — that is precisely the window whose allocation and GC totals say what
        // the stall was, and suppressing it would throw away the only evidence an unattributed hiccup ever leaves.
        // Late ticks alone in a window where nothing happened are not: Windows runs a background window's timers a little
        // late as a matter of course, and such lines (late=1, worst 35 ms, focus=False) can be 2,435 of a day's 2,530,
        // filling the log's megabyte by mid-afternoon so it records nothing after. Late ticks still count beside any work.
        var cpu = Environment.CpuUsage.TotalTime;
        var cpuMs = (long)(cpu - lastCpu).TotalMilliseconds;
        lastCpu = cpu;
        if (count == 0 && (summary.Idle || late == 0 && summary.Keystrokes == 0)) return;
        // Totals since launch: state.db's writes and how long they held its gate, which a draft restore waits behind.
        var (stateWrites, stateWriteMs) = MessageLink.Storage.SqlitePrivateStateStore.WriteTotals;
        AppLog.Write($"ui window {summary.Report} stalls={count} stalled_ms={stalledMs} state_writes={stateWrites} state_write_ms={stateWriteMs} " +
            $"ticks={ticks} late={late} worst_tick_ms={worstTick} cpu_ms={cpuMs} " +
            $"power={MachineState.PowerThrottling()} focus={notificationPreferences.WindowFocused} " +
            $"frames={summary.Frames} painted={summary.Painted} paint_avg_ms={summary.AveragePaintMs} " +
            $"paint_worst_ms={summary.WorstPaintMs} gc={collections} gc_pause_ms={pausedMs} alloc_kb={allocatedKb}");
    }
}
