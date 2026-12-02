using System.Text.Json;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// One set of read-receipt rules for every service. Each case is written so the rule it checks is the only way to get
// the answer: a group where one person has read says Delivered, where a per-message rule would say Read; a direct chat
// with a mark draws no face, where a Messenger-only rule would draw one; and so on.
internal static class ReceiptRuleChecks
{
    private static readonly ChatParticipant Me = new("me", "You", null, true);
    private static readonly ChatParticipant Ann = new("ann", "Ann");
    private static readonly ChatParticipant Bob = new("bob", "Bob");

    public static async Task RunAsync()
    {
        OneToOne();
        Groups();
        Faces();
        Voice();
        Capabilities();
        await SavedByOlderBuildAsync();
        Details();
        await DerivedMarksAsync();
        await ReceiptOnlyAsync();
        MessengerDelivery();
    }

    private static void OneToOne()
    {
        var direct = Chat("single", [Me, Ann]);
        Check(Row(direct, Sent()).Status == "Sent" && Row(direct, Sent()).ReceiptStage == "sent");
        Check(Row(direct, Sent() with { Delivery = Delivery(delivered: 1) }).ReceiptStage == "delivered");
        // Google says so with a flag, Messenger and Instagram by naming the reader: either is the other person reading.
        Check(Row(direct, Sent() with { Delivery = Delivery(seen: true) }).ReceiptStage == "read");
        Check(Row(direct, Sent() with { Delivery = Delivery(seenBy: ["ann"]) }).Status == "Read");
        // This account reading its own message is nobody else reading it.
        Check(Row(direct, Sent() with { Delivery = Delivery(seenBy: ["me"]) }).ReceiptStage == "sent");
        Console.WriteLine("PASS A one-to-one conversation says Read once the other person has read, by flag or by name");
    }

    private static void Groups()
    {
        var group = Chat("group", [Me, Ann, Bob]);
        var everyone = Row(group, Sent() with { Delivery = Delivery(seenBy: ["ann", "bob"], mark: ["ann", "bob"]) });
        Check(everyone.Status == "Read" && everyone.ReceiptStage == "read" && Names(everyone) == "Ann, Bob");
        // One of two has read: that is delivered, not read, and the one face says who.
        var some = Row(group, Sent() with { Delivery = Delivery(seenBy: ["ann"], mark: ["ann"]) });
        Check(some.Status == "Delivered" && some.ReceiptStage == "delivered" && Names(some) == "Ann");
        Check(Row(group, Sent()).ReceiptStage == "sent");
        // A group-wide "seen" flag cannot say everyone has read; it does say it arrived somewhere.
        Check(Row(group, Sent() with { Delivery = Delivery(seen: true) }).ReceiptStage == "delivered");
        // Everyone listed has read, but the conversation has a member it has not listed: never Read on a partial list.
        var partial = Chat("group", [Me, Ann]) with { ParticipantCount = 3 };
        Check(Row(partial, Sent() with { Delivery = Delivery(seenBy: ["ann"]) }).ReceiptStage == "delivered");
        // No participants at all: readers alone never make it Read.
        var unknown = Chat("group", []) with { ParticipantCount = 0 };
        Check(Row(unknown, Sent() with { Delivery = Delivery(seenBy: ["ann", "bob"]) }).ReceiptStage == "delivered");
        Console.WriteLine("PASS A group says Read only when everyone else has read, and never from an incomplete member list");
    }

    private static void Faces()
    {
        var marked = Sent() with { Delivery = Delivery(seenBy: ["ann"], mark: ["ann"]) };
        Check(Names(Row(Chat("group", [Me, Ann, Bob]), marked)) == "Ann");
        Check(Names(Row(Chat("single", [Me, Ann]), marked)) == "");
        // A merged conversation is one person across services; its rows never draw faces, whatever the source says.
        Check(Names(new MessageItemViewModel(marked, null, Chat("group", [Me, Ann, Bob]), new Dictionary<string, ChatMessage>(),
            showService: true)) == "");
        Console.WriteLine("PASS Reader faces appear in group conversations only, never one-to-one or merged");
    }

    private static void Voice()
    {
        const string key = "0123456789abcdef";
        var chat = GoogleVoiceModels.Map(key, new VoiceChat("t.+15550100", "Synthetic", [new("+15550100", "Synthetic person", false)],
            false, 1000, null, false, false, false));
        Check(chat.Capabilities.ReadReceipts == false);
        var sent = GoogleVoiceModels.Map(key, new VoiceMessage("m", "t.+15550100", null, 1000, true, "sms", "Synthetic", null));
        Check(Row(chat, sent).Status == "Sent");
        // Even handed data that claims reading, a service that has said it has no receipts shows none.
        var claimed = sent with { Delivery = sent.Delivery with { Seen = true, SeenBy = new Dictionary<string, bool?> { [chat.Participants[0].Id] = true },
            ReadMark = [chat.Participants[0].Id] } };
        Check(Row(chat, claimed).ReceiptStage == "sent" && Names(Row(chat with { Type = "group" }, claimed)) == "");
        Check(!MessageDetails.Create(claimed, chat).Fields.Any(field => field.Name is "Read by" or "Read"));
        Console.WriteLine("PASS Google Voice declares no read receipts and its messages say Sent");
    }

    // The services whose data carries reading say so; where it may or may not, the answer stays unknown rather than no.
    private static void Capabilities()
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var messenger = MessengerModels.Map(JsonSerializer.Deserialize<MessengerChat>("""
            {"id":"7","title":"Synthetic","group":false,"participants":[],"preview":"","at":"2026-09-20T12:02:00Z"}
            """, json)!);
        Check(messenger.Capabilities.ReadReceipts == true);
        var rcs = new GoogleChat("9", "Synthetic", [], "", DateTimeOffset.UnixEpoch, false, false, Transport: "RCS");
        Check(GoogleModels.Map(rcs).Capabilities.ReadReceipts == true);
        // SMS reports no reading, but a conversation can carry both kinds of message, so it is unknown rather than no.
        Check(GoogleModels.Map(rcs with { Transport = "SMS" }).Capabilities.ReadReceipts is null);
        Check(GoogleModels.Map(rcs with { Transport = null }).Capabilities.ReadReceipts is null);
        Console.WriteLine("PASS Messenger and RCS conversations declare read receipts, and other Google conversations leave it unknown");
    }

    // A copy saved by an older build marks every Google conversation as having no read receipts. Taken at its word,
    // the saved copy would show a read message as Delivered until the network's summary arrived.
    private static async Task SavedByOlderBuildAsync()
    {
        var older = Chat("single", [Me, Ann]) with { Id = "google-direct:9", Capabilities = new(0, 0, 0, 0, false, true) };
        var displayed = Sent() with { ChatId = older.Id, Delivery = Delivery(delivered: 1, seen: true) };
        Check(Row(older, displayed).ReceiptStage == "delivered");
        var cache = new ConversationCache(new PrivateState(new Store(), new Tokens()));
        await cache.SaveAsync(new(older, [displayed], null, false, new HashSet<string>()));
        var saved = (await cache.ReadSavedAsync(older.Id))!;
        Check(saved.Chat.Capabilities is { ReadReceipts: null, TypingNotifications: true } && Row(saved.Chat, displayed).ReceiptStage == "read");
        // Only Google's saved "no" is set aside. Voice says no and means it, and says so again in a saved copy.
        var voice = older with { Id = "gvoice:k:9" };
        Check(ReferenceEquals(ReceiptRules.FromSaved(voice), voice) && ReceiptRules.FromSaved(voice).Capabilities.ReadReceipts == false);
        var current = older with { Capabilities = older.Capabilities with { ReadReceipts = true } };
        Check(ReferenceEquals(ReceiptRules.FromSaved(current), current));
        Console.WriteLine("PASS A Google conversation saved by an older build shows its receipts, and Voice's saved no still means no");
    }

    private static void Details()
    {
        var group = Chat("group", [Me, Ann, Bob]);
        // Nobody's face is on this message — both read further — but both have read it, as has someone who has left.
        var read = Sent() with { Delivery = Delivery(seenBy: ["ann", "bob", "gone"], mark: []) with { SeenAt = DateTimeOffset.UnixEpoch.AddDays(20000) } };
        var fields = MessageDetails.Create(read, group).Fields;
        Check(fields.Single(field => field.Name == "Read by").Value == "Ann, Bob, 1 other");
        Check(fields.Any(field => field.Name == "Read"));
        // Partly read: who has read is listed, but no read time is claimed for a message that is not yet Read.
        var partly = Sent() with { Delivery = Delivery(seenBy: ["ann"]) with { SeenAt = DateTimeOffset.UnixEpoch.AddDays(20000) } };
        fields = MessageDetails.Create(partly, group).Fields;
        Check(fields.Single(field => field.Name == "Read by").Value == "Ann" && !fields.Any(field => field.Name == "Read"));
        Check(fields.Single(field => field.Name == "Status").Value == "Delivered");
        Console.WriteLine("PASS Message details list everyone who has read, not only the faces, and a read time only once Read");
    }

    // A provider that names each message's readers but not where each stopped (as Instagram and Google will) gets its
    // faces placed by the conversation: each reader's newest message that names them.
    private static async Task DerivedMarksAsync()
    {
        var chat = Chat("group", [Me, Ann, Bob]) with { Network = "Instagram" };
        var reader = new Reader(chat, [
            Sent("1", 1) with { Delivery = Delivery(seenBy: ["ann", "bob"], mark: null) },
            Sent("2", 2) with { Delivery = Delivery(seenBy: ["ann"], mark: null) },
            Sent("3", 3)]);
        using (var history = new ConversationViewModel(reader, new()))
        {
            await history.OpenAsync(chat);
            Check(Names(history.Messages[0]) == "Bob" && Names(history.Messages[1]) == "Ann" && Names(history.Messages[2]) == "");
            Check(history.Messages[0].Status == "Read" && history.Messages[1].Status == "Delivered" && history.Messages[2].Status == "Sent");
            Check(history.Messages.Count(row => row.ShowReceipt) == 1 && history.Messages[2].ShowReceipt);
        }
        // A provider that places its own marks keeps them exactly: nothing is derived beside them.
        var placed = new[] { Sent("1", 1) with { Delivery = Delivery(seenBy: ["ann"], mark: []) }, Sent("2", 2) };
        Check(ReferenceEquals(ReceiptRules.DeriveReadMarks(placed), placed));
        Console.WriteLine("PASS Faces are derived from readers where a provider gives no read positions, and left alone where it does");
    }

    private static async Task ReceiptOnlyAsync()
    {
        using var data = JsonDocument.Parse("""
            {"chats":["9"],"messages":{"7":["a"]},"receipts":{"7":["b","c"]},"deleted":{"7":["d"]}}
            """);
        var events = MessengerModels.MessageEvents(data.RootElement, DateTimeOffset.UtcNow).ToArray();
        Check(events.Length == 3);
        Check(events.Single(e => e.Ids!.Contains("messenger:a")) is { Kind: RealtimeKind.MessageChanged, IsNewMessage: true, ChatId: "messenger:7", ReceiptOnly: false });
        Check(events.Single(e => e.Ids!.Contains("messenger:b")) is { Kind: RealtimeKind.MessageChanged, IsNewMessage: false, ReceiptOnly: true } receipt &&
            receipt.Ids!.SequenceEqual(["messenger:b", "messenger:c"]));
        Check(events.Single(e => e.Ids!.Contains("messenger:d")) is { Kind: RealtimeKind.MessageDeleted, IsNewMessage: null });

        var chat = Chat("single", [Me, Ann]) with { Id = "messenger:7", UnreadCount = 0, LastActivity = DateTimeOffset.UtcNow };
        var list = new ListReader(chat);
        using var model = new ChatListViewModel(list);
        await model.RefreshCommand.ExecuteAsync(null);
        var arrivals = 0;
        model.NewMessagesReceived += (_, _) => arrivals++;
        var reads = list.ChatReads;
        var receiptEvent = events.Single(e => e.IsNewMessage == false);
        for (var repeat = 0; repeat < 3; repeat++) await model.ApplyEventsAsync([receiptEvent], false, default);
        // A receipt against a read conversation is neither an arrival nor a reason to read its summary again.
        Check(arrivals == 0 && list.ChatReads == reads);
        await model.ApplyEventsAsync([events.Single(e => e.IsNewMessage == true)], false, default);
        Check(arrivals == 1 && list.ChatReads == reads + 1);
        Console.WriteLine("PASS A Messenger receipt redraws its messages without being announced as a new message");
    }

    private static void MessengerDelivery()
    {
        var json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var seenAt = new DateTimeOffset(2026, 9, 20, 12, 5, 0, TimeSpan.Zero);
        var page = JsonSerializer.Deserialize<MessengerMessage[]>($$"""
            [{"id":"o","chatId":"7","sender":"11","text":"x","at":"2026-09-20T12:00:00Z","outgoing":true,"deleted":false,"status":0,"delivered":1},
             {"id":"r","chatId":"7","sender":"11","text":"x","at":"2026-09-20T12:01:00Z","outgoing":true,"deleted":false,"status":0,"delivered":1,"seenBy":["22"],"seenAt":{{seenAt.ToUnixTimeMilliseconds()}}},
             {"id":"i","chatId":"7","sender":"22","text":"x","at":"2026-09-20T12:02:00Z","outgoing":false,"deleted":false,"status":0,"delivered":1,"seenAt":1}]
            """, json)!;
        var messages = page.Select(MessengerModels.Map).ToArray();
        Check(messages[0].Delivery is { DeliveredParticipantCount: 1, SeenAt: null });
        Check(messages[1].Delivery.SeenAt == seenAt && messages[1].Delivery.DeliveredParticipantCount == 1);
        // Delivery and reading times belong to messages this account sent; an incoming message carries neither.
        Check(messages[2].Delivery is { DeliveredParticipantCount: null, SeenAt: null });
        var chat = MessengerModels.Map(JsonSerializer.Deserialize<MessengerChat>("""
            {"id":"7","title":"Synthetic","group":false,"participants":[{"id":"11","name":"You","self":true},{"id":"22","name":"Synthetic"}],"preview":"","at":"2026-09-20T12:02:00Z"}
            """, json)!);
        Check(Row(chat, messages[0]).ReceiptStage == "delivered" && Row(chat, messages[1]).ReceiptStage == "read");
        Check(MessageDetails.Create(messages[1], chat).Fields.Any(field => field.Name == "Read"));
        // A group whose listed members have all read, while Facebook counts more members than are listed yet: not Read.
        // Without the count the same group says Read, so the count is what holds it back.
        var group = """
            {"id":"8","title":"Synthetic","group":true,"participants":[{"id":"11","name":"You","self":true},{"id":"22","name":"Synthetic"}],
             "preview":"","at":"2026-09-20T12:02:00Z"MEMBERS}
            """;
        var counted = MessengerModels.Map(JsonSerializer.Deserialize<MessengerChat>(group.Replace("MEMBERS", ",\"members\":30"), json)!);
        var uncounted = MessengerModels.Map(JsonSerializer.Deserialize<MessengerChat>(group.Replace("MEMBERS", ""), json)!);
        var groupRead = messages[1] with { ChatId = counted.Id };
        Check(counted.ParticipantCount == 30 && Row(counted, groupRead).ReceiptStage == "delivered");
        Check(uncounted.ParticipantCount == 2 && Row(uncounted, groupRead).ReceiptStage == "read");
        Console.WriteLine("PASS Messenger delivery and read time reach the receipt and Message details, and a group is Read only once all its counted members are listed");
    }

    private static MessageItemViewModel Row(ChatSummary chat, ChatMessage message) =>
        new(message, null, chat, new Dictionary<string, ChatMessage> { [message.Id] = message });
    private static string Names(MessageItemViewModel row) => string.Join(", ", row.ReadBy.Select(face => face.Name));
    private static ChatSummary Chat(string type, ChatParticipant[] people) => new("chat", "account", "Synthetic", "Messenger", type,
        null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, people, people.Length);
    private static MessageDelivery Delivery(int? delivered = null, bool? seen = null, string[]? seenBy = null, string[]? mark = null) =>
        new("SUCCESS", delivered, seen, null, (seenBy ?? []).ToDictionary(id => id, _ => (bool?)true), mark);
    private static ChatMessage Sent(string id = "m", int minute = 0) => new(id, "chat", "me", null,
        new DateTimeOffset(2026, 9, 20, 12, minute, 0, TimeSpan.Zero), minute.ToString("D4"), "Synthetic", "text", true,
        false, false, null, null, [], [], Delivery());
    private static void Check(bool value) { if (!value) throw new Exception("Receipt rule assertion failed"); }

    private sealed class Reader(ChatSummary chat, ChatMessage[] rows) : IChatReader
    {
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(rows, false, null, null));
    }

    private sealed class Store : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]);
    }

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-profile");
    }

    private sealed class ListReader(ChatSummary chat) : IChatReader
    {
        public int ChatReads;
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) { ChatReads++; return Task.FromResult(chat); }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>([chat], false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }
}
