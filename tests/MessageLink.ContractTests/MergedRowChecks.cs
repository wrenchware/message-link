using System.Globalization;
using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// A merged conversation's row: the table of cases in Fixtures/merged-row-cases.json, which the phone's MergedRowTest and the car's
// CarConversationsTest hold their own rule to, asked of MergedConversations as the window's list asks it (each member shown first).
internal static class MergedRowChecks
{
    private static readonly DateTimeOffset At = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
    private static readonly MessageDelivery NoDelivery = new(null, null, null, null, new Dictionary<string, bool?>());

    public static async Task RunAsync()
    {
        var path = Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "merged-row-cases.json");
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var cases = file.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        Check(cases.Length >= 20, "the table is there");
        var edited = 0;
        foreach (var item in cases)
        {
            var name = item.GetProperty("name").GetString()!;
            var members = item.GetProperty("members").EnumerateArray().Select(m => (Name: m.GetProperty("name").GetString()!, Chat: Member(m), ReadHere: Time(m, "readHere"))).ToArray();
            // How the members came to be the merge's: added after the rest were merged, or merged and taken out again.
            var edits = item.TryGetProperty("edits", out var listed) ? listed.EnumerateArray().ToArray() : [];
            var added = edits.Where(e => e.TryGetProperty("added", out _)).Select(e => e.GetProperty("added").GetString()!).ToHashSet(StringComparer.Ordinal);
            var removed = edits.Where(e => e.TryGetProperty("removed", out _)).Select(e => Member(e.GetProperty("removed"))).ToArray();
            var merges = new MergedConversations(new PrivateState(new MemoryState(), new FakeTokens(TestKit.LocalKey)));
            // Merged as the service listed them; spam is the service's filing since, which no merge is refused for.
            var id = await merges.MergeAsync("Synthetic merge", [.. members.Where(m => !added.Contains(m.Name)).Select(m => m.Chat with { IsSpam = false }),
                .. removed.Select(chat => chat with { IsSpam = false })]);
            if (item.TryGetProperty("merge", out var merge) && Flag(merge, "markedUnread")) await merges.SetAsync(id, group => group with { MarkedUnread = true });
            foreach (var edit in edits)
            {
                if (edit.TryGetProperty("added", out var joins)) await merges.AddMembersAsync(id, [members.Single(m => m.Name == joins.GetString()).Chat with { IsSpam = false }]);
                else await merges.RemoveMemberAsync(id, Member(edit.GetProperty("removed")).Id);
            }
            if (edits.Length > 0) edited++;
            Check(merges.Find(id)!.Members.Select(m => m.Id).Order().SequenceEqual(members.Select(m => m.Chat.Id).Order()), $"\"{name}\" holds its members");
            var readHere = members.ToDictionary(m => m.Chat.Id, m => m.ReadHere);
            ChatSummary Present(ChatSummary chat) => ShownUnread.Present(chat, readHere.GetValueOrDefault(chat.Id), null);
            // What was taken out is listed on its own again beside the merge.
            var row = merges.Project([.. members.Select(m => Present(m.Chat)), .. removed.Select(Present)], Present).Single(c => c.Id == id);
            var expect = item.GetProperty("expect");
            Check(row.UnreadCount == expect.GetProperty("count").GetInt32(), $"\"{name}\" counted {row.UnreadCount}");
            Check(ShownUnread.CountsShown(row) == expect.GetProperty("counted").GetBoolean(), $"\"{name}\" counted among the unread: {ShownUnread.CountsShown(row)}");
            Check(row.LastActivity == Time(expect, "lastActivity"), $"\"{name}\" dated {row.LastActivity:O}");
        }
        Check(edited >= 4, "membership edits are in the table");
        Console.WriteLine($"PASS Merged row: {cases.Length} cases ({edited} reached by adding or taking out members), a merged conversation's unread count, whether it counts and its time (the phone and the car hold the same table)");
    }

    private static ChatSummary Member(JsonElement source)
    {
        var name = source.GetProperty("name").GetString()!;
        var call = source.TryGetProperty("call", out var kind) ? kind.GetString() : null;
        var shape = source.TryGetProperty("preview", out var p) ? p.GetString() : null;
        var (id, network) = call is not null ? ("gvoice:case:c." + name, "Google Voice")
            : shape == "metaAi" ? ("messenger:case:" + name, "Messenger") : ("google-direct:case-" + name, "Google Messages");
        var activity = source.TryGetProperty("at", out var at) ? at.ValueKind == JsonValueKind.Null ? (DateTimeOffset?)null : Parse(at.GetString()!) : At;
        var outgoing = Flag(source, "outgoingLast");
        var sender = shape == "metaAi" ? MetaAiMessages.SenderId : outgoing ? "me" : "person-" + name;
        var text = shape is "blank" or "metaAi" ? null : call is not null ? null : "Synthetic words";
        var preview = new ChatMessage("m-" + name, id, sender, null, activity ?? At, "0001", text, call is null ? "text" : "system", outgoing, shape == "deleted", false,
            null, null, [], [], NoDelivery) { CallKind = call };
        return new(id, "case", "Synthetic " + name, network, "single", activity, source.TryGetProperty("unreadCount", out var unread) ? unread.GetInt32() : 0,
            false, false, false, false, null, preview, [], null, null, ChatCapabilities.Unknown, [new("person-" + name, "Synthetic " + name)], 1,
            IsMarkedUnread: Flag(source, "markedUnread"), IsSpam: Flag(source, "spam"), IsCallHistory: call is not null);
    }

    private static bool Flag(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.GetBoolean();
    private static DateTimeOffset Parse(string at) => DateTimeOffset.Parse(at, CultureInfo.InvariantCulture);
    private static DateTimeOffset? Time(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? Parse(value.GetString()!) : null;

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at MergedRowChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
