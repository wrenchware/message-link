using MessageLink.Presentation.Services;

// The launch's quiet, read through a clock: what remains of it moves only with the clock and stops at zero, and the
// system's own reading is the same rule over the process start. The shared manual clock fires a one-shot wait at its
// moment and not before, and a cancelled wait leaves nothing behind.
internal static class ProgressIndicatorChecks
{
    private static void Check(bool condition, string what) { if (!condition) throw new InvalidOperationException("Progress indicator assertion failed: " + what); }

    public static async Task RunAsync()
    {
        QuietThroughAClock();
        await ManualClockWaitsAsync();
    }

    private static void QuietThroughAClock()
    {
        var clock = new ManualClock();
        var launched = clock.GetUtcNow();
        var quiet = ProgressIndicator.StartupQuiet;
        Check(ProgressIndicator.QuietRemaining(quiet, clock, launched) == quiet, "the whole quiet at launch");
        clock.Advance(TimeSpan.FromSeconds(2));
        Check(ProgressIndicator.QuietRemaining(quiet, clock, launched) == TimeSpan.FromSeconds(3), "what is left after 2 s");
        clock.Advance(TimeSpan.FromSeconds(3));
        Check(ProgressIndicator.QuietRemaining(quiet, clock, launched) == TimeSpan.Zero, "none at its end");
        clock.Advance(TimeSpan.FromMinutes(1));
        Check(ProgressIndicator.QuietRemaining(quiet, clock, launched) == TimeSpan.Zero, "never below zero");
        Check(ProgressIndicator.QuietRemaining(quiet, clock, launched.AddSeconds(61)) == TimeSpan.FromSeconds(1), "measured from the moment given");

        // The system's reading is the clocked one over the system clock and the process start: it falls between a
        // clocked reading taken before it and one taken after, however long the process paused between them.
        var day = TimeSpan.FromDays(1);
        var before = ProgressIndicator.QuietRemaining(day, TimeProvider.System, ProgressIndicator.Launched);
        var system = ProgressIndicator.QuietRemaining(day);
        var after = ProgressIndicator.QuietRemaining(day, TimeProvider.System, ProgressIndicator.Launched);
        Check(system > TimeSpan.Zero && after <= system && system <= before, $"the system reading {system} outside {after}..{before}");
        Check(ProgressIndicator.Launched <= DateTimeOffset.UtcNow, "launched in the past");
        Console.WriteLine("PASS the launch's quiet read through a clock is what remains of it from the moment given, never below zero, and the system reading is the same rule");
    }

    private static async Task ManualClockWaitsAsync()
    {
        var clock = new ManualClock();
        var wait = Task.Delay(TimeSpan.FromSeconds(3), clock);
        clock.Advance(TimeSpan.FromMilliseconds(2999));
        Check(!wait.IsCompleted, "a wait ended early");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await wait.WaitAsync(TimeSpan.FromSeconds(1));

        using var cancel = new CancellationTokenSource();
        var cancelled = Task.Delay(TimeSpan.FromSeconds(10), clock, cancel.Token);
        Check(clock.Pending == 1, "the wait is not pending");
        cancel.Cancel();
        try { await cancelled.WaitAsync(TimeSpan.FromSeconds(1)); Check(false, "a cancelled wait ended"); }
        catch (OperationCanceledException) { }
        Check(clock.Pending == 0, "a cancelled wait left its timer");
        Console.WriteLine("PASS the shared manual clock ends a one-shot wait at its moment and not before, and a cancelled wait leaves no timer");
    }
}
