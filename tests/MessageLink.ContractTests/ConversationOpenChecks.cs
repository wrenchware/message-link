using System.Runtime.CompilerServices;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// A conversation's opening: every read it needs is in flight together from the click, the picture of the conversation
// being left is taken while they run, search indexing is observed rather than waited for, and the saved copy is read
// and parsed off the interface thread. Driven through the view model's OpenAsync against readers that hold each read
// until the check lets it go, so "together" is what was asked before anything answered.
internal static class ConversationOpenChecks
{
    public static async Task RunAsync()
    {
        await PlainReadsTogetherAsync();
        await SavedCopyAlongsideAsync();
        await PictureAlongsideAsync();
        await PictureAbandonedAsync();
        await NewsWhileWaitingAsync();
        await WarmNewsWhileWaitingAsync();
        await OvertakenOpeningAsync();
        SearchKeepsRemovals();
        await IndexingObservedAsync();
        await SavedCopyOffInterfaceAsync();
        await FirstDrawnSignalAsync();
        Held();
    }

    private static async Task PlainReadsTogetherAsync()
    {
        var reader = new HeldReader();
        using var history = new ConversationViewModel(reader, new ConversationCache());
        var open = history.OpenAsync(Chat("google:1"));
        Check(await reader.Both("google:1"), "details and newest page asked before either answered");
        reader.Release("google:1");
        await open;
        Check(history.Messages.Count == 1 && history.ActiveChatId == "google:1");
        Console.WriteLine("PASS A conversation's details and newest messages are read together");
    }

    private static async Task SavedCopyAlongsideAsync()
    {
        var held = new HeldCopies();
        held.Hold("google:2", [Message("old", "google:2")]);
        held.RecallHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new HeldReader();
        using var history = new ConversationViewModel(reader, new ConversationCache(), copies: held);
        var open = history.OpenAsync(Chat("google:2"));
        Check(await reader.Both("google:2") && !held.RecallHold.Task.IsCompleted, "the service read while the held thread copy was still being recalled");
        var savedDrawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        history.Messages.CollectionChanged += (_, _) => { if (history.Messages.Any(row => row.Message.Id == "old")) savedDrawn.TrySetResult(); };
        held.RecallHold.SetResult();
        await Within(savedDrawn.Task, "the held copy drawn while the service's read is held");
        reader.Release("google:2");
        await open;
        Check(history.Messages.Any(row => row.Message.Id == "old"), "the read draws what the thread copy holds");
        Console.WriteLine("PASS Opening reads the service while the thread copy held on this PC is still being recalled");
    }

    private static async Task PictureAlongsideAsync()
    {
        var reader = new HeldReader();
        using var history = new ConversationViewModel(reader, new ConversationCache());
        var first = history.OpenAsync(Chat("google:3"));
        reader.Release("google:3");
        await first;
        var picture = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var open = history.OpenAsync(Chat("google:4"), () => picture.Task);
        Check(await reader.Both("google:4"), "reads asked while the picture was being taken");
        Check(history.ActiveChatId == "google:3" && history.Messages.Count == 1 && history.Messages[0].Message.ChatId == "google:3",
            "the conversation being left stays as it was until its picture is taken");
        picture.SetResult(true);
        reader.Release("google:4");
        await open;
        Check(history.ActiveChatId == "google:4" && history.Messages.Single().Message.ChatId == "google:4");
        Console.WriteLine("PASS Opening reads while the picture of the conversation being left is taken, and changes it only after");
    }

    private static async Task PictureAbandonedAsync()
    {
        var reader = new HeldReader();
        using var history = new ConversationViewModel(reader, new ConversationCache());
        var first = history.OpenAsync(Chat("google:5"));
        reader.Release("google:5");
        await first;
        var open = history.OpenAsync(Chat("google:6"), () => Task.FromResult(false));
        Check(await Task.WhenAny(open, Task.Delay(Patience)) == open, "given up without waiting for its reads");
        Check(await reader.Cancelled("google:6"), "an abandoned opening's reads are cancelled");
        Check(history.ActiveChatId == "google:5" && history.Messages.Single().Message.ChatId == "google:5" && !history.IsBusy && history.RefreshCommand.CanExecute(null),
            "a choice taken back while its picture was taken leaves the open conversation as it was");
        Console.WriteLine("PASS An opening given up while its picture is taken leaves the open conversation untouched");
    }

    // An event or a shared change naming the conversation while its picture is taken: the reads that may have answered
    // before it are read again, since nothing else applies it to a conversation not yet on screen.
    private static async Task NewsWhileWaitingAsync()
    {
        foreach (var (what, news) in new (string, Action<ConversationViewModel>)[]
        {
            ("an event", history => history.PassedBy([new(RealtimeKind.MessageDeleted, "google:11", ["m"])], false)),
            ("a shared change", history => history.ApplyShared(new(Chat("google:11") with { Title = "Renamed" }, 1, Names: true))),
        })
        {
            var reader = new HeldReader();
            using var history = new ConversationViewModel(reader, new ConversationCache());
            var first = history.OpenAsync(Chat("google:10"));
            reader.Release("google:10");
            await first;
            reader.Release("google:11");
            var picture = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var open = history.OpenAsync(Chat("google:11"), () => picture.Task);
            news(history);
            picture.SetResult(true);
            await open;
            Check(reader.Pages("google:11") == 2 && history.ActiveChatId == "google:11", $"{what} while the picture was taken reads the conversation again");
            // Nothing naming it: read once.
            var quiet = history.OpenAsync(Chat("google:10"), () => Task.FromResult(true));
            await quiet;
            Check(reader.Pages("google:10") == 1, "an opening with no news while it waited reads once");
        }
        Console.WriteLine("PASS News of a conversation while its picture is taken has it read again before it is shown");
    }

    // A conversation held in memory reads nothing on opening, so a rename from another device while its picture is
    // taken is laid over the summary it opens with; an event naming another conversation reads nothing again.
    private static async Task WarmNewsWhileWaitingAsync()
    {
        var reader = new HeldReader();
        reader.Release("google:20"); reader.Release("google:21");
        using var history = new ConversationViewModel(reader, new ConversationCache());
        await history.OpenAsync(Chat("google:20"));
        await history.OpenAsync(Chat("google:21"));
        var picture = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var open = history.OpenAsync(Chat("google:20"), () => picture.Task);
        history.ApplyShared(new(Chat("google:20") with { Title = "Renamed" }, 1, Names: true));
        picture.SetResult(true);
        await open;
        Check(history.Title == "Renamed" && reader.Pages("google:20") == 1, $"a held conversation renamed while its picture was taken opened as {history.Title}");

        picture = new(TaskCreationOptions.RunContinuationsAsynchronously);
        open = history.OpenAsync(Chat("google:22"), () => picture.Task);
        reader.Release("google:22");
        history.PassedBy([new(RealtimeKind.ChatChanged, null, ["gvoice:other"]), new(RealtimeKind.MessageChanged, "google:23", ["m"])], false);
        picture.SetResult(true);
        await open;
        Check(reader.Pages("google:22") == 1, "an event naming other conversations read the opening again");
        Console.WriteLine("PASS A held conversation renamed while its picture is taken opens renamed; news of others reads nothing again");
    }

    // An older opening finishing its picture after a newer one began never covers the window, and its reads are
    // cancelled as soon as the newer one starts.
    private static async Task OvertakenOpeningAsync()
    {
        var reader = new HeldReader();
        using var history = new ConversationViewModel(reader, new ConversationCache());
        var older = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var covered = new List<string>();
        var first = history.OpenAsync(Chat("google:12"), () => older.Task, () => covered.Add("google:12"));
        Check(await reader.Both("google:12"));
        var second = history.OpenAsync(Chat("google:13"), () => Task.FromResult(true), () => covered.Add("google:13"));
        Check(await reader.Cancelled("google:12"), "the overtaken opening's reads cancelled while its picture was still being taken");
        reader.Release("google:13");
        await second;
        older.SetResult(true);
        await first;
        Check(covered.SequenceEqual(["google:13"]) && history.ActiveChatId == "google:13", $"covered: {string.Join(",", covered)}");
        Console.WriteLine("PASS An opening overtaken while its picture is taken never covers the window and stops reading at once");
    }

    // A read that answered before an invalidation is indexed after it: what the invalidation removed stays out of
    // search.
    private static void SearchKeepsRemovals()
    {
        var catalog = new LocalSearchCatalog();
        var generation = catalog.SetProfile(new ProfileEpochs(_ => Task.FromResult<string?>("profile")).Current);
        var old = Message("edited", "instagram:1") with { Text = "words before the edit" };
        var answered = catalog.Stamp;
        catalog.Invalidate(new(RealtimeKind.MessageChanged, "instagram:1", ["edited"]));
        catalog.Observe([old], generation, answered);
        Check(!catalog.Holds(MessageIdentity.Key(old)), "a page answered before the edit put the old words back");
        catalog.Observe([old], generation, catalog.Stamp);
        Check(catalog.Holds(MessageIdentity.Key(old)), "a page answered after it is indexed");
        Console.WriteLine("PASS Indexing that lands after an invalidation keeps out what it removed");
    }

    private static async Task IndexingObservedAsync()
    {
        var catalog = new LocalSearchCatalog();
        var indexing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        catalog.ChatsObserved += _ => { inside.TrySetResult(); indexing.Task.Wait(Patience); };
        var logged = new List<string>();
        var searched = new LocalSearchChatReader(new Reader(), catalog, new FakeTokens(null), line => { lock (logged) logged.Add(line); });
        var read = searched.GetChatAsync("google:7");
        // Half the time the indexing is held, so a read that waited for it cannot pass.
        var answered = await Task.WhenAny(read, Task.Delay(Patience / 2)) == read;
        indexing.SetResult();
        Check(answered, "the read answered while its indexing was still running");
        await inside.Task;

        var failing = new LocalSearchCatalog();
        failing.ChatsObserved += _ => throw new InvalidOperationException("synthetic");
        var noted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failingReader = new LocalSearchChatReader(new Reader(), failing, new FakeTokens(null), line => noted.TrySetResult(line));
        await failingReader.GetChatAsync("google:8");
        var line = await Task.WhenAny(noted.Task, Task.Delay(Patience)) == noted.Task ? noted.Task.Result : "";
        Check(line.StartsWith("search observe failed", StringComparison.Ordinal) && line.Contains("InvalidOperationException", StringComparison.Ordinal), $"logged: {line}");
        Console.WriteLine("PASS A read answers without waiting for search to index it, and an indexing failure is logged");
    }

    private static async Task SavedCopyOffInterfaceAsync()
    {
        var store = new Store();
        var saved = new SavedThreadCopies(new PrivateState(store, () => Task.FromResult<string?>("profile")));
        await saved.WriteAsync("google:9", new([Message("old", "google:9")], "epoch.4", false));
        using var ui = new UiThread();
        SynchronizationContext? readOn = null;
        store.Reading = () => readOn = SynchronizationContext.Current;
        var copy = await ui.Run(() => saved.ReadAsync("google:9"));
        Check(copy?.Messages.Single().Id == "old" && copy.Revision == "epoch.4" && readOn is null, "the saved thread copy was read and parsed on the thread pool, with its revision");
        Console.WriteLine("PASS A saved thread copy is read and parsed off the interface thread, with its revision");
    }

    private static async Task FirstDrawnSignalAsync()
    {
        // A fresh held thread copy signals drawn as soon as it renders, while the live service reads are still held.
        var held = new HeldCopies();
        held.Hold("google:20", [Message("held-fresh", "google:20")], fresh: true);
        var reader = new HeldReader();
        using var history = new ConversationViewModel(reader, new ConversationCache(), copies: held);
        var drawnCalls = 0;
        var drawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var open = history.OpenAsync(Chat("google:20"), drawn: () => { Interlocked.Increment(ref drawnCalls); drawn.TrySetResult(); });
        Check(await reader.Both("google:20"), "live reads are still held");
        await Within(drawn.Task, "fresh held copy signals drawn before the live read answers");
        Check(!open.IsCompleted && history.Messages.Any(row => row.Message.Id == "held-fresh"), "messages were rendered while OpenAsync still waits for live reads");
        reader.Release("google:20");
        await open;
        Check(drawnCalls == 1, $"drawn runs once (got {drawnCalls})");

        // A stale disk copy (Fresh == false) does not signal early, because the view holds it back for StaleCopyGrace.
        held.Hold("google:21", [Message("held-stale", "google:21")], fresh: false);
        var staleDrawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleCalls = 0;
        var staleOpen = history.OpenAsync(Chat("google:21"), drawn: () => { Interlocked.Increment(ref staleCalls); staleDrawn.TrySetResult(); });
        Check(await reader.Both("google:21"), "stale live reads are held");
        Check(await Task.WhenAny(staleDrawn.Task, Task.Delay(100)) != staleDrawn.Task, "stale copy waits for live read before signaling drawn");
        reader.Release("google:21");
        await staleOpen;
        await Within(staleDrawn.Task, "stale copy signals drawn once the live read finishes");
        Check(staleCalls == 1, $"stale drawn runs once (got {staleCalls})");

        // An opening abandoned during beforeShowing still signals drawn once so callers waiting on it never hang.
        var abandoned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandonedCalls = 0;
        await history.OpenAsync(Chat("google:22"), () => Task.FromResult(false), drawn: () => { Interlocked.Increment(ref abandonedCalls); abandoned.TrySetResult(); });
        Check(abandoned.Task.IsCompleted && abandonedCalls == 1, "abandoned opening signals drawn once");
        Console.WriteLine("PASS Opening signals drawn as soon as a fresh held copy renders, waits on stale copies, and never hangs when abandoned");
    }

    private static void Held()
    {
        var cache = new ConversationCache();
        for (var i = 0; i < 33; i++) cache.Put(new(Chat("google:" + i), [], null, false, new HashSet<string>()));
        Check(cache.SnapshotCount == 32 && cache.Get("google:0") is null && cache.Get("google:1") is not null && cache.Get("google:32") is not null);
        Console.WriteLine("PASS The 32 most recently opened conversations are held in memory");
    }

    // Holds every read until the check releases its conversation; records which were asked.
    private sealed class HeldReader : IChatReader
    {
        private readonly Dictionary<string, TaskCompletionSource> gates = [];
        private readonly Dictionary<string, (TaskCompletionSource Details, TaskCompletionSource Rows, TaskCompletionSource Cancelled)> asked = [];
        private (TaskCompletionSource Details, TaskCompletionSource Rows, TaskCompletionSource Cancelled) Asked(string id)
        {
            lock (asked)
            {
                if (!asked.TryGetValue(id, out var entry)) asked[id] = entry = (New(), New(), New());
                return entry;
            }
        }
        private readonly Dictionary<string, int> pages = [];
        public int Pages(string id) { lock (pages) return pages.GetValueOrDefault(id); }
        private TaskCompletionSource Gate(string id) { lock (gates) return gates.TryGetValue(id, out var gate) ? gate : gates[id] = New(); }
        private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release(string id) => Gate(id).TrySetResult();
        public async Task<bool> Both(string id)
        {
            var entry = Asked(id);
            var both = Task.WhenAll(entry.Details.Task, entry.Rows.Task);
            return await Task.WhenAny(both, Task.Delay(Patience)) == both && !Gate(id).Task.IsCompleted;
        }
        public async Task<bool> Cancelled(string id)
        {
            var cancelled = Asked(id).Cancelled.Task;
            return await Task.WhenAny(cancelled, Task.Delay(Patience)) == cancelled;
        }
        private async Task Wait(string id, CancellationToken token)
        {
            try { await Gate(id).Task.WaitAsync(token); }
            catch (OperationCanceledException) { Asked(id).Cancelled.TrySetResult(); throw; }
        }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([], false, null, null));
        public async Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            Asked(chatId).Details.TrySetResult();
            await Wait(chatId, cancellationToken);
            return Chat(chatId);
        }
        public async Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            Asked(chatId).Rows.TrySetResult();
            lock (pages) pages[chatId] = pages.GetValueOrDefault(chatId) + 1;
            await Wait(chatId, cancellationToken);
            // More before it.
            return new([Message("m", chatId)], true, "older", null);
        }
    }

    private sealed class Reader : IChatReader
    {
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat(chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }

    private sealed class Store : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> rows = [];
        public Action? Reading;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default)
        {
            Reading?.Invoke();
            lock (rows) return Task.FromResult(rows.GetValueOrDefault(key));
        }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { lock (rows) rows[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (rows) rows.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (rows) return Task.FromResult<IReadOnlyList<string>>([.. rows.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]); }
    }

    private static ChatSummary Chat(string id) => new(id, "synthetic", "Synthetic", "Google Messages", "single", null, 0,
        false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
    private static ChatMessage Message(string id, string chat) => new(id, chat, "synthetic", "Synthetic", DateTimeOffset.UnixEpoch.AddMinutes(id == "m" ? 2 : 1),
        id, "synthetic", "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ConversationOpenChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
