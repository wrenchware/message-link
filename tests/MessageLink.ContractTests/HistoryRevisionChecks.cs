using System.Runtime.CompilerServices;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Protocol;
using MessageLink.Storage;

// The history copy's reads at a revision, called on the copy itself over a SQLite file in a temporary folder: a
// conversation since a revision as a patch or a start-over, the conversations changed since one, and whether a client's
// copy matches. WholeHistoryChecks walks the same answers through the protocol.
internal static class HistoryRevisionChecks
{
    private const string A = "svc:a", B = "svc:b";

    public static async Task RunAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-history-revision-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var service = new Service();
        service.Thread(A, 4);
        service.Thread(B, 3);
        var lines = new List<string>();
        using var stop = new CancellationTokenSource();
        using var db = new HistoryDatabase(Path.Combine(folder, "history.db"), new TestKit.XorProtector());
        var copy = new HistoryCopy(db, service, service, null, new Facts(), new HistoryTimings(), line => { lock (lines) lines.Add(line); }, stop.Token);
        try
        {
            Check(await copy.OpenAsync(), "the store opens");
            var a = await copy.FilledAsync(A, default);
            var b = await copy.FilledAsync(B, default);

            // No revision, or one from another store, starts over with the newest page.
            var first = await copy.SinceAsync(a, null, 10, default);
            Check(first is { Reset: true, Complete: true, MoreOlder: false } && Ids(first) == "a1,a2,a3,a4", Describe(first));
            Check((await copy.SinceAsync(a, "another-epoch." + Seq(first), 10, default)).Reset, "another epoch's revision starts over");
            Check((await copy.SinceAsync(a, first.Revision, 2, default)) is { Reset: false, Messages.Count: 0, Removed.Count: 0 } same && same.Revision == first.Revision, "nothing since the newest is an empty patch");
            var limited = await copy.SinceAsync(a, null, 2, default);
            Check(limited is { Reset: true, MoreOlder: true } && Ids(limited) == "a3,a4", Describe(limited));

            // A change after the revision comes as a patch: what was put, and what went.
            // The store's revision once both are filled, as a client holding both would have it.
            var since = Revision(first, db.Seq);
            service.Add(A, "a5");
            copy.ReadInto(a, ["a5"], HistoryReason.Event);
            Check(copy.Removed(A, ["a2"]), "a removal is taken");
            await copy.SettledAsync(a, default);
            var patch = await copy.SinceAsync(a, since, 10, default);
            Check(patch is { Reset: false, MoreOlder: true } && Ids(patch) == "a5" && string.Join(",", patch.Removed) == "a2" && Seq(patch) > Seq(first), Describe(patch));
            // A revision from ahead of the store is none it handed out: start over.
            Check((await copy.SinceAsync(a, Revision(first, db.Seq + 5), 10, default)).Reset, "a revision ahead of the store starts over");

            // Only the conversations changed after a revision, each at its own; nothing held is a start-over.
            var changes = await copy.ChangedChatsAsync(since, default);
            Check(changes is { Reset: false, Chats: [{ ChatId: A }] } && changes.Chats[0].Revision == patch.Revision && changes.Revision == Revision(first, db.Seq), string.Join(",", changes.Chats));
            Check((await copy.ChangedChatsAsync(null, default)) is { Reset: true, Chats.Count: 0 } && (await copy.ChangedChatsAsync("x.1", default)).Reset, "no revision held starts over");
            Check((await copy.ChangedChatsAsync(changes.Revision, default)) is { Reset: false, Chats.Count: 0 }, "nothing changed since the newest");

            // A reset written while a patch's changes were read takes what it replaced with no row to say so: start
            // over, never a patch.
            copy.AfterChangesRead = chat => { lock (chat.Numbers) chat.ResetSeq = db.Seq; };
            var crossed = await copy.SinceAsync(a, since, 10, default);
            copy.AfterChangesRead = null;
            Check(crossed.Reset && Ids(crossed) == "a1,a3,a4,a5", Describe(crossed));
            // And a revision from before the conversation's last reset can't be patched either.
            Check((await copy.SinceAsync(a, since, 10, default)).Reset, "a revision from before the reset starts over");
            Check((await copy.SinceAsync(a, crossed.Revision, 10, default)) is { Reset: false, Messages.Count: 0 }, "the start-over's revision patches from there");

            // A client's copy against what is held: the same, different, behind, or unknown.
            var held = (await copy.SinceAsync(b, null, 10, default));
            HistoryCopyDigest Digest(HistorySyncResult answer, IReadOnlyList<ChatMessage> messages, string? revision = null) =>
                new(B, revision ?? answer.Revision, messages[0].Timestamp, messages[0].SortKey, messages[0].Id, messages.Count, HistoryDigest.Of(messages));
            Check((await copy.CompareAsync(Digest(held, held.Messages), default)) is { Outcome: HistoryCopyOutcomes.Same, Count: 3 }, "the same copy");
            var edited = held.Messages.Select(message => message.Id == "b2" ? message with { Text = "other words" } : message).ToArray();
            Check((await copy.CompareAsync(Digest(held, edited), default)) is { Outcome: HistoryCopyOutcomes.Differ, Count: 3 }, "a different copy");
            Check((await copy.CompareAsync(Digest(held, held.Messages, Revision(held, Seq(held) - 1)), default)).Outcome == HistoryCopyOutcomes.Behind, "a copy from before the conversation's revision");
            Check((await copy.CompareAsync(Digest(held, held.Messages, "another-epoch.9"), default)).Outcome == HistoryCopyOutcomes.Unknown, "another epoch's copy");
            Check((await copy.CompareAsync(Digest(held, held.Messages) with { ChatId = "svc:none" }, default)) is { Outcome: HistoryCopyOutcomes.Unknown, Count: 0 }, "a conversation not held");
            Console.WriteLine("PASS History at a revision, on the copy itself: no revision, another epoch, one ahead of the store or from before a reset start over with the newest page; a change after one is a patch of what was put and what went; a reset written while a patch is read starts over; the conversations changed since a revision each at its own; a client's copy is the same, different, behind or unknown");
        }
        finally
        {
            stop.Cancel();
            copy.Queue.Complete();
            db.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
        }
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HistoryRevisionChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static string Ids(HistorySyncResult answer) => string.Join(",", answer.Messages.Select(message => message.Id));

    private static string Describe(HistorySyncResult answer) => $"reset={answer.Reset} more={answer.MoreOlder} complete={answer.Complete} ids={Ids(answer)} removed={string.Join(",", answer.Removed)} rev={answer.Revision}";

    private static long Seq(HistorySyncResult answer) => long.Parse(answer.Revision[(answer.Revision.LastIndexOf('.') + 1)..], System.Globalization.CultureInfo.InvariantCulture);

    private static string Revision(HistorySyncResult like, long seq) => like.Revision[..(like.Revision.LastIndexOf('.') + 1)] + seq.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private sealed class Facts : IHistoryFacts
    {
        public HistoryFacts FactsOf(string chatId) => HistoryFacts.Plain;
        public bool TryTakeUnaskedRead(string chatId) => true;
    }

    // A service that answers every conversation in one page, and resolves a message by its id.
    private sealed class Service : IChatReader, IMessageSender
    {
        private readonly Dictionary<string, List<ChatMessage>> threads = new(StringComparer.Ordinal);
        private int minute;

        public void Thread(string chat, int count)
        {
            lock (threads) threads[chat] = [];
            Add(chat, [.. Enumerable.Range(1, count).Select(i => chat[^1] + i.ToString(System.Globalization.CultureInfo.InvariantCulture))]);
        }

        public void Add(string chat, params string[] ids)
        {
            lock (threads)
                foreach (var id in ids)
                    threads[chat].Add(new(id, chat, "p", "Person", new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(++minute), id.PadLeft(8, '0'), "words " + id, "text",
                        false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>())));
        }

        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            lock (threads) return Task.FromResult(new Page<ChatMessage>(olderThan is null ? [.. threads[chatId]] : [], false, null, null));
        }

        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            lock (threads) return Task.FromResult(threads[chatId].Single(message => message.Id == messageId));
        }

        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
