using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// What a conversation row's second line says and which time it shows: the table of cases in Fixtures/row-summary-cases.json, which the phone's
// RowSummaryTest holds its own rule to, and the window's row asking the rule.
internal static class RowSummaryChecks
{
    private static readonly MessageDelivery NoDelivery = new(null, null, null, null, new Dictionary<string, bool?>());

    public static Task RunAsync()
    {
        var path = Path.Combine(TestKit.AppSourceRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "row-summary-cases.json");
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var cases = file.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        Check(cases.Length >= 15, "the table is there");
        foreach (var item in cases)
        {
            var name = item.GetProperty("name").GetString()!;
            var group = Flag(item, "group");
            var members = item.TryGetProperty("members", out var m) ? m.EnumerateArray().Select(e => e.GetString()!).ToArray() : [];
            var self = item.TryGetProperty("self", out var me) ? me.GetString() : null;
            // The PC's history never holds a send that did not go or one kept to send later: those are the server's outbox.
            var history = item.GetProperty("messages").EnumerateArray().Where(e => !Flag(e, "notSent") && !Flag(e, "scheduled")).Select(Message).ToArray();
            var newest = RowSummary.Newest(history);
            var chat = new ChatSummary("google-direct:case", "google-direct", "Synthetic", "Google Messages", group ? "group" : "single", Time(item, "lastActivity"), 0,
                false, false, false, false, null, newest, [], null, null, ChatCapabilities.Unknown,
                [.. members.Select((member, i) => new ChatParticipant("p" + i, member, IsSelf: member == self))], members.Length);
            var typing = item.TryGetProperty("typing", out var t) ? ListTyping.Words([.. t.EnumerateArray().Select(e => e.GetString()!)], group) : null;
            var draft = item.TryGetProperty("draft", out var d) ? d.GetString() : null;
            var line = RowSummary.Of(chat, typing, draft);
            var expect = item.GetProperty("expect");
            var kind = expect.GetProperty("kind").GetString() switch
            {
                "typing" => RowSummary.Kind.Typing, "draft" => RowSummary.Kind.Draft, "message" => RowSummary.Kind.Message,
                var other => throw new Exception($"\"{name}\" names no kind {other}"),
            };
            Check(line.Kind == kind && line.Words == expect.GetProperty("words").GetString(), $"\"{name}\" said {line.Kind} \"{line.Words}\"");
            Check(line.Time == Time(expect, "time"), $"\"{name}\" showed {line.Time:O}");
        }
        Console.WriteLine($"PASS Row summary: {cases.Length} cases, a row's line (who is typing, a draft, the newest message, reactions and senders worded) and its time, the list's (the phone holds the same table)");

        // The window's row asks the rule: a draft, then someone typing over it, and the line typing covers kept beneath.
        var at = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var said = Message(JsonDocument.Parse("""{ "id": "a", "text": "See you soon", "at": "2026-12-01T10:00:00Z" }""").RootElement);
        var row = new ChatItemViewModel(new("google-direct:row", "google-direct", "Synthetic", "Google Messages", "single", at, 0, false, false, false, false, null,
            said, [], null, null, ChatCapabilities.Unknown, [new("p", "Synthetic")], 1));
        Check(row.Line == new RowSummary.Line(RowSummary.Kind.Message, "See you soon", at) && row.Covered == row.Line, $"the row said {row.Line}");
        var raised = new List<string>();
        row.PropertyChanged += (_, args) => raised.Add(args.PropertyName ?? "");
        row.SetDraft("Pick up bread");
        Check(row.Line == new RowSummary.Line(RowSummary.Kind.Draft, "Pick up bread", at) && raised.Contains(nameof(row.Line)), $"with a draft the row said {row.Line}");
        row.SetTyping("typing…");
        Check(row.Line == new RowSummary.Line(RowSummary.Kind.Typing, "typing…", at) && row.Covered.Kind == RowSummary.Kind.Draft, $"typing, the row said {row.Line} over {row.Covered}");
        row.SetTyping(null);
        row.SetDraft(null);
        Check(row.Line == row.Covered && row.Line.Words == "See you soon", $"after both the row said {row.Line}");
        Console.WriteLine("PASS Row summary: the window's row draws the rule's line, typing over a draft over the message");
        return Task.CompletedTask;
    }

    private static bool Flag(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.GetBoolean();

    private static DateTimeOffset? Time(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.GetString() is { } at ? DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture) : null;

    private static ChatMessage Message(JsonElement item)
    {
        var id = item.GetProperty("id").GetString()!;
        var chatId = Flag(item, "hermes") ? MessageLink.Core.Services.HermesIds.Chat("case") : "google-direct:case";
        var sender = item.TryGetProperty("sender", out var s) ? s.GetString() : null;
        return new(id, chatId, sender is null ? "" : "sender:" + id, sender, DateTimeOffset.Parse(item.GetProperty("at").GetString()!, System.Globalization.CultureInfo.InvariantCulture),
            id, item.GetProperty("text").GetString(), "text", Flag(item, "outgoing"), false, false, null, null, [], [], NoDelivery);
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at RowSummaryChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
