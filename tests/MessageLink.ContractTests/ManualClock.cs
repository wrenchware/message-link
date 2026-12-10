// The harness's one test clock: time moves only when a check moves it, and every check that needs a clock it controls
// uses this one. Its wall time and its timestamps (GetTimestamp, GetElapsedTime) are the same moment, except with
// ClockTimers.Real. LocalTimeZone is UTC unless a check names a zone.
//
// Waits are held by default. A timer whose moment is passed fires when a check calls Advance, on the thread calling it.
// That is safe for a module that only awaits clocked delays (Task.Delay with this clock): the delay's continuation goes
// back to the context it was started on, the harness's UiThread. A periodic timer fires at most once per Advance and is
// next due one period after the moment it fired. A wait that a fired wait's continuation starts is not due within the
// same Advance (the continuation runs later, on the UiThread), so a check that means several waits in a row advances
// once per wait. Setting Now moves the time and fires nothing until the next Advance: time passing inside a step, or a
// clock set back.
//
// ClockTimers.AtOnce: a wait instead moves the time on by its length and finishes at once, its callback on the thread
// pool, for a check of a module that waits between steps and nothing else. A periodic timer then fires once.
//
// ClockTimers.Real: timers and timestamps are the system's, and only the wall time is the check's, for a rig whose
// module needs its short waits to end by themselves while a check holds something else.
internal enum ClockTimers { Held, AtOnce, Real }

internal sealed class ManualClock(DateTimeOffset start, TimeZoneInfo? zone = null) : TimeProvider
{
    private readonly object gate = new();
    private DateTimeOffset now = start.ToUniversalTime();
    private readonly List<Timer> timers = [];
    private int created;

    public ManualClock() : this(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero)) { }

    public DateTimeOffset Start { get; } = start.ToUniversalTime();
    public TimeSpan Elapsed => Now - Start;

    public DateTimeOffset Now
    {
        get { lock (gate) return now; }
        set { lock (gate) now = value.ToUniversalTime(); }
    }

    public ClockTimers Timers { get; init; }

    // Runs as each wait starts, after the time has moved past it, with ClockTimers.AtOnce: something that happens while
    // the module waits.
    public Action? OnWait { get; set; }

    public override DateTimeOffset GetUtcNow() => Now;
    public override long GetTimestamp() => Timers == ClockTimers.Real ? System.GetTimestamp() : Now.UtcTicks;
    public override long TimestampFrequency => Timers == ClockTimers.Real ? System.TimestampFrequency : TimeSpan.TicksPerSecond;
    public override TimeZoneInfo LocalTimeZone { get; } = zone ?? TimeZoneInfo.Utc;

    // How many timers are waiting to fire: a check that a cancelled or disposed wait left nothing behind.
    public int Pending { get { lock (gate) return timers.Count; } }

    // How many timers have been made, so a check can wait for a continuation on another thread to set its timer.
    public int Created { get { lock (gate) return created; } }

    public void Advance(TimeSpan by)
    {
        Timer[] due;
        lock (gate)
        {
            now += by;
            due = [.. timers.Where(t => t.Due <= now).OrderBy(t => t.Due)];
            foreach (var timer in due) timers.Remove(timer);
        }
        foreach (var timer in due) timer.Fire();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ITimer timer = Timers switch
        {
            ClockTimers.Real => System.CreateTimer(callback, state, dueTime, period),
            ClockTimers.AtOnce => new AtOnce(this, callback, state),
            _ => new Timer(this, callback, state),
        };
        if (Timers != ClockTimers.Real) timer.Change(dueTime, period);
        // Counted once the timer is set, so a check that waits for the count can move the clock past it.
        lock (gate) created++;
        return timer;
    }

    private sealed class Timer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        private TimeSpan period = Timeout.InfiniteTimeSpan;
        private bool disposed;
        public DateTimeOffset Due { get; private set; }
        public void Fire()
        {
            lock (clock.gate)
                if (!disposed && period > TimeSpan.Zero && period != Timeout.InfiniteTimeSpan)
                {
                    Due = clock.now + period;
                    clock.timers.Add(this);
                }
            callback(state);
        }
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock.gate)
            {
                clock.timers.Remove(this);
                this.period = period;
                if (disposed || dueTime == Timeout.InfiniteTimeSpan) return true;
                Due = clock.now + dueTime;
                clock.timers.Add(this);
            }
            return true;
        }
        public void Dispose() { lock (clock.gate) { disposed = true; clock.timers.Remove(this); } }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class AtOnce(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        private volatile bool disposed;
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (disposed || dueTime == Timeout.InfiniteTimeSpan) return true;
            if (dueTime > TimeSpan.Zero) lock (clock.gate) clock.now += dueTime;
            clock.OnWait?.Invoke();
            ThreadPool.QueueUserWorkItem(_ => { if (!disposed) callback(state); });
            return true;
        }
        public void Dispose() => disposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
