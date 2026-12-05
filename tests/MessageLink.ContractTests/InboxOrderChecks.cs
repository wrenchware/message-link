using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// The one rule for where a conversation sits in the list: the table of cases in Fixtures/inbox-order-cases.json, which the phone's InboxOrderTest
// holds its own rule to, and the window's list asking it.
internal static class InboxOrderChecks
{
    public static async Task RunAsync()
    {
        var path = Path.Combine(TestKit.AppSourceRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "inbox-order-cases.json");
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var cases = file.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        Check(cases.Length >= 10, "the table is there");
        foreach (var item in cases)
        {
            var name = item.GetProperty("name").GetString()!;
            var rows = item.GetProperty("rows").EnumerateArray().ToArray();
            var ranks = rows.Where(r => r.TryGetProperty("pinRank", out _)).ToDictionary(r => r.GetProperty("id").GetString()!, r => r.GetProperty("pinRank").GetInt32());
            var promoted = item.TryGetProperty("promoted", out var p) ? p.GetString() : null;
            var order = InboxOrder.Of(rows.Select(Row), id => ranks.GetValueOrDefault(id, int.MaxValue), promoted).Select(c => c.Id).ToArray();
            var expect = item.GetProperty("expect").EnumerateArray().Select(e => e.GetString()!).ToArray();
            Check(order.SequenceEqual(expect), $"\"{name}\" gave {string.Join(", ", order)}");
        }
        Console.WriteLine($"PASS Inbox order: {cases.Length} cases, pinned, then the conversation New chat opened, then newest, equal times by id (the phone holds the same table)");

        // The window's list asks the rule: equal times by id, and a conversation opened from New chat first until another one is opened.
        var at = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var c = Chat("google-direct:c", at);
        var a = Chat("google-direct:a", at);
        var b = Chat("google-direct:b", at);
        var old = Chat("google-direct:old", at.AddYears(-2));
        using var model = new ChatListViewModel(new Reader(c, old, a, b));
        await model.RefreshCommand.ExecuteAsync(null);
        string Shown() => string.Join(", ", model.Chats.Select(item => item.Chat.Id));
        Check(Shown() == "google-direct:a, google-direct:b, google-direct:c, google-direct:old", $"the list showed {Shown()}");
        model.PromoteChat(old);
        Check(Shown() == "google-direct:old, google-direct:a, google-direct:b, google-direct:c", $"after New chat the list showed {Shown()}");
        model.ReleasePromotion(b.Id);
        Check(Shown() == "google-direct:a, google-direct:b, google-direct:c, google-direct:old", $"after another was opened the list showed {Shown()}");
        Console.WriteLine("PASS Inbox order: the window's list orders by the rule, the conversation New chat opened first until another is opened");

        // Archived or marked spam, here or from another device, the conversation New chat opened leaves Inbox as any other does.
        model.PromoteChat(old);
        model.ApplyLocalSetting(old.Id, ChatSetting.Archived, true);
        Check(Shown() == "google-direct:a, google-direct:b, google-direct:c", $"after archiving it here the list showed {Shown()}");
        model.ApplyLocalSetting(old.Id, ChatSetting.Archived, false);
        Check(Shown() == "google-direct:a, google-direct:b, google-direct:c, google-direct:old", $"after unarchiving it the list showed {Shown()}");
        model.PromoteChat(old);
        model.ApplyLocalSetting(old.Id, ChatSetting.Spam, true);
        Check(Shown() == "google-direct:a, google-direct:b, google-direct:c", $"after marking it spam the list showed {Shown()}");
        var reader = new Reader(c, old, a, b);
        using var elsewhere = new ChatListViewModel(reader);
        await elsewhere.RefreshCommand.ExecuteAsync(null);
        elsewhere.PromoteChat(old);
        reader.Replace(old with { IsArchived = true });
        await elsewhere.RefreshCommand.ExecuteAsync(null);
        string ShownElsewhere() => string.Join(", ", elsewhere.Chats.Select(item => item.Chat.Id));
        Check(ShownElsewhere() == "google-direct:a, google-direct:b, google-direct:c", $"after another device archived it the list showed {ShownElsewhere()}");
        Console.WriteLine("PASS Inbox order: archiving the conversation New chat opened, or marking it spam, here or elsewhere, takes it out of Inbox");
    }

    // A row's unsent, a send made here that did not go, has no part in the PC's row: the list reads the server's summary, whose time such a send
    // never moves. The phone draws one in the conversation's messages and leaves it out of the time.
    private static ChatSummary Row(JsonElement row)
    {
        var time = row.GetProperty("time");
        var at = time.ValueKind == JsonValueKind.Null ? (DateTimeOffset?)null
            : DateTimeOffset.Parse(time.GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        return Chat(row.GetProperty("id").GetString()!, at) with { IsPinned = row.TryGetProperty("pinned", out var pinned) && pinned.GetBoolean() };
    }

    private static ChatSummary Chat(string id, DateTimeOffset? at) =>
        new(id, "google-direct", "Synthetic " + id, "Google Messages", "single", at, 0, false, false, false, false, null, null, [], null, null,
            ChatCapabilities.Unknown, [new("person", "Synthetic")], 1);

    private sealed class Reader(params ChatSummary[] chats) : IChatReader
    {
        public void Replace(ChatSummary chat) => chats = [.. chats.Select(c => c.Id == chat.Id ? chat : c)];
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(chats, false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chats.Single(chat => chat.Id == chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at InboxOrderChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
