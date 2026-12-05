using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MessageLink.App.Services.Messenger;
using MessageLink.WindowsPlatform;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Search across Messenger's kept history (MessengerKeptHistory), against a synthetic messages.db built here with the
// helper's own schema and its own DPAPI cell format. Nothing real is opened: the store sits under the harness's scratch
// data root, and every name and word in it is invented.
internal static class MessengerHistorySearchChecks
{
    private const string Self = "100001";
    private const long Ana = 200002, Ben = 300003;
    private static readonly DateTimeOffset T0 = new(2025, 3, 10, 12, 0, 0, TimeSpan.Zero);
    // Words that must never reach a log line: the query, message text and every name in the store.
    private static readonly string[] Secrets = ["birthday", "Birthday", "beach", "anniversary", "Ana", "Ben", "Trip", "Synthetic", "cake"];

    public static async Task RunAsync()
    {
        var count = 0;
        void Pass(string text) { count++; Console.WriteLine("PASS Messenger kept history search: " + text); }

        // Where the helper keeps an account's store: its messengerAccountFolder, under the app's data root.
        var who = MessengerKeptAccount.For(Self);
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("messenger:" + Self)))[..32];
        Check(who.OwnerKey == key && who.DatabasePath == Path.Combine(HarnessIsolation.DataRoot, "Messenger", "accounts", key, "messages.db"));
        Check(MessengerKeptAccount.StoreKey(Self) == key);
        var folder = Path.GetDirectoryName(who.DatabasePath)!;
        Directory.CreateDirectory(folder);
        var filler = int.TryParse(Environment.GetEnvironmentVariable("MESSAGELINK_KEPT_SEARCH_ROWS"), out var rows) && rows > 0 ? rows : 2000;
        var built = Stopwatch.StartNew();
        CreateStore(who.DatabasePath, key, filler);
        var sealMs = built.ElapsedMilliseconds;
        Pass("the store is found where the helper keeps it, named by the helper's own account key");

        var lines = new ConcurrentQueue<string>();
        var live = new Dictionary<string, ChatSummary>();
        var search = new MessengerKeptHistory(() => who, id => live.GetValueOrDefault(id), lines.Enqueue, new MessengerSealedCells());
        var fileBefore = Fingerprint(who.DatabasePath);

        // Schema read, and matches across conversations: one-to-one, group and encrypted, newest first, with the
        // conversation, the sender and the time a result shows.
        var heapBefore = GC.GetTotalMemory(true);
        var first = Stopwatch.StartNew();
        var hits = await search.SearchAsync(new("birthday", SearchKind.Messages), default);
        var firstMs = first.ElapsedMilliseconds;
        var heapMb = (GC.GetTotalMemory(true) - heapBefore) / 1048576;
        Check(hits.Select(h => h.Message!.Id).SequenceEqual(["messenger:m3", "messenger:m2", "messenger:m1"]));
        var byId = hits.ToDictionary(h => h.Message!.Id);
        Check(byId["messenger:m1"].Chat is { Id: "messenger:5001", Title: "Ana Synthetic", Network: "Messenger", Type: "single" });
        Check(byId["messenger:m1"].Message is { SenderName: "Ana Synthetic", IsOutgoing: false, ChatId: "messenger:5001", SenderId: "fb:200002" });
        Check(byId["messenger:m1"].Message!.Timestamp == T0 && byId["messenger:m1"].Message!.Text == "Happy birthday, the cake is ready");
        Check(byId["messenger:m2"].Chat is { Title: "Trip planning", Type: "group" } && byId["messenger:m2"].Message!.SenderName == "Ben Example");
        Check(byId["messenger:m3"].Chat.IsEncrypted == true && byId["messenger:m3"].Message!.IsOutgoing);
        Check(byId["messenger:m3"].Chat.Participants.Any(p => p.IsSelf == true && p.Id == "fb:" + Self));
        Pass("sealed cells open as this Windows user and match across one-to-one, group and encrypted conversations, newest first");

        // The helper seals with the same prefix and entropy this reader opens with, byte for byte.
        var (helperPrefix, helperEntropy) = HelperSealDeclarations();
        Check(MessengerSealedCells.Prefix.SequenceEqual("MLP\x01"u8.ToArray()) && helperPrefix.SequenceEqual(MessengerSealedCells.Prefix));
        Check(MessengerSealedCells.Entropy.SequenceEqual("Message Link Messenger retained history v1"u8.ToArray()) && helperEntropy.SequenceEqual(MessengerSealedCells.Entropy));
        // Another entropy, any other prefix and plaintext do not open: no such cell is read as text.
        var cellsHere = new MessengerSealedCells();
        var otherEntropy = Encoding.ASCII.GetBytes("other Messenger kept-history entropy v1");
        Check(cellsHere.Open(Seal("synthetic note")) is { } openedHere && Encoding.UTF8.GetString(openedHere) == "synthetic note");
        Check(cellsHere.Open(Seal("synthetic note", otherEntropy, MessengerSealedCells.Prefix)) is null);
        Check(cellsHere.Open(Seal("synthetic note", MessengerSealedCells.Entropy, [(byte)'M', (byte)'S', (byte)'P', 2])) is null);
        Check(cellsHere.Open(Seal("synthetic note", MessengerSealedCells.Entropy, [(byte)'X', (byte)'Y', (byte)'Z', 1])) is null);
        Check(cellsHere.Open(Encoding.UTF8.GetBytes("synthetic plaintext")) is null && cellsHere.Open([.. MessengerSealedCells.Prefix]) is null);
        Pass("the helper and this reader share the Message Link prefix and entropy, and a foreign or plaintext cell does not open");

        Check(!hits.Any(h => h.Message!.Id is "messenger:m4" or "messenger:m5" or "messenger:m8"));
        Check((await search.SearchAsync(new("secret", SearchKind.Messages), default)).Count == 0);
        Check((await search.SearchAsync(new("timestamps", SearchKind.Messages), default)).Count == 0);
        Pass("a message taken back, a deleted conversation and the part of one cleared before its cutoff stay out");

        // Filters: service, conversation, dates, person and content, as the dialog passes them.
        Check((await search.SearchAsync(new("birthday", SearchKind.Messages, Filters: new(Service: "Google Messages")), default)).Count == 0);
        Check((await search.SearchAsync(new("birthday", SearchKind.Messages, Filters: new(Service: "Messenger")), default)).Count == 3);
        Check((await search.SearchAsync(new("birthday", SearchKind.Messages, "messenger:5002"), default)).Single().Message!.Id == "messenger:m2");
        Check((await search.SearchAsync(new("birthday", SearchKind.Messages, "instagram:5002"), default)).Count == 0);
        var day = DateOnly.FromDateTime(T0.AddDays(1).LocalDateTime);
        Check((await search.SearchAsync(new("birthday", SearchKind.Messages, Filters: new(From: day, Through: day)), default)).Single().Message!.Id == "messenger:m2");
        Check((await search.SearchAsync(new("birthday", SearchKind.Messages, Filters: new(Person: "ben")), default)).Select(h => h.Message!.Id)
            .SequenceEqual(["messenger:m3", "messenger:m2"]));
        var photos = await search.SearchAsync(new("", SearchKind.Messages, Filters: new(Content: SearchContent.Photos)), default);
        Check(photos.Single().Message is { Id: "messenger:m6", Text: "" } photo && photo.Attachments.Single() is { Type: "img", Name: "beach.jpg", Id: null, SourceUrl: null });
        Check((await search.SearchAsync(new("beach", SearchKind.Messages), default)).Single().Message!.Id == "messenger:m6");
        Check((await search.SearchAsync(new("guide", SearchKind.Messages, Filters: new(Content: SearchContent.Links)), default)).Single().Message!.Id == "messenger:m7");
        Check((await search.SearchAsync(new("birthday", SearchKind.Conversations), default)).Count == 0);
        Pass("service, conversation, inclusive dates, person and photo/link filters apply to kept messages and their attachments");

        // A conversation the list has shown this session is shown as the list shows it (local names included).
        live["messenger:5001"] = (await search.SearchAsync(new("cake", SearchKind.Messages), default)).Single().Chat with { Title = "Ana (my name for her)" };
        Check((await search.SearchAsync(new("cake", SearchKind.Messages), default)).Single().Chat.Title == "Ana (my name for her)");
        live.Clear();
        Pass("a conversation the list has shown is presented as the list shows it");

        // Read-only: byte for byte the same file, nothing beside it, and an unchanged store costs no re-read.
        Check(Fingerprint(who.DatabasePath) == fileBefore);
        Check(Directory.GetFiles(folder).Select(Path.GetFileName).SequenceEqual(["messages.db"]));
        lines.Clear();
        await search.SearchAsync(new("birthday", SearchKind.Messages), default);
        Check(lines.Single().StartsWith("kept search outcome=unchanged ", StringComparison.Ordinal));
        Pass("searching leaves the store byte for byte unchanged, creates no journal or copy, and does not re-read an unchanged store");

        // What the helper writes afterwards is seen at the next search, reopening only the rows that changed.
        using (var writer = Writer(who.DatabasePath))
        {
            Exec(writer, "UPDATE encrypted_message SET body=$b, edited_at=$e WHERE id='m1'", ("$b", Seal("Happy anniversary, the cake is ready")), ("$e", T0.AddHours(1).ToUnixTimeMilliseconds()));
            Exec(writer, "DELETE FROM encrypted_message WHERE id='m2'");
            InsertMessage(writer, "m9", 5002, Ben, "A later birthday reminder", T0.AddDays(5));
        }
        lines.Clear();
        hits = await search.SearchAsync(new("birthday", SearchKind.Messages), default);
        Check(hits.Select(h => h.Message!.Id).SequenceEqual(["messenger:m9", "messenger:m3"]));
        Check((await search.SearchAsync(new("anniversary", SearchKind.Messages), default)).Single().Message is { Id: "messenger:m1", EditedAt: not null });
        var read = lines.Single(line => line.StartsWith("kept history read ", StringComparison.Ordinal));
        // The legacy plaintext row stays counted as unreadable but is not opened again while its bytes are unchanged.
        Check(Number(read, "opened") == 4 && Number(read, "unreadable") == 1);
        Pass("edits, removals and new rows the helper writes are found at the next search, reopening only what changed");

        // A helper-style writer (rollback journal, five-second busy timeout) keeps committing while searches read.
        var sealedRows = Enumerable.Range(0, 400).Select(i => Seal($"concurrent note {i}")).ToArray();
        var writes = new List<double>();
        Exception? writerFailure = null;
        var writing = Task.Run(() =>
        {
            try
            {
                using var writer = Writer(who.DatabasePath);
                for (var batch = 0; batch < 80; batch++)
                {
                    var clock = Stopwatch.StartNew();
                    using (var transaction = writer.BeginTransaction())
                    {
                        for (var i = 0; i < 5; i++)
                        {
                            var n = batch * 5 + i;
                            Exec(writer, "INSERT INTO encrypted_message (id, thread, sender, body, at, encrypted) VALUES ($i, 5001, $s, $b, $a, 0)",
                                ("$i", "c" + n), ("$s", Ana), ("$b", sealedRows[n]), ("$a", T0.AddDays(9).AddSeconds(n).ToUnixTimeMilliseconds()));
                        }
                        transaction.Commit();
                    }
                    lock (writes) writes.Add(clock.Elapsed.TotalMilliseconds);
                    // A pause between commits for searches to fall into. Spun, not slept: Thread.Sleep(10) is a whole
                    // 15.6 ms timer tick on Windows, a second and a quarter over the 80 commits.
                    var pause = Stopwatch.StartNew();
                    while (pause.ElapsedMilliseconds < 5) Thread.SpinWait(50);
                }
            }
            catch (Exception error) { writerFailure = error; }
        });
        var searches = 0;
        while (!writing.IsCompleted) { await search.SearchAsync(new("birthday", SearchKind.Messages), default); searches++; }
        await writing;
        Check(writerFailure is null && writes.Count == 80 && searches > 0);
        var slowestWrite = writes.Max();
        Check(slowestWrite < 1000);
        Check((await search.SearchAsync(new("concurrent", SearchKind.Messages), default)).Count == 400);
        Pass($"a helper-style writer is never held up by searching: 80 commits, slowest {slowestWrite:F0} ms, over {searches} searches");

        // Busy: a writer holding the store's exclusive lock. A search already holding an index answers from it; one
        // with none answers nothing; neither throws, and both are back once the lock is gone.
        var fresh = new MessengerKeptHistory(() => who, _ => null, lines.Enqueue, new MessengerSealedCells());
        using (var holder = Writer(who.DatabasePath))
        {
            using var exclusive = holder.CreateCommand();
            exclusive.CommandText = "BEGIN EXCLUSIVE";
            exclusive.ExecuteNonQuery();
            InsertMessage(holder, "m10", 5001, Ana, "birthday while locked", T0.AddDays(20));
            var clock = Stopwatch.StartNew();
            lines.Clear();
            var stale = await search.SearchAsync(new("birthday", SearchKind.Messages), default);
            var none = await fresh.SearchAsync(new("birthday", SearchKind.Messages), default);
            Check(clock.ElapsedMilliseconds < 5000);
            Check(stale.Select(h => h.Message!.Id).SequenceEqual(["messenger:m9", "messenger:m3"]) && none.Count == 0);
            Check(lines.Count(line => line.StartsWith("kept search outcome=busy ", StringComparison.Ordinal)) == 2);
            exclusive.CommandText = "COMMIT";
            exclusive.ExecuteNonQuery();
        }
        Check((await fresh.SearchAsync(new("birthday", SearchKind.Messages), default)).Select(h => h.Message!.Id).SequenceEqual(["messenger:m10", "messenger:m9", "messenger:m3"]));
        Pass("a store busy past the timeout is skipped quietly, keeping the last index, and read again once free");

        // Missing, corrupt, another account's, and nobody signed in: nothing, quietly, and nothing written.
        var missing = who with { DatabasePath = Path.Combine(folder, "absent", "messages.db") };
        Check((await new MessengerKeptHistory(() => missing, _ => null, lines.Enqueue, new MessengerSealedCells()).SearchAsync(new("birthday", SearchKind.Messages), default)).Count == 0);
        Check(!File.Exists(missing.DatabasePath) && !Directory.Exists(Path.GetDirectoryName(missing.DatabasePath)));
        var corruptPath = Path.Combine(folder, "corrupt", "messages.db");
        Directory.CreateDirectory(Path.GetDirectoryName(corruptPath)!);
        File.WriteAllBytes(corruptPath, [.. Encoding.ASCII.GetBytes("SQLite format 3\0"), .. Enumerable.Repeat((byte)0x5a, 4000)]);
        var corruptBefore = Fingerprint(corruptPath);
        Check((await new MessengerKeptHistory(() => who with { DatabasePath = corruptPath }, _ => null, lines.Enqueue, new MessengerSealedCells()).SearchAsync(new("birthday", SearchKind.Messages), default)).Count == 0);
        Check(Fingerprint(corruptPath) == corruptBefore);
        var otherAccount = new MessengerKeptHistory(() => who with { OwnerKey = new string('0', 32) }, _ => null, lines.Enqueue, new MessengerSealedCells());
        Check((await otherAccount.SearchAsync(new("birthday", SearchKind.Messages), default)).Count == 0);
        MessengerKeptAccount? signedIn = who;
        var signOut = new MessengerKeptHistory(() => signedIn, _ => null, lines.Enqueue, new MessengerSealedCells());
        Check((await signOut.SearchAsync(new("birthday", SearchKind.Messages), default)).Count == 3);
        signedIn = null;
        Check((await signOut.SearchAsync(new("birthday", SearchKind.Messages), default)).Count == 0);
        foreach (var outcome in new[] { "missing", "unreadable", "other_account", "no_account" })
            Check(lines.Any(line => line.StartsWith($"kept search outcome={outcome} ", StringComparison.Ordinal)));
        Pass("a missing, corrupt or other account's store, or no signed-in account, answers nothing without an error or a write");

        // Merged with the other services: the Google archive, the session catalogue and kept Messenger history page
        // together newest first, and a message the session has loaded is answered once, by the catalogue.
        var tokens = new Tokens();
        var catalog = new LocalSearchCatalog();
        var generation = catalog.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        var instagram = Chat("instagram:a", "Instagram", "Friend");
        var messengerChat = hits.Single(h => h.Message!.Id == "messenger:m9").Chat;
        catalog.Observe([instagram, messengerChat], generation);
        var sessionCopy = Message("messenger:5002", "messenger:m9", T0.AddDays(5)) with { Text = "A later birthday reminder" };
        catalog.Observe([Message(instagram.Id, "ig-1", T0.AddDays(3)) with { Text = "Instagram birthday" }, sessionCopy], generation);
        var google = Chat("google-direct:a", "Google Messages", "Friend");
        var archive = new Archive([.. Enumerable.Range(0, 40).Select(i => new SearchHit(google, Message(google.Id, "g" + i, T0.AddDays(4).AddMinutes(-i)) with { Text = "google birthday " + i }))]);
        var backend = new UniversalSearchBackend(archive, catalog, tokens, kept: search);
        Check(backend.SearchScopeDescription.StartsWith("Searches Google Messages and Messenger history saved on this PC, the Instagram and Voice messages", StringComparison.Ordinal));
        var found = new List<SearchHit>(); string? cursor = null;
        do
        {
            var page = await backend.SearchAsync(new("birthday", SearchKind.Messages), cursor);
            found.AddRange(page.Items); cursor = page.OldestCursor;
        } while (cursor is not null);
        Check(found.Count == 40 + 1 + 3 && found.Select(h => MessageIdentity.Key(h.Message!)).Distinct().Count() == found.Count);
        Check(found.Select(h => h.Message!.Timestamp).SequenceEqual(found.Select(h => h.Message!.Timestamp).OrderDescending()));
        Check(found.Count(h => h.Message!.Id == "messenger:m9") == 1 && found.Single(h => h.Message!.Id == "messenger:m9").Message == sessionCopy);
        Check(found.Select(h => h.Chat.Network).Distinct().Order().SequenceEqual(["Google Messages", "Instagram", "Messenger"]));
        Check((await backend.SearchAsync(new("birthday", SearchKind.Messages, Filters: new(Service: "Instagram")))).Items.Single().Message!.Id == "ig-1");
        Pass("kept Messenger results merge with Google's archive and the session's results, newest first, without duplicates");

        // A search cancelled while the store is first read leaves the read going for the next search.
        var patient = new MessengerKeptHistory(() => who, _ => null, lines.Enqueue, new MessengerSealedCells());
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try { await patient.SearchAsync(new("birthday", SearchKind.Messages), cancelled.Token); Check(false); }
            catch (OperationCanceledException) { }
        }
        patient.Warm();
        Check((await patient.SearchAsync(new("birthday", SearchKind.Messages), default)).Count == 3);
        Pass("a cancelled search and a warm-up share one read of the store");

        // The log: counts and timings only, never the words searched for, the text or anyone's name.
        Check(lines.Count > 10 && lines.All(line => line.StartsWith("kept ", StringComparison.Ordinal)));
        Check(!lines.Any(line => Secrets.Any(secret => line.Contains(secret, StringComparison.OrdinalIgnoreCase))));
        Check(lines.Where(line => line.StartsWith("kept search ", StringComparison.Ordinal)).All(line => line.Contains(" ms=", StringComparison.Ordinal) && line.Contains(" hits=", StringComparison.Ordinal)));
        Pass("each search logs one line of counts and timings, never the query, text or names");

        // Opening a kept result further back than a conversation holds (its newest 1,000 messages) says so plainly, once;
        // one that is simply gone from history that far back still says it is no longer there.
        var deep = new DeepReader();
        using (var conversation = new ConversationViewModel(deep, new()))
        {
            Check(!await conversation.OpenSearchResultAsync(new(deep.Chat, deep.At(0))));
            Check(conversation.Status == ConversationViewModel.SearchResultTooOld && deep.Pages <= 21);
            Check(conversation.Messages.Count == 1000);
            Check(!await conversation.OpenSearchResultAsync(new(deep.Chat, deep.At(1400) with { Id = "gone" })));
            Check(conversation.Status == "This result is no longer available in the loaded history.");
            Check(await conversation.OpenSearchResultAsync(new(deep.Chat, deep.At(600))));
        }
        Pass("a kept result older than a conversation holds opens the conversation and says plainly why it cannot be reached");

        using (var conversation = new ConversationViewModel(deep, new()))
        {
            var renders = 0;
            conversation.HistoryChanged += (_, _) => renders++;
            Check(await conversation.OpenSearchResultAsync(new(deep.Chat, deep.At(1100))));
            Check(renders == 2 && conversation.Messages.Count == 450 && conversation.Messages[0].Message.Id == "messenger:d1050");
        }
        Pass("a result several pages back is read to with one page before it, and drawn once rather than page by page");

        // Where the history is kept on this PC, a result at any depth is read around in one read: a window drawn
        // instead of the newest messages, paged from in both directions, and given up for the conversation's own
        // history once the rows on screen are in it, or by Latest. The conversation's cached history never holds the
        // window's rows.
        var kept = new DeepWindows(deep);
        var cache = new ConversationCache();
        using (var conversation = new ConversationViewModel(deep, cache, windows: kept))
        {
            var renders = 0;
            conversation.HistoryChanged += (_, _) => renders++;
            Check(await conversation.OpenSearchResultAsync(new(deep.Chat, deep.At(100))));
            Check(conversation.IsInWindow && renders == 2 && kept.Reads == 1);
            Check(conversation.Messages[0].Message.Id == "messenger:d40" && conversation.Messages[^1].Message.Id == "messenger:d279");
            Check(cache.Get(deep.Chat.Id)!.Messages.All(m => int.Parse(m.Id["messenger:d".Length..]) >= 1450));
            Check(conversation.HasMore && conversation.HasNewer);
            await conversation.LoadOlderCommand.ExecuteAsync(null);
            Check(conversation.Messages[0].Message.Id == "messenger:d0" && !conversation.HasMore);
            Check(!conversation.JoinHistoryAt(MessageIdentity.Key(conversation.Messages[0].Message)));
            for (var page = 0; page < 40 && conversation.HasNewer; page++) await conversation.LoadNewerCommand.ExecuteAsync(null);
            Check(!conversation.HasNewer && conversation.IsInWindow && conversation.Messages.Count <= 600);
            Check(conversation.Messages.Any(m => m.Message.Id == "messenger:d1460"));
            Check(conversation.JoinHistoryAt(MessageIdentity.Key(deep.At(1460))));
            Check(!conversation.IsInWindow && conversation.Messages[^1].Message.Id == "messenger:d1499" && conversation.Messages[0].Message.Id == "messenger:d1460" && conversation.HasMore);

            Check(await conversation.OpenSearchResultAsync(new(deep.Chat, deep.At(300))));
            var leaving = 0;
            conversation.WindowLeaving += (_, _) => leaving++;
            conversation.LeaveWindow();
            Check(!conversation.IsInWindow && leaving == 1 && conversation.Messages[^1].Message.Id == "messenger:d1499" && conversation.Messages.Count == ConversationViewModel.DrawnRows);
        }
        using (var conversation = new ConversationViewModel(deep, new(), windows: kept))
        {
            // Close enough that the window reaches the loaded history: one run of messages, no window.
            Check(await conversation.OpenSearchResultAsync(new(deep.Chat, deep.At(1420))));
            Check(!conversation.IsInWindow && conversation.Messages[0].Message.Id == "messenger:d1360" && conversation.Messages[^1].Message.Id == "messenger:d1499");
        }
        Pass("a result at any depth opens in a window around it, pages both ways, and gives way to the conversation's own history");

        // A kept row can lack what its photo needs: the window is drawn at once, and the service's copies replace their
        // rows.
        kept.Fresh = rows => [.. rows.Where((_, index) => index % 2 == 0).Select(m => m with { Text = "fresh" })];
        using (var conversation = new ConversationViewModel(deep, new(), windows: kept))
        {
            Check(await conversation.OpenSearchResultAsync(new(deep.Chat, deep.At(300))));
            Check(conversation.IsInWindow && conversation.Messages.Count(row => row.Message.Text == "fresh") == conversation.Messages.Count / 2);
        }
        kept.Fresh = null;
        Pass("a window's rows are replaced by the service's fresher copies when they come");

        // A merge with a service that keeps nothing here (Instagram) still has a window: its Messenger member's,
        // without the Instagram rows from then. A result from the Instagram member is not in it, and the caller pages
        // back as it does without a window.
        var merges = new MergedConversations(new PrivateState(new WindowStore(), new WindowTokens()));
        static ChatSummary Direct(ChatSummary chat, string id, string network) =>
            chat with { Id = id, Network = network, Participants = [new ChatParticipant(id + ":person", "Friend", IsSelf: false)] };
        var mergedId = await merges.MergeAsync("Friend", [Direct(deep.Chat, deep.Chat.Id, "Messenger"), Direct(deep.Chat, "instagram:9", "Instagram")]);
        var mergedWindows = new MergedHistoryWindows(kept, merges);
        Check(mergedWindows.CanReadWindow(mergedId));
        var mergedWindow = await mergedWindows.ReadWindowAsync(mergedId, deep.At(300).Timestamp, 10, 10);
        Check(mergedWindow.Messages.Count == 20 && mergedWindow.Messages.All(m => m.ChatId == deep.Chat.Id) && mergedWindow.MoreOlder && mergedWindow.MoreNewer);
        Check(!(await mergedWindows.ReadWindowAsync(mergedId, deep.At(300).Timestamp, 10, 10)).Messages.Any(m => m.ChatId == "instagram:9"));
        Pass("a merge with a service that keeps nothing here is read around a moment from the services that do");

        // Timing on this store: the first read opens every sealed cell; later searches reuse the index.
        var timer = Stopwatch.StartNew();
        await search.SearchAsync(new("birthday", SearchKind.Messages), default);
        var unchangedMs = timer.ElapsedMilliseconds;
        timer.Restart();
        var broad = await search.SearchAsync(new("filler", SearchKind.Messages), default);
        var broadMs = timer.ElapsedMilliseconds;
        using (var writer = Writer(who.DatabasePath)) InsertMessage(writer, "m13", 5001, Ana, "one more birthday", T0.AddDays(30));
        timer.Restart();
        Check((await search.SearchAsync(new("birthday", SearchKind.Messages), default)).Count == 4);
        var changedMs = timer.ElapsedMilliseconds;
        Console.WriteLine($"  timing kept store rows={filler + 13} first_search_ms={firstMs} unchanged_search_ms={unchangedMs} " +
            $"broad_search_ms={broadMs} (hits={broad.Count}) one_new_row_search_ms={changedMs} index_heap_mb={heapMb} (seal_ms={sealMs} to build the store)");
        Check(count == 19);
    }

    // ---- The synthetic store -------------------------------------------------------------------------------------

    // How the store's cells are sealed while CreateStore writes them: DPAPI as on Windows, unless a check gives the
    // Linux server's format.
    [ThreadStatic] private static Func<string, byte[]>? sealing;
    private static byte[] Sealed(string value) => (sealing ?? Seal)(value);

    internal static void CreateStore(string path, string owner, int filler, Func<string, byte[]>? seal = null)
    {
        sealing = seal;
        try { WriteStore(path, owner, filler); }
        finally { sealing = null; }
    }

    private static void WriteStore(string path, string owner, int filler)
    {
        using var connection = Writer(path);
        // The helper's schema as openMessageStore and receiptstore.go leave it after every migration.
        Exec(connection, """
            CREATE TABLE encrypted_message (id TEXT PRIMARY KEY, thread INTEGER NOT NULL, sender INTEGER NOT NULL, body TEXT NOT NULL,
              at INTEGER NOT NULL, reply TEXT NOT NULL DEFAULT '', ai_updated_at INTEGER NOT NULL DEFAULT 0, edited_at INTEGER NOT NULL DEFAULT 0,
              card_text TEXT NOT NULL DEFAULT '', encrypted INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE encrypted_media (id TEXT PRIMARY KEY, message TEXT NOT NULL, thread INTEGER NOT NULL, name TEXT NOT NULL, mime TEXT NOT NULL,
              size INTEGER NOT NULL, width INTEGER NOT NULL, height INTEGER NOT NULL, video INTEGER NOT NULL, animated INTEGER NOT NULL, kind TEXT NOT NULL,
              transport BLOB NOT NULL, at INTEGER NOT NULL, link TEXT NOT NULL DEFAULT '');
            CREATE TABLE encrypted_share (message TEXT PRIMARY KEY, payload BLOB NOT NULL);
            CREATE TABLE message_attachment (id TEXT PRIMARY KEY, message TEXT NOT NULL, thread INTEGER NOT NULL, name TEXT NOT NULL, mime TEXT NOT NULL,
              size INTEGER NOT NULL, width INTEGER NOT NULL, height INTEGER NOT NULL, video INTEGER NOT NULL, animated INTEGER NOT NULL, source TEXT NOT NULL,
              preview TEXT NOT NULL, playable TEXT NOT NULL, previewSource TEXT NOT NULL, link TEXT NOT NULL DEFAULT '', description TEXT NOT NULL DEFAULT '');
            CREATE TABLE encrypted_reaction (message TEXT NOT NULL, actor INTEGER NOT NULL, thread INTEGER NOT NULL, emoji TEXT NOT NULL, PRIMARY KEY (message, actor));
            CREATE TABLE deleted_message (id TEXT PRIMARY KEY, thread INTEGER NOT NULL, at INTEGER NOT NULL);
            CREATE TABLE thread_identity (thread INTEGER PRIMARY KEY, identity BLOB NOT NULL);
            CREATE TABLE thread_mapping (jid INTEGER PRIMARY KEY, thread INTEGER NOT NULL);
            CREATE TABLE thread_contact (id INTEGER PRIMARY KEY, name TEXT NOT NULL, picture TEXT NOT NULL);
            CREATE TABLE receipt_watermark (thread INTEGER NOT NULL, contact INTEGER NOT NULL, read_mark INTEGER NOT NULL, read_from INTEGER NOT NULL,
              read_at INTEGER NOT NULL, delivered INTEGER NOT NULL, PRIMARY KEY (thread, contact));
            CREATE TABLE receipt_waiting (message TEXT NOT NULL, thread INTEGER NOT NULL, contact INTEGER NOT NULL, kind INTEGER NOT NULL, at INTEGER NOT NULL,
              parked INTEGER NOT NULL, PRIMARY KEY (message, contact, kind));
            CREATE TABLE store_owner (slot INTEGER PRIMARY KEY CHECK(slot=1), owner TEXT NOT NULL);
            """);
        using var transaction = connection.BeginTransaction();
        Exec(connection, "INSERT INTO store_owner(slot, owner) VALUES(1, $o)", ("$o", owner));
        foreach (var (id, name) in new[] { (long.Parse(Self), "Me Synthetic"), (Ana, "Ana Synthetic"), (Ben, "Ben Example") })
            Exec(connection, "INSERT INTO thread_contact (id, name, picture) VALUES ($i, $n, $p)", ("$i", id), ("$n", Sealed(name)), ("$p", Sealed("")));
        void Identity(long thread, string name, int kind, long[] members, bool deleted = false, long deletedAt = 0) =>
            Exec(connection, "INSERT INTO thread_identity (thread, identity) VALUES ($t, $d)", ("$t", thread), ("$d", Sealed(JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["Key"] = thread, ["Name"] = name, ["Picture"] = "", ["Folder"] = "inbox", ["Snippet"] = "", ["Kind"] = kind,
                ["Participants"] = members.ToDictionary(member => member.ToString(), _ => new object()), ["Activity"] = T0.AddDays(30).ToUnixTimeMilliseconds(),
                ["ReadAt"] = 0, ["AnchorAt"] = 0, ["AnchorID"] = "", ["CannotReply"] = false, ["Deleted"] = deleted, ["Unresolved"] = false,
                ["DeletedAt"] = deletedAt, ["PreviewOutgoing"] = false,
            }))));
        var me = long.Parse(Self);
        Identity(5001, "", 1, [me, Ana]);
        Identity(5002, "Trip planning", 2, [me, Ana, Ben]);
        Identity(5003, "", 15, [me, Ben]);
        Identity(5004, "Gone", 2, [me, Ana], deleted: true);
        Identity(5005, "Cleared", 2, [me, Ben], deletedAt: T0.AddDays(2).ToUnixTimeMilliseconds());
        InsertMessage(connection, "m1", 5001, Ana, "Happy birthday, the cake is ready", T0);
        InsertMessage(connection, "m2", 5002, Ben, "Birthday plans for the trip", T0.AddDays(1));
        InsertMessage(connection, "m3", 5003, me, "A birthday gift idea", T0.AddDays(2), encrypted: true);
        InsertMessage(connection, "m4", 5004, Ana, "birthday secret", T0.AddDays(3));
        InsertMessage(connection, "m5", 5001, Ana, "birthday taken back", T0.AddDays(3));
        Exec(connection, "INSERT INTO deleted_message (id, thread, at) VALUES ('m5', 5001, $a)", ("$a", T0.AddDays(4).ToUnixTimeMilliseconds()));
        InsertMessage(connection, "m6", 5002, Ana, "", T0.AddDays(1).AddHours(2));
        Exec(connection, """
            INSERT INTO message_attachment (id, message, thread, name, mime, size, width, height, video, animated, source, preview, playable, previewSource, link, description)
            VALUES ('a6', 'm6', 5002, $n, $m, 2048, 640, 480, 0, 0, $x, $x, $x, $x, $e, $e)
            """, ("$n", Sealed("beach.jpg")), ("$m", Sealed("image/jpeg")), ("$x", Sealed("https://example.invalid/synthetic")), ("$e", Sealed("")));
        InsertMessage(connection, "m7", 5003, Ben, "", T0.AddDays(1).AddHours(4), encrypted: true);
        Exec(connection, """
            INSERT INTO encrypted_media (id, message, thread, name, mime, size, width, height, video, animated, kind, transport, at, link)
            VALUES ('e7', 'm7', 5003, $n, $m, 0, 0, 0, 0, 0, $k, $t, $a, $l)
            """, ("$n", Sealed("Synthetic guide")), ("$m", Sealed("text/html")), ("$k", Sealed("share")), ("$t", Sealed("transport")),
            ("$a", T0.AddDays(1).AddHours(4).ToUnixTimeMilliseconds()), ("$l", Sealed("https://example.invalid/guide")));
        InsertMessage(connection, "m8", 5005, Ben, "birthday before the cutoff", T0.AddDays(1));
        // A row the helper hides: no text and nothing attached, which Facebook sends for conversations it has not
        // synced.
        InsertMessage(connection, "m11", 5001, Ana, "", T0.AddDays(6));
        Exec(connection, "UPDATE encrypted_message SET body = x'' WHERE id='m11'");
        Exec(connection, "INSERT INTO encrypted_message (id, thread, sender, body, at) VALUES ('m12', 5001, $s, 'plain legacy timestamps', $a)",
            ("$s", Ana), ("$a", T0.AddDays(7).ToUnixTimeMilliseconds()));
        string[] vocabulary = ["filler", "weather", "meeting", "tomorrow", "lunch", "photos", "garden", "train", "later", "thanks", "sounds", "good", "call", "evening"];
        var random = new Random(7);
        for (var i = 0; i < filler; i++)
        {
            var text = string.Join(' ', Enumerable.Range(0, 8 + random.Next(12)).Select(_ => vocabulary[random.Next(vocabulary.Length)])) + " " + i;
            InsertMessage(connection, "f" + i, 5001 + random.Next(3), random.Next(2) == 0 ? Ana : me, text, T0.AddDays(-400).AddMinutes(i * 7));
        }
        transaction.Commit();
    }

    private static void InsertMessage(SqliteConnection connection, string id, long thread, long sender, string body, DateTimeOffset at, bool encrypted = false) =>
        Exec(connection, "INSERT INTO encrypted_message (id, thread, sender, body, reply, at, encrypted) VALUES ($i, $t, $s, $b, $r, $a, $e)",
            ("$i", id), ("$t", thread), ("$s", sender), ("$b", Sealed(body)), ("$r", Sealed("")), ("$a", at.ToUnixTimeMilliseconds()), ("$e", encrypted ? 1 : 0));

    // As the helper opens its store: read-write, rollback journal, a five-second busy timeout.
    private static SqliteConnection Writer(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        Exec(connection, "PRAGMA busy_timeout=5000");
        return connection;
    }

    private static void Exec(SqliteConnection connection, string sql, params (string Name, object Value)[] values)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    private static string Fingerprint(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(file)) + ":" + File.GetLastWriteTimeUtc(path).Ticks;
    }

    private static long Number(string line, string name)
    {
        var marker = name + "=";
        var at = line.StartsWith(marker, StringComparison.Ordinal) ? 0 : line.IndexOf(" " + marker, StringComparison.Ordinal) is var found and >= 0 ? found + 1 : -1;
        if (at < 0) return -1;
        var start = at + marker.Length;
        var end = line.IndexOf(' ', start);
        return long.Parse(end < 0 ? line[start..] : line[start..end]);
    }

    // A conversation of 1,500 messages served fifty at a time, newest first.
    private sealed class DeepReader : IChatReader
    {
        public int Pages;
        public ChatSummary Chat { get; } = new("messenger:9", "messenger:me", "Deep", "Messenger", "single", null, 0, false, false, false, false, null, null, [],
            null, null, ChatCapabilities.Unknown, [], 0);
        public ChatMessage At(int index) => Message("messenger:9", "messenger:d" + index, T0.AddMinutes(index));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            Pages++;
            var end = olderThan is null ? 1500 : int.Parse(olderThan);
            var start = Math.Max(0, end - 50);
            var items = Enumerable.Range(start, end - start).Select(At).ToArray();
            return Task.FromResult(new Page<ChatMessage>(items, start > 0, start > 0 ? start.ToString() : null, null));
        }
    }

    private sealed class WindowStore : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) { lock (values) return Task.FromResult(values.GetValueOrDefault(key)); }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { lock (values) values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (values) values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (values) return Task.FromResult<IReadOnlyList<string>>([.. values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))]); }
    }
    private sealed class WindowTokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("window-profile");
    }

    // The deep conversation as a kept store answers windows: every one of its 1,500 messages, around any moment.
    private sealed class DeepWindows(DeepReader deep) : IHistoryWindowReader
    {
        public int Reads;
        public Func<ChatMessage[], IReadOnlyList<ChatMessage>>? Fresh;
        private readonly ChatMessage[] all = Enumerable.Range(0, 1500).Select(deep.At).ToArray();
        public bool CanReadWindow(string chatId) => chatId == deep.Chat.Id;
        public Task<HistoryWindow> ReadWindowAsync(string chatId, DateTimeOffset at, int older, int newer, CancellationToken cancellationToken = default)
        {
            Reads++;
            var cut = MergedHistoryWindows.Cut(all, at, older, newer);
            return Task.FromResult(new HistoryWindow(cut.Messages, cut.MoreOlder, cut.MoreNewer)
                { Refreshed = Fresh is null ? null : Task.FromResult(Fresh(cut.Messages)) });
        }
    }

    // protectLocal in the helper's protection_windows.go: a format byte, CryptProtectData with its entropy, "MLP\x01"
    // first.
    private static byte[] Seal(string value) => Seal(value, MessengerSealedCells.Entropy, MessengerSealedCells.Prefix);
    private static byte[] Seal(string value, byte[] entropy, byte[] prefix)
    {
        var payload = new byte[Encoding.UTF8.GetByteCount(value) + 1];
        payload[0] = 1;
        Encoding.UTF8.GetBytes(value, payload.AsSpan(1));
        var input = GCHandle.Alloc(payload, GCHandleType.Pinned);
        var salt = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        try
        {
            var inBlob = new DataBlob { Size = payload.Length, Data = input.AddrOfPinnedObject() };
            var saltBlob = new DataBlob { Size = entropy.Length, Data = salt.AddrOfPinnedObject() };
            if (!CryptProtectData(ref inBlob, null, ref saltBlob, 0, 0, 1, out var output)) throw new InvalidOperationException("DPAPI refused");
            try
            {
                var sealedValue = new byte[prefix.Length + output.Size];
                prefix.CopyTo(sealedValue, 0);
                Marshal.Copy(output.Data, sealedValue, prefix.Length, output.Size);
                return sealedValue;
            }
            finally { LocalFree(output.Data); }
        }
        finally { input.Free(); salt.Free(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int Size; public nint Data; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, ref DataBlob entropy, nint reserved, nint prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);

    private static ChatSummary Chat(string id, string network, string title) => new(id, network + ":account", title, network, "single", T0, 0,
        false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [new("person", title, IsSelf: false)], 1);
    private static ChatMessage Message(string chat, string id, DateTimeOffset at) => new(id, chat, "person", "Friend", at, id,
        "Hello synthetic", "text", false, false, false, null, null, [], [], new("SUCCESS", null, null, null, new Dictionary<string, bool?>()));

    // protectedPrefix and protectedEntropy as protection_windows.go declares them, read from its code with comments
    // taken out and any spacing allowed: a stale value left in a comment cannot pass, and reformatting cannot fail it.
    private static (byte[] Prefix, byte[] Entropy) HelperSealDeclarations()
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "helpers", "Messenger", "helper", "protection_windows.go"));
        var code = Regex.Replace(Regex.Replace(source, @"/\*.*?\*/", "", RegexOptions.Singleline), "//[^\n]*", "");
        var prefixes = Regex.Matches(code, @"\bprotectedPrefix\s*=\s*\[\s*\]\s*byte\s*\{([^}]*)\}");
        var entropies = Regex.Matches(code, @"\bprotectedEntropy\s*=\s*\[\s*\]\s*byte\s*\(\s*""([^""\\]*)""\s*\)");
        Check(prefixes.Count == 1 && entropies.Count == 1);
        var prefix = prefixes[0].Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(item =>
            Regex.Match(item, @"^'(.)'$") is { Success: true } quoted ? (byte)quoted.Groups[1].Value[0] : byte.Parse(item)).ToArray();
        return (prefix, Encoding.ASCII.GetBytes(entropies[0].Groups[1].Value));
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool condition, [CallerLineNumber] int line = 0)
    {
        if (!condition) throw new Exception($"Messenger kept history search assertion failed at MessengerHistorySearchChecks.cs:{line}");
    }

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("test");
    }

    private sealed class Archive(SearchHit[] rows) : ISearchBackend
    {
        public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default)
        {
            var filtered = rows.Where(h => MessageSearch.Matches(h.Chat, h.Message!, request)).ToArray();
            var offset = cursor is null ? 0 : int.Parse(cursor);
            var page = filtered.Skip(offset).Take(7).ToArray(); var more = filtered.Length > offset + page.Length;
            return Task.FromResult(new Page<SearchHit>(page, more, more ? (offset + page.Length).ToString() : null, null));
        }
    }
}
