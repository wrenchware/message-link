using System.Runtime.CompilerServices;
using System.Text;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.App.Services.Helpers;
using MessageLink.Server;
using MessageLink.Storage;
using Microsoft.Data.Sqlite;

// A conversation a connected service keeps saying it doesn't have. The ledger's rule through its interface over a
// scratch history store and a clock moved a day at a time: refused on at least five separate UTC days spanning at least
// fourteen, no answer in between, an outage never counting, the record kept (sealed) across a restart and until its
// forget has finished. And the boundary that gives the ledger its typed answer: each helper's unknown_chat (Messenger's
// store, Google Messages' phone answering a lookup with no conversation), and nothing else.
internal static class RefusedChatChecks
{
    private const string Chat = "svc:r";

    public static async Task RunAsync()
    {
        await RuleAsync();
        await AnswersAsync();
        await RestartAsync();
        await ForgetAsync();
        await MessengerAsync();
        await GoogleAsync();
        await GoogleLedgerAsync();
    }

    private static async Task RuleAsync()
    {
        // Five refusals on one day are one day: a sixth, two weeks on, is the second.
        await using (var rig = await Rig.OpenAsync())
        {
            for (var i = 0; i < 5; i++) await rig.LookUpAsync(0, Refusal());
            await rig.LookUpAsync(14, Refusal());
            Check(rig.Forgotten.Count == 0, "five refusals on one day counted as more than one day");
        }
        Console.WriteLine("PASS Refusals on one day count once toward forgetting a conversation");

        // Five days inside fourteen forget nothing; a refusal fourteen days after the first, the fifth day or later,
        // does, with its one line.
        await using (var rig = await Rig.OpenAsync())
        {
            foreach (var day in new[] { 0, 1, 2, 3, 13 }) await rig.LookUpAsync(day, Refusal());
            Check(rig.Forgotten.Count == 0, "five days inside fourteen forgot the conversation");
            await rig.LookUpAsync(14, Refusal());
            Check(rig.Forgotten.SequenceEqual([Chat]), "five days spanning fourteen did not forget the conversation");
            Check(rig.Lines.SequenceEqual([$"history forget refused chat={ConversationHistory.Tag(Chat)} days=6 first=2026-12-02"]), "the line: " + string.Join(" | ", rig.Lines));
            // Its record went with it: it starts again.
            await rig.LookUpAsync(15, Refusal());
            Check(rig.Forgotten.Count == 1, "a forgotten conversation's record was kept");
        }
        Console.WriteLine("PASS A conversation refused on five days spanning fourteen is forgotten, with one fixed line, and not before");

        // An outage, a disconnected helper or still connecting never counts.
        await using (var rig = await Rig.OpenAsync())
        {
            foreach (var day in new[] { 0, 1, 2, 3 })
                await rig.LookUpAsync(day, new BackendException(day % 2 == 0 ? BackendFailure.Unavailable : BackendFailure.NotReady, $"Messenger is reconnecting."));
            await rig.LookUpAsync(14, Refusal());
            Check(rig.Forgotten.Count == 0, "failures other than a refusal counted toward forgetting");
        }
        Console.WriteLine("PASS An outage never counts toward forgetting a conversation");
    }

    private static async Task AnswersAsync()
    {
        // A lookup the service answers clears the record.
        await using (var rig = await Rig.OpenAsync())
        {
            foreach (var day in new[] { 0, 1, 2, 3 }) await rig.LookUpAsync(day, Refusal());
            await rig.LookUpAsync(4, null);
            await rig.LookUpAsync(14, Refusal());
            Check(rig.Forgotten.Count == 0, "an answered lookup did not clear the refusals before it");
            foreach (var day in new[] { 15, 16, 17, 27 }) await rig.LookUpAsync(day, Refusal());
            Check(rig.Forgotten.Count == 0, "counted from before the answer");
            await rig.LookUpAsync(28, Refusal());
            Check(rig.Forgotten.Count == 1, "counted again from the first refusal after the answer");
        }
        Console.WriteLine("PASS A lookup the service answers clears a conversation's refusals");

        // So does the conversation in a list the service read.
        await using (var rig = await Rig.OpenAsync())
        {
            foreach (var day in new[] { 0, 1, 2, 3 }) await rig.LookUpAsync(day, Refusal());
            await rig.ListAsync();
            await rig.LookUpAsync(14, Refusal());
            Check(rig.Forgotten.Count == 0, "a list that held the conversation did not clear its refusals");
        }
        Console.WriteLine("PASS A conversation in a list the service read has its refusals cleared");
    }

    private static async Task RestartAsync()
    {
        // The record is kept in the store, sealed, so the days before a restart still count after it and the file names
        // no conversation.
        var folder = Rig.NewFolder();
        try
        {
            await using (var before = await Rig.OpenAsync(folder))
                foreach (var day in new[] { 0, 1, 2, 3 }) await before.LookUpAsync(day, Refusal());
            var stored = Directory.GetFiles(folder).Select(File.ReadAllBytes).Select(Encoding.UTF8.GetString).ToArray();
            Check(stored.Length > 0 && stored.All(text => !text.Contains(Chat, StringComparison.Ordinal) && !text.Contains("2026-12-0", StringComparison.Ordinal)),
                "the store's file names the refused conversation");
            await using (var after = await Rig.OpenAsync(folder))
            {
                await after.LookUpAsync(14, Refusal());
                Check(after.Forgotten.SequenceEqual([Chat]), "the refusals before the restart were lost");
            }
            Console.WriteLine("PASS A conversation's refusals are kept across a restart, sealed");

            // An answer before the store has opened still clears what the store kept.
            await using (var before = await Rig.OpenAsync(folder))
                foreach (var day in new[] { 0, 1, 2, 3 }) await before.LookUpAsync(day, Refusal());
            await using (var early = await Rig.OpenAsync(folder, load: false))
            {
                await early.LookUpAsync(4, null, wait: false);
                await early.Ledger.LoadAsync();
                await early.LookUpAsync(14, Refusal());
                Check(early.Forgotten.Count == 0, "an answer before the store opened did not clear its record");
            }
            await using (var later = await Rig.OpenAsync(folder))
            {
                await later.LookUpAsync(15, Refusal());
                Check(later.Forgotten.Count == 0, "the cleared record was not kept cleared");
            }
            Console.WriteLine("PASS A lookup answered before the store opens clears the refusals it kept");

        }
        finally { Rig.Delete(folder); }

        // A refusal counts on the day it was said: one late on day 13, counted after midnight, is not the fourteenth
        // day.
        var other = Rig.NewFolder();
        try
        {
            await using (var before = await Rig.OpenAsync(other))
                foreach (var day in new[] { 0, 1, 2, 3 }) await before.LookUpAsync(day, Refusal());
            await using (var late = await Rig.OpenAsync(other, load: false))
            {
                await late.LookUpAsync(13, Refusal(), wait: false);
                late.Today(14);
                await late.Ledger.LoadAsync();
                await late.Ledger.Counted;
                Check(late.Forgotten.Count == 0, "a refusal was counted on the day it was handled rather than said");
            }
            Console.WriteLine("PASS A refusal counts on the day the service said it");

            // An answer after a refusal still waiting to be counted clears what that refusal adds: the four days after
            // it can't complete the rule.
            await using (var waiting = await Rig.OpenAsync(load: false))
            {
                await waiting.LookUpAsync(20, Refusal(), wait: false);
                await waiting.LookUpAsync(20, null, wait: false);
                await waiting.Ledger.LoadAsync();
                await waiting.Ledger.Counted;
                foreach (var day in new[] { 31, 32, 33, 34 }) await waiting.LookUpAsync(day, Refusal());
                Check(waiting.Forgotten.Count == 0, "a refusal counted after the answer that followed it");
            }
            Console.WriteLine("PASS An answer counts after the refusals reported before it");
        }
        finally { Rig.Delete(other); }
    }

    private static async Task ForgetAsync()
    {
        // A forget that didn't finish keeps the record, and the next refusal forgets again.
        await using (var rig = await Rig.OpenAsync())
        {
            rig.Finishes = false;
            foreach (var day in new[] { 0, 1, 2, 3, 14 }) await rig.LookUpAsync(day, Refusal());
            rig.Finishes = true;
            await rig.LookUpAsync(14, Refusal());
            Check(rig.Forgotten.SequenceEqual([Chat, Chat]), $"a forget that didn't finish was not tried again: {rig.Forgotten.Count}");
        }
        Console.WriteLine("PASS A forget that didn't finish keeps its record and is tried again at the next refusal");

        // An answer while the forget runs: the forget is told it is no longer due, and the record is gone.
        await using (var rig = await Rig.OpenAsync())
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.During = async () => { started.SetResult(); await Within(release.Task); };
            foreach (var day in new[] { 0, 1, 2, 3 }) await rig.LookUpAsync(day, Refusal());
            await rig.LookUpAsync(14, Refusal(), wait: false);
            await Within(started.Task);
            Check(rig.StillDue() == true, "a forget under way was not due");
            await rig.LookUpAsync(14, null, wait: false);
            Check(rig.StillDue() == false, "an answer during the forget left it due");
            release.SetResult();
            await rig.Ledger.Counted;
            rig.During = null;
            foreach (var day in new[] { 15, 16, 17, 18 }) await rig.LookUpAsync(day, Refusal());
            Check(rig.Forgotten.Count == 1, "the answered conversation's refusals were kept");
        }
        Console.WriteLine("PASS A conversation answered for while it is being forgotten stops being forgotten, and its refusals are cleared");
    }

    // Messenger's router: the connected helper's unknown_chat is the typed refusal; any other failure, and a helper
    // that is not connected, are not.
    private static async Task MessengerAsync()
    {
        foreach (var (code, refused) in new[] { ("unknown_chat", true), ("not_connected", false), ("history_failed", false) })
        {
            var root = Path.Combine(Path.GetTempPath(), "messages-refused-messenger-" + Guid.NewGuid().ToString("N"));
            var messenger = new MessengerBackend(new TestKit.XorProtector(), new ProviderAccountSlot(null, root));
            var connection = HelperConnection.Over(new FakeHelperProcess((method, _, _) => method switch
            {
                "ui.chats" => Task.FromResult<object?>(Array.Empty<object>()),
                "ui.chat" => throw new InvalidOperationException(code),
                _ => Task.FromResult<object?>(null),
            }), "messenger-helper");
            try
            {
                messenger.Adopt(connection);
                messenger.Helper.MarkReady(connection);
                var failure = await FailureAsync(() => messenger.GetChatAsync("messenger:77"));
                Check(failure is BackendException { Failure: BackendFailure.Unavailable } && failure is NoSuchChatException == refused,
                    $"{code}: {failure?.GetType().Name}");
            }
            finally
            {
                // Closed first, so the helper's stop is not taken for one to recover from.
                messenger.Dispose();
                await connection.DisposeAsync();
                try { Directory.Delete(root, true); } catch (IOException) { }
            }
        }
        var signedOut = Path.Combine(Path.GetTempPath(), "messages-refused-messenger-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var disconnected = new MessengerBackend(new TestKit.XorProtector(), new ProviderAccountSlot(null, signedOut));
            var failure = await FailureAsync(() => disconnected.GetChatAsync("messenger:77"));
            Check(failure is BackendException and not NoSuchChatException, $"disconnected: {failure?.GetType().Name}");
        }
        finally { try { Directory.Delete(signedOut, true); } catch (IOException) { } }
        Console.WriteLine("PASS Messenger's unknown_chat is a typed refusal, still Unavailable; its other failures and a disconnected helper are not");
    }

    // Google Messages' router: the helper's unknown_chat (the phone answered the lookup with no conversation) is the typed
    // refusal; every other way a lookup fails, the same answer from a helper since replaced or marked down, and an
    // account that never connected are not.
    private static async Task GoogleAsync()
    {
        foreach (var (code, refused) in new[] { ("unknown_chat", true), ("chat_id_mismatch", false), ("phone_unavailable", false),
                     ("connection_closed", false), ("no_server_response", false), ("request_cancelled", false), ("history_failed", false) })
        {
            await using var rig = new GoogleAccountRig();
            await rig.SaveSessionAsync();
            rig.Refuse("ui.chat", code);
            var failure = await GoogleAccountRig.FailureOf(rig.Google.GetChatAsync(rig.Google.Models.Qualify(GoogleId)));
            Check(failure is BackendException { Failure: BackendFailure.Unavailable } && failure is NoSuchChatException == refused,
                $"{code}: {failure?.GetType().Name}");
        }
        foreach (var (what, leave) in new (string, Func<GoogleMessagesBackend, Task>)[]
                 {
                     // A new helper connected while the old one's answer was on its way.
                     ("replaced", async google => { google.Helper.Release(); await Within(google.DiscoverAsync()); Check(google.Helper.IsReady, "the new helper"); }),
                     ("marked down", google => { google.Helper.MarkDown(); return Task.CompletedTask; }),
                 })
        {
            await using var rig = new GoogleAccountRig();
            await rig.SaveSessionAsync();
            await Within(rig.Google.DiscoverAsync());
            rig.Refuse("ui.chat", "unknown_chat");
            var (asked, release) = rig.Hold("ui.chat");
            var lookup = rig.Google.GetChatAsync(rig.Google.Models.Qualify(GoogleId));
            await Within(asked);
            await leave(rig.Google);
            release.SetResult();
            var failure = await GoogleAccountRig.FailureOf(lookup);
            Check(failure is BackendException { Failure: BackendFailure.Unavailable } and not NoSuchChatException, $"{what}: {failure?.GetType().Name}");
        }
        await using (var signedOut = new GoogleAccountRig())
        {
            signedOut.Refuse("ui.chat", "unknown_chat");
            var failure = await GoogleAccountRig.FailureOf(signedOut.Google.GetChatAsync(signedOut.Google.Models.Qualify(GoogleId)));
            Check(failure is BackendException and not NoSuchChatException && signedOut.Calls("ui.chat") == 0, $"not connected: {failure?.GetType().Name}");
        }
        Console.WriteLine("PASS Google Messages' empty answer to a lookup is a typed refusal, still Unavailable; a failed lookup, a replaced or down helper and no connection are not");
    }

    // The ledger over the Google Messages backend: refused page reads on five days spanning fourteen forget the
    // conversation, and a lookup the phone answered in between clears them, so counting starts again from the next refusal.
    private static async Task GoogleLedgerAsync()
    {
        await using (var rig = await Rig.OpenAsync())
        {
            await using var google = new GoogleAccountRig();
            await google.SaveSessionAsync();
            google.Refuse("ui.chat", "unknown_chat");
            rig.Service = google.Google;
            var chat = google.Google.Models.Qualify(GoogleId);
            // Through page reads, as a reconnect's catch-up reads it: Google looks the conversation up before each page.
            foreach (var day in new[] { 0, 1, 2, 3, 14 }) await rig.AskAsync(day, chat, page: true);
            Check(rig.Forgotten.SequenceEqual([chat]), "Google's refusals on five days spanning fourteen did not forget the conversation");
        }
        await using (var rig = await Rig.OpenAsync())
        {
            await using var answering = new GoogleAccountRig();
            await answering.SaveSessionAsync();
            answering.Refuse("ui.chat", "unknown_chat");
            rig.Service = answering.Google;
            var chat = answering.Google.Models.Qualify(GoogleId);
            foreach (var day in new[] { 0, 1, 2, 3 }) await rig.AskAsync(day, chat);
            answering.Answer("ui.chat", () => new GoogleChat(GoogleId, "Ann", [new("p1", "Ann", false, "n1"), new("me", "Me", true, "n0")], "",
                DateTimeOffset.UnixEpoch, false, false));
            await rig.AskAsync(13, chat);
            // The backend that answered now holds the conversation, so the next refusals come from a fresh one.
            await using var refusing = new GoogleAccountRig();
            await refusing.SaveSessionAsync();
            refusing.Refuse("ui.chat", "unknown_chat");
            rig.Service = refusing.Google;
            foreach (var day in new[] { 14, 15, 16, 17 }) await rig.AskAsync(day, chat);
            Check(rig.Forgotten.Count == 0, "an answered lookup left Google's refusals counted");
            await rig.AskAsync(28, chat);
            Check(rig.Forgotten.SequenceEqual([chat]), "counting did not start again after the answer");
        }
        Console.WriteLine("PASS Google Messages' refusals forget a conversation through the ledger, and a lookup the phone answered clears them");
    }

    private const string GoogleId = "77";

    private static async Task<Exception?> FailureAsync(Func<Task> lookup)
    {
        try { await lookup(); return null; }
        catch (Exception failure) { return failure; }
    }

    private static NoSuchChatException Refusal() => new($"No such conversation.");

    // A scratch history store, a ledger over it and a lookup that answers as told, on a clock a day at a time.
    private sealed class Rig : IAsyncDisposable
    {
        private readonly string folder;
        private readonly bool owned;
        private readonly HistoryDatabase db;
        private readonly HistoryTimings timings = new();
        private readonly Lookup lookup = new();
        private readonly IChatReader over;
        private Func<bool>? due;
        public RefusalLedger Ledger { get; }
        public List<string> Forgotten { get; } = [];
        public List<string> Lines { get; } = [];
        /// <summary>Whether a forget finishes.</summary>
        public bool Finishes = true;
        /// <summary>Waited for inside a forget.</summary>
        public Func<Task>? During;

        private Rig(string folder, bool owned)
        {
            this.folder = folder;
            this.owned = owned;
            db = new HistoryDatabase(Path.Combine(folder, "history.db"), Protector);
            Ledger = new RefusalLedger(db, timings, async (chatId, stillDue) =>
            {
                due = stillDue;
                lock (Forgotten) Forgotten.Add(chatId);
                if (During is { } during) await during();
                return Finishes;
            }, line => { lock (Lines) Lines.Add(line); });
            over = Ledger.Over(lookup);
        }

        private static readonly TestKit.XorProtector Protector = new();

        public static string NewFolder() => Path.Combine(Path.GetTempPath(), "messages-refusals-" + Guid.NewGuid().ToString("N"));

        public static async Task<Rig> OpenAsync(string? folder = null, bool load = true)
        {
            var rig = new Rig(folder ?? NewFolder(), folder is null);
            await rig.db.OpenAsync();
            if (load) await rig.Ledger.LoadAsync();
            return rig;
        }

        /// <summary>What the forget under way was last told about being due.</summary>
        public bool? StillDue() => due?.Invoke();

        public void Today(int day) => timings.Clock = new DayClock(day);

        /// <summary>Looks the conversation up on that day: answered when <paramref name="failure"/> is null, otherwise
        /// failing with it.</summary>
        public async Task LookUpAsync(int day, Exception? failure, bool wait = true)
        {
            Today(day);
            lookup.Failure = failure;
            try { await over.GetChatAsync(Chat); }
            catch (Exception thrown) when (ReferenceEquals(thrown, failure)) { }
            if (wait) await Ledger.Counted;
        }

        /// <summary>A real service looked up in place of the one that answers as told.</summary>
        public IChatReader? Service { set => lookup.Service = value; }

        /// <summary>Looks a conversation up in <see cref="Service"/> on that day, or reads its newest page, whatever it answers.</summary>
        public async Task AskAsync(int day, string chatId, bool page = false)
        {
            Today(day);
            try { await (page ? (Task)over.GetMessagesAsync(chatId) : over.GetChatAsync(chatId)).WaitAsync(Waits.Patience); }
            catch (BackendException) { }
            await Ledger.Counted;
        }

        /// <summary>The service's list, with the conversation in it.</summary>
        public async Task ListAsync()
        {
            await over.GetChatsAsync();
            await Ledger.Counted;
        }

        public async ValueTask DisposeAsync()
        {
            await Within(Ledger.Counted);
            db.Dispose();
            SqliteConnection.ClearAllPools();
            if (owned) Delete(folder);
        }

        public static void Delete(string folder) { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    private sealed class DayClock(int day) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero).AddDays(day);
    }

    private sealed class Lookup : IChatReader
    {
        public Exception? Failure;
        public IChatReader? Service;
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) =>
            Service is { } service ? service.GetChatAsync(chatId, cancellationToken)
            : Failure is { } failure ? Task.FromException<ChatSummary>(failure) : Task.FromResult(Row(chatId));
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>([Row("svc:other"), Row(Chat)], false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Service is { } service ? service.GetMessagesAsync(chatId, olderThan, cancellationToken) : throw new NotSupportedException();

        private static ChatSummary Row(string chatId) => new(chatId, "a", chatId, "Network", "single", DateTimeOffset.UnixEpoch, 0, false, false, false, false, null, null, [],
            null, null, ChatCapabilities.Unknown, [], 0);
    }

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Refused conversation check failed at line {line}: {what}");
    }
}
