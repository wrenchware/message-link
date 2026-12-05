using System.Diagnostics;
using System.Text;
using System.Text.Json;

// How a run goes. By default a coordinator holds the PC's lock (HarnessLock), splits the catalogue (SuiteCatalogue)
// into shards by measured time, largest first, and starts each shard as a copy of this harness with its own temporary
// folder and data root; it then adds up their PASS counts, FAIL and SLOW lines and timings into the one result.
// `--serial` runs the whole catalogue in this process, one suite after another, for chasing an ordering or load
// problem. Either way the run ends with one ALL line and one pass record, or with what failed.
//
// Suites never run at once inside one process: several swap process-wide hooks around themselves (ProtocolRig, the
// protocol client's cancel grace, the helpers' counters, diagnostics, preferences), and PassCounter times a check as
// the gap since the line before it. Separate processes share none of that.
internal static class HarnessRun
{
    // A shard that runs this long has hung; it is ended and its suites named. The longest share is about 90 s.
    private static readonly TimeSpan ShardLimit = TimeSpan.FromMinutes(15);

    public static async Task<int> RunAsync(string[] args)
    {
        Only.Parse(args);
        if (Value(args, "--shard") is { } list)
            return await ShardAsync(list, Value(args, "--shard-result") ?? throw new ArgumentException("--shard needs --shard-result"));
        HarnessLock.Take();
        Suite.Wall.Restart();
        // Which build this is, so a run shows it is the binary just built and not a stale second output folder that
        // `--no-build` ran (building the test project on its own can write one).
        Console.WriteLine($"Harness built {File.GetLastWriteTimeUtc(typeof(HarnessIsolation).Assembly.Location):u}");
        if (Only.Active) Console.WriteLine($"ONLY suites and checks naming: {string.Join(", ", Only.Words)}");
        var chosen = SuiteCatalogue.Chosen();
        var serial = args.Contains("--serial", StringComparer.Ordinal);
        var outcome = serial ? await SerialAsync(chosen) : await ShardedAsync(chosen, ShardCount(args));
        await HarnessIsolation.RemoveAsync();
        return Finish(outcome, chosen, serial, args.Contains("--times", StringComparer.Ordinal));
    }

    private static async Task<Outcome> SerialAsync(IReadOnlyList<CatalogueEntry> chosen)
    {
        foreach (var entry in chosen) await Suite.RunAsync(entry);
        return Outcome.OfThisProcess();
    }

    // One shard's share, started by the coordinator: the named suites in catalogue order, then what happened, written
    // where the coordinator reads it. No lock: the coordinator holds it for the whole PC.
    private static async Task<int> ShardAsync(string listFile, string resultFile)
    {
        HarnessIsolation.Passes.Restart();
        foreach (var name in await File.ReadAllLinesAsync(listFile)) await Suite.RunAsync(SuiteCatalogue.Named(name));
        await HarnessIsolation.RemoveAsync();
        await File.WriteAllTextAsync(resultFile, JsonSerializer.Serialize(Outcome.OfThisProcess()));
        return 0;
    }

    // ---- The coordinator ----

    // A third of the cores ran five shards on 16 with no SLOW line; more shards fight over the cores, and the 5 s budget
    // and the checks that assert elapsed times measure wall time.
    private static int ShardCount(string[] args) =>
        Value(args, "--shards") is { } given ? int.Parse(given, System.Globalization.CultureInfo.InvariantCulture)
            : Math.Clamp(Environment.ProcessorCount / 3, 2, 8);

    private static async Task<Outcome> ShardedAsync(IReadOnlyList<CatalogueEntry> chosen, int count)
    {
        var shards = Plan(chosen, count);
        Say($"SHARDS {shards.Count} processes for {chosen.Count} suites; the longest share measured {shards.Max(share => share.Sum(entry => entry.Seconds)):0} s");
        var outcomes = await Task.WhenAll(shards.Select((share, index) => RunShardAsync(index + 1, share)));
        return Outcome.Combine([Outcome.OfThisProcess(), .. outcomes]);
    }

    /// <summary>The suites in shares of about equal measured time: each one that must have a process to itself in its
    /// own, the rest largest first into whichever share is shortest so far. Each share runs in catalogue
    /// order.</summary>
    internal static List<List<CatalogueEntry>> Plan(IReadOnlyList<CatalogueEntry> chosen, int count)
    {
        var alone = chosen.Where(entry => entry.Alone).Select(entry => new List<CatalogueEntry> { entry }).ToList();
        var rest = chosen.Where(entry => !entry.Alone).ToList();
        var shares = Enumerable.Range(0, Math.Min(Math.Max(1, count - alone.Count), rest.Count)).Select(_ => new List<CatalogueEntry>()).ToList();
        foreach (var entry in rest.OrderByDescending(entry => entry.Seconds))
            shares.MinBy(share => share.Sum(other => other.Seconds))!.Add(entry);
        var order = chosen.Select((entry, index) => (entry, index)).ToDictionary(pair => pair.entry, pair => pair.index);
        return [.. alone, .. shares.Select(share => share.OrderBy(entry => order[entry]).ToList())];
    }

    private static async Task<Outcome> RunShardAsync(int number, List<CatalogueEntry> share)
    {
        // The shard's %TEMP% is a folder of its own, so the suites that look through %TEMP% by pattern
        // (ProtocolMediaChecks, HermesSetupScriptChecks) see only their own shard's files, and so does every process a
        // suite starts. Its name is short: a relay's Unix socket path under it must stay within 108 characters.
        var folder = Path.Combine(Path.GetTempPath(), "mls" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        var list = Path.Combine(folder, "suites.txt");
        var result = Path.Combine(folder, "result.json");
        await File.WriteAllLinesAsync(list, share.Select(entry => entry.Name));
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // Started as `dotnet <dll>` rather than through the harness's own executable.
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(HarnessRun).Assembly.Location);
        foreach (var argument in new[] { "--shard", list, "--shard-result", result }) start.ArgumentList.Add(argument);
        if (Only.Active) { start.ArgumentList.Add("--only"); start.ArgumentList.Add(string.Join(",", Only.Words)); }
        start.Environment["TMP"] = folder;
        start.Environment["TEMP"] = folder;
        string? ended = null;
        Outcome? outcome = null;
        // The suites the shard has said it finished (its SUITE lines), for naming what a crash cut short.
        var finished = new List<string>();
        try
        {
            using var process = Process.Start(start)!;
            var output = ForwardAsync(process.StandardOutput, finished);
            var error = ForwardAsync(process.StandardError, null);
            using (var limit = new CancellationTokenSource(ShardLimit))
                try { await process.WaitForExitAsync(limit.Token); }
                catch (OperationCanceledException)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                    ended = $"ran over {ShardLimit.TotalMinutes:0} minutes and was ended";
                }
            await Task.WhenAll(output, error);
            // Both a whole result and a clean exit: a background thread that throws after the result is written still ends
            // the shard with an error, as it would end a serial run before its ALL line.
            if (ended is null && process.ExitCode == 0 && File.Exists(result)) outcome = JsonSerializer.Deserialize<Outcome>(await File.ReadAllTextAsync(result));
            ended ??= $"exited with code {process.ExitCode}";
        }
        catch (Exception ex) when (ex is IOException or JsonException or System.ComponentModel.Win32Exception)
        {
            ended = $"could not be run ({ex.GetType().Name}: {ex.Message})";
        }
        finally { await HarnessIsolation.DeleteAsync(folder); }
        var missing = share.Select(entry => entry.Name).Except(outcome?.Ran ?? finished).ToList();
        if (outcome is not null && missing.Count == 0) return outcome;
        // A shard that crashed, hung or lost suites fails the run, naming the suite it was in and every one after it.
        var failure = outcome is null
            ? (missing.Count == 0 ? $"shard {number} {ended} after its suites finished"
                : $"shard {number} {ended} during {missing[0]}; never finished: {string.Join(", ", missing)}")
            : $"shard {number} did not run every suite of its share; never finished: {string.Join(", ", missing)}";
        Say("FAIL (" + failure + ")");
        outcome ??= new Outcome { Ran = finished };
        outcome.Failed.Add(failure);
        return outcome;
    }

    // A shard's lines go straight to the output: they are counted and timed in the shard that wrote them.
    private static async Task ForwardAsync(StreamReader reader, List<string>? finished)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            Say(line);
            if (finished is not null && Suite.Finished(line) is { } name) lock (finished) finished.Add(name);
        }
    }

    private static void Say(string line) => HarnessIsolation.Passes.Inner.WriteLine(line);

    // ---- The run's end ----

    private static int Finish(Outcome outcome, IReadOnlyList<CatalogueEntry> chosen, bool serial, bool times)
    {
        // `--times` lists every suite by how long it took; every run names the slowest few.
        if (times)
            foreach (var timing in outcome.Timings.OrderByDescending(timing => timing.Seconds)) Console.WriteLine($"TIME {timing.Seconds,6:0.00} s {timing.Name}");
        Console.WriteLine($"TIME {Suite.Wall.Elapsed.TotalSeconds:0.0} s; longest check {outcome.Longest.Seconds:0.0} s; slowest: " +
            string.Join(", ", outcome.Timings.OrderByDescending(timing => timing.Seconds).Take(8).Select(timing => $"{timing.Name} {timing.Seconds:0.0} s")));
        // A check over the budget fails the run as a failed check does (PassCounter says why), each named with what it took.
        foreach (var slow in outcome.Slow) Console.WriteLine($"SLOW {slow.Seconds:0.0} s up to: {slow.Name}");
        var unfinished = chosen.Select(entry => entry.Name).Except(outcome.Ran).ToList();
        var failures = outcome.Failed.Concat(unfinished.Select(name => name + " (never finished)")).Distinct().ToList();
        if (failures.Count > 0) Console.WriteLine($"{failures.Count} FAILED, first: {failures[0]}");
        if (outcome.Slow.Count > 0) Console.WriteLine($"{outcome.Slow.Count} SLOW: no check may take over {PassCounter.Budget.TotalSeconds:0} s (PassCounter names the few allowed longer); set the app timer it waits on short (Quick.cs).");
        if (failures.Count > 0 || outcome.Slow.Count > 0) return 1;
        if (Only.Active)
        {
            if (outcome.Matched.Count == 0) { Console.WriteLine($"ONLY {string.Join(",", Only.Words)} matched no suite or check."); return 2; }
            Console.WriteLine($"ONLY {outcome.Passes} checks passed in {outcome.Matched.Count} matched " +
                $"({string.Join(", ", outcome.Matched.Take(8))}{(outcome.Matched.Count > 8 ? ", ..." : "")}); not a full run.");
            return 0;
        }
        // Every PASS line every shard printed; reaching this line also means every suite in the catalogue finished.
        // Without Python the word check and the Hermes scripts were skipped, so tools\Release.ps1 won't take this pass as its own.
        var withoutPython = HermesReportScriptChecks.FindPython(TestKit.AppSourceRoot()) is null ? ", without Python" : "";
        var allPassed = $"ALL {outcome.Passes} checks passed (all {chosen.Count} suites ran, {(serial ? "in one process" : "in shards")}{withoutPython}).";
        Console.WriteLine(allPassed);
        HarnessPassRecord.Write(allPassed);
        return 0;
    }

    private static string? Value(string[] args, string name)
    {
        var at = Array.IndexOf(args, name);
        if (at < 0) return null;
        return at + 1 < args.Length && !args[at + 1].StartsWith("--", StringComparison.Ordinal) ? args[at + 1]
            : throw new ArgumentException(name + " needs a value");
    }
}

internal sealed record Timed(string Name, double Seconds);

// What one process's suites did, in a form a shard writes and the coordinator adds up.
internal sealed class Outcome
{
    public int Passes { get; set; }
    public List<string> Failed { get; set; } = [];
    public List<Timed> Slow { get; set; } = [];
    public List<Timed> Timings { get; set; } = [];
    public List<string> Matched { get; set; } = [];
    public List<string> Ran { get; set; } = [];
    public Timed Longest { get; set; } = new("", 0);

    public static Outcome OfThisProcess() => new()
    {
        Passes = HarnessIsolation.Passes.Count,
        Failed = [.. Suite.Failed],
        Slow = [.. HarnessIsolation.Passes.Slow.Select(slow => new Timed(slow.Line, slow.Took.TotalSeconds))],
        Timings = [.. Suite.Timings.Select(timing => new Timed(timing.Name, timing.Took.TotalSeconds))],
        Matched = [.. Only.Matched],
        Ran = [.. Suite.Ran],
        Longest = new(HarnessIsolation.Passes.Longest.Line, HarnessIsolation.Passes.Longest.Took.TotalSeconds),
    };

    public static Outcome Combine(IReadOnlyList<Outcome> parts) => new()
    {
        Passes = parts.Sum(part => part.Passes),
        Failed = [.. parts.SelectMany(part => part.Failed)],
        Slow = [.. parts.SelectMany(part => part.Slow)],
        Timings = [.. parts.SelectMany(part => part.Timings)],
        Matched = [.. parts.SelectMany(part => part.Matched).Distinct()],
        Ran = [.. parts.SelectMany(part => part.Ran)],
        Longest = parts.Select(part => part.Longest).MaxBy(longest => longest.Seconds)!,
    };
}
