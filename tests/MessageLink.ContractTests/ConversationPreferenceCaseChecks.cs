using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Server;

// The one rule for how a row shows pin, mute, archive, marked unread and Remind me later: the table of cases in
// Fixtures/conversation-preferences-cases.json, which the phone's ConversationPreferencesTest holds its own rule to. Read here as a client of a
// server reads it: each case's rows in a shared state, a conversation through LocalPreferenceChatReader, a merge through MergedConversations and
// the merged rows' reader on top.
internal static class ConversationPreferenceCaseChecks
{
    private const string LocalKey = "sample:preference-cases";

    public static async Task RunAsync()
    {
        var path = Path.Combine(TestKit.AppSourceRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "conversation-preferences-cases.json");
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var now = file.RootElement.GetProperty("now").GetDateTimeOffset();
        var cases = file.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        Check(cases.Length >= 30, "the table is there");
        var profile = NotificationIdentity.ProfileOf(LocalKey)!;
        foreach (var item in cases)
        {
            var name = item.GetProperty("name").GetString()!;
            var rows = new Rows();
            if (item.TryGetProperty("preferences", out var preferences))
                foreach (var chat in preferences.EnumerateObject())
                    foreach (var setting in chat.Value.EnumerateObject())
                        rows.Set(SharedCategories.ChatPreferenceKey(profile, chat.Name, setting.Name), setting.Value.GetRawText());
            var mergeId = "merged:case";
            if (item.TryGetProperty("snoozes", out var snoozes))
                foreach (var snooze in snoozes.EnumerateObject())
                {
                    var id = snooze.Name == "merge" ? mergeId : snooze.Name;
                    rows.Set(SharedCategories.Snooze.KeyOf(profile, id),
                        System.Text.Encoding.UTF8.GetString(SharedRows.Snoozes.Encode(new ChatSnooze(profile, id, snooze.Value.GetDateTimeOffset()))));
                }
            var clock = new Clock(now);
            var tokens = new Tokens();
            ChatSummary shown;
            if (item.TryGetProperty("merge", out var merge))
            {
                var members = merge.GetProperty("members").EnumerateArray().Select(m => (Chat: Chat(m), Listed: !m.TryGetProperty("listed", out var listed) || listed.GetBoolean())).ToArray();
                var fields = merge.GetProperty("fields");
                var group = new MergedConversation(mergeId, "Synthetic merge", [.. members.Select(m => m.Chat)],
                    Archived: Flag(fields, "Archived"), Pinned: Flag(fields, "Pinned"), Muted: Flag(fields, "Muted"), MarkedUnread: Flag(fields, "MarkedUnread"),
                    SnoozedUntil: Moment(fields, "SnoozedUntil"), MutedUntil: Moment(fields, "MutedUntil"));
                rows.Set(SharedCategories.Merges.KeyOf(profile), JsonSerializer.Serialize(new[] { group }));
                var merges = new MergedConversations(new PrivateState(SharedRowReads.Rows(rows), tokens), clock: clock);
                var sources = new LocalPreferenceChatReader(new Reader([.. members.Where(m => m.Listed).Select(m => m.Chat)]), SharedRowReads.Preferences(rows), tokens,
                    snoozes: SharedRowReads.Snoozes(rows), clock: clock);
                var reader = new LocalPreferenceChatReader(new MergedChatReader(sources, merges), SharedRowReads.Preferences(rows), tokens,
                    snoozes: SharedRowReads.Snoozes(rows), mergedOnly: true, clock: clock);
                // The list's read first, so the merge's members are the ones the list shows this run.
                await reader.GetChatsAsync();
                shown = await reader.GetChatAsync(mergeId);
                // The window asks the merges row when a merge's mute ends (ConversationPreferences.Offers).
                shown = shown with { MutedUntil = merges.MutedUntil(mergeId) };
            }
            else
            {
                var chat = Chat(item.GetProperty("chat"));
                var reader = new LocalPreferenceChatReader(new Reader([chat]), SharedRowReads.Preferences(rows), tokens, snoozes: SharedRowReads.Snoozes(rows), clock: clock);
                shown = await reader.GetChatAsync(chat.Id);
            }
            var expect = item.GetProperty("expect");
            // What a person sees: a reminder or a timed mute whose moment has passed is none (ChatItemViewModel, ConversationPreferences.Offers).
            var snoozed = shown.SnoozedUntil > now ? shown.SnoozedUntil : null;
            var mutedUntil = shown.IsMuted ? shown.MutedUntil : null;
            var got = $"pinned={shown.IsPinned} muted={shown.IsMuted} until={Iso(mutedUntil)} archived={shown.IsArchived} marked={shown.IsMarkedUnread} snoozed={Iso(snoozed)}";
            var want = $"pinned={Flag(expect, "pinned")} muted={Flag(expect, "muted")} until={Iso(Moment(expect, "mutedUntil"))} archived={Flag(expect, "archived")} " +
                $"marked={Flag(expect, "markedUnread")} snoozed={Iso(Moment(expect, "snoozedUntil"))}";
            Check(got == want, $"\"{name}\" showed {got}, not {want}");
        }
        Console.WriteLine($"PASS Conversation preferences: {cases.Length} cases, how a row shows pin, mute, archive, marked unread and Remind me later (the phone holds the same table)");

        // The menu's Unmute and the end it names, in local times on this machine, as the phone's unmuteWords words them.
        var unmuteNow = Local(file.RootElement.GetProperty("unmuteNow").GetString()!);
        var unmutes = file.RootElement.GetProperty("unmute").EnumerateArray().ToArray();
        Check(unmutes.Length >= 3, "the unmute cases are there");
        foreach (var item in unmutes)
        {
            var name = item.GetProperty("name").GetString()!;
            var until = item.GetProperty("mutedUntil").GetString() is { } at ? Local(at) : (DateTimeOffset?)null;
            var chat = Chat(JsonDocument.Parse("""{ "id": "google-direct:a", "muted": true }""").RootElement) with { MutedUntil = until };
            var got = ConversationPreferences.Offers(chat, null, markUnreadHere: false, unmuteNow).Mute.Label;
            var want = item.GetProperty("expect").GetString()!.Replace("{clock}", until is { } end ? $"{end:t}" : "", StringComparison.Ordinal);
            Check(got == want, $"\"{name}\" read \"{got}\", not \"{want}\"");
        }
        Console.WriteLine($"PASS Conversation preferences: {unmutes.Length} cases, how Unmute names a timed mute's end (the phone holds the same table)");
    }

    // A local time in the table, with no zone, as a moment on this machine.
    private static DateTimeOffset Local(string at)
    {
        var local = DateTime.Parse(at, System.Globalization.CultureInfo.InvariantCulture);
        return new(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    // A conversation as its service reports it, in the table's words.
    private static ChatSummary Chat(JsonElement chat)
    {
        var id = chat.GetProperty("id").GetString()!;
        var network = id.Split(':')[0] switch
        {
            "google-direct" => "Google Messages", "messenger" => "Messenger", "gvoice" => "Google Voice", "instagram" => "Instagram", "hermes" => "Hermes", var other => other,
        };
        ChatMessage? preview = null;
        if (chat.TryGetProperty("preview", out var p))
        {
            var at = p.GetProperty("at").GetDateTimeOffset();
            preview = new ChatMessage("m-" + id, id, Flag(p, "outgoing") ? "me" : "p-" + id, null, at, at.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
                "Synthetic", p.TryGetProperty("type", out var type) ? type.GetString() : "text", Flag(p, "outgoing"), Flag(p, "deleted"), Flag(p, "hidden"), null, null, [], [],
                new MessageDelivery(null, null, null, null, new Dictionary<string, bool?>()), CallKind: p.TryGetProperty("callKind", out var kind) ? kind.GetString() : null);
        }
        var serviceMute = chat.TryGetProperty("serviceMute", out var mute) ? new ServiceMute(Moment(mute, "until")) : null;
        return new ChatSummary(id, "a", "Synthetic " + id, network, "single", preview?.Timestamp, 0, Flag(chat, "muted"), Flag(chat, "pinned"), Flag(chat, "archived"), false,
            null, preview, [], null, null, ChatCapabilities.Unknown, [new("p-" + id, "Synthetic person"), new("me", "Me", IsSelf: true)], 2,
            IsMarkedUnread: Flag(chat, "markedUnread"), IsCallHistory: Flag(chat, "callHistory"), ServiceMute: serviceMute);
    }

    private static bool Flag(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.GetBoolean();
    private static DateTimeOffset? Moment(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetDateTimeOffset() : null;
    private static string Iso(DateTimeOffset? at) => at?.UtcDateTime.ToString("O") ?? "none";

    // The case's shared rows, as a server holds them.
    private sealed class Rows : ISharedState
    {
        private readonly Dictionary<string, string> rows = new(StringComparer.Ordinal);
        public void Set(string key, string json) => rows[key] = json;
        public Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<StatePutResult> PutAsync(StatePutParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<StateGetResult> GetAsync(StateGetParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) =>
            Task.FromResult(new StateGetResult([.. request.Keys.Where(rows.ContainsKey).Select(k => new SharedRow(k, 1, JsonDocument.Parse(rows[k]).RootElement.Clone()))]));
    }

    private sealed class Reader(ChatSummary[] chats) : IChatReader
    {
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(chats, false, null, null));
        // A member the list has not shown cannot be read now either: the merge draws it from its saved copy.
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) =>
            chats.FirstOrDefault(chat => chat.Id == chatId) is { } chat ? Task.FromResult(chat) : throw new InvalidOperationException("Not listed.");
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(LocalKey);
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ConversationPreferenceCaseChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
