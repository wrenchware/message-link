using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// The one rule for which view lists a conversation: the table of cases in Fixtures/inbox-view-cases.json, which the phone's InboxViewsTest holds its
// own rule to, and the window's list asking it.
internal static class InboxViewChecks
{
    public static async Task RunAsync()
    {
        var path = Path.Combine(TestKit.AppSourceRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "inbox-view-cases.json");
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var cases = file.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        Check(cases.Length >= 15, "the table is there");
        foreach (var item in cases)
        {
            var name = item.GetProperty("name").GetString()!;
            var scope = item.GetProperty("view").GetString() switch
            {
                "Inbox" => InboxScope.Inbox, "Unread" => InboxScope.Unread, "Archive" => InboxScope.Archived, "Spam" => InboxScope.Spam,
                "Drafts" => InboxScope.Drafts, var other => throw new Exception($"\"{name}\" names no view {other}"),
            };
            var label = item.TryGetProperty("label", out var l) ? l.GetString() : null;
            var rows = item.GetProperty("rows").EnumerateArray().ToArray();
            // The conversation New chat opened, read by the list once as it stood then, and again as it stands now.
            var promotion = item.TryGetProperty("promoted", out var p) ? new InboxViews.Promotion(p.GetString()!) : null;
            if (item.TryGetProperty("promotedWas", out var was))
                promotion = promotion?.After(was.GetProperty("archived").GetBoolean(), was.GetProperty("spam").GetBoolean());
            if (rows.Select(Row).FirstOrDefault(c => c.Id == promotion?.Id) is { } promoted) promotion = promotion!.After(promoted.IsArchived, promoted.IsSpam);
            var held = item.TryGetProperty("held", out var h) ? h.GetString() : null;
            var searching = item.TryGetProperty("searching", out var s) && s.GetBoolean();
            var listed = rows.Where(row => InboxViews.Lists(Row(row), scope, Flag(row, "draft"), label is null || Labels(row).Contains(label), promotion?.Id, held, searching))
                .Select(row => row.GetProperty("id").GetString()!).ToArray();
            var expect = item.GetProperty("expect").EnumerateArray().Select(e => e.GetString()!).ToArray();
            Check(listed.SequenceEqual(expect), $"\"{name}\" listed {string.Join(", ", listed)}");
        }
        Console.WriteLine($"PASS Inbox views: {cases.Length} cases, which of Inbox, Unread, Archived, Spam, Drafts and a label lists a conversation (the phone holds the same table)");

        // The window's list asks the rule: a conversation New chat reopened from Archive is first in Inbox, and archived again it leaves.
        var at = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var a = Chat("google-direct:a", at);
        var old = Chat("google-direct:old", at.AddYears(-2)) with { IsArchived = true };
        var reader = new Reader(a, old);
        using var model = new ChatListViewModel(new InboxState(reader));
        await model.RefreshCommand.ExecuteAsync(null);
        string Shown() => string.Join(", ", model.Chats.Select(item => item.Chat.Id));
        Check(Shown() == "google-direct:a", $"the list showed {Shown()}");
        model.PromoteChat(old);
        Check(Shown() == "google-direct:old, google-direct:a", $"after New chat the list showed {Shown()}");
        model.Inbox.ApplyLocalSetting(old.Id, ChatSetting.Archived, false);
        model.Inbox.ApplyLocalSetting(old.Id, ChatSetting.Archived, true);
        Check(Shown() == "google-direct:a", $"after bringing it back and archiving it again the list showed {Shown()}");
        model.Scope = InboxScope.Archived;
        Check(Shown() == "google-direct:old", $"Archived showed {Shown()}");
        model.Scope = InboxScope.Inbox;
        model.PromoteChat(old);
        reader.Replace(old with { IsSpam = true });
        await model.RefreshCommand.ExecuteAsync(null);
        Check(Shown() == "google-direct:a", $"after another device marked it spam the list showed {Shown()}");
        Console.WriteLine("PASS Inbox views: the window's list lists by the rule, the conversation New chat reopened from Archive in Inbox until archived or marked spam again");
    }

    private static bool Flag(JsonElement row, string name) => row.TryGetProperty(name, out var value) && value.GetBoolean();
    private static string[] Labels(JsonElement row) =>
        row.TryGetProperty("labels", out var labels) ? [.. labels.EnumerateArray().Select(label => label.GetString()!)] : [];

    private static ChatSummary Row(JsonElement row) => Chat(row.GetProperty("id").GetString()!, null) with
    {
        IsArchived = Flag(row, "archived"), IsSpam = Flag(row, "spam"), UnreadCount = row.TryGetProperty("unread", out var unread) ? unread.GetInt32() : 0,
    };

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
        if (!value) throw new Exception($"Assertion failed at InboxViewChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
