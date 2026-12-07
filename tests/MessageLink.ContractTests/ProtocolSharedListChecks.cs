using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Protocol;
using static ProtocolSharedPreferenceChecks;
using static SharedRig;

// The shared state: another device's changes reaching what a client shows, with no reload. Two clients composed by the
// client composition on one test server (SharedRig), each device with its replica and the stores over it; B's list
// model, its open conversation and its snooze reminders follow what A does, through SharedListChanges, as the window
// composes it. Nothing touches a provider, an account or the person's data.
internal static class ProtocolSharedListChecks
{
    public static async Task RunAsync()
    {
        await TwoClientsAsync();
        await BurstAsync();
        await SourceAsync();
        await BusyAsync();
        await RaceAsync();
        await EmptyLoadAsync();
        await NeverReadAsync();
        await CopiesAsync();
        await PinnedOrderReadAsync();
        await ArchiveLiftedAsync();
        await InProcessSameAsync();
        await RemindersAsync();
        Composition();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolSharedListChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(20);
    private const string AppliedLine = "^shared list applied rows=\\d+ chats=\\d+( all=true)?( stale=\\d+)? ms=\\d+$";

    // The interface thread: one action at a time, as the window's dispatcher runs them, and how the checks read the
    // list. HoldAfter lets that many turns run and keeps the next waiting until Release, as a busy interface thread
    // would.
    private sealed class Ui : IUiDispatcher
    {
        private readonly SemaphoreSlim turn = new(1, 1);
        private volatile TaskCompletionSource? released;
        private int passing;
        public TaskCompletionSource Reached { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void HoldAfter(int turns)
        {
            passing = turns;
            Reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        public void Release() => Interlocked.Exchange(ref released, null)?.TrySetResult();
        public async Task InvokeAsync(Func<Task> action)
        {
            if (released is { } gate && Interlocked.Decrement(ref passing) < 0)
            {
                Reached.TrySetResult();
                await gate.Task;
            }
            await turn.WaitAsync();
            try { await action(); }
            finally { turn.Release(); }
        }
        public async Task<T> ReadAsync<T>(Func<T> read)
        {
            T value = default!;
            await InvokeAsync(() => { value = read(); return Task.CompletedTask; });
            return value;
        }
    }

    // The provider under B's reader: counts every conversation read, which a remote change must never make. Replace
    // changes what the provider says of one conversation; Hold keeps page reads waiting before the reader sees them.
    private sealed class Counted(IReadOnlyList<ChatSummary> chats) : IChatReader
    {
        private volatile IReadOnlyList<ChatSummary> chats = chats;
        public int Reads;
        public volatile TaskCompletionSource? Hold;
        public void Replace(ChatSummary chat) => chats = [.. chats.Select(other => other.Id == chat.Id ? chat : other)];
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult(chats.Single(chat => chat.Id == chatId));
        }
        public async Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Reads);
            if (Hold is { } hold) await hold.Task;
            return new Page<ChatSummary>(chats, false, null, null);
        }
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }

    // A device's window as the app composes it for a client of a server: the composition's reader over the provider's
    // conversations (its inner reader keeps what it read), the list over it, and the followers the composition wired,
    // attached to the list and to the open conversation's header.
    private sealed class Window : IDisposable
    {
        public Ui Ui { get; } = new();
        public Counted Source { get; }
        public LocalPreferenceChatReader Reader { get; }
        public ChatListViewModel List { get; }
        public ConversationViewModel History { get; }
        public SharedListChanges Shared { get; }
        public int PinnedChanges;

        /// <param name="above">What stands between the composition's reader and the list: a check's hold on the pages
        /// it reads.</param>
        public Window(TestClient device, IReadOnlyList<ChatSummary> chats, Func<IChatReader, IChatReader>? above = null, TimeSpan? quiet = null, MessageLink.Presentation.Services.IListFollower? follower = null)
        {
            Source = new Counted(chats);
            device.Conversations.Inner = Source;
            Reader = device.Composed.SourceReader;
            List = new ChatListViewModel(new InboxState(above?.Invoke(device.Reader) ?? device.Reader, device.State, follower: follower));
            List.Inbox.PinnedChatsChanged += (_, _) => Interlocked.Increment(ref PinnedChanges);
            History = new ConversationViewModel(device.Reader, new ConversationCache());
            Shared = device.Followers;
            Shared.Quiet = quiet ?? Quiet;
        }

        public async Task OpenAsync()
        {
            await Ui.InvokeAsync(() => List.RefreshCommand.ExecuteAsync(null));
            Attach();
        }

        public void Attach() => Shared.Attach(Ui, List.Inbox, rows => { foreach (var row in rows) History.ApplyShared(row); });

        public Task<ChatSummary> RowAsync(string id) => Ui.ReadAsync(() => List.Inbox.AllLoadedChats.Single(chat => chat.Id == id));

        public void Dispose()
        {
            Shared.Detach(List.Inbox);
            History.Dispose();
            List.Dispose();
        }
    }

    // The longest arrival-to-list time the device logged.
    private static long Slowest(Lines lines) => lines.All.Select(line => Regex.Match(line, "^shared list applied .* ms=(\\d+)$")).Where(match => match.Success)
        .Select(match => long.Parse(match.Groups[1].Value)).DefaultIfEmpty(0).Max();

    private static async Task UntilRowAsync(Window window, string id, Func<ChatSummary, bool> holds, string what) =>
        await Until(async () => holds(await window.RowAsync(id)), what);

    private static readonly IReadOnlyList<ChatSummary> List =
    [
        Chat("messenger:pin", "Messenger"),
        Chat("messenger:timed", "Messenger"),
        Chat("google-direct:unread", "Google Messages"),
        Chat("instagram:archived", "Instagram"),
        Chat("messenger:snoozed", "Messenger"),
        Chat("messenger:named", "Messenger", person: "person-7"),
        Chat("messenger:plain", "Messenger"),
    ];

    private static readonly DateTimeOffset MuteEnds = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(5).ToUnixTimeMilliseconds());
    private static readonly DateTimeOffset SnoozeEnds = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(6).ToUnixTimeMilliseconds());

    // ---- Each kind of change, from A to B's list, header and order ----

    private static async Task TwoClientsAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new TestClient(host, root.Sub("a"));
        using var b = new TestClient(host, root.Sub("b"));
        await a.SyncedAsync();
        await b.SyncedAsync();
        using var window = new Window(b, List);
        await window.OpenAsync();
        var named = await window.RowAsync("messenger:named");
        await window.Ui.InvokeAsync(() => window.History.OpenAsync(named));
        Check(window.History.Title == "Chat messenger:named");
        var reads = Volatile.Read(ref window.Source.Reads);
        var syncs = b.Calls.Count(ProtocolMethods.StateSync);

        await a.Preferences.SetAsync(Profile, "messenger:pin", ChatSetting.Pinned, true);
        await UntilRowAsync(window, "messenger:pin", chat => chat.IsPinned, "A's pin on B's list");
        await a.Preferences.SetMutedAsync(Profile, "messenger:timed", true, MuteEnds);
        await UntilRowAsync(window, "messenger:timed", chat => chat is { IsMuted: true } && chat.MutedUntil == MuteEnds, "A's timed mute on B's list");
        await a.Preferences.SetAsync(Profile, "google-direct:unread", ChatSetting.MarkedUnread, true);
        await UntilRowAsync(window, "google-direct:unread", chat => chat.IsMarkedUnread, "A's marked unread on B's list");
        await a.Preferences.SetAsync(Profile, "instagram:archived", ChatSetting.Archived, true);
        await UntilRowAsync(window, "instagram:archived", chat => chat.IsArchived, "A's archive here on B's list");
        await a.Snoozes.SetAsync(Profile, "messenger:snoozed", SnoozeEnds);
        await UntilRowAsync(window, "messenger:snoozed", chat => chat.SnoozedUntil == SnoozeEnds, "A's snooze on B's list");
        await a.Names.SetAsync(Profile, AvatarOverrideIdentity.ForChat(List[5]), "Named Seven");
        await UntilRowAsync(window, "messenger:named", chat => chat.Title == "Named Seven", "A's name on B's list");
        // The open conversation's header follows its row.
        await Until(() => window.History.Title == "Named Seven" && window.History.CurrentChat?.Title == "Named Seven", "A's name on B's header");
        // The shown list, not only what is loaded: the pinned row leads, the archived one has left the inbox, the
        // unread count holds the marked one.
        var shown = await window.Ui.ReadAsync(() => window.List.Chats.Select(item => item.Chat.Id).ToArray());
        Check(shown[0] == "messenger:pin" && !shown.Contains("instagram:archived"), string.Join(",", shown));
        Check(await window.Ui.ReadAsync(() => window.List.Inbox.PinnedChats.Select(chat => chat.Id).SequenceEqual(["messenger:pin"])));

        // The pinned order: A pins a second and orders the two; B shows A's order, then A's reorder.
        await a.Preferences.SetAsync(Profile, "messenger:plain", ChatSetting.Pinned, true);
        await a.State.WriteAsync(Profile, "preferences", "pinned-order", new[] { "messenger:plain", "messenger:pin" });
        await Until(async () => await window.Ui.ReadAsync(() => window.List.Inbox.PinnedChats.Select(chat => chat.Id).SequenceEqual(["messenger:plain", "messenger:pin"])),
            "A's pinned order on B's list");
        await a.State.WriteAsync(Profile, "preferences", "pinned-order", new[] { "messenger:pin", "messenger:plain" });
        await Until(async () => await window.Ui.ReadAsync(() => window.List.Inbox.PinnedChats.Select(chat => chat.Id).SequenceEqual(["messenger:pin", "messenger:plain"])
            && window.List.Inbox.PinnedOrderIds.SequenceEqual(["messenger:pin", "messenger:plain"])), "A's reorder on B's list");

        // Ends: unpin, unmute, snooze over, name taken off (the provider's title back, on the row and in the header),
        // archive lifted.
        await a.Preferences.SetAsync(Profile, "messenger:pin", ChatSetting.Pinned, false);
        await a.Preferences.SetMutedAsync(Profile, "messenger:timed", false, null);
        await a.Snoozes.SetAsync(Profile, "messenger:snoozed", null);
        await a.Names.SetAsync(Profile, AvatarOverrideIdentity.ForChat(List[5]), null);
        await a.Preferences.SetAsync(Profile, "instagram:archived", ChatSetting.Archived, false);
        await Until(async () =>
        {
            var rows = await window.Ui.ReadAsync(() => window.List.Inbox.AllLoadedChats.ToDictionary(chat => chat.Id));
            return !rows["messenger:pin"].IsPinned && !rows["messenger:timed"].IsMuted && rows["messenger:timed"].MutedUntil is null && rows["messenger:snoozed"].SnoozedUntil is null
                && rows["messenger:named"].Title == "Chat messenger:named" && !rows["instagram:archived"].IsArchived;
        }, "A's ends on B's list");
        await Until(() => window.History.Title == "Chat messenger:named", "the provider's title back on B's header");

        // Every change came by its event: B asked its provider nothing and its server for no sync, and said each time
        // how long it took.
        Check(Volatile.Read(ref window.Source.Reads) == reads, $"B read its provider {Volatile.Read(ref window.Source.Reads) - reads} times");
        Check(b.Calls.Count(ProtocolMethods.StateSync) == syncs, "B synced again");
        Check(b.Lines.Count(AppliedLine) >= 8, string.Join(" | ", b.Lines.All.Where(line => line.StartsWith("shared list", StringComparison.Ordinal))));
        // B's own writes reach nobody's list here: A has none attached, and B's are not heard back.
        foreach (var line in a.Lines.All.Concat(b.Lines.All))
            Check(!line.Contains("Named", StringComparison.Ordinal) && !line.Contains("messenger:", StringComparison.Ordinal) && !Regex.IsMatch(line, "[0-9A-F]{40}"), line);
        Console.WriteLine($"PASS Two clients on one host: A's pin, timed mute, marked unread, archive here, snooze, name and pinned order (and reorder) reach B's list and open header with no reload, and their ends too; B read its provider 0 times and synced 0 times, and every apply logged `shared list applied` ({b.Lines.Count(AppliedLine)} lines, event to list at most {Slowest(b.Lines)} ms with a {Quiet.TotalMilliseconds} ms quiet)");
    }

    // ---- A burst is one apply ----

    private static async Task BurstAsync()
    {
        // As many as one state.put may carry (SharedLimits.PutWrites), so they are one commit and one event.
        const int count = SharedLimits.PutWrites;
        var chats = Enumerable.Range(0, count).Select(index => Chat("messenger:burst-" + index, "Messenger")).ToArray();
        using var root = new Folder();
        using var host = new TestServer();
        using var b = new TestClient(host, root.Sub("b"));
        await b.SyncedAsync();
        using var window = new Window(b, chats);
        await window.OpenAsync();
        var pinnedChanges = Volatile.Read(ref window.PinnedChanges);
        // One commit of the server's naming every row, as a snapshot's page does: one event, one apply, one redraw.
        var pinned = JsonSerializer.Deserialize<JsonElement>("{\"Version\":1,\"Value\":true}");
        await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(),
            [.. chats.Select(chat => new SharedWrite(SharedCategories.ChatPreferenceKey(Profile, chat.Id, nameof(ChatSetting.Pinned)), pinned))]));
        await Until(async () => await window.Ui.ReadAsync(() => window.List.Inbox.PinnedChats.Count) == count, "the burst on B's list");
        // Fixed: no signal says the code under test went quiet; the wait is real time.
        await Task.Delay(Quiet * 10);
        Check(b.Lines.Count(AppliedLine) == 1 && b.Lines.Has($"^shared list applied rows={count} chats={count} ms=\\d+$"),
            string.Join(" | ", b.Lines.All.Where(line => line.StartsWith("shared", StringComparison.Ordinal))));
        Check(Volatile.Read(ref window.PinnedChanges) == pinnedChanges + 1, $"the list redrew its pins {Volatile.Read(ref window.PinnedChanges) - pinnedChanges} times");

        // A server whose shared.db was made anew: B's snapshot drops every row it held (one keeps a pin), and that too
        // is one apply. A connection serves the store it was made with, so B reconnects to reach the new one.
        host.Replace();
        await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(),
            [new SharedWrite(SharedCategories.ChatPreferenceKey(Profile, chats[7].Id, nameof(ChatSetting.Pinned)), pinned)]));
        host.Sever();
        await Until(async () => await window.Ui.ReadAsync(() => window.List.Inbox.PinnedChats.Select(chat => chat.Id).SequenceEqual([chats[7].Id])), "the snapshot on B's list");
        // Fixed: no signal says the code under test went quiet; the wait is real time.
        await Task.Delay(Quiet * 10);
        Check(b.Lines.Count(AppliedLine) == 2 && b.Lines.Has("^shared sync reset=true"), string.Join(" | ", b.Lines.All.Where(line => line.StartsWith("shared", StringComparison.Ordinal))));
        Check(Volatile.Read(ref window.PinnedChanges) == pinnedChanges + 2);
        Check(Volatile.Read(ref window.Source.Reads) == 1, "B read its provider for a burst");
        Console.WriteLine($"PASS A burst of {count} remote rows in one commit is one list apply and one redraw (`shared list applied rows={count} chats={count}`), a snapshot replacing them is one more, and neither reads the provider");
    }

    // ---- The move from the files to the rows ----

    private static async Task SourceAsync()
    {
        using var root = new Folder();
        using var host = new TestServer { KeepsNone = true };
        using var b = new TestClient(host, root.Sub("b"));
        await b.ConnectedAsync(0);
        // A server without the store: the pin is kept in this PC's file, and the list draws it from there.
        await b.Preferences.SetAsync(Profile, "messenger:pin", ChatSetting.Pinned, true);
        using var window = new Window(b, List);
        await window.OpenAsync();
        Check((await window.RowAsync("messenger:pin")).IsPinned);
        // The server keeps it now: the stores draw from its rows (none), and every loaded row is applied again at
        // once.
        host.KeepsNone = false;
        host.Sever();
        await UntilRowAsync(window, "messenger:pin", chat => !chat.IsPinned, "the move to the rows on B's list");
        Check(b.Lines.Has("^shared list applied rows=0 chats=1 all=true ms=\\d+$"), string.Join(" | ", b.Lines.All.Where(line => line.StartsWith("shared", StringComparison.Ordinal))));
        Check(Volatile.Read(ref window.Source.Reads) == 1);
        Console.WriteLine("PASS The move from this PC's files to the host's rows applies every loaded row again at once, with no provider read");
    }

    // ---- A load under way ----

    // Holds the list's page reads, once applied, until let go: a load whose rows were read before a remote change and
    // land after it.
    private sealed class HeldPages(IChatReader inner) : IChatReader
    {
        public volatile TaskCompletionSource? Hold;
        public readonly TaskCompletionSource Read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => inner.GetChatAsync(chatId, cancellationToken);
        public async Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        {
            var page = await inner.GetChatsAsync(olderThan, cancellationToken);
            if (Hold is { } hold)
            {
                Read.TrySetResult();
                await hold.Task;
            }
            return page;
        }
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            inner.GetMessagesAsync(chatId, olderThan, cancellationToken);
    }

    private static async Task BusyAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new TestClient(host, root.Sub("a"));
        using var b = new TestClient(host, root.Sub("b"));
        await a.SyncedAsync();
        await b.SyncedAsync();
        HeldPages? held = null;
        using var window = new Window(b, List, reader => held = new HeldPages(reader));
        await window.OpenAsync();
        // A refresh reads its page (unpinned) and is held before the list takes it; A's pin is applied meanwhile, and
        // then the page lands.
        held!.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Outside the checks' interface turn: an awaited load leaves the window's thread free, and the remote change is
        // applied in between.
        var refresh = Task.Run(() => window.List.RefreshCommand.ExecuteAsync(null));
        await Within(held.Read.Task);
        var applied = b.Lines.Count(AppliedLine);
        await a.Preferences.SetAsync(Profile, "messenger:pin", ChatSetting.Pinned, true);
        await Until(() => b.Lines.Count("^shared list applied") > applied || b.Lines.Has("^shared list failed"), "the pin reaching B while the refresh waits");
        held.Hold.SetResult();
        await refresh;
        // The page put the old row back; the change is applied again once the list is idle.
        await UntilRowAsync(window, "messenger:pin", chat => chat.IsPinned, "A's pin applied again after B's refresh");
        Check(b.Lines.Count(AppliedLine) >= applied + 2, string.Join(" | ", b.Lines.All.Where(line => line.StartsWith("shared list", StringComparison.Ordinal))));
        Console.WriteLine("PASS A remote change applied while the list is loading rows read before it is applied again once the load has landed");
    }

    // ---- A read that lands between the rows' copies and the list ----

    private static async Task RaceAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new TestClient(host, root.Sub("a"));
        using var b = new TestClient(host, root.Sub("b"));
        await a.SyncedAsync();
        await b.SyncedAsync();
        using var window = new Window(b, List, follower: new NamedRows());
        await window.OpenAsync();
        // The drain's first turn (taking the rows) runs; the second (giving the list what was applied off it) waits.
        window.Ui.HoldAfter(1);
        await a.Preferences.SetAsync(Profile, "messenger:plain", ChatSetting.Pinned, true);
        await Within(window.Ui.Reached.Task);
        // Meanwhile the provider renames the conversation and an event batch reads it and lands: the list is idle
        // again, with the newer row.
        window.Source.Replace(List[6] with { Title = "Renamed by the provider" });
        await window.List.Inbox.ApplyEventsAsync([new RealtimeEvent(RealtimeKind.ChatChanged, ChatId: "messenger:plain")], full: false, CancellationToken.None);
        Check(!window.List.IsBusy && window.List.Inbox.AllLoadedChats.Single(chat => chat.Id == "messenger:plain").Title == "Renamed by the provider");
        window.Ui.Release();
        // The copy taken before the read is not put over it: that row is left, and the burst is applied again from the
        // newer copy.
        await Until(async () => b.Lines.Count(AppliedLine) > 0 && await window.Ui.ReadAsync(() => true), "the held apply");
        // Fixed: no signal says the code under test went quiet; the wait is real time.
        await Task.Delay(Quiet * 10);
        Check((await window.RowAsync("messenger:plain")) is { IsPinned: true, Title: "Renamed by the provider" }, "an older copy's title went over the newer row");
        Check(b.Lines.Has("^shared list applied .* stale=1 ms=\\d+$"), string.Join(" | ", b.Lines.All.Where(line => line.StartsWith("shared list", StringComparison.Ordinal))));
        Console.WriteLine("PASS A conversation read again between taking its copy and applying it keeps the newer read (the provider's new title), and the change is applied again from that read");
    }

    // ---- A load under way with nothing in the list yet ----

    private static async Task EmptyLoadAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new TestClient(host, root.Sub("a"));
        using var b = new TestClient(host, root.Sub("b"));
        await a.SyncedAsync();
        await b.SyncedAsync();
        HeldPages? held = null;
        using var window = new Window(b, List, reader => held = new HeldPages(reader));
        // Attached before the first load, as at a start: the list holds nothing while its page (read unpinned) waits.
        window.Attach();
        held!.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = Task.Run(() => window.List.RefreshCommand.ExecuteAsync(null));
        await Within(held.Read.Task);
        await a.Preferences.SetAsync(Profile, "messenger:pin", ChatSetting.Pinned, true);
        await Until(async () => (await b.Preferences.GetAsync(Profile, "messenger:pin")).Pinned, "B holding A's pin");
        // Fixed: no signal says the code under test went quiet; the wait is real time.
        await Task.Delay(Quiet * 10);
        held.Hold.SetResult();
        await refresh;
        // Nothing matched while loading, but the load was waited for, and its old page did not stand.
        await UntilRowAsync(window, "messenger:pin", chat => chat.IsPinned, "A's pin after B's first load");
        Console.WriteLine("PASS A remote change heard while the list's first load is under way, with no row yet to apply it to, is applied once the load lands");
    }

    // ---- Rows the reader never read ----

    private static async Task NeverReadAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new TestClient(host, root.Sub("a"));
        using var b = new TestClient(host, root.Sub("b"));
        await a.SyncedAsync();
        await b.SyncedAsync();
        using var window = new Window(b, List);
        // The saved list, drawn at a start while the provider's page has not come.
        await b.State.WriteAsync(Profile, "cache", "chats", List.ToArray());
        window.Attach();
        window.Source.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = Task.Run(() => window.List.RefreshCommand.ExecuteAsync(null));
        await Until(async () => await window.Ui.ReadAsync(() => window.List.Inbox.AllLoadedChats.Count) == List.Count, "the saved list drawn");
        Check(window.Reader.CopyVersion("messenger:pin") == 0, "the reader has a copy of a row it never read");
        // A's pin reaches the saved row itself; A's name waits for the row's read (its provider title is not on it to
        // put back).
        await a.Names.SetAsync(Profile, AvatarOverrideIdentity.ForChat(List[5]), "Named Seven");
        await a.Preferences.SetAsync(Profile, "messenger:pin", ChatSetting.Pinned, true);
        await UntilRowAsync(window, "messenger:pin", chat => chat.IsPinned, "A's pin on a row B never read");
        Check((await window.RowAsync("messenger:named")).Title == "Chat messenger:named", "a name was put on a row with no copy");
        window.Source.Hold.SetResult();
        await refresh;
        await UntilRowAsync(window, "messenger:named", chat => chat.Title == "Named Seven", "the name once the row was read");
        Check((await window.RowAsync("messenger:pin")).IsPinned);
        Console.WriteLine("PASS A row the reader never read (the saved list at a start) takes another device's settings at once, and its name once it is read");
    }

    // ---- What the reader keeps ----

    private sealed class Switchable(string key) : IAccessTokenStore
    {
        public volatile string Key = key;
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(Key);
    }

    private static async Task CopiesAsync()
    {
        using var root = new Folder();
        var tokens = new Switchable(LocalKey);
        var reader = new LocalPreferenceChatReader(new Chats(List), new LocalChatPreferenceStore(root.Sub("prefs")), tokens, remembersSources: true);
        await reader.GetChatsAsync();
        Check(reader.CopyVersion("messenger:pin") > 0 && reader.CopyVersion("messenger:timed") > 0);
        // Trimmed to what the list holds, but never a copy read after the list was looked at.
        var looked = reader.LatestVersion;
        await reader.GetChatAsync("messenger:plain");
        reader.KeepOnly(new HashSet<string>(StringComparer.Ordinal) { "messenger:pin" }, looked);
        Check(reader.CopyVersion("messenger:pin") > 0 && reader.CopyVersion("messenger:timed") == 0 && reader.CopyVersion("messenger:plain") > 0);
        // Another profile's copies are not applied, and go with its first read.
        tokens.Key = "google-direct:another-device";
        Check(await reader.ReapplyAsync(List[0]) is { Version: 0, Names: false });
        await reader.GetChatAsync("messenger:timed");
        Check(reader.CopyVersion("messenger:pin") == 0 && reader.CopyVersion("messenger:timed") > 0);
        // Bounded: past 8,000 the oldest go.
        var many = Enumerable.Range(0, 8100).Select(index => Chat("messenger:many-" + index, "Messenger")).ToArray();
        var large = new LocalPreferenceChatReader(new Chats(many), new LocalChatPreferenceStore(root.Sub("prefs")), tokens, remembersSources: true);
        await large.GetChatsAsync();
        Check(large.CopyVersion("messenger:many-0") == 0 && large.CopyVersion("messenger:many-8099") > 0);
        Console.WriteLine("PASS The reader's copies are trimmed to the list (never one read since), let go at a change of profile, and bounded at 8,000");
    }

    // ---- A read that lands while the list reads the pinned order ----

    // The device's replica as its client reads it, with the pinned order's read held when Hold is set.
    private sealed class HeldOrder(ReplicatedStateStore inner, string key) : IPrivateStateStore, IConditionalSharedRows
    {
        public volatile TaskCompletionSource? Hold;
        public readonly TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<byte[]?> ReadAsync(string read, CancellationToken cancellationToken = default)
        {
            if (read == key && Hold is { } hold)
            {
                Reached.TrySetResult();
                await hold.Task;
            }
            return await inner.ReadAsync(read, cancellationToken);
        }
        public Task WriteAsync(string write, byte[] value, CancellationToken cancellationToken = default) => inner.WriteAsync(write, value, cancellationToken);
        public Task WriteInPlaceAsync(string write, byte[] value, CancellationToken cancellationToken = default) => inner.WriteInPlaceAsync(write, value, cancellationToken);
        public Task DeleteAsync(string delete, CancellationToken cancellationToken = default) => inner.DeleteAsync(delete, cancellationToken);
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) => inner.KeysAsync(prefix, cancellationToken);
        public Task<bool> AddAsync(string add, byte[] value, CancellationToken cancellationToken = default) => inner.AddAsync(add, value, cancellationToken);
        public Task<FollowedRow> FollowAsync(string follow, ISharedRowFollower follower, CancellationToken cancellationToken = default) => inner.FollowAsync(follow, follower, cancellationToken);
        public bool Shares(string shared, string profile) => inner.Shares(shared, profile);
        bool ISharedRows.Shares(string shared) => ((ISharedRows)inner).Shares(shared);
        public int SharedValueLimit => inner.SharedValueLimit;
        public Task WriteAsync(string write, byte[] value, long tag, CancellationToken cancellationToken = default) => inner.WriteAsync(write, value, tag, cancellationToken);
        // The replica's conditional writes, kept as the composed client's other stores (the saved messages' create-only
        // save) use them.
        public Task<(byte[]? Value, long Rev, string? Epoch)> ReadWithRevAsync(string read, CancellationToken cancellationToken = default) => inner.ReadWithRevAsync(read, cancellationToken);
        public Task WriteIfAsync(string write, byte[] value, long ifRev, string? epoch, CancellationToken cancellationToken = default) => inner.WriteIfAsync(write, value, ifRev, epoch, cancellationToken);
        public Task WriteAfterPendingAsync(string write, byte[] value, CancellationToken cancellationToken = default) => inner.WriteAfterPendingAsync(write, value, cancellationToken);
        public event EventHandler<IReadOnlyList<string>>? ServerChanged { add => inner.ServerChanged += value; remove => inner.ServerChanged -= value; }
    }

    private static async Task PinnedOrderReadAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        var orderKey = PrivateState.KeyOf(Profile, "preferences", "pinned-order");
        // B's client reads its replica through a hold on the pinned order's row.
        HeldOrder? held = null;
        using var b = new TestClient(host, root.Sub("b"), wrap: replica => held = new HeldOrder(replica, orderKey));
        await b.SyncedAsync();
        using var window = new Window(b, List, quiet: TimeSpan.FromMilliseconds(100), follower: new NamedRows());
        var order = held!;
        await window.OpenAsync();
        // One commit pins a conversation and orders it: the list's apply reads the pinned order, and that read is held.
        order.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(),
        [
            new SharedWrite(SharedCategories.ChatPreferenceKey(Profile, "messenger:plain", nameof(ChatSetting.Pinned)), JsonSerializer.Deserialize<JsonElement>("{\"Version\":1,\"Value\":true}")),
            new SharedWrite(orderKey, JsonSerializer.Deserialize<JsonElement>("[\"messenger:plain\"]")),
        ]));
        await Within(order.Reached.Task);
        // Meanwhile the provider renames the conversation and an event batch reads it and lands (the copy the apply was
        // made from is now older).
        window.Source.Replace(List[6] with { Title = "Renamed during the order's read" });
        await window.List.Inbox.ApplyEventsAsync([new RealtimeEvent(RealtimeKind.ChatChanged, ChatId: "messenger:plain")], full: false, CancellationToken.None);
        Check(!window.List.IsBusy && window.List.Inbox.AllLoadedChats.Single(chat => chat.Id == "messenger:plain").Title == "Renamed during the order's read");
        order.Hold.SetResult();
        await Until(() => b.Lines.Count(AppliedLine) > 0, "the held apply");
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Check(await window.RowAsync("messenger:plain") is { IsPinned: true, Title: "Renamed during the order's read" }, "the older copy's title went over the read that landed during the order's read");
        Check(await window.Ui.ReadAsync(() => window.List.Inbox.PinnedOrderIds.SequenceEqual(["messenger:plain"])));
        Check(b.Lines.Has("^shared list applied .* stale=1 ms=\\d+$"), string.Join(" | ", b.Lines.All.Where(line => line.StartsWith("shared list", StringComparison.Ordinal))));
        Console.WriteLine("PASS A provider read that lands while the list reads the pinned order is kept: the rows are checked after that read, and the older copy is applied again from the newer one");
    }

    // ---- Archive here lifted on a row never read ----

    private static async Task ArchiveLiftedAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new TestClient(host, root.Sub("a"));
        using var b = new TestClient(host, root.Sub("b"));
        await a.SyncedAsync();
        await b.SyncedAsync();
        await a.Preferences.SetAsync(Profile, "instagram:archived", ChatSetting.Archived, true);
        await Until(async () => (await b.Preferences.GetAsync(Profile, "instagram:archived")).ArchivedAt is not null, "B holding A's archive here");
        // B's saved list from its last run, drawn while the provider's page has not come: the Instagram row as it was
        // shown then, archived here.
        await b.State.WriteAsync(Profile, "cache", "chats", List.Select(chat => chat.Id == "instagram:archived" ? chat with { IsArchived = true } : chat).ToArray());
        using var window = new Window(b, List);
        window.Attach();
        window.Source.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = Task.Run(() => window.List.RefreshCommand.ExecuteAsync(null));
        await Until(async () => await window.Ui.ReadAsync(() => window.List.Inbox.AllLoadedChats.Count) == List.Count, "the saved list drawn");
        Check((await window.RowAsync("instagram:archived")).IsArchived && window.Reader.CopyVersion("instagram:archived") == 0);
        // A lifts it: B's saved row comes back to the inbox at once, not at the provider's read.
        await a.Preferences.SetAsync(Profile, "instagram:archived", ChatSetting.Archived, false);
        await UntilRowAsync(window, "instagram:archived", chat => !chat.IsArchived, "archive here lifted on B's saved row");
        window.Source.Hold.SetResult();
        await refresh;
        Check(!(await window.RowAsync("instagram:archived")).IsArchived);
        Console.WriteLine("PASS Archive here lifted on another device brings a saved Instagram row this PC never read back to the inbox at once");
    }

    // ---- The in-process reader ----

    // The in-process app's reader (remembering nothing) draws exactly what a remembering one draws, archive here and
    // names included: what changed for a client of a server is reached only through ReapplyAsync, which the in-process
    // reader answers null.
    private static async Task InProcessSameAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var b = new TestClient(host, root.Sub("b"));
        await b.SyncedAsync();
        await b.Preferences.SetAsync(Profile, "instagram:archived", ChatSetting.Archived, true);
        await b.Preferences.SetAsync(Profile, "messenger:pin", ChatSetting.Pinned, true);
        await b.Names.SetAsync(Profile, AvatarOverrideIdentity.ForChat(List[5]), "Named Seven");
        var plain = new LocalPreferenceChatReader(new Chats(List), b.Preferences, b.Tokens, b.Names, b.Snoozes);
        var remembering = new LocalPreferenceChatReader(new Chats(List), b.Preferences, b.Tokens, b.Names, b.Snoozes, remembersSources: true);
        var page = JsonSerializer.Serialize((await plain.GetChatsAsync()).Items);
        Check(page == JsonSerializer.Serialize((await remembering.GetChatsAsync()).Items), "a remembering reader draws another page");
        foreach (var chat in List)
            Check(JsonSerializer.Serialize(await plain.GetChatAsync(chat.Id)) == JsonSerializer.Serialize(await remembering.GetChatAsync(chat.Id)), "a remembering reader draws another row");
        var rows = (await plain.GetChatsAsync()).Items.ToDictionary(chat => chat.Id);
        Check(rows["instagram:archived"].IsArchived && rows["messenger:pin"].IsPinned && rows["messenger:named"].Title == "Named Seven");
        Check(await plain.ReapplyAsync(rows["instagram:archived"]) is null);
        Console.WriteLine("PASS The in-process reader draws the same rows as a remembering one (archive here, pin and name included), and applies nothing again");
    }

    // ---- Windows' snooze reminders ----

    private sealed class Scheduled : IScheduledNotifications
    {
        public readonly Dictionary<string, DateTimeOffset> Held = new(StringComparer.Ordinal);
        public bool IsAvailable => true;
        public IReadOnlyList<ScheduledNotification> Pending() { lock (Held) return [.. Held.Select(pair => new ScheduledNotification(pair.Key, pair.Value))]; }
        public void Add(NotificationContent content, DateTimeOffset at) { lock (Held) Held[content.Record.Id] = at; }
        public bool Remove(string id) { lock (Held) return Held.Remove(id); }
        public int Count { get { lock (Held) return Held.Count; } }
    }

    private sealed class Records : INotificationStore
    {
        private readonly Dictionary<string, NotificationRecord> records = [];
        public Task<T> UpdateAsync<T>(string id, Func<NotificationRecord?, (NotificationRecord? Record, T Result)> mutation, CancellationToken cancellationToken = default)
        {
            lock (records)
            {
                records.TryGetValue(id, out var prior);
                var (next, result) = mutation(prior);
                if (next is not null) records[id] = next;
                return Task.FromResult(result);
            }
        }
    }

    private sealed class Shown : INotificationPresenter
    {
        public Task ShowMessageAsync(NotificationContent content) => Task.CompletedTask;
        public Task ShowResultAsync(NotificationRecord record, string status) => Task.CompletedTask;
        public Task RemoveAsync(string id) => Task.CompletedTask;
    }

    private static async Task RemindersAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new TestClient(host, root.Sub("a"));
        using var b = new TestClient(host, root.Sub("b"));
        await a.SyncedAsync();
        await b.SyncedAsync();
        using var window = new Window(b, List);
        await window.OpenAsync();
        // B's reminders as the window composes them: over ObservedChatSnoozes, scheduled with Windows from B's own copy
        // of the conversation.
        var observed = b.Composed.Snoozes;
        var preferences = new NotificationPreferences { RequireUnreadSnapshot = false };
        var records = new Records();
        var windows = new Scheduled();
        var loaded = window.List.Inbox.AllLoadedChats.ToDictionary(chat => chat.Id);
        var service = new NotificationSnoozeService(observed, window.Reader, new NotificationObserver(null!, null!, null!, b.Tokens, records, new Shown(), preferences),
            b.Tokens, null, new ReminderSchedule(windows, records, preferences), localChat: id => loaded.GetValueOrDefault(id));
        using var stop = new CancellationTokenSource();
        var running = service.RunAsync(stop.Token);
        try
        {
            await Until(() => service.Summary == "No conversations are snoozed.", "the first pass");
            await a.Snoozes.SetAsync(Profile, "messenger:snoozed", SnoozeEnds);
            await Until(() => windows.Count == 1, "A's snooze handed to Windows on B");
            await UntilRowAsync(window, "messenger:snoozed", chat => chat.SnoozedUntil == SnoozeEnds, "A's snooze on B's list");
            // Ended on A: Windows lets go of B's reminder, and B's row is awake.
            await a.Snoozes.SetAsync(Profile, "messenger:snoozed", null);
            await Until(() => windows.Count == 0, "A's snooze end taking B's reminder back from Windows");
            await UntilRowAsync(window, "messenger:snoozed", chat => chat.SnoozedUntil is null, "A's snooze end on B's list");
            Check(service.Summary == "No conversations are snoozed.");
        }
        finally
        {
            stop.Cancel();
            try { await running; } catch (OperationCanceledException) { }
        }
        Console.WriteLine("PASS A snooze made on A is handed to Windows on B, and ended on A, B's reminder is taken back from Windows and its row wakes");
    }

    // ---- Who registers what ----

    private static void Composition()
    {
        // The loopback and the in-process app register none of it; a client of a server registers it once.
        var loopback = new ServiceCollection();
        ClientPortRegistrations.AddPorts(loopback, _ => throw new InvalidOperationException());
        var backends = new ServiceCollection();
        backends.AddBackends();
        Check(!loopback.Concat(backends).Any(descriptor => descriptor.ServiceType == typeof(SharedListChanges)), "the in-process app or the loopback registers SharedListChanges");
        var local = new ServiceCollection();
        ClientPortRegistrations.AddLocal(local, _ => throw new InvalidOperationException());
        Check(local.Count(descriptor => descriptor.ServiceType == typeof(SharedListChanges)) == 1);
        // The reader keeps what it read only when there is one to apply it, and the window attaches its list only then.
        // The client composition's reader, the one the window, mlink and the checks read the list through.
        var client = Regex.Replace(AppSource.Client(RepositoryRoot()), "//[^\\r\\n]*", "");
        Check(client.Contains("var shared = followers?.Value;", StringComparison.Ordinal)
            && client.Contains("remembersSources: shared is not null", StringComparison.Ordinal) && client.Contains("shared?.ReappliesWith(sources);", StringComparison.Ordinal),
            "the reader is composed otherwise");
        Check(Regex.Matches(client, "remembersSources").Count == 1 && !Clean("src/MessageLink.App/App.xaml.cs").Contains("remembersSources", StringComparison.Ordinal)
            && !Clean("src/MessageLink.Terminal/Session/MlinkSession.cs").Contains("remembersSources", StringComparison.Ordinal), "another reader remembers");
        var window = Clean("src/MessageLink.App/MainWindow.SharedChanges.cs");
        Check(window.Contains("if (App.Ports.SharedListChanges is not { } shared) return;", StringComparison.Ordinal));
        // A reader that does not remember (the in-process app's) keeps nothing and applies nothing again.
        var plain = new LocalPreferenceChatReader(new Chats(List), new LocalChatPreferenceStore(Path.Combine(Path.GetTempPath(), "messages-unused-" + Guid.NewGuid().ToString("N"))),
            new Tokens(LocalKey));
        plain.GetChatsAsync().GetAwaiter().GetResult();
        Check(plain.ReapplyAsync(List[0]).GetAwaiter().GetResult() is null, "a reader that does not remember applied a row again");
        Console.WriteLine("PASS Only a client of a server registers SharedListChanges, its reader alone remembers what it read, and the in-process reader keeps nothing");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static string Clean(string path) =>
        Regex.Replace(File.ReadAllText(Path.Combine(RepositoryRoot(), path.Replace('/', Path.DirectorySeparatorChar))), "//[^\\r\\n]*", "");
}
