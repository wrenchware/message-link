using MessageLink.Presentation.Services;

internal static class ShellNoticeChecks
{
    public static void Run()
    {
        var clock = new Clock();
        var list = new ShellNotice(clock); var connection = new ShellNotice(clock);
        list.BeginStartup(); connection.BeginStartup();
        list.Update("Google Messages could not refresh.");
        connection.Update("Messenger is unavailable.");
        clock.Advance(8);
        list.Update("Some Voice conversations could not refresh.");
        connection.Update("Instagram is unavailable.");
        Check(!list.IsOpen && !connection.IsOpen, "Startup keeps independent provider warnings quiet while saved sessions restore");
        list.Update(null); connection.Update(null);
        list.EndStartup(); connection.EndStartup();
        clock.Advance(4); list.Update(null); connection.Update(null);
        Check(!list.IsOpen && !connection.IsOpen && !list.NeedsTick && !connection.NeedsTick,
            "Successful startup discards stale warnings and stops their timer");

        connection.BeginStartup(); connection.Update("Authorization required.");
        clock.Advance(3); connection.EndStartup(); connection.Update("Authorization required.");
        clock.Advance(2.4); connection.Update("Authorization required.");
        Check(!connection.IsOpen, "A finished startup still gives queued connection events time to settle");
        clock.Advance(.1); connection.Update("Authorization required.");
        Check(connection.IsOpen && !connection.NeedsTick, "A lasting authentication failure becomes visible after startup");

        connection.Update(null, busy: true);
        Check(connection.IsOpen && connection.Message == "Authorization required.", "Background synchronization does not flicker an established warning");
        connection.Update(null);
        Check(!connection.IsOpen && !connection.NeedsTick, "Confirmed recovery clears an established warning immediately");

        connection.Update("Disconnected.");
        clock.Advance(2); connection.Update("Partially connected.");
        clock.Advance(.5); connection.Update("Partially connected.");
        Check(connection.IsOpen && connection.Message == "Partially connected.", "Changing warning text cannot postpone a persistent error forever");
        connection.Update(null);
        connection.Update("Brief interruption."); clock.Advance(1); connection.Update(null);
        clock.Advance(3); connection.Update(null);
        Check(!connection.IsOpen && !connection.NeedsTick, "A brief interruption never opens a yellow notice");

        list.BeginStartup(); list.Update("A provider could not refresh.");
        clock.Advance(30); list.Update("A provider could not refresh.");
        clock.Advance(2.5); list.Update("A provider could not refresh.");
        Check(list.IsOpen, "A stalled startup cannot suppress a genuine failure indefinitely");
        list.EndStartup(); list.Update("A provider could not refresh.");
        Check(list.IsOpen, "Finishing a slow startup does not blink a warning already shown");
    }

    private static void Check(bool passed, string reason)
    {
        if (!passed) throw new Exception(reason);
        Console.WriteLine("PASS " + reason);
    }

    private sealed class Clock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public void Advance(double seconds) => ticks += TimeSpan.FromSeconds(seconds).Ticks;
    }
}
