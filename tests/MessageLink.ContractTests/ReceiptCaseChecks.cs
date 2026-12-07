using System.Globalization;
using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// What a conversation claims of its messages: the table of cases in Fixtures/receipt-cases.json, which the phone's ReceiptsTest holds its own rule to,
// asked of the window's rows as the conversation draws them (ReceiptRules.DeriveReadMarks, then MessageRow).
internal static class ReceiptCaseChecks
{
    private static readonly DateTimeOffset At = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    public static Task RunAsync()
    {
        var path = Path.Combine(TestKit.AppSourceRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "receipt-cases.json");
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var chats = file.RootElement.GetProperty("chats").EnumerateObject().ToDictionary(c => c.Name, c => Chat(c.Name, c.Value));
        var cases = file.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        Check(cases.Length >= 25, "the table is there");
        foreach (var item in cases)
        {
            var name = item.GetProperty("name").GetString()!;
            var chat = chats[item.GetProperty("chat").GetString()!];
            var messages = ReceiptRules.DeriveReadMarks([.. item.GetProperty("messages").EnumerateArray().Select((m, i) => Message(chat, m, i))]);
            var loaded = messages.ToDictionary(m => m.Id);
            ChatMessage? previous = null;
            foreach (var message in messages)
            {
                var row = MessageRow.Derive(message, previous, chat, loaded);
                previous = message;
                var expect = item.GetProperty("expect").GetProperty(message.Id);
                var stage = expect.GetProperty("status").GetString() ?? "";
                Check(row.ReceiptStage == stage, $"\"{name}\" {message.Id} said \"{row.ReceiptStage}\"");
                var readBy = expect.GetProperty("readBy").EnumerateArray().Select(e => e.GetString()!).ToArray();
                Check(row.ReadBy.Select(f => f.ParticipantId).Order(StringComparer.Ordinal).SequenceEqual(readBy),
                    $"\"{name}\" {message.Id} placed {string.Join(", ", row.ReadBy.Select(f => f.ParticipantId))}");
            }
        }
        Console.WriteLine($"PASS Receipt cases: {cases.Length} cases, a message's status and the readers' faces under it (the phone holds the same table)");
        return Task.CompletedTask;
    }

    private static ChatSummary Chat(string name, JsonElement source)
    {
        var people = source.GetProperty("participants").EnumerateArray()
            .Select(p => new ChatParticipant(p.GetProperty("id").GetString()!, p.GetProperty("name").GetString()!, IsSelf: Flag(p, "self") ? true : null)).ToArray();
        var receipts = source.TryGetProperty("readReceipts", out var r) ? r.GetBoolean() : (bool?)null;
        var count = source.TryGetProperty("participantCount", out var c) ? c.GetInt32() : people.Length;
        return new("case:" + name, "case", "Synthetic " + name, "Synthetic", source.GetProperty("type").GetString()!, At, 0, false, false, false, false, null, null, [],
            null, null, ChatCapabilities.Unknown with { ReadReceipts = receipts }, people, count);
    }

    private static ChatMessage Message(ChatSummary chat, JsonElement source, int index)
    {
        var from = source.TryGetProperty("from", out var f) ? f.GetString()! : "me";
        var seenBy = source.TryGetProperty("seenBy", out var s) ? s.EnumerateObject().ToDictionary(p => p.Name, p => (bool?)p.Value.GetBoolean()) : [];
        var mark = source.TryGetProperty("readMark", out var m) ? m.EnumerateArray().Select(e => e.GetString()!).ToArray() : null;
        var delivery = new MessageDelivery(source.TryGetProperty("sendState", out var state) ? state.GetString() : null,
            source.TryGetProperty("delivered", out var d) ? d.GetInt32() : null, source.TryGetProperty("seen", out var seen) ? seen.GetBoolean() : null, null, seenBy)
        { ReadMark = mark };
        return new(source.GetProperty("id").GetString()!, chat.Id, from, null, At.AddSeconds(index), index.ToString("D4", CultureInfo.InvariantCulture), "Synthetic words",
            source.TryGetProperty("type", out var type) ? type.GetString() : "text", from == "me", Flag(source, "deleted"), false, null, null, [], [], delivery);
    }

    private static bool Flag(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.GetBoolean();

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ReceiptCaseChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
