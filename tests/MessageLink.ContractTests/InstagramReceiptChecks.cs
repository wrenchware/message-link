using System.Text.Json;
using MessageLink.App.Services.Instagram;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Where Instagram's receipts come from: each other person's read watermark. Each case is built so that only the mapping
// under test can produce its answer: a watermark one millisecond short leaves a message Sent, and a person the helper
// could not name keeps a fully-read group at Delivered.
internal static class InstagramReceiptChecks
{
    private const string Account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static async Task RunAsync()
    {
        OneToOne();
        Group();
        Positions();
        SeenOrder();
        Wire();
        await ReceiptOnlyAsync();
    }

    private static void OneToOne()
    {
        var identity = new InstagramIdentity(Account);
        var chat = identity.Map(new InstagramChat("t", "Ann", [new("1234", "You", true), new("456", "Ann")], null, 3000,
            false, false, false, false, "inbox", Reads: [new("456", 2000)]));
        // Every thread carries the watermarks, so Instagram says outright that it has read receipts.
        Check(chat.Capabilities.ReadReceipts == true);
        var positions = new Dictionary<string, long> { ["456"] = 2000 };
        // A watermark covers every message at or before it, the message it lands on included.
        var covered = identity.WithReaders(identity.Map(Said("a", "1234", 2000, true)), positions);
        var after = identity.WithReaders(identity.Map(Said("b", "1234", 2001, true)), positions);
        Check(Row(chat, covered).ReceiptStage == "read" && Row(chat, covered).Status == "Read");
        Check(Row(chat, after).ReceiptStage == "sent");
        Check(covered.Delivery.SeenBy.Keys.SequenceEqual([identity.Person("456")]));
        // Nobody reads their own message, and Instagram says nothing about delivery or when a reading happened.
        Check(identity.WithReaders(identity.Map(Said("c", "456", 1500, false)), positions).Delivery.SeenBy.Count == 0);
        Check(covered.Delivery is { DeliveredParticipantCount: null, SeenAt: null, ReadMark: null });
        // No positions at all leaves the message exactly as it was: Sent.
        var plain = identity.Map(Said("d", "1234", 1000, true));
        Check(ReferenceEquals(identity.WithReaders(plain, null), plain) && Row(chat, plain).ReceiptStage == "sent");
        Console.WriteLine("PASS An Instagram direct message says Read once the other person's watermark reaches it, and not a moment before");
    }

    private static void Group()
    {
        var identity = new InstagramIdentity(Account);
        InstagramPerson[] people = [new("1234", "You", true), new("456", "Ann"), new("789", "Bob")];
        var group = new InstagramChat("g", "Team", people, null, 9000, false, true, false, false, "inbox");
        var chat = identity.Map(group);
        ChatMessage[] Page(Dictionary<string, long> positions) => ReceiptRules.DeriveReadMarks([..
            new[] { Said("m1", "1234", 1000, true, "g"), Said("m2", "789", 4000, false, "g"), Said("m3", "1234", 6000, true, "g") }
                .Select(message => identity.WithReaders(identity.Map(message), positions))]);

        // Ann has read to 5000 and Bob not at all: the first message is Delivered, not Read, and Ann's face sits on the
        // newest message she has read, which is Bob's.
        var partial = Page(new() { ["456"] = 5000 });
        Check(Row(chat, partial[0]).ReceiptStage == "delivered" && Row(chat, partial[2]).ReceiptStage == "sent");
        Check(Faces(chat, partial[1]) == "Ann" && Faces(chat, partial[0]) == "" && Faces(chat, partial[2]) == "");
        // Everyone has read the newest: Read, with both faces on it.
        var everyone = Page(new() { ["456"] = 9000, ["789"] = 9000 });
        Check(Row(chat, everyone[2]).ReceiptStage == "read" && Faces(chat, everyone[2]) == "Ann, Bob");
        // The same readers in a group with somebody the helper could not name: never Read on a partial list.
        var unnamed = identity.Map(group with { Unnamed = 1 });
        Check(unnamed.ParticipantCount == 4 && Row(unnamed, everyone[2]).ReceiptStage == "delivered");
        Console.WriteLine("PASS An Instagram group says Delivered until everyone has read, places faces from watermarks, and counts people it cannot name");
    }

    private static void Positions()
    {
        var identity = new InstagramIdentity(Account);
        var knowledge = new InstagramSessionKnowledge();
        static (string, InstagramRead[]?)[] In(string chat, InstagramRead[]? reads) => [(chat, reads)];
        var mine = identity.Map(Said("m1", "1234", 1000, true, "g"));
        var later = identity.Map(Said("m3", "1234", 6000, true, "g"));
        var elsewhere = identity.Map(Said("x1", "1234", 1000, true, "other"));
        knowledge.Answered(new object(), identity.Chat("g"), knowledge.BeginRead(), [mine, later, elsewhere], hasMore: false, hold: false);
        // Only the messages whose readers changed are named for a redraw; another conversation is left alone.
        var first = knowledge.AdoptReads(In("g", [new("456", 5000)]), identity);
        Check(first.Moved == 1 && first.Redrawn is [(var chat, var ids)] && chat == identity.Chat("g") && ids.SequenceEqual([mine.Id]));
        Check(knowledge.ReadsOf("g")!["456"] == 5000 && knowledge.Find(mine.Id)!.Delivery.SeenBy.ContainsKey(identity.Person("456")));
        Check(ReferenceEquals(knowledge.Find(later.Id), later) && ReferenceEquals(knowledge.Find(elsewhere.Id), elsewhere));
        // An older answer arriving later does not take a reading back, and nothing is not a reading.
        Check(knowledge.AdoptReads(In("g", [new("456", 4000)]), identity).Moved == 0 && knowledge.ReadsOf("g")!["456"] == 5000);
        Check(knowledge.AdoptReads(In("g", null), identity).Moved == 0 && knowledge.AdoptReads(In("g", []), identity).Moved == 0
            && knowledge.AdoptReads(In("g", [new("", 9000), new("789", 0)]), identity).Moved == 0);
        Check(knowledge.ReadsOf("other") is null);
        // A copy: the poll moving a position later leaves what a page was mapped with as it was.
        var copy = knowledge.ReadsOf("g")!;
        Check(knowledge.AdoptReads(In("g", [new("456", 7000)]), identity).Redrawn.Single().Ids.SequenceEqual([later.Id]) && copy["456"] == 5000);
        // Moved, with nothing remembered to redraw (an answer for another person at an earlier point) names nothing.
        Check(knowledge.AdoptReads(In("g", [new("789", 500)]), identity) is { Moved: 1, Redrawn: [(_, { Count: 0 })] });
        knowledge.SignedOut();
        Check(knowledge.ReadsOf("g") is null);
        Console.WriteLine("PASS Instagram read positions only move forward and redraw only the messages they changed");
    }

    // A newest page the old helper answers after a reconnect can come back after a newer read's page: its older copy of
    // an edited message must not replace the newer one, or a peek answers with the old words. Stamps are the
    // session's order of when each read began.
    private static void SeenOrder()
    {
        var identity = new InstagramIdentity(Account);
        var original = identity.Map(Said("m1", "456", 1000, false) with { Text = "Before" });
        var edited = identity.Map(Said("m1", "456", 1000, false) with { Text = "After" });
        var seen = new InstagramSessionKnowledge();
        var connection = new object();
        var chat = identity.Chat("t");
        ChatMessage[] Answer(long stamp, params ChatMessage[] page) => seen.Answered(connection, chat, stamp, page, hasMore: false, hold: false);
        var early = seen.BeginRead();
        var late = seen.BeginRead();
        Check(late > early);
        Answer(late, edited);
        Answer(early, original);
        Check(seen.Find(original.Id)?.Text == "After", "an earlier read's page replaced a later read's copy");
        // A read that began later still takes over, and so does a later page of the same read (a held answer's reuse).
        var newest = identity.Map(Said("m1", "456", 1000, false) with { Text = "Newest" });
        Answer(late, newest);
        Check(seen.Find(original.Id)?.Text == "Newest");
        // The list's copy of an arrival never replaces a read's.
        seen.Arrived([original], []);
        Check(seen.Find(original.Id)?.Text == "Newest");
        seen.Arrived([identity.Map(Said("m2", "456", 2000, false))], []);
        Check(seen.Find(identity.Message("m2")) is not null);
        // Unsent: a page from a read begun before it doesn't draw the message back; one begun after it is Instagram's
        // word.
        var before = seen.BeginRead();
        seen.Unsent(original.Id);
        var other = identity.Map(Said("m3", "456", 3000, false));
        var answered = Answer(before, newest, other);
        Check(seen.Find(original.Id) is null, "a page read before the unsend drew the message back");
        // Nor does that read answer with it: what it gives back is what a lookup waiting on it, and the held page, go
        // by.
        Check(answered.Select(message => message.Id).SequenceEqual([other.Id]), "a read begun before the unsend answered with the message");
        Check(Answer(seen.BeginRead(), newest).Length == 1);
        Check(seen.Find(original.Id)?.Text == "Newest");
        // The mark outlasts any number of messages remembered after it. Sharing their bound, 2,000 newer ones would
        // push it out and a read begun before the unsend would draw the message back.
        var pending = seen.BeginRead();
        seen.Unsent(other.Id);
        seen.Arrived([.. Enumerable.Range(0, 2500).Select(index => identity.Map(Said($"n{index}", "456", 4000 + index, false)))], []);
        Answer(seen.BeginRead(), [.. Enumerable.Range(0, 2500).Select(index => identity.Map(Said($"r{index}", "456", 7000 + index, false)))]);
        Check(Answer(pending, other).Length == 0 && seen.Find(other.Id) is null, "an unsend mark fell out behind newer messages");
        // Messages stay bounded by their own count.
        Check(seen.Find(identity.Message("n0")) is null && seen.Find(identity.Message("r2499")) is not null);
        // A mark put back, after a later read took it away, keeps its own place, or the first mark's old place, come
        // round, takes the new mark with it.
        var again = identity.Map(Said("again", "456", 9000, false));
        seen.Unsent(again.Id);
        foreach (var index in Enumerable.Range(0, 1999)) seen.Unsent(identity.Message($"gone{index}"));
        Answer(seen.BeginRead(), again);
        var beforeSecond = seen.BeginRead();
        seen.Unsent(again.Id);
        Check(Answer(beforeSecond, again).Length == 0, "a mark put back went with its first place in the order");
        Console.WriteLine("PASS Instagram remembers each message as the latest-begun read brought it, and an unsend over any read begun before it, in memory and in that read's answer");
    }

    private static void Wire()
    {
        var chat = JsonSerializer.Deserialize<InstagramChat>("""
            {"id":"g","title":"Team","participants":[{"id":"456","name":"Ann"}],"at":1,"unread":false,"group":true,"muted":false,
             "pinned":false,"folder":"inbox","reads":[{"person":"456","at":5000}],"unnamed":1}
            """, Web)!;
        Check(chat.Reads is [{ Person: "456", At: 5000 }] && chat.Unnamed == 1);
        var page = JsonSerializer.Deserialize<InstagramMessagePage>("""{"messages":[],"hasMore":false,"reads":[{"person":"456","at":5000}]}""", Web)!;
        Check(page.Reads is [{ Person: "456", At: 5000 }]);
        // A list saved by an earlier build has neither, and still reads.
        var saved = JsonSerializer.Deserialize<InstagramChat>("""
            {"id":"g","title":"Team","participants":[],"at":1,"unread":false,"group":true,"muted":false,"pinned":false,"folder":"inbox"}
            """, Web)!;
        Check(saved.Reads is null && saved.Unnamed == 0);
        Console.WriteLine("PASS Instagram read positions and unnamed people arrive from the helper under the names it sends");
    }

    private static async Task ReceiptOnlyAsync()
    {
        var identity = new InstagramIdentity(Account);
        var chat = identity.Map(new InstagramChat("t", "Ann", [new("1234", "You", true), new("456", "Ann")], null, 3000,
            false, false, false, false, "inbox"));
        var list = new ListReader(chat);
        using var model = new ChatListViewModel(list);
        await model.RefreshCommand.ExecuteAsync(null);
        var arrivals = 0;
        model.NewMessagesReceived += (_, _) => arrivals++;
        var reads = list.ChatReads;
        // What the poll publishes when a watermark moves: a change to existing messages that is not a new one.
        var receipt = new RealtimeEvent(RealtimeKind.MessageChanged, chat.Id, [identity.Message("a")], false, DateTimeOffset.UtcNow, ReceiptOnly: true);
        await model.ApplyEventsAsync([receipt], false, default);
        Check(arrivals == 0 && list.ChatReads == reads);
        // Nor one still shown unread: an Instagram receipt is only other people's reading, so it cannot change the row,
        // and reading it again would be a request to Instagram for nothing. A change not marked as a receipt is read
        // again there, as it is for Google and Messenger, which shows the mark is what spared the first.
        var unread = new ListReader(chat with { UnreadCount = 1 });
        using var second = new ChatListViewModel(unread);
        await second.RefreshCommand.ExecuteAsync(null);
        var before = unread.ChatReads;
        await second.ApplyEventsAsync([receipt], false, default);
        Check(unread.ChatReads == before);
        await second.ApplyEventsAsync([receipt with { ReceiptOnly = false }], false, default);
        Check(unread.ChatReads == before + 1);
        Console.WriteLine("PASS An Instagram receipt neither announces a message nor re-reads its conversation, read or unread");
    }

    private static InstagramMessage Said(string id, string sender, long at, bool outgoing, string chat = "t") =>
        new(id, chat, sender, null, "Synthetic", at, outgoing);
    private static MessageItemViewModel Row(ChatSummary chat, ChatMessage message) =>
        new(message, null, chat, new Dictionary<string, ChatMessage> { [message.Id] = message });
    private static string Faces(ChatSummary chat, ChatMessage message) => string.Join(", ", Row(chat, message).ReadBy.Select(face => face.Name));
    private static void Check(bool value, string? what = null) { if (!value) throw new Exception("Instagram receipt assertion failed" + (what is null ? "" : ": " + what)); }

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
