using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// The one shown-unread rule: the table of cases in Fixtures/shown-unread-cases.json, which the phone's ShownUnreadTest
// holds its own rule to, and the window's counts asking it: muted and archived conversations count, spam does not.
internal static class ShownUnreadChecks
{
    private static readonly DateTimeOffset At = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        var path = Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "shown-unread-cases.json");
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var cases = file.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        Check(cases.Length >= 20, "the table is there");
        foreach (var item in cases)
        {
            var name = item.GetProperty("name").GetString()!;
            var source = item.GetProperty("chat");
            var chat = Chat(name, source);
            var parent = item.TryGetProperty("parent", out var p)
                ? chat with { Id = "merged:" + name, IsMuted = Flag(p, "muted"), IsArchived = Flag(p, "archived"), MemberChatIds = [chat.Id] } : null;
            if (parent is not null) chat = chat with { MergedIntoChatId = parent.Id };
            var verdict = ShownUnread.Of(chat, Time(item, "readHere"), Time(item, "readLocally"), parent, Flag(item, "countsSpam"));
            var expect = item.GetProperty("expect");
            Check(verdict.Count == expect.GetProperty("count").GetInt32() && verdict.Marked == expect.GetProperty("marked").GetBoolean() &&
                verdict.Counted == expect.GetProperty("counted").GetBoolean() && verdict.MayNotify == expect.GetProperty("mayNotify").GetBoolean(),
                $"\"{name}\" gave {verdict}");
            // The row as shown says the same, and asking again of it changes nothing: the counts ask of shown rows.
            var shown = ShownUnread.Present(chat, Time(item, "readHere"), Time(item, "readLocally"));
            var again = ShownUnread.Of(shown, countsSpam: Flag(item, "countsSpam"));
            Check(shown.UnreadCount == verdict.Count && again.Count == verdict.Count && again.Counted == verdict.Counted, $"\"{name}\" shown");
        }
        Console.WriteLine($"PASS Shown unread: {cases.Length} cases, one rule for rows, counts and repeats (the phone holds the same table)");

        // The window's counts: muted and archived counted, spam and a read-here conversation not.
        var plain = Chat("plain", Json("""{ "unreadCount": 1 }"""));
        var muted = Chat("muted", Json("""{ "unreadCount": 1, "muted": true }"""));
        var archived = Chat("archived", Json("""{ "unreadCount": 1, "archived": true }"""));
        var spam = Chat("spam", Json("""{ "unreadCount": 1, "spam": true }"""));
        var readPrivately = Chat("read-privately", Json("""{ "unreadCount": 1 }"""));
        var marks = new ReadHereMarks();
        await marks.EnsureLoadedAsync();
        marks.Mark(readPrivately.Id, At);
        using var model = new ChatListViewModel(new InboxState(new Reader(plain, muted, archived, spam, readPrivately), readHere: marks));
        await model.RefreshCommand.ExecuteAsync(null);
        Check(model.Inbox.UnreadChatCount == 3 && model.Inbox.UnreadChats.Select(c => c.Id).Order(StringComparer.Ordinal)
            .SequenceEqual(new[] { plain.Id, muted.Id, archived.Id }.Order(StringComparer.Ordinal)), $"badge counted {model.Inbox.UnreadChatCount}");
        Check(model.Inbox.UnreadCountFor(null, "Google Messages") == 3, "the Services menu's count");
        Console.WriteLine("PASS Shown unread: the badge, tray and Services counts take in muted and archived conversations, and leave out spam and private reads");

        // A merged row is counted by its members' count as shown: its newest message can be the person's own while a
        // member is still unread.
        var mergedRow = Chat("merged-row", Json("""{ "unreadCount": 1, "outgoingLast": true }""")) with { Id = "merged:row", MemberChatIds = ["a", "b"] };
        Check(ShownUnread.CountsShown(mergedRow) && !ShownUnread.CountsShown(mergedRow with { UnreadCount = 0 }), "a merged row whose newest message is the person's own");
        Console.WriteLine("PASS Shown unread: a merged conversation still unread through a member counts, whoever wrote its newest message");

        // mlink counts spam too, but a spam conversation merged into a person once, through the person.
        var state = new PrivateState(new Store(), new ProfileTokens());
        var merges = new MergedConversations(state);
        var first = Chat("member-one", Json("""{ "unreadCount": 1 }"""));
        var second = Chat("member-two", Json("""{ "unreadCount": 1 }"""));
        await merges.MergeAsync("Synthetic person", [first, second]);
        IReadOnlyList<ChatSummary> loaded = [first, second with { IsSpam = true }, spam];
        using var targets = new ConversationTargets(() => loaded, merges);
        var everything = targets.Everything();
        Check(everything.Count == 2 && everything.Count(t => t.Unread()) == 2 && everything.Count(t => t.Members.Any(m => m.Id == second.Id)) == 1,
            $"mlink's conversations: {string.Join(", ", everything.Select(t => t.DisplayId))}");
        Console.WriteLine("PASS Shown unread: mlink counts a spam conversation merged into a person once");

        await MergedOutsideTheRuleAsync();
    }

    // The three merged cases the rule did not reach: a member off the page, a merge marked unread in mlink, an answered
    // call in a merge.
    private static async Task MergedOutsideTheRuleAsync()
    {
        // A member a refresh left off the page, read privately on another device meanwhile, is read in the window's
        // count and mlink's at once.
        var state = new PrivateState(new Store(), new ProfileTokens());
        var merges = new MergedConversations(state);
        var away = Chat("off-the-page", Json("""{ "unreadCount": 1 }"""));
        var staying = Chat("on-the-page", Json("""{ "unreadCount": 0 }"""));
        var id = await merges.MergeAsync("Synthetic merge", [away, staying]);
        var marks = new ReadHereMarks();
        await marks.EnsureLoadedAsync();
        var reader = new Reader(away, staying);
        using var model = new ChatListViewModel(new InboxState(reader, merges: merges, readHere: marks), merges: merges);
        await model.RefreshCommand.ExecuteAsync(null);
        using var targets = new ConversationTargets(() => model.Inbox.AllShownChats, merges, present: model.Inbox.Present);
        bool MlinkUnread() => targets.Entries().Single(t => t.DisplayId == id).Unread();
        Check(model.Inbox.UnreadChatCount == 1 && MlinkUnread(), "the merge counts while its member is unread");
        reader.Chats = [staying];
        await model.RefreshCommand.ExecuteAsync(null);
        Check(model.Inbox.AllLoadedChats.All(c => c.Id != away.Id) && model.Inbox.UnreadChatCount == 1 && MlinkUnread(), "a member off the page still counts as it was");
        marks.Mark(away.Id, At);
        model.Inbox.Publish();
        Check(model.Inbox.UnreadChatCount == 0, $"the window counted {model.Inbox.UnreadChatCount} after a private read of a member off the page");
        Check(!MlinkUnread(), "mlink counted a member off the page read privately");
        Console.WriteLine("PASS Shown unread: a merged member off the page, read privately on another device, is read in the window and mlink");

        // A merge marked unread with every member read counts in mlink, as in the window.
        await merges.SetAsync(id, group => group with { MarkedUnread = true });
        model.Inbox.Publish();
        Check(model.Inbox.UnreadChatCount == 1 && MlinkUnread(), "a merge marked unread with nothing unread in its members");
        Check(!targets.Entries().Single(t => t.DisplayId == id).Unread("Google Messages"), "one service's column counts members alone, as the window's does");
        Console.WriteLine("PASS Shown unread: a merge marked unread counts in mlink with every member read");

        // An answered Voice call still unread, newer than every text, leaves its merge read, as it leaves itself; a
        // missed one counts.
        var text = Chat("voice-text", Json("""{ "unreadCount": 0 }""")) with { Network = "Google Voice" };
        var answered = Chat("answered-call", Json("""{ "unreadCount": 1, "call": "incoming" }""")) with { Network = "Google Voice", LastActivity = At.AddMinutes(1) };
        var calls = new MergedConversations(new PrivateState(new Store(), new ProfileTokens()));
        var callMerge = await calls.MergeAsync("Synthetic caller", [text, answered]);
        ChatSummary Row(params ChatSummary[] rows) => calls.Project(rows).Single(row => row.Id == callMerge);
        Check(!ShownUnread.Of(answered).Counted, "alone, an answered call never counts");
        Check(!ShownUnread.CountsShown(Row(text, answered)), $"an answered call made its merge count {Row(text, answered).UnreadCount}");
        var missed = answered with { Preview = answered.Preview! with { CallKind = "missed" } };
        Check(ShownUnread.CountsShown(Row(text, missed)), "a missed call newer than every text still counts");
        var markedAnswered = answered with { IsMarkedUnread = true };
        Check(!ShownUnread.Of(markedAnswered).Counted && !ShownUnread.CountsShown(Row(text, markedAnswered)), "an answered call marked unread counted in its merge");
        Console.WriteLine("PASS Shown unread: an answered call still unread leaves its merged conversation read, as it leaves itself");
    }

    private static ChatSummary Chat(string name, JsonElement source)
    {
        var id = "google-direct:" + name.Replace(' ', '-');
        var activity = source.TryGetProperty("lastActivity", out var last) && last.ValueKind == JsonValueKind.Null ? (DateTimeOffset?)null : At;
        var call = source.TryGetProperty("call", out var kind) ? kind.GetString() : null;
        var preview = new ChatMessage("m-" + id, id, Flag(source, "outgoingLast") ? "me" : "someone", "Synthetic", At, "0001", "Synthetic", call is null ? "text" : "system",
            Flag(source, "outgoingLast"), false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>())) { CallKind = call };
        return new(id, "google-direct", "Synthetic " + name, "Google Messages", "single", activity, source.TryGetProperty("unreadCount", out var unread) ? unread.GetInt32() : 0,
            Flag(source, "muted"), false, Flag(source, "archived"), false, null, preview, [], null, null, ChatCapabilities.Unknown,
            [new("person", "Synthetic")], 1, IsCallHistory: call is not null)
        { IsMarkedUnread = Flag(source, "markedUnread"), IsSpam = Flag(source, "spam") };
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();
    private static bool Flag(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.GetBoolean();
    private static DateTimeOffset? Time(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? DateTimeOffset.Parse(value.GetString()!, System.Globalization.CultureInfo.InvariantCulture) : null;

    private sealed class Reader(params ChatSummary[] chats) : IChatReader
    {
        public ChatSummary[] Chats { get; set; } = chats;
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.Single(chat => chat.Id == chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class ProfileTokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-profile");
    }
    private sealed class Store : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) { lock (values) return Task.FromResult(values.GetValueOrDefault(key)); }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { lock (values) values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (values) values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (values) return Task.FromResult<IReadOnlyList<string>>(values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray()); }
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ShownUnreadChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
