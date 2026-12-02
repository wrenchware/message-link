// One harness run at a time on this PC. Runs at once fail each other with SLOW lines and timed waits, so a run waits
// here for any other to end before its first check. The mutex is held until the process ends: Main awaits across
// threads, and a mutex can only be released by the thread that took it, so Windows releases it at exit instead, and the
// next run reads that as abandoned, which still hands it the lock.
internal static class HarnessLock
{
    private static Mutex? held;

    public static void Take()
    {
        held = new Mutex(false, @"Global\MessageLink.ContractHarness");
        if (!Acquire(TimeSpan.Zero))
        {
            Console.WriteLine("WAIT another harness run is going on this PC; this one starts when it ends");
            var waited = System.Diagnostics.Stopwatch.StartNew();
            Acquire(Timeout.InfiniteTimeSpan);
            Console.WriteLine($"WAIT over after {waited.Elapsed.TotalSeconds:0} s");
        }
        HarnessIsolation.Passes.Restart();
    }

    private static bool Acquire(TimeSpan wait)
    {
        try { return held!.WaitOne(wait); }
        catch (AbandonedMutexException) { return true; }
    }
}
