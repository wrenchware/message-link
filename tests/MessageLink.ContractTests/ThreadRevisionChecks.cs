using System.Runtime.CompilerServices;
using System.Text.Json;
using MessageLink.Protocol;

// The one rule for whether a thread copy takes a change: the table of cases in Fixtures/thread-copy-cases.json, which the
// phone's WholeHistoryTest holds its own rule to, held here to ThreadRevision, the rule every copy on the PC takes changes by.
internal static class ThreadRevisionChecks
{
    public static void Run()
    {
        var path = Path.Combine(TestKit.AppSourceRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "thread-copy-cases.json");
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var changes = file.RootElement.GetProperty("changes").EnumerateArray().ToArray();
        var answers = file.RootElement.GetProperty("answers").EnumerateArray().ToArray();
        Check(changes.Length >= 15 && answers.Length >= 4, "the table is there");
        foreach (var item in changes)
        {
            var name = item.GetProperty("name").GetString()!;
            var copy = item.GetProperty("copy").GetString();
            var c = item.GetProperty("change");
            var change = new HistoryChange("chat", c.GetProperty("from").GetString()!, c.GetProperty("to").GetString()!, [], [],
                Reset: c.TryGetProperty("reset", out var reset) && reset.GetBoolean(), Truncated: c.TryGetProperty("truncated", out var truncated) && truncated.GetBoolean());
            var take = ThreadRevision.Take(copy, change);
            var expected = item.GetProperty("take").GetString();
            Check(take.ToString().Equals(expected, StringComparison.OrdinalIgnoreCase), $"{name}: {take}, not {expected}");
            if (take == ChangeTake.Follows) Check(ThreadRevision.After(copy, change) == item.GetProperty("after").GetString(), $"{name}: after");
        }
        foreach (var item in answers)
        {
            var name = item.GetProperty("name").GetString()!;
            Check(ThreadRevision.Ahead(item.GetProperty("copy").GetString(), item.GetProperty("answer").GetString()!) == item.GetProperty("ahead").GetBoolean(), name);
        }
        // Every copy on the PC takes changes by it: the copies follow the one rule, and nothing else compares revisions.
        var copies = File.ReadAllText(Path.Combine(TestKit.AppSourceRoot(), "src", "MessageLink.Protocol", "ThreadCopies.cs"));
        Check(copies.Contains("ThreadRevision.Take(", StringComparison.Ordinal), "the copies take changes by a rule of their own");
        Console.WriteLine($"PASS A thread copy takes a change by the one table the phone holds too ({changes.Length} changes, {answers.Length} sync answers)");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ThreadRevisionChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
