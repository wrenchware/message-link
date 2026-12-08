using System.Globalization;
using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// Which members a read of a merged conversation reaches: the table of cases in Fixtures/merge-read-cases.json, which the phone's MergedConversationTest
// holds its own rule to, asked of MergedConversations as its row asks it, over the members the list has shown once the read has gone through the texts.
// The table's upTo (the message each member is read up to) is the phone's and the car's alone: the PC reads what its window shows.
internal static class MergeReadChecks
{
    private static readonly DateTimeOffset At = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
    private static readonly MessageDelivery NoDelivery = new(null, null, null, null, new Dictionary<string, bool?>());

    public static Task RunAsync()
    {
        var path = Path.Combine(TestKit.AppSourceRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "merge-read-cases.json");
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var cases = file.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        Check(cases.Length >= 15, "the table is there");
        foreach (var item in cases)
        {
            var name = item.GetProperty("name").GetString()!;
            var listed = item.GetProperty("members").EnumerateArray().Where(m => !m.TryGetProperty("listed", out var l) || l.GetBoolean()).Select(Member).ToArray();
            var through = MergedConversations.TextsReadThrough(listed);
            var reached = listed.Where(m => !MergedConversations.LeftByRead(m, through)).Select(m => m.Title).ToArray();
            var expect = item.GetProperty("expect").GetProperty("reached").EnumerateArray().Select(n => n.GetString()!).ToArray();
            Check(reached.SequenceEqual(expect), $"\"{name}\" reached {string.Join(", ", reached)}");
        }
        Console.WriteLine($"PASS Merge read: {cases.Length} cases, which members a merged conversation's read reaches (the phone and the car hold the same table)");
        return Task.CompletedTask;
    }

    // A member as the read finds it: every text read through (MergedConversations counts a read text toward how far the merge is read).
    private static ChatSummary Member(JsonElement source)
    {
        var name = source.GetProperty("name").GetString()!;
        var call = source.TryGetProperty("call", out var kind) ? kind.GetString() : null;
        var id = call is not null ? "gvoice:case:c." + name : "google-direct:case-" + name;
        var activity = source.TryGetProperty("at", out var at) ? DateTimeOffset.Parse(at.GetString()!, CultureInfo.InvariantCulture) : At;
        var preview = new ChatMessage("m-" + name, id, "person-" + name, null, activity, "0001", call is null ? "Synthetic words" : null, call is null ? "text" : "system",
            false, false, false, null, null, [], [], NoDelivery) { CallKind = call };
        return new(id, "case", name, call is null ? "Google Messages" : "Google Voice", "single", activity, 0, false, false, false, false, null, preview, [], null, null,
            ChatCapabilities.Unknown, [new("person-" + name, "Synthetic " + name)], 1,
            IsSpam: source.TryGetProperty("spam", out var spam) && spam.GetBoolean(), IsCallHistory: call is not null);
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at MergeReadChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
