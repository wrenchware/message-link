using System.Runtime.CompilerServices;

// The harness links the app's own AppPaths, AppLog and provider logs, and with no data root of its own every run would
// write the user's real data folder: the first avatar line would rotate their app.log over app.log.previous and start
// a three-line log in its place, and the diagnostics-switch check compares the log's length across a sleep, so a
// running Message Link copy appending its responsiveness lines would fail it with a bare CLR exception.
// AppPaths reads MESSAGELINK_DATA_ROOT once, in a static initializer. A module initializer runs before Main and before
// anything in this assembly touches AppPaths, so no reordering of the checks can put a real path first. The root is
// always a fresh one: a root inherited from the shell may be a development copy's, which the logs would rotate just the
// same.
internal static class HarnessIsolation
{
    public static string DataRoot { get; private set; } = "";
    public static PassCounter Passes { get; private set; } = null!;

    [ModuleInitializer]
    internal static void Isolate()
    {
        // A lifecycle stand-in (this harness started again by LifecycleProbeChecks) runs none of the checks, and one is
        // killed rather than ended, so it would leave a data root of its own behind.
        if (LifecycleProbeChecks.IsChild(Environment.GetCommandLineArgs()[1..])) return;
        // A stand-in browser keeps nothing of its own but the profile it is given.
        if (FakeChromium.IsChild(Environment.GetCommandLineArgs()[1..])) return;
        DataRoot = Path.Combine(Path.GetTempPath(), "messagelink-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DataRoot);
        Environment.SetEnvironmentVariable("MESSAGELINK_DATA_ROOT", DataRoot);
        Console.SetOut(Passes = new PassCounter(Console.Out));
        // Suite.Run catches what a suite throws; this is for what escapes it, a throw on a background thread, which
        // still ends the run, but with its own frame on standard output rather than only a runtime dump on standard
        // error that a captured log can lose.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Console.WriteLine($"FAIL (suite) {(e.ExceptionObject as Exception)?.GetType().Name} {Where(e.ExceptionObject as Exception)}");
    }

    // The first two frames: the assertion helper and the check that called it. Harness messages are synthetic.
    public static string Where(Exception? exception) => exception is null ? "" : exception.Message + " " +
        string.Join(" < ", (exception.StackTrace ?? "").Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).Take(2));

    // Best effort. The logs are flushed on the spot rather than waited out, and a file still held for a moment by a
    // drain or a media cache's batched marks is retried for up to three seconds.
    public static async Task RemoveAsync()
    {
        MessageLink.App.Services.AppLog.Flush();
        MessageLink.App.Services.GoogleMessages.GoogleMessagesLog.Flush();
        MessageLink.App.Services.GoogleVoice.GoogleVoiceLog.Flush();
        MessageLink.App.Services.Instagram.InstagramLog.Flush();
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Delete(DataRoot, true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 30) return;
                await Task.Delay(100);
            }
        }
    }
}

// Each registered suite runs through here, so a suite that fails is named and the suites after it still run, their
// results not hidden by it. A later suite that shared state with the
// failed one may fail in turn, which is why the run's end repeats the first failure.
internal static class Suite
{
    public static readonly List<string> Failed = [];
    // How long each suite and top-level check took, for the run's end to name the slowest. The harness is part of every
    // release, so a suite that starts sitting through a real timer should show up the first time it does.
    public static readonly List<(string Name, TimeSpan Took)> Timings = [];
    public static readonly System.Diagnostics.Stopwatch Wall = System.Diagnostics.Stopwatch.StartNew();

    public static async Task Run(Func<Task> run, [CallerArgumentExpression(nameof(run))] string name = "")
    {
        if (!Only.Runs(name)) return;
        var started = Wall.Elapsed;
        try { await run(); }
        catch (Exception ex) { Failed.Add(name); Console.WriteLine($"FAIL (suite) {name}: {ex.GetType().Name} {HarnessIsolation.Where(ex)}"); }
        finally { Timings.Add((name.Replace(".RunAsync", "").Replace(".Run", ""), Wall.Elapsed - started)); }
    }

    // One line: the whole run's time and its slowest parts. TIME lines are not PASS lines, so they count toward
    // nothing.
    public static string Summary(int count = 8) =>
        $"TIME {Wall.Elapsed.TotalSeconds:0.0} s; longest check {HarnessIsolation.Passes.Longest.Took.TotalSeconds:0.0} s; slowest: " + string.Join(", ", Timings.OrderByDescending(timing => timing.Took).Take(count)
            .Select(timing => $"{timing.Name} {timing.Took.TotalSeconds:0.0} s"));

    public static Task Run(Action run, [CallerArgumentExpression(nameof(run))] string name = "") =>
        Run(() => { run(); return Task.CompletedTask; }, name);
}

// `--only <words>` runs just the suites and top-level checks whose name holds one of the comma-separated words, case
// ignored (`--only Instagram,Receipt`), for working on one area. Such a run is never a release check: it ends with ONLY
// and what matched, not ALL, and it fails when nothing matched rather than passing with nothing run.
internal static class Only
{
    public static string[] Words { get; private set; } = [];
    public static bool Active => Words.Length > 0;
    public static readonly List<string> Matched = [];

    public static void Parse(string[] args)
    {
        var at = Array.IndexOf(args, "--only");
        if (at < 0) return;
        if (at + 1 >= args.Length || args[at + 1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException("--only needs the words to match, e.g. --only Instagram,Receipt");
        Words = args[at + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static bool Runs(string name)
    {
        if (!Active) return true;
        if (!Words.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase))) return false;
        Matched.Add(name);
        return true;
    }
}

// The suites keep their own counters and print their own PASS lines, and none returns a count, so the run's total is
// counted where every one of them ends up: the PASS lines written to standard output.
//
// It also times each check, as the time since the PASS or FAIL line before it, since that is the only mark every suite
// leaves. Unchecked, the run grew from about 60 s to 410 s in eleven days, nearly all of the growth checks sitting
// through the app's real timers (12 s of outbox lookups, the protocol client's 12 s cancel grace), and nothing said so.
// A check over Budget fails the run; the fix is the timer's property set short in the check (Quick.cs), not a
// larger budget.
internal sealed class PassCounter(TextWriter inner) : TextWriter
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);
    // Checks whose time is work rather than a timer, each with a limit of its own, by the start of its PASS line.
    static readonly (string Check, TimeSpan Budget)[] Allowances = [];
    public static TimeSpan BudgetFor(string line) =>
        Allowances.FirstOrDefault(allowance => line.StartsWith("PASS " + allowance.Check, StringComparison.Ordinal)) is { Check: not null } allowed ? allowed.Budget : Budget;
    int passes;
    readonly object timing = new();
    long previous = System.Diagnostics.Stopwatch.GetTimestamp();
    public int Count => Volatile.Read(ref passes);
    // The first check's time counts from here, not from start, so a wait for another run's lock (HarnessLock) isn't
    // billed to it.
    public void Restart() { lock (timing) previous = System.Diagnostics.Stopwatch.GetTimestamp(); }
    public volatile string? Tag;
    public List<(string Line, TimeSpan Took)> Slow { get; } = [];
    public (string Line, TimeSpan Took) Longest { get; private set; } = ("", TimeSpan.Zero);
    public override System.Text.Encoding Encoding => inner.Encoding;
    public override void Write(char value) => inner.Write(value);
    public override void Write(char[] buffer, int index, int count) => inner.Write(buffer, index, count);
    public override void Write(string? value) => inner.Write(value);
    public override void WriteLine(string? value)
    {
        if (value is not null && value.StartsWith("PASS ", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref passes);
            // The protocol suites run a second time over a real pipe; their lines say so.
            if (Tag is { } tag) value = "PASS " + tag + " " + value[5..];
        }
        if (value is not null && (value.StartsWith("PASS ", StringComparison.Ordinal) || value.StartsWith("FAIL ", StringComparison.Ordinal)))
            lock (timing)
            {
                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                var took = System.Diagnostics.Stopwatch.GetElapsedTime(previous, now);
                previous = now;
                var line = value.Length > 140 ? value[..137] + "..." : value;
                if (took > Longest.Took) Longest = (line, took);
                if (took > BudgetFor(value)) Slow.Add((line, took));
            }
        inner.WriteLine(value);
    }
    public override void Flush() => inner.Flush();
}
