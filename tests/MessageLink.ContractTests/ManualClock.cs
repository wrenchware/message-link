// The harness's one shared manual clock, taken from the scheduled-send engine checks' own (whose suites keep theirs).
// Time moves only when a check advances it, and a timer whose moment is passed fires then, on the thread calling
// Advance. That is safe for a module that only awaits clocked delays (Task.Delay with this clock): the delay's
// continuation goes back to the context it was started on, the harness's UiThread. A periodic timer fires at most once
// per Advance and is next due one period after the moment it fired. A wait that a fired wait's continuation starts is
// not due within the same Advance (the continuation runs later, on the UiThread), so a check that means several waits
// in a row advances once per wait.
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private readonly object gate = new();
    private DateTimeOffset now = start;
    private readonly List<Timer> timers = [];

    public ManualClock() : this(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero)) { }

    public override DateTimeOffset GetUtcNow() { lock (gate) return now; }
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    // How many timers are waiting to fire: a check that a cancelled or disposed wait left nothing behind.
    public int Pending { get { lock (gate) return timers.Count; } }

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
        var timer = new Timer(this, callback, state);
        timer.Change(dueTime, period);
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
}
