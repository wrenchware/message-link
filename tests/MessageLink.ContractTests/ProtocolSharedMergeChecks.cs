using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Protocol;
using MessageLink.Storage;
using static ProtocolSharedPreferenceChecks;
using static SharedRig;

// The shared state: the merges and the labels as rows, protocol version 5, each one row written by compare-and-set. A
// write that loses to another device's is made again by what holds the row (MergedConversations, LabelStore) over the
// server's row, and a change that no longer holds there is left out and said to be. Two clients composed by the client
// composition on one test server (SharedRig), each of which can be cut off to make its changes from an older row.
// Nothing touches a provider, an account or the person's data.
internal static class ProtocolSharedMergeChecks
{
    public static async Task RunAsync()
    {
        Categories();
        await TwoGroupsAsync();
        await SameChatAsync();
        await LabelsAsync();
        await RedrawAsync();
        await RenamedOpenAsync();
        await GiveUpAsync();
        await OlderHostAsync();
        await StartupAsync();
        await AbandonAsync();
        await RemadeAsync();
        await HostMayHoldAsync();
        await LocalOnlyAsync();
        await LoadRaceAsync();
        await FailedWriteAsync();
        await FailedCreateAsync();
        await PreSyncLabelsAsync();
        await LabelsRefusedAsync();
        await EqualLabelChangeAsync();
        await OversizedAsync();
        await OversizedThenShrunkAsync();
        await OversizedUnsharedAsync();
        await RefusedAsync();
        await RefusedBeforeALaterWriteAsync();
        await MergeShownAtOnceAsync();
        await CallSettledAfterSaveAsync();
        await PreSyncMergesAsync();
        await EqualMergeChangeAsync();
        await MergesRefusedAsync();
        InProcess();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolSharedMergeChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // The longest a store's settled signal is waited for: below the harness's 5 s a check.
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(4);
    private static readonly string MergesKey = PrivateState.KeyOf(Profile, "merges", "groups");
    private static readonly string LabelsKey = PrivateState.KeyOf(Profile, LabelStore.Category, "book");

    private static ChatSummary Person(string id) => Chat(id, "Messenger", person: "person-" + id);

    // ---- A client that can be cut off ----

    // A client of the server as the client composition composes one (SharedRig's), with what it was told of the merges
    // and labels it holds over its replica: its connection can be cut and mended, and changes made while cut are made
    // from the row it held before.
    internal sealed class Peer : TestClient
    {
        public List<MergesDropped> DroppedMerges { get; } = [];
        // What the replica told of the compare-and-set rows (held, replaced).
        public List<SharedRowTold> Told { get; } = [];
        public int Count(SharedRowTold what) { lock (Told) return Told.Count(told => told == what); }
        public int DroppedLabels;
        // What each label change let go was, in the order told.
        public List<LabelChange> DroppedLabelChanges { get; } = [];

        // `startCut`: cut off from the start, so its stores load and change before any connection (Mend lets the first
        // one come). `adapter`: its stores read the replica through the shared-rows adapter.
        public Peer(TestServer host, string folder, bool startCut = false, bool adapter = false, bool drawsReadHere = false, TimeSpan? readHereDelay = null)
            : base(host, folder, startCut: startCut, adapter: adapter, drawsReadHere: drawsReadHere, readHereDelay: readHereDelay)
        {
            Merges.ChangedElsewhere += (_, dropped) => { lock (DroppedMerges) DroppedMerges.Add(dropped); };
            Labels.ChangedElsewhere += (_, changes) =>
            {
                lock (DroppedLabelChanges) DroppedLabelChanges.AddRange(changes);
                Interlocked.Add(ref DroppedLabels, changes.Count);
            };
            Replica.Told += (_, what) => { lock (Told) Told.Add(what); };
        }

        public async Task ReadyAsync()
        {
            await ConnectedAsync(0);
            await Merges.EnsureLoadedAsync();
            await Labels.EnsureLoadedAsync();
        }

        public int Dropped { get { lock (DroppedMerges) return DroppedMerges.Sum(dropped => dropped.Changes); } }
    }

    private static async Task<MergedConversation[]> HostMergesAsync(TestServer host) =>
        (await host.RowsAsync()).FirstOrDefault(row => row.Key == MergesKey)?.Value is { } value ? JsonSerializer.Deserialize<MergedConversation[]>(value.GetRawText())! : [];

    // The server's merges row as an array, or null when it holds one that is not.
    private static async Task<MergedConversation[]?> HostMergesAsync(TestServer host, bool raw) =>
        (await host.RowsAsync()).FirstOrDefault(row => row.Key == MergesKey)?.Value is { ValueKind: JsonValueKind.Array } value
            ? JsonSerializer.Deserialize<MergedConversation[]>(value.GetRawText()) : raw ? null : [];

    private static async Task<KeptBook?> HostLabelsAsync(TestServer host) =>
        (await host.RowsAsync()).FirstOrDefault(row => row.Key == LabelsKey)?.Value is { } value ? JsonSerializer.Deserialize<KeptBook>(value.GetRawText()) : null;

    private static bool Muted(Peer peer, string id) => peer.Merges.Find(id)?.Muted == true;

    // ---- What is shared ----

    private static void Categories()
    {
        var added = SharedCategories.All.Where(category => category.Since == ProtocolVersion.SharedMerges).ToList();
        Check(added.Count == 2 && added.All(category => category.Policy == SharedConflictPolicy.CompareAndSet)
            && added.Any(category => category is { Category: "merges", Row: "groups" }) && added.Any(category => category is { Category: LabelStore.Category, Row: "book" }));
        // Filed exactly as MergedConversations and LabelStore file them; never shared with a peer of version 4.
        Check(SharedCategories.KeyOf(Profile, SharedCategories.Merges, SharedCategories.MergesRow) == MergesKey
            && SharedCategories.KeyOf(Profile, SharedCategories.Labels, SharedCategories.LabelsRow) == LabelsKey);
        Check(SharedCategories.Match(MergesKey, Profile) is not null && SharedCategories.Match(LabelsKey, Profile) is not null
            && SharedCategories.Match(MergesKey, Profile, protocol: 4) is null && SharedCategories.Match(LabelsKey, Profile, protocol: 4) is null);
        // Only the one row: another key under the prefix, or the row of another profile, stays on the device.
        Check(SharedCategories.Match(PrivateState.KeyOf(Profile, "merges", "other"), Profile) is null && SharedCategories.Match(MergesKey, NotificationIdentity.ProfileOf("local:unpaired")) is null);
        Check(ReplicatedStateStore.ReapplyLimit == 3);
        Console.WriteLine("PASS The merges and labels are shared at version 5, each one row by compare-and-set, filed as MergedConversations and LabelStore file them");
    }

    // ---- Two devices, two groups ----

    private static async Task TwoGroupsAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        var one = await a.Merges.MergeAsync("One", [Person("messenger:1"), Person("messenger:2")]);
        var two = await a.Merges.MergeAsync("Two", [Person("messenger:3"), Person("messenger:4")]);
        // A's merges reach B's MergedConversations with no reload.
        await Until(() => b.Merges.GroupIds.Count == 2, "A's merges on B");
        // B is cut off; A mutes the first group and B, from the row before it, the second.
        b.Cut();
        await a.Merges.SetMutedAsync(one, true, null);
        await a.SettledAsync("A's mute sent");
        await b.Merges.SetMutedAsync(two, true, null);
        b.Mend();
        await Until(() => Muted(a, one) && Muted(a, two) && Muted(b, one) && Muted(b, two), "both mutes on both devices");
        await b.SettledAsync("B's mute sent");
        var held = await HostMergesAsync(host);
        Check(held.Length == 2 && held.All(group => group.Muted), "the host lost a mute");
        // B's write lost once and was made again over A's; nothing was left out, and A never lost.
        Check(b.Lines.Has("^shared reapply n=1$") && b.Dropped == 0 && a.Dropped == 0 && !a.Lines.Has("^shared reapply"), string.Join(" | ", b.Lines.All.Where(line => line.StartsWith("shared", StringComparison.Ordinal))));
        Check(b.Lines.Has("^shared put n=1 conflicts=1 ms=\\d+"));
        foreach (var line in a.Lines.All.Concat(b.Lines.All)) Check(!line.Contains("merged:", StringComparison.Ordinal) && !Regex.IsMatch(line, "[0-9A-F]{40}"), line);
        Console.WriteLine("PASS Two devices change two different merged conversations at once: both changes survive on the host and on both devices, the one that lost made again over the other (`shared reapply n=1`)");
    }

    // ---- Two devices, one chat ----

    // A device's chat list as the window composes it for a client of a server: the list over its reader with the merges
    // and labels, and SharedListChanges attached to it.
    private sealed class Ui : IUiDispatcher
    {
        private readonly SemaphoreSlim turn = new(1, 1);
        public async Task InvokeAsync(Func<Task> action)
        {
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

    private sealed class Counted(IReadOnlyList<ChatSummary> chats) : IChatReader
    {
        public int Reads;
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult(chats.Single(chat => chat.Id == chatId));
        }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult(new Page<ChatSummary>(chats, false, null, null));
        }
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult(new Page<ChatMessage>([], false, null, null));
        }
    }

    private sealed class ListWindow : IDisposable
    {
        public Ui Ui { get; } = new();
        public Counted Source { get; }
        public ChatListViewModel List { get; }
        public SharedListChanges Shared { get; }
        // The open conversation's header, as the window attaches it.
        public ConversationViewModel History { get; }

        // The composition's list reader over the provider's conversations, the list over it as mlink holds it, and the
        // followers it wired.
        public ListWindow(Peer peer, IReadOnlyList<ChatSummary> chats, TimeSpan quiet)
        {
            Source = new Counted(chats);
            peer.Conversations.Inner = Source;
            List = new ChatListViewModel(peer.Reader, peer.State, peer.Merges, peer.Labels);
            History = new ConversationViewModel(peer.Reader, new ConversationCache());
            Shared = peer.Followers;
            Shared.Quiet = quiet;
            Shared.Longest = quiet * 4;
        }

        // What the window's action notice was asked to say.
        public List<string> Told { get; } = [];

        public async Task OpenAsync()
        {
            await Ui.InvokeAsync(() => List.RefreshCommand.ExecuteAsync(null));
            Shared.Attach(Ui, List, rows => { foreach (var row in rows) History.ApplyShared(row); }, told: message => { lock (Told) Told.Add(message); });
        }

        public Task<string[]> ShownAsync() => Ui.ReadAsync(() => List.Chats.Select(item => item.Chat.Id).ToArray());

        public void Dispose()
        {
            Shared.Detach(List);
            History.Dispose();
            List.Dispose();
        }
    }

    private static async Task SameChatAsync()
    {
        var x = Person("messenger:x");
        var y = Person("messenger:y");
        var z = Person("messenger:z");
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        using var window = new ListWindow(b, [x, y, z], TimeSpan.FromMilliseconds(20));
        await window.OpenAsync();
        // B's own label on x, before anything is merged.
        var close = await window.Ui.ReadAsync(() => b.Labels.Create("Close", "red", applyTo: x.Id));
        await b.SettledAsync("B's label sent");

        // A merges x with y while B, cut off, merges x with z, moving x's label to its merge as the window does.
        b.Cut();
        var mine = await a.Merges.MergeAsync("A's", [x, y]);
        await a.SettledAsync("A's merge sent");
        var theirs = await b.Merges.MergeAsync("B's", [x, z]);
        await window.Ui.InvokeAsync(() => { b.Labels.Merge(theirs, [x.Id, z.Id]); return Task.CompletedTask; });
        Check(b.Labels.Has(theirs, close.Id) && !b.Labels.Has(x.Id, close.Id));
        b.Mend();

        // One wins (A's, which reached the server first); B's is left out, B is told, and B converges on A's.
        await Until(() => b.Merges.GroupIds.SequenceEqual([mine]) && b.Dropped == 1, "B's merge left out");
        await b.SettledAsync("B settled");
        Check(a.Merges.GroupIds.SequenceEqual([mine]) && a.Dropped == 0, "A's merge changed");
        Check((await HostMergesAsync(host)).Select(group => group.Id).SequenceEqual([mine]), "the host holds another merge");
        MergesDropped dropped;
        lock (b.DroppedMerges) dropped = b.DroppedMerges.Single();
        Check(dropped.Changes == 1 && dropped.Unmade.Keys.SequenceEqual([theirs]) && dropped.Unmade[theirs].Order().SequenceEqual([x.Id, z.Id]));
        // Told once, in the window's action notice (which stays until closed; the list's own line is its summary again
        // at the redraw that follows).
        await Until(() => { lock (window.Told) return window.Told.Count == 1; }, "B's window to say so");
        lock (window.Told) Check(window.Told.Single() == SharedListChanges.ChangedElsewhereNotice && SharedListChanges.ChangedElsewhereNotice == "Changed on another device.");
        Check(b.Lines.Count("^shared list changed_elsewhere$") == 1);
        // The label B's merge took from x is x's again (handed back as an unmerge hands labels back), on both devices.
        await Until(() => b.Labels.Has(x.Id, close.Id) && !b.Labels.Has(theirs, close.Id), "B's label handed back");
        await b.SettledAsync("B's labels sent");
        await Until(() => a.Labels.Has(x.Id, close.Id) && !a.Labels.Has(theirs, close.Id), "the label back on A");
        // B's list draws A's merge: x and y under it, z on its own.
        await UntilAsync(async () =>
        {
            var shown = await window.ShownAsync();
            return shown.Contains(mine) && !shown.Contains(x.Id) && !shown.Contains(y.Id) && shown.Contains(z.Id) && !shown.Contains(theirs);
        }, "A's merge on B's list");
        Console.WriteLine("PASS Two devices merge the same conversation at once: one wins, the other's merge is left out, it is told (\"Changed on another device.\" in the window's notice), its list and merges become the winner's, and the label its merge took is handed back");
    }

    // ---- Labels ----

    private static async Task LabelsAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        var work = a.Labels.Create("Work", "blue");
        await Until(() => b.Labels.Find(work.Id) is not null, "A's label on B");

        // Cut off, B renames A's label and makes one of its own on a conversation; A, meanwhile, puts A's on another
        // and makes a second.
        b.Cut();
        Check(a.Labels.Set("messenger:1", work.Id, true));
        var home = a.Labels.Create("Home", "green");
        await a.Labels.Settled.WaitAsync(Limit);
        Check(b.Labels.Rename(work.Id, "Office"));
        var later = b.Labels.Create("Later", "red", applyTo: "messenger:2");
        b.Mend();
        static string Shape(LabelStore labels) => string.Join(",", labels.Labels.Select(label => label.Id + "=" + label.Name)) + "|"
            + string.Join(",", labels.AssignedChatIds.Order(StringComparer.Ordinal).Select(chat => chat + ":" + string.Join("+", labels.For(chat).Select(label => label.Id))));
        await Until(() => Shape(a.Labels) == Shape(b.Labels) && b.Labels.Find(work.Id)?.Name == "Office" && a.Labels.Find(later.Id) is not null
            && a.Labels.Has("messenger:1", work.Id) && b.Labels.Has("messenger:2", later.Id) && b.Labels.Find(home.Id) is not null, "the labels to converge");
        await b.Labels.Settled.WaitAsync(Limit);
        var book = await HostLabelsAsync(host);
        Check(book is not null && book.Labels.Select(label => label.Name).Order().SequenceEqual(["Home", "Later", "Office"]) && book.Assignments.Count == 2);
        Check(b.DroppedLabels == 0);

        // A deletes a label while B, cut off, puts it on a conversation: B's change no longer holds, is left out and
        // said to be.
        b.Cut();
        Check(a.Labels.Delete(home.Id) == 0);
        await a.Labels.Settled.WaitAsync(Limit);
        Check(b.Labels.Set("messenger:3", home.Id, true));
        b.Mend();
        await Until(() => b.Labels.Find(home.Id) is null && !b.Labels.Has("messenger:3", home.Id) && b.DroppedLabels == 1, "B's change left out");
        Check(b.DroppedLabelChanges.Single() == new LabelChange(LabelChangeKind.Set, home.Id, "messenger:3"), "B was told of another change");
        await b.Labels.Settled.WaitAsync(Limit);
        await Until(() => Shape(a.Labels) == Shape(b.Labels), "the labels to converge again");
        Check((await HostLabelsAsync(host))!.Labels.All(label => label.Id != home.Id));
        Console.WriteLine("PASS Label changes on two devices at once converge (a rename, new labels and assignments on both sides survive), and one that another device's delete made impossible is left out and said to be");
    }

    // ---- A remote merge on B's list ----

    private static async Task RedrawAsync()
    {
        var chats = new[] { Person("messenger:r1"), Person("messenger:r2"), Person("messenger:r3") };
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        var tag = a.Labels.Create("Family", "teal", applyTo: chats[0].Id);
        await Until(() => b.Labels.Has(chats[0].Id, tag.Id), "A's label on B");
        // A quiet that holds a reconnection's replayed events and its sync together, as the app's 40 ms does on a
        // machine not running the whole harness.
        using var window = new ListWindow(b, chats, TimeSpan.FromMilliseconds(100));
        await window.OpenAsync();
        const string Applied = "^shared list applied rows=\\d+ chats=\\d+( all=true)?( stale=\\d+)? ms=\\d+$";
        var reads = Volatile.Read(ref window.Source.Reads);

        // A merges two of B's rows (one commit, one event): B's list draws the merged row in their place, once.
        var applied = b.Lines.Count(Applied);
        var merged = await a.Merges.MergeAsync("Family", [chats[0], chats[1]]);
        await UntilAsync(async () =>
        {
            var shown = await window.ShownAsync();
            return shown.Contains(merged) && !shown.Contains(chats[0].Id) && !shown.Contains(chats[1].Id) && shown.Contains(chats[2].Id);
        }, "A's merge on B's list");
        await Task.Delay(200);
        Check(b.Lines.Count(Applied) == applied + 1, $"{b.Lines.Count(Applied) - applied} applies for one merge: " + string.Join(" | ", b.Lines.All.Where(line => line.StartsWith("shared list", StringComparison.Ordinal))));

        // A undoes it: B's list has the two rows again, once.
        applied = b.Lines.Count(Applied);
        await a.Merges.UnmergeAsync(merged);
        await UntilAsync(async () =>
        {
            var shown = await window.ShownAsync();
            return !shown.Contains(merged) && shown.Contains(chats[0].Id) && shown.Contains(chats[1].Id);
        }, "A's unmerge on B's list");
        await Task.Delay(200);
        Check(b.Lines.Count(Applied) == applied + 1, $"{b.Lines.Count(Applied) - applied} applies for one unmerge");

        // While B is away A merges again and moves the label to it, as the window does (two commits): B, back, takes
        // both in one sync, and one redraw shows the merged row with the label.
        b.Cut();
        var again = await a.Merges.MergeAsync("Family", [chats[0], chats[1]]);
        a.Labels.Merge(again, [chats[0].Id, chats[1].Id]);
        await a.Labels.LastSave;
        await a.SettledAsync("A's merge and labels sent");
        applied = b.Lines.Count(Applied);
        b.Mend();
        await UntilAsync(async () => await window.Ui.ReadAsync(() =>
            window.List.Chats.FirstOrDefault(item => item.Chat.Id == again)?.Labels.Any(label => label.Id == tag.Id) == true), "A's merge and its label on B's list");
        await Task.Delay(200);
        Check(b.Lines.Count(Applied) == applied + 1, $"{b.Lines.Count(Applied) - applied} applies for one sync");
        // Nothing was read from B's provider for any of it.
        Check(Volatile.Read(ref window.Source.Reads) == reads, "B read its provider");
        Console.WriteLine("PASS Another device's merge and unmerge each redraw B's list once, the merges row and the labels it moved arriving together are one redraw, and none reads the provider");
    }

    // Another device renames (or mutes) a merged conversation open here: the merges row names no conversation the list
    // holds, yet the open header takes the new name without being opened again.
    private static async Task RenamedOpenAsync()
    {
        var chats = new[] { Person("messenger:n1"), Person("messenger:n2") };
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        using var window = new ListWindow(b, chats, TimeSpan.FromMilliseconds(20));
        await window.OpenAsync();
        var merged = await a.Merges.MergeAsync("Old name", [chats[0], chats[1]]);
        await UntilAsync(async () => (await window.ShownAsync()).Contains(merged), "A's merge on B's list");
        var row = await window.Ui.ReadAsync(() => window.List.Chats.Single(item => item.Chat.Id == merged).Chat);
        await window.Ui.InvokeAsync(() => window.History.OpenAsync(row));
        Check(window.History.Title == "Old name" && window.History.CurrentChat?.IsMuted == false);
        var reads = Volatile.Read(ref window.Source.Reads);

        await a.Merges.SetAsync(merged, group => group with { Title = "New name" });
        await Until(() => window.History.Title == "New name" && window.History.CurrentChat?.Title == "New name", "A's name on B's open merge");
        Check(await window.Ui.ReadAsync(() => window.List.Chats.Single(item => item.Chat.Id == merged).Chat.Title) == "New name");
        await a.Merges.SetMutedAsync(merged, true, null);
        await Until(() => window.History.CurrentChat?.IsMuted == true, "A's mute on B's open merge");
        Check(window.History.Title == "New name");
        await a.Merges.SetAsync(merged, group => group with { Archived = true });
        await Until(() => window.History.CurrentChat?.IsArchived == true, "A's archive on B's open merge");
        // The header's copy is the one a read of the merge gives: a name row left on the merge's own id still
        // names it there.
        await a.Names.SetAsync(Profile, AvatarOverrideIdentity.ForChat(row), "Left over");
        await a.Merges.SetMutedAsync(merged, false, null);
        await Until(() => window.History.CurrentChat is { IsMuted: false, Title: "Left over" }, "B's open merge as its read gives it");
        // Nothing was read from B's provider for it.
        Check(Volatile.Read(ref window.Source.Reads) == reads, "B read its provider");
        Console.WriteLine("PASS Another device's rename and mute of a merged conversation open on B reach its header with no read");
    }

    // ---- Losing again and again ----

    // The server's state with another device writing the merges row just before each conditional write of it: every
    // such write loses.
    private sealed class Contested(SharedStateStore store) : ISharedState
    {
        public volatile bool On = true;
        public int Rivals;
        public static readonly ChatSummary[] Members = [Person("messenger:rival-1"), Person("messenger:rival-2")];

        public Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) =>
            store.SyncAsync(request, protocol, cancellationToken);
        public Task<StateGetResult> GetAsync(StateGetParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) =>
            store.GetAsync(request, protocol, cancellationToken);
        public async Task<StatePutResult> PutAsync(StatePutParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default)
        {
            if (On && request.Writes.Any(write => write.Key == MergesKey && write.IfRev is not null))
            {
                var rival = Interlocked.Increment(ref Rivals);
                await store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(),
                    [new SharedWrite(MergesKey, JsonSerializer.SerializeToElement(new[] { new MergedConversation("merged:rival", "Rival " + rival, Members) }))]), protocol, cancellationToken);
            }
            return await store.PutAsync(request, protocol, cancellationToken);
        }
    }

    private static async Task GiveUpAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        var contested = new Contested(host.Store);
        host.Serving = contested;
        using var b = new Peer(host, root.Sub("b"));
        using var window = new ListWindow(b, [], TimeSpan.FromMilliseconds(20));
        // A wait long enough that only a newer row of the server's ends it here.
        b.Replica.ParkFirst = TimeSpan.FromMinutes(1);
        await b.ReadyAsync();
        await window.OpenAsync();
        var mine = await b.Merges.MergeAsync("Mine", [Person("messenger:p"), Person("messenger:q")]);
        // The first write and three made again all lose: B gives up, keeps what it holds, and says so.
        const string GaveUp = "^shared reapply gave_up wait_ms=\\d+$";
        await Until(() => b.Count(SharedRowTold.Held) == 1, "B to give up");
        Check(contested.Rivals == ReplicatedStateStore.ReapplyLimit + 1, $"{contested.Rivals} rival writes");
        Check(Enumerable.Range(1, ReplicatedStateStore.ReapplyLimit).All(n => b.Lines.Count($"^shared reapply n={n}$") == 1) && !b.Lines.Has($"^shared reapply n={ReplicatedStateStore.ReapplyLimit + 1}$"),
            string.Join(" | ", b.Lines.All.Where(line => line.StartsWith("shared", StringComparison.Ordinal))));
        Check(b.Lines.Has("^shared reapply gave_up wait_ms=60000$") && b.Count(SharedRowTold.Held) == 1);
        await Until(() => { lock (window.Told) return window.Told.Contains(SharedListChanges.HeldNotice); }, "B's window to say its change waits");
        // The rival row it lost to last arrives too, and is no reason to try again: nothing more is sent.
        await Task.Delay(150);
        Check(contested.Rivals == ReplicatedStateStore.ReapplyLimit + 1, "B went on trying");
        // The local state is whole: B's merge in memory and in its replica (beside the rival's it took), and its write
        // waiting.
        Check(b.Merges.Find(mine) is not null && b.Merges.Find("merged:rival") is not null);
        var replica = await b.State.ReadAsync<MergedConversation[]>(Profile, "merges", "groups");
        Check(replica is not null && replica.Any(group => group.Id == mine));
        Check(await b.Replica.PendingCountAsync() == 1 && (await HostMergesAsync(host)).All(group => group.Id != mine));

        // The other device stops, then writes once more: that newer row ends B's wait with no reconnection, and B's
        // write goes, made again over it.
        contested.On = false;
        await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(),
            [new SharedWrite(MergesKey, JsonSerializer.SerializeToElement(new[] { new MergedConversation("merged:rival", "Rival last", Contested.Members) }))]));
        await UntilAsync(async () => (await HostMergesAsync(host)).Any(group => group.Id == mine), "B's merge on the host");
        await b.SettledAsync("B settled");
        var held = await HostMergesAsync(host);
        Check(held.Length == 2 && held.Single(group => group.Id == "merged:rival").Title == "Rival last", "the rival's latest was lost");
        Check(b.Merges.GroupIds.Count == 2 && b.Dropped == 0 && b.Lines.Count("^protocol connected") == 1, "B reconnected");

        // Again, with a short wait and no newer row: the wait alone ends it.
        b.Replica.ParkFirst = TimeSpan.FromMilliseconds(300);
        contested.On = true;
        var rivals = contested.Rivals;
        // (The rival writes its own group alone, so what B adds has to be a merge of its own, which holds over any
        // row.)
        var second = await b.Merges.MergeAsync("Second", [Person("messenger:p2"), Person("messenger:q2")]);
        await Until(() => b.Count(SharedRowTold.Held) == 2, "B to give up again");
        Check(b.Lines.Count(GaveUp) == 2);
        Check(b.Lines.Has("^shared reapply gave_up wait_ms=300$") && contested.Rivals == rivals + ReplicatedStateStore.ReapplyLimit + 1);
        contested.On = false;
        await UntilAsync(async () => (await HostMergesAsync(host)).Any(group => group.Id == second), "B's second merge on the host after the wait");
        await b.SettledAsync("B settled again");
        Check(b.Lines.Count("^protocol connected") == 1, "B reconnected");
        Console.WriteLine($"PASS A write that loses {ReplicatedStateStore.ReapplyLimit + 1} times in a row gives up (`shared reapply gave_up wait_ms=`), says so, keeps the local merge and its write, and goes again when the host's row changes or the wait (doubling) ends, made again over the other device's latest");
    }

    // ---- A server of version 4 ----

    private static async Task OlderHostAsync()
    {
        using var root = new Folder();
        using var host = new TestServer { Highest = 4 };
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        var merged = await a.Merges.MergeAsync("Kept", [Person("messenger:k1"), Person("messenger:k2")]);
        var label = a.Labels.Create("Here", "purple", applyTo: merged);
        await a.Labels.LastSave;
        // Kept on A, held for a server that keeps them, and never sent.
        await UntilAsync(async () => await a.Replica.PendingCountAsync() == 2, "A's two writes held");
        await Task.Delay(200);
        Check((await host.RowsAsync()).All(row => row.Key != MergesKey && row.Key != LabelsKey), "a version 4 host was sent merges or labels");
        Check(b.Merges.GroupIds.Count == 0 && b.Labels.Count == 0);
        // A server that does not keep them confirms nothing: A's changes are not unconfirmed, so its own work is
        // settled (they are kept for the run, to be made over the server's row should it come).
        await Task.WhenAll(a.Merges.Settled, a.Labels.Settled).WaitAsync(Limit);
        Check(!a.Replica.Shares(MergesKey, Profile) && !a.Replica.Shares(LabelsKey, Profile));
        // A reconnection to the same server keeps them (its sync does not know them, so it drops none).
        var connection = a.Client.ConnectionNumber;
        host.Sever();
        await a.ConnectedAsync(connection);
        Check(a.Merges.Find(merged) is not null && a.Labels.Has(merged, label.Id) && await a.Replica.PendingCountAsync() == 2);

        // The server is upgraded: A's held writes go (create only), and B takes them.
        host.Highest = ProtocolVersion.Current;
        host.Sever();
        await Until(() => b.Merges.Find(merged) is not null && b.Labels.Has(merged, label.Id), "A's merge and label on B");
        await a.SettledAsync("A settled");
        Check(a.Replica.Shares(MergesKey, Profile) && a.Replica.Shares(LabelsKey, Profile) && a.Dropped == 0 && a.DroppedLabels == 0 && a.Count(SharedRowTold.Replaced) == 0);
        Console.WriteLine("PASS A host of version 4 leaves merges and labels on each device (held, never sent, kept through a reconnection), and once upgraded they go up and reach the other device");
    }

    // ---- Loading while the first sync lands ----

    private static async Task StartupAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        await a.ReadyAsync();
        var theirs = await a.Merges.MergeAsync("A's", [Person("messenger:s1"), Person("messenger:s2")]);
        await a.SettledAsync("A's merge sent");
        // B loads its merges at once, before or while its first sync brings A's row: the row is in what it read, or
        // handed to it after.
        using var b = new Peer(host, root.Sub("b"));
        await b.Merges.EnsureLoadedAsync();
        await Until(() => b.Merges.Find(theirs) is not null, "A's merge in B's loaded merges");
        // So B's change is made from A's row, and goes without losing.
        var mine = await b.Merges.MergeAsync("B's", [Person("messenger:s3"), Person("messenger:s4")]);
        await b.SettledAsync("B's merge sent");
        Check((await HostMergesAsync(host)).Select(group => group.Id).Order().SequenceEqual(new[] { theirs, mine }.Order()), "a merge was written over");
        Check(!b.Lines.Has("^shared reapply") && b.Dropped == 0);
        Console.WriteLine("PASS Merges loaded while the first sync lands follow the row from the read on, so the first change is made from another device's merges and loses nothing");
    }

    // ---- A row this build cannot read ----

    private static async Task AbandonAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var b = new Peer(host, root.Sub("b"));
        await b.ReadyAsync();
        b.Cut();
        var mine = await b.Merges.MergeAsync("B's", [Person("messenger:u1"), Person("messenger:u2")]);
        // Meanwhile a newer build writes the row in a shape this one does not read.
        await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(), [new SharedWrite(MergesKey, JsonSerializer.SerializeToElement(new { groups = 2 }))]));
        b.Mend();
        // B's write loses, and the merges cannot be brought to the server's row: they let B's change go, say so, and
        // take no change until read again.
        await Until(() => b.Dropped == 1, "B's merges abandoned");
        Check(b.Lines.Has("^shared follow failed error=JsonException$"));
        await b.SettledAsync("B's write dropped");
        Check((await HostMergesAsync(host, raw: true)) is null && b.Lines.Count("^shared put ") == 1, "B wrote over a row it cannot read");
        var refused = false;
        try { await b.Merges.SetMutedAsync(mine, true, null); }
        catch (InvalidOperationException) { refused = true; }
        Check(refused, "an abandoned follower took a change");
        // A new merge reads the merges first, which fails on this row: refused with the agreed words for the window to
        // say, not the read's error.
        string? merging = null;
        try { await b.Merges.MergeAsync("New", [Person("messenger:u5"), Person("messenger:u6")]).WaitAsync(Limit); }
        catch (InvalidOperationException error) { merging = error.Message; }
        Check(merging == MergedConversations.Refused, $"a merge over an unreadable row was answered {merging ?? "with nothing"}");
        // Reading again fails as long as the row is unreadable; once the server holds one this build reads, the merges
        // are that one, and changes go again.
        var readable = new MergedConversation("merged:readable", "Readable", [Person("messenger:u3"), Person("messenger:u4")]);
        await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(), [new SharedWrite(MergesKey, JsonSerializer.SerializeToElement(new[] { readable }))]));
        await UntilAsync(async () =>
        {
            try { await b.Merges.EnsureLoadedAsync(); }
            catch (JsonException) { return false; }
            return b.Merges.Find(readable.Id) is not null;
        }, "B's merges read again");
        Check(b.Merges.Find(mine) is null);
        await b.Merges.SetMutedAsync(readable.Id, true, null);
        await b.SettledAsync("B's mute sent");
        Check((await HostMergesAsync(host)).Single().Muted);
        Console.WriteLine("PASS Merges the replica cannot bring to the host's row (a row this build cannot read) let their kept change go, say so, refuse changes, and take the host's row once it is readable");
    }

    // ---- A change made again over itself ----

    private static async Task RemadeAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var b = new Peer(host, root.Sub("b"));
        using var window = new ListWindow(b, [], TimeSpan.FromMilliseconds(20));
        await b.ReadyAsync();
        await window.OpenAsync();
        b.Cut();
        var mine = await b.Merges.MergeAsync("B's", [Person("messenger:m1"), Person("messenger:m2")]);
        // B's merge is on the server already (as if its write was taken and the answer lost), so B's write, conditional
        // on no row, loses to B's own merge.
        var held = await b.State.ReadAsync<MergedConversation[]>(Profile, "merges", "groups");
        await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(), [new SharedWrite(MergesKey, JsonSerializer.SerializeToElement(held))]));
        b.Mend();
        // B's merge waits for the server until its write, lost once, is made again over its own merge there.
        await b.Merges.Settled.WaitAsync(Limit);
        Check(b.Lines.Has("^shared reapply n=1$"), "B's write did not lose once");
        await b.SettledAsync("B settled");
        // Made again over a row that holds it, the merge is already done: nothing left out, nothing said, nothing
        // written again.
        Check(b.Dropped == 0 && b.Merges.GroupIds.SequenceEqual([mine]) && (await HostMergesAsync(host)).Select(group => group.Id).SequenceEqual([mine]));
        await Task.Delay(100);
        lock (window.Told) Check(window.Told.Count == 0, string.Join(" | ", window.Told));
        Check(b.Lines.Count("^shared put ") == 1, "B wrote its merge again");
        Console.WriteLine("PASS A merge made again over a host row that already holds it is already done: nothing is left out, said or written again");
    }

    // ---- An unmerge on its way, and the incoming unarchive ----

    private static async Task HostMayHoldAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        var one = Person("messenger:h1");
        var group = await a.Merges.MergeAsync("G", [one, Person("messenger:h2")]);
        await Until(() => b.Merges.Find(group) is not null, "A's merge on B");
        Check(!b.Merges.ServerMayHold(one.Id), "nothing on its way");
        // B unmerges while cut off: the server still holds the merge, so B takes the conversation's unarchive (the
        // server leaves it to the merge it holds).
        b.Cut();
        await b.Merges.UnmergeAsync(group);
        Check(b.Merges.ServerMayHold(one.Id) && !b.Merges.ServerMayHold("messenger:elsewhere"));
        Check(!IncomingUnarchiveSplit.ClientTakes(true, true, one) && (IncomingUnarchiveSplit.ClientTakes(true, true, one) || b.Merges.ServerMayHold(one.Id)));
        b.Mend();
        await b.SettledAsync("B's unmerge sent");
        await Until(() => !b.Merges.ServerMayHold(one.Id), "the unmerge confirmed");
        Check((await HostMergesAsync(host)).Length == 0);
        Console.WriteLine("PASS While an unmerge is on its way to the host, the client takes the conversation's incoming unarchive (the host still holds the merge), and gives it back once confirmed");
    }

    // ---- Rows held before sharing ----

    private static async Task LocalOnlyAsync()
    {
        using var root = new Folder();
        using var host = new TestServer { Highest = 4 };
        // A device whose merges were made before the server kept them, as a client from before protocol 5 leaves its
        // replica: the row, and nothing queued for it.
        async Task<string> OldDeviceAsync(string folder, string title, string first, string second)
        {
            string merged;
            using (var old = new Peer(host, folder))
            {
                await old.ReadyAsync();
                merged = await old.Merges.MergeAsync(title, [Person(first), Person(second)]);
                await UntilAsync(async () => await old.Replica.PendingCountAsync() == 1, "the write held");
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(folder, ReplicatedStateStore.FolderName, ReplicatedStateStore.LocalServer, ReplicatedStateStore.FileName), Pooling = false,
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM pending";
            command.ExecuteNonQuery();
            return merged;
        }
        var mine = await OldDeviceAsync(root.Sub("b"), "B's", "messenger:o1", "messenger:o2");
        var theirs = await OldDeviceAsync(root.Sub("c"), "C's", "messenger:o3", "messenger:o4");

        // The server is upgraded. B's sync is no snapshot, and still offers B's row (create only): the server had none,
        // so it keeps B's.
        host.Highest = ProtocolVersion.Current;
        using var b = new Peer(host, root.Sub("b"));
        await b.ReadyAsync();
        await UntilAsync(async () => (await HostMergesAsync(host)).Any(group => group.Id == mine), "B's merges offered");
        Check(b.Lines.Has("^shared local offered n=1$") && !b.Lines.Has("^shared sync reset=true") && b.Count(SharedRowTold.Replaced) == 0);

        // C's is offered too, but B's is there first: C takes B's, keeps a copy of its own, and says so.
        using var c = new Peer(host, root.Sub("c"));
        await c.ReadyAsync();
        await Until(() => c.Count(SharedRowTold.Replaced) == 1, "C told");
        Check(c.Lines.Has("^shared local replaced n=1$"));
        await c.SettledAsync("C settled");
        await UntilAsync(async () => { await c.Merges.ReloadAsync(); return c.Merges.GroupIds.SequenceEqual([mine]); }, "C on B's merges");
        Check((await HostMergesAsync(host)).Select(group => group.Id).SequenceEqual([mine]), "C's merges were written over B's");
        var copy = JsonSerializer.Deserialize<MergedConversation[]>((await c.Replica.ReadAsync(ISharedRows.ReplacedPrefix + MergesKey))!);
        Check(copy is [{ } kept] && kept.Id == theirs, "C's own merges were not kept");
        Console.WriteLine("PASS Merges a device held before the host kept them are offered create only at any sync: kept by the host when it has none, and when another device's is there first, replaced with a copy kept and said to be");
    }

    // ---- A server row taken while a load is still reading ----

    private static async Task LoadRaceAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"), adapter: true);
        await a.ReadyAsync();
        await b.ConnectedAsync(0);
        // B's labels and merges as the window holds them, over B's replica through the adapter, which pauses each load
        // after it has read.
        var adapter = b.Adapter;
        var labels = b.Labels;
        var merges = b.Merges;

        var labelsPaused = adapter.PauseNextFollow(LabelsKey);
        var mergesPaused = adapter.PauseNextFollow(MergesKey);
        try
        {
            // The labels: B reads the book (none yet); A adds a label, which B's replica takes before B's load has its
            // answer.
            var loading = labels.EnsureLoadedAsync();
            await labelsPaused.Reached.WaitAsync(TimeSpan.FromSeconds(4));
            var theirs = a.Labels.Create("Theirs", "blue");
            await UntilAsync(async () => (await b.Replica.ReadAsync(LabelsKey)) is { } book && JsonSerializer.Deserialize<LabelBook>(book)!.Labels.Any(label => label.Id == theirs.Id),
                "A's label in B's replica");
            labelsPaused.Release();
            await loading.WaitAsync(TimeSpan.FromSeconds(4));
            // B's load must not put the older book back over A's label, which B's next change would then write over on
            // the server.
            await Until(() => labels.Find(theirs.Id) is not null, "A's label in B's loaded labels");
            var mine = labels.Create("Mine", "red");
            await labels.LastSave;
            await b.SettledAsync("B's label sent");
            var held = await HostLabelsAsync(host);
            Check(held is not null && held.Labels.Any(label => label.Id == theirs.Id) && held.Labels.Any(label => label.Id == mine.Id), "A's label was lost");

            // The merges, the same way.
            var loadingMerges = merges.EnsureLoadedAsync();
            await mergesPaused.Reached.WaitAsync(TimeSpan.FromSeconds(4));
            var group = await a.Merges.MergeAsync("Theirs", [Person("messenger:lr1"), Person("messenger:lr2")]);
            await UntilAsync(async () => (await b.Replica.ReadAsync(MergesKey)) is { } row && JsonSerializer.Deserialize<MergedConversation[]>(row)!.Any(g => g.Id == group),
                "A's merge in B's replica");
            mergesPaused.Release();
            await loadingMerges.WaitAsync(TimeSpan.FromSeconds(4));
            await Until(() => merges.Find(group) is not null, "A's merge in B's loaded merges");
            var other = await merges.MergeAsync("Mine", [Person("messenger:lr3"), Person("messenger:lr4")]);
            await b.SettledAsync("B's merge sent");
            Check((await HostMergesAsync(host)).Select(g => g.Id).Order().SequenceEqual(new[] { group, other }.Order()), "A's merge was lost");
        }
        finally
        {
            // A pause still held when a wait above fails holds that store's load, and the replica's catch-up behind it,
            // past the peers' disposal.
            labelsPaused.Release();
            mergesPaused.Release();
        }
        Console.WriteLine("PASS A host row taken while the labels or merges are still loading is what they hold once loaded, so the next change keeps another device's label or merge");
    }

    // ---- A local write that fails ----

    private static async Task FailedWriteAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"), adapter: true);
        await UntilAsync(async () => (await a.Replica.PositionAsync()).Epoch is not null, "A's first sync");
        // A's labels as the window holds them, over A's replica through the adapter, which fails the write it is asked
        // to.
        var adapter = a.Adapter;
        // The adapter keeps every shared-rows interface the replica has, so the saved messages over it write
        // create-only, as over the replica.
        Check(a.Composed.Store is IConditionalSharedRows && a.Saved.IsShared, "the adapter hid the replica's conditional writes");
        var labels = a.Labels;
        await labels.EnsureLoadedAsync();
        _ = adapter.FailNextWrite(LabelsKey);
        labels.Create("Lost", "blue");
        Exception? failure = null;
        try { await labels.LastSave; }
        catch (Exception error) { failure = error; }
        // The change's save says it failed, and nothing of it reached the replica, so nothing of it waits to go.
        Check(failure is IOException && adapter.FailedWrites(LabelsKey) == 1, "the asked failure never reached the save");
        Check(await a.Replica.ReadAsync(LabelsKey) is null && await a.Replica.PendingCountAsync() == 0, "a failed write reached the replica");
        // Only the write asked for fails: the next one of the key lands and reaches the server.
        var kept = labels.Create("Kept", "red");
        await labels.LastSave;
        await a.SettledAsync("A's label sent");
        Check((await HostLabelsAsync(host))?.Labels.Any(label => label.Id == kept.Id) == true && adapter.FailedWrites(LabelsKey) == 1, "the write after the failed one never landed");
        Console.WriteLine("PASS The replica adapter fails the one local write of a row it is asked to, before anything of it reaches the replica, and the row's next write lands");
    }

    // A label made, then while its write is on its way a rename of it (which needs it) and a recolor of another label
    // (which does not); the create's write fails. The create and the rename are undone and said to be, the recolor
    // stands, and no write ever carries the failed label. The book's change notification fires when each change shows
    // and again when the failed ones are undone.
    private static async Task FailedCreateAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"), adapter: true);
        await a.ConnectedAsync(0);
        var adapter = a.Adapter;
        var labels = a.Labels;
        List<LabelChange> told = [];
        labels.ChangedElsewhere += (_, changes) => { lock (told) told.AddRange(changes); };
        var notified = 0;
        labels.Changed += (_, _) => Interlocked.Increment(ref notified);
        await labels.EnsureLoadedAsync();
        var other = labels.Create("Other", "green");
        await labels.Settled.WaitAsync(Limit);
        var before = adapter.Landed(LabelsKey).Count;

        var release = new TaskCompletionSource();
        var reached = adapter.FailNextWrite(LabelsKey, release.Task);
        var lost = labels.Create("Lost", "blue");
        var created = labels.LastSave;
        // The create's write is taken, and held, before the two changes after it are made.
        await reached.WaitAsync(Limit);
        Check(labels.Rename(lost.Id, "Renamed"), "the dependent rename was not made");
        var renamed = labels.LastSave;
        Check(labels.Recolor(other.Id, "purple"), "the independent recolor was not made");
        var recolored = labels.LastSave;
        // Each shows at once, with the create's write held.
        Check(labels.Find(lost.Id)?.Name == "Renamed" && labels.Find(other.Id)?.Color == "purple" && Volatile.Read(ref notified) == 4 && !created.IsCompleted);
        release.SetResult();
        Exception? failure = null, renameFailure = null;
        try { await created.WaitAsync(Limit); } catch (Exception error) { failure = error; }
        try { await renamed.WaitAsync(Limit); } catch (Exception error) { renameFailure = error; }
        await recolored.WaitAsync(Limit);
        await labels.Settled.WaitAsync(Limit);
        await a.SettledAsync("A's recolor sent");

        Check(failure is IOException && renameFailure is not null, "the failed changes' saves did not fail");
        Check(labels.Find(lost.Id) is null && labels.Find(other.Id)?.Color == "purple", "the book after the failed write");
        lock (told) Check(told.SequenceEqual([new LabelChange(LabelChangeKind.Create, lost.Id), new LabelChange(LabelChangeKind.Rename, lost.Id)]),
            "told " + string.Join(", ", told));
        Check(Volatile.Read(ref notified) == 5, $"{notified} notifications");
        var after = adapter.Landed(LabelsKey).Skip(before).ToList();
        Check(after.Count >= 1 && after.All(value => !System.Text.Encoding.UTF8.GetString(value).Contains(lost.Id, StringComparison.Ordinal)), "a write carried the failed label");
        var held = await HostLabelsAsync(host);
        Check(held is not null && held.Labels.Select(label => (label.Id, label.Color)).SequenceEqual([(other.Id, "purple")]), "the server's book");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS A label whose create's write fails is undone with a rename that needed it, both said to be, while a recolor made meanwhile stands, and no write carries the failed label ({clock.ElapsedMilliseconds} ms)");
    }

    // ---- Labels made before the first sync ----

    // Made while cut off from the start, so the server does not keep the row yet: onto an empty server the write is
    // taken and confirmed (no catch-up); onto a server that has another device's book it loses, and the label is made
    // again over that book. Deleted afterwards on the other device, it stays deleted.
    private static async Task PreSyncLabelsAsync()
    {
        foreach (var occupied in new[] { false, true })
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var root = new Folder();
            using var host = new TestServer();
            using var b = new Peer(host, root.Sub("b"));
            await b.ReadyAsync();
            Label? theirs = null;
            if (occupied)
            {
                theirs = b.Labels.Create("Theirs", "red");
                await b.Labels.Settled.WaitAsync(Limit);
            }
            using var a = new Peer(host, root.Sub("a"), startCut: true);
            await a.Labels.EnsureLoadedAsync();
            Check(!a.Replica.Shares(LabelsKey, Profile), "the row was shared before any connection");
            var mine = a.Labels.Create("Mine", "blue", applyTo: "messenger:p1");
            await a.Labels.Settled.WaitAsync(Limit);
            a.Mend();
            await a.ConnectedAsync(0);
            await UntilAsync(async () => (await HostLabelsAsync(host))?.Labels.Any(label => label.Id == mine.Id) == true, "A's label on the server");
            await a.Labels.Settled.WaitAsync(Limit);
            await a.SettledAsync("A's label sent");
            if (theirs is not null) await Until(() => a.Labels.Find(theirs.Id) is not null, "B's label on A");
            var expected = occupied ? new[] { theirs!.Id, mine.Id } : [mine.Id];
            var book = await HostLabelsAsync(host);
            Check(book is not null && book.Labels.Select(label => label.Id).SequenceEqual(expected) && a.Labels.Labels.Select(label => label.Id).SequenceEqual(expected),
                $"occupied={occupied}: the label made before the first sync was lost");
            Check(a.Labels.Has("messenger:p1", mine.Id) && a.DroppedLabels == 0 && a.Count(SharedRowTold.Replaced) == 0, $"occupied={occupied}: A's book");
            await Until(() => b.Labels.Find(mine.Id) is not null, "A's label on B");

            // B deletes it: A takes B's book and keeps nothing of its own to make again over it.
            Check(b.Labels.Delete(mine.Id) == 1);
            await b.Labels.Settled.WaitAsync(Limit);
            await b.SettledAsync("B's delete sent");
            await Until(() => a.Labels.Find(mine.Id) is null, "B's delete on A");
            await a.Labels.Settled.WaitAsync(Limit);
            await a.SettledAsync("A caught up");
            Check(a.Labels.Find(mine.Id) is null && (await HostLabelsAsync(host))!.Labels.All(label => label.Id != mine.Id), $"occupied={occupied}: the deleted label came back");
            Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
            Console.WriteLine($"PASS A label made before the first sync survives onto {(occupied ? "another device's book, made again over it" : "an empty server, by confirmation alone")}, and deleted on the other device stays deleted ({clock.ElapsedMilliseconds} ms)");
        }
    }

    // ---- Labels while the book is read again ----

    // The replica could not bring the book to the server's (a catch-up that fails), so it is read again before it takes
    // a change: until then each change is refused with the agreed words, in the window (LabelStore.FailureWords) and in
    // mlink (SetAndSaveAsync), and nothing is written. Once read, it works.
    private static async Task LabelsRefusedAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"), adapter: true);
        await a.ReadyAsync();
        await b.ConnectedAsync(0);
        var adapter = b.Adapter;
        var labels = b.Labels;
        await labels.EnsureLoadedAsync();
        var mine = labels.Create("Mine", "green");
        await labels.Settled.WaitAsync(Limit);
        await b.SettledAsync("B's label sent");
        await Until(() => a.Labels.Find(mine.Id) is not null, "B's label on A");

        adapter.FailNextCatchUp(LabelsKey);
        a.Labels.Create("Theirs", "blue");
        // A probe that changes nothing while the book is there, and is refused once it is being read again.
        bool Refusing()
        {
            try { labels.Set("messenger:probe", "no-such-label", false); return false; }
            catch (InvalidOperationException) { return true; }
        }
        await Until(Refusing, "B's book to be read again");
        await labels.Settled.WaitAsync(Limit);
        var landed = adapter.Landed(LabelsKey).Count;
        Exception? refused = null;
        try { labels.Create("New", "red"); } catch (InvalidOperationException error) { refused = error; }
        Check(refused?.Message == LabelStore.Refused && LabelStore.Refused == "Reconnect before changing labels.", "the create was not refused with the agreed words");
        Check(LabelStore.FailureWords(refused!, "Could not make this label. Try again.") == LabelStore.Refused
            && LabelStore.FailureWords(new IOException("disk"), "Could not make this label. Try again.") == "Could not make this label. Try again.", "the window's words");
        Check(RefusedWith(() => labels.Rename(mine.Id, "Other")) && RefusedWith(() => labels.Recolor(mine.Id, "red")) && RefusedWith(() => labels.Delete(mine.Id)), "a change was not refused");
        var answer = await labels.SetAndSaveAsync("messenger:1", mine.Id, true, "Could not change this conversation's labels. Try again.").WaitAsync(Limit);
        Check(answer == new ConsoleActionResult(ConsoleActionOutcome.Refused, LabelStore.Refused), $"mlink was told {answer}");
        // Housekeeping that follows another change does nothing, quietly.
        Check(!labels.Forget("messenger:1") && !labels.Merge("merged:x", ["messenger:1"]));
        Check(adapter.Landed(LabelsKey).Count == landed && adapter.FailedCatchUps(LabelsKey) == 1, "a refused change was written");

        await labels.EnsureLoadedAsync();
        Check(labels.Labels.Count == 2 && labels.Set("messenger:1", mine.Id, true), "the book read again takes changes");
        await labels.Settled.WaitAsync(Limit);
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS While the labels are read again every change is refused with \"{LabelStore.Refused}\", in the window and in mlink, and nothing is written; read again, they take changes ({clock.ElapsedMilliseconds} ms)");
    }

    private static bool RefusedWith(Action action)
    {
        try { action(); return false; }
        catch (InvalidOperationException error) { return error.Message == LabelStore.Refused; }
    }

    // A change that leaves the book as it is (a rename to its name, a recolor to its color, a label put on where it is)
    // returns false and writes nothing.
    private static async Task EqualLabelChangeAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"), adapter: true);
        await a.ConnectedAsync(0);
        var adapter = a.Adapter;
        var labels = a.Labels;
        await labels.EnsureLoadedAsync();
        var work = labels.Create("Work", "blue", applyTo: "messenger:1");
        await labels.Settled.WaitAsync(Limit);
        var landed = adapter.Landed(LabelsKey).Count;
        var version = labels.Version;
        Check(!labels.Rename(work.Id, "Work") && !labels.Rename(work.Id, " Work ") && !labels.Recolor(work.Id, "blue") && !labels.Set("messenger:1", work.Id, true)
            && !labels.Set("messenger:2", work.Id, false) && labels.Delete("no-such-label") == 0, "an equal change said it changed something");
        // Settled at once: no write was even scheduled.
        Check(labels.Settled.IsCompleted && labels.Version == version && adapter.Landed(LabelsKey).Count == landed, "an equal change was written");
        Console.WriteLine("PASS A label change that leaves the book as it was returns false, moves nothing and writes nothing");
    }

    // ---- A write that can never go ----

    // A label book too large for the server: the change that made it so is let go and said to be, the book is the
    // server's again, and nothing of it is kept to be made again, so another device's book arriving afterwards brings
    // no second try.
    private static async Task OversizedAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer();
        var counting = new Counting(host.Store);
        host.Serving = counting;
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        var kept = a.Labels.Create("Kept", "blue");
        await a.Labels.LastSave;
        await a.SettledAsync("A's label sent");
        var puts = Volatile.Read(ref counting.LabelPuts);
        // A conversation id long enough that the book no longer fits what the server keeps of a row.
        var huge = "messenger:" + new string('x', SharedLimits.ValueBytes);
        Check(a.Labels.Set(huge, kept.Id, true), "the oversized change was not made");
        // Its save says it can never go.
        Exception? never = null;
        try { await a.Labels.LastSave.WaitAsync(Limit); } catch (InvalidDataException error) { never = error; }
        Check(never is not null, "the oversized change's save did not fail");
        await Until(() => Volatile.Read(ref a.DroppedLabels) == 1 && !a.Labels.Has(huge, kept.Id), "the oversized change let go and said to be");
        Check(await a.Replica.ReadAsync(LabelsKey) is { Length: < SharedLimits.ValueBytes } && await a.Replica.PendingCountAsync() == 0, "the oversized book stayed in the replica");
        Check(a.Labels.Find(kept.Id) is not null && (await HostLabelsAsync(host))?.Labels.Single().Id == kept.Id);
        // Another device's change arrives: A's book takes it, with nothing of A's to make again over it, and nothing
        // more of A's is written.
        var theirs = b.Labels.Create("Theirs", "red");
        await b.Labels.LastSave;
        await b.SettledAsync("B's label sent");
        await Until(() => a.Labels.Find(theirs.Id) is not null, "B's label on A");
        await a.SettledAsync("A caught up");
        // The one put since is B's.
        Check(Volatile.Read(ref counting.LabelPuts) == puts + 1 && Volatile.Read(ref a.DroppedLabels) == 1 && !a.Labels.Has(huge, kept.Id),
            $"A tried the oversized change again: {counting.LabelPuts - puts} puts, {a.DroppedLabels} dropped");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS A label change that leaves the book too large for the server is let go once and said to be, the replica keeps nothing of it, and another device's book arriving brings no second try ({clock.ElapsedMilliseconds} ms)");
    }

    // A change that makes the book too large, then at once one that shrinks it under the limit, made while the first
    // one's write is on its way: that write is refused, and the second change is written alone over the book without
    // the first. What the server ends with is the book without the first change, as A holds it.
    private static async Task OversizedThenShrunkAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"), adapter: true);
        await a.ConnectedAsync(0);
        var adapter = a.Adapter;
        var labels = a.Labels;
        List<LabelChange> told = [];
        labels.ChangedElsewhere += (_, changes) => { lock (told) told.AddRange(changes); };
        await labels.EnsureLoadedAsync();
        var kept = labels.Create("Kept", "blue");
        var big = "messenger:" + new string('b', 600_000);
        labels.Set(big, kept.Id, true);
        await labels.Settled.WaitAsync(Limit);
        var over = "messenger:" + new string('o', 500_000);
        var release = new TaskCompletionSource();
        var reached = adapter.HoldNextWrite(LabelsKey, release.Task);
        Check(labels.Set(over, kept.Id, true), "the oversized change was not made");
        await reached.WaitAsync(Limit);
        Check(labels.Set(big, kept.Id, false), "the shrinking change was not made");
        release.SetResult();
        await Until(() => { lock (told) return told.Count == 1; }, "the oversized change let go");
        await labels.Settled.WaitAsync(Limit);
        await a.SettledAsync("A settled");
        await UntilAsync(async () => (await HostLabelsAsync(host)) is { } book && book.Assignments.Count == 0, "the host's book without either assignment");
        lock (told) Check(told.Single() == new LabelChange(LabelChangeKind.Set, kept.Id, over), "told of another change");
        Check(!labels.Has(over, kept.Id) && !labels.Has(big, kept.Id) && labels.AssignmentCount == 0, "A's book is not the host's");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS A change let go as too large, followed at once by one that shrinks the book, leaves the server and the device on the book without the first ({clock.ElapsedMilliseconds} ms)");
    }

    // The same change on a server of version 4, which does not keep the labels: nothing would be sent anyway, so it
    // stays on this PC as before.
    private static async Task OversizedUnsharedAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer { Highest = 4 };
        using var a = new Peer(host, root.Sub("a"));
        await a.ReadyAsync();
        var kept = a.Labels.Create("Kept", "blue");
        var huge = "messenger:" + new string('y', SharedLimits.ValueBytes);
        Check(a.Labels.Set(huge, kept.Id, true), "the oversized change was not made");
        await a.Labels.LastSave;
        Check(a.Labels.Has(huge, kept.Id) && Volatile.Read(ref a.DroppedLabels) == 0, "a change on a server that keeps no labels was let go");
        Check(await a.Replica.ReadAsync(LabelsKey) is { Length: > SharedLimits.ValueBytes }, "the change did not stay on this PC");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS On a server that does not keep the labels, a change that makes the book too large for a server stays on this PC, not let go ({clock.ElapsedMilliseconds} ms)");
    }

    // The server's state, counting the puts that carry the labels row.
    private sealed class Counting(SharedStateStore store) : ISharedState
    {
        public int LabelPuts;

        public Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) =>
            store.SyncAsync(request, protocol, cancellationToken);
        public Task<StateGetResult> GetAsync(StateGetParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) =>
            store.GetAsync(request, protocol, cancellationToken);
        public Task<StatePutResult> PutAsync(StatePutParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default)
        {
            if (request.Writes.Any(write => write.Key == LabelsKey)) Interlocked.Increment(ref LabelPuts);
            return store.PutAsync(request, protocol, cancellationToken);
        }
    }

    // The server's state refusing every write of the merges row while On, as a server refuses a key it will not keep;
    // everything else is the server's.
    private sealed class Refusing(SharedStateStore store) : ISharedState
    {
        public volatile bool On = true;
        public int Refusals;

        public Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) =>
            store.SyncAsync(request, protocol, cancellationToken);
        public Task<StateGetResult> GetAsync(StateGetParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) =>
            store.GetAsync(request, protocol, cancellationToken);
        public Task<StatePutResult> PutAsync(StatePutParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default)
        {
            if (!On || request.Writes.All(write => write.Key != MergesKey)) return store.PutAsync(request, protocol, cancellationToken);
            Interlocked.Increment(ref Refusals);
            return Task.FromResult(new StatePutResult(0, [.. request.Writes.Select(write => new SharedWriteResult(write.Key, SharedWriteStatus.Refused, 0))]));
        }
    }

    // A merge the server refuses: let go once and said to be, with no write loop, and nothing of it kept, so the next
    // merge after the server takes writes again goes alone.
    private static async Task RefusedAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer();
        var refusing = new Refusing(host.Store);
        host.Serving = refusing;
        using var a = new Peer(host, root.Sub("a"));
        await a.ReadyAsync();
        var refused = await a.Merges.MergeAsync("Refused", [Person("messenger:rf1"), Person("messenger:rf2")]);
        await Until(() => a.Dropped == 1 && a.Merges.Find(refused) is null, "the refused merge let go and said to be");
        await a.SettledAsync("A's refused write settled");
        Check(refusing.Refusals == 1 && (await HostMergesAsync(host)).Length == 0, $"{refusing.Refusals} refusals");
        Check(a.DroppedMerges.Single().Unmade.ContainsKey(refused), "the drop did not name the merge");
        // The server takes writes again: the next merge goes alone, and the refused one does not come back.
        refusing.On = false;
        var next = await a.Merges.MergeAsync("Next", [Person("messenger:rf3"), Person("messenger:rf4")]);
        await a.SettledAsync("A's next merge sent");
        Check((await HostMergesAsync(host)).Select(group => group.Id).SequenceEqual([next]) && a.Merges.GroupIds.SequenceEqual([next]), "the refused merge came back");
        Check(refusing.Refusals == 1 && a.Dropped == 1, "A wrote the refused merge again");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS A merge the server refuses is let go once and said to be, with no write loop, and the next merge goes alone once the server takes writes ({clock.ElapsedMilliseconds} ms)");
    }

    // The server's state holding the first write of the label book until let go, then refusing it; everything else is
    // the server's.
    private sealed class HeldThenRefused(SharedStateStore store) : ISharedState
    {
        public readonly TaskCompletionSource Arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int seen;

        public Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) =>
            store.SyncAsync(request, protocol, cancellationToken);
        public Task<StateGetResult> GetAsync(StateGetParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) =>
            store.GetAsync(request, protocol, cancellationToken);
        public async Task<StatePutResult> PutAsync(StatePutParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default)
        {
            if (request.Writes.All(write => write.Key != LabelsKey) || Interlocked.Exchange(ref seen, 1) == 1) return await store.PutAsync(request, protocol, cancellationToken);
            Arrived.TrySetResult();
            await Answer.Task.WaitAsync(Limit, cancellationToken);
            return new StatePutResult(0, [.. request.Writes.Select(write => new SharedWriteResult(write.Key, SharedWriteStatus.Refused, 0))]);
        }
    }

    // A label the server refuses while a rename of it waits in the replica behind that write: both are let go and said
    // to be, and the rename's write, which still holds the label, never takes it to the server.
    private static async Task RefusedBeforeALaterWriteAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer();
        var serving = new HeldThenRefused(host.Store);
        host.Serving = serving;
        using var a = new Peer(host, root.Sub("a"));
        await a.ReadyAsync();
        var trip = a.Labels.Create("Trip", "blue");
        await serving.Arrived.Task.WaitAsync(Limit);
        Check(a.Labels.Rename(trip.Id, "Travel"));
        // The rename's write is in the replica, waiting behind the one the server holds.
        await a.Labels.LastSave.WaitAsync(Limit);
        serving.Answer.SetResult();
        await Until(() => a.Labels.Find(trip.Id) is null && a.DroppedLabelChanges.Any(change => change.Kind == LabelChangeKind.Create), "the refused label let go and said to be");
        await a.Labels.Settled.WaitAsync(Limit);
        await a.SettledAsync("A's writes settled");
        Check((await HostLabelsAsync(host))?.Labels.Any(label => label.Id == trip.Id) != true, "the refused label reached the server in the write behind it");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS A label the server refuses is let go with the rename behind it, and the rename's waiting write does not take it to the server ({clock.ElapsedMilliseconds} ms)");
    }

    // ---- A merge shows before its save ----

    // The merges as the window holds them over A's replica, through the adapter: a merge shows, and the change
    // notification fires, while its write is held; a pin through ConversationPreferences (the menu's and mlink's way)
    // shows at once and is done only once its write lands; a merge whose write fails is undone, said to be, and
    // notified again, and no write carries it.
    private static async Task MergeShownAtOnceAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"), adapter: true);
        await a.ConnectedAsync(0);
        var adapter = a.Adapter;
        var state = a.State;
        var merges = a.Merges;
        List<MergesDropped> told = [];
        merges.ChangedElsewhere += (_, dropped) => { lock (told) told.Add(dropped); };
        var notified = 0;
        merges.Changed += (_, _) => Interlocked.Increment(ref notified);
        await merges.EnsureLoadedAsync().WaitAsync(Limit);
        // Every write held here is let go however the check ends, so none stays parked past the peer's disposal.
        var release = new TaskCompletionSource();
        var pinRelease = new TaskCompletionSource();
        var fail = new TaskCompletionSource();
        try
        {
            // A merge whose write is held: shown and notified before its save lands, and not notified again when it
            // does.
            var reached = adapter.HoldNextWrite(MergesKey, release.Task);
            var merging = merges.MergeAsync("Held", [Person("messenger:g1"), Person("messenger:g2")]);
            await reached.WaitAsync(Limit);
            Check(Volatile.Read(ref notified) == 1 && merges.GroupIds.Count == 1 && !merging.IsCompleted, $"the merge did not show before its save ({notified} notifications)");
            release.TrySetResult();
            var kept = await merging.WaitAsync(Limit);
            await merges.Settled.WaitAsync(Limit);
            Check(Volatile.Read(ref notified) == 1 && merges.Find(kept) is not null, $"{notified} notifications after the save landed");

            // A pin as the menu and mlink make it: shown at once, done only once its write has landed.
            using var list = new ChatListViewModel(new Counted([]), state, merges);
            var preferences = new ConversationPreferences(a.Preferences, a.Snoozes, merges, list, a.Tokens, _ => { });
            var pinReached = adapter.HoldNextWrite(MergesKey, pinRelease.Task);
            var pinning = preferences.SetAsync(merges.Summary(kept), ChatSetting.Pinned, true);
            await pinReached.WaitAsync(Limit);
            Check(merges.Find(kept)?.Pinned == true && Volatile.Read(ref notified) == 2 && !pinning.IsCompleted, "the pin was done before its save landed");
            pinRelease.TrySetResult();
            Check(await pinning.WaitAsync(Limit) == ConsoleActionResult.Done, "the pin was not done once saved");
            await merges.Settled.WaitAsync(Limit);

            // A merge whose write fails: shown and notified, then undone, said to be and notified again; the merge
            // before it stands.
            var failing = adapter.FailNextWrite(MergesKey, fail.Task);
            var losing = merges.MergeAsync("Lost", [Person("messenger:g3"), Person("messenger:g4")]);
            await failing.WaitAsync(Limit);
            var lost = merges.GroupIds.Single(id => id != kept);
            Check(Volatile.Read(ref notified) == 3 && !losing.IsCompleted, $"the failing merge did not show before its save ({notified} notifications)");
            fail.TrySetResult();
            Exception? failure = null;
            try { await losing.WaitAsync(Limit); } catch (Exception error) { failure = error; }
            Check(failure is IOException, "the failed merge's save did not fail");
            await Until(() => Volatile.Read(ref notified) == 4, "the undone merge notified");
            await merges.Settled.WaitAsync(Limit);
            Check(merges.Find(lost) is null && merges.Find(kept)?.Pinned == true, "the merges after the failed write");
            lock (told) Check(told.Sum(dropped => dropped.Changes) == 1 && told.Single().Unmade.ContainsKey(lost), "the failed merge was not said to be let go");
            Check(adapter.Landed(MergesKey).All(value => !System.Text.Encoding.UTF8.GetString(value).Contains(lost, StringComparison.Ordinal)), "a write carried the failed merge");
            await a.SettledAsync("A's merges sent");
            Check((await HostMergesAsync(host)).Select(group => (group.Id, group.Pinned)).SequenceEqual([(kept, true)]), "the server's merges");
        }
        finally
        {
            release.TrySetResult();
            pinRelease.TrySetResult();
            fail.TrySetResult();
        }
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS A merge and a pin show and notify before their saves land (the pin done only once saved), and a merge whose write fails is undone, said to be and notified again, with no write carrying it ({clock.ElapsedMilliseconds} ms)");
    }

    // ---- A call record put behind by a merge on its way ----

    // A merge of a read text conversation and an older unread call record shows the call read at once, but Voice is
    // told (CallRecordsSettled) only once the merge is saved: never while its write is on its way, and never for a
    // merge whose write fails and is undone.
    private static async Task CallSettledAfterSaveAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"), adapter: true);
        await a.ConnectedAsync(0);
        var adapter = a.Adapter;
        var merges = a.Merges;
        List<string> settled = [];
        merges.CallRecordsSettled += (_, calls) => { lock (settled) settled.AddRange(calls.Select(call => call.Id)); };
        int Told() { lock (settled) return settled.Count; }
        await merges.EnsureLoadedAsync().WaitAsync(Limit);
        var at = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        var text = Person("messenger:cs1") with { UnreadCount = 0, LastActivity = at.AddDays(14) };
        var call = Person("messenger:cs2") with { UnreadCount = 1, IsCallHistory = true, LastActivity = at };
        ChatSummary[] rows = [text, call];
        var fail = new TaskCompletionSource();
        var hold = new TaskCompletionSource();
        try
        {
            // The write fails: shown read while it is on its way, Voice told nothing, then and after the merge is
            // undone.
            var failing = adapter.FailNextWrite(MergesKey, fail.Task);
            var losing = merges.MergeAsync("Calls", rows);
            await failing.WaitAsync(Limit);
            Check(merges.Project(rows).Single(chat => chat.Id == call.Id).UnreadCount == 0 && Told() == 0, "Voice was told while the merge was on its way");
            fail.TrySetResult();
            try { await losing.WaitAsync(Limit); } catch (IOException) { }
            await merges.Settled.WaitAsync(Limit);
            Check(merges.GroupIds.Count == 0 && merges.Project(rows).Single(chat => chat.Id == call.Id).UnreadCount == 1 && Told() == 0, "Voice was told for a merge undone");

            // The write lands: Voice is told at the rebuild after it, once.
            var held = adapter.HoldNextWrite(MergesKey, hold.Task);
            var merging = merges.MergeAsync("Calls", rows);
            await held.WaitAsync(Limit);
            merges.Project(rows);
            Check(Told() == 0, "Voice was told before the merge was saved");
            hold.TrySetResult();
            await merging.WaitAsync(Limit);
            merges.Project(rows);
            merges.Project(rows);
            lock (settled) Check(settled.SequenceEqual([call.Id]), $"Voice was told of {settled.Count} calls once the merge was saved");
        }
        finally
        {
            fail.TrySetResult();
            hold.TrySetResult();
        }
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS A call record a merge puts behind newer read text is shown read at once, and Voice is told only once the merge is saved, never for one undone ({clock.ElapsedMilliseconds} ms)");
    }

    // ---- Merges made before the first sync ----

    // Made while cut off from the start, so the server does not keep the row yet: onto an empty server the write is
    // taken and confirmed; onto a server that has another device's merges it loses, and the merge is made again over
    // them. Unmerged afterwards on the other device, it stays unmerged.
    private static async Task PreSyncMergesAsync()
    {
        foreach (var occupied in new[] { false, true })
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var root = new Folder();
            using var host = new TestServer();
            using var b = new Peer(host, root.Sub("b"));
            await b.ReadyAsync();
            string? theirs = null;
            if (occupied)
            {
                theirs = await b.Merges.MergeAsync("Theirs", [Person("messenger:ps1"), Person("messenger:ps2")]).WaitAsync(Limit);
                await b.Merges.Settled.WaitAsync(Limit);
                await b.SettledAsync("B's merge sent");
            }
            using var a = new Peer(host, root.Sub("a"), startCut: true);
            await a.Merges.EnsureLoadedAsync().WaitAsync(Limit);
            Check(!a.Replica.Shares(MergesKey, Profile), "the row was shared before any connection");
            var mine = await a.Merges.MergeAsync("Mine", [Person("messenger:ps3"), Person("messenger:ps4")]).WaitAsync(Limit);
            await a.Merges.Settled.WaitAsync(Limit);
            a.Mend();
            await a.ConnectedAsync(0);
            await UntilAsync(async () => (await HostMergesAsync(host)).Any(group => group.Id == mine), "A's merge on the server");
            await a.Merges.Settled.WaitAsync(Limit);
            await a.SettledAsync("A's merge sent");
            if (theirs is not null) await Until(() => a.Merges.Find(theirs) is not null, "B's merge on A");
            var expected = occupied ? new[] { theirs!, mine } : [mine];
            Check((await HostMergesAsync(host)).Select(group => group.Id).SequenceEqual(expected) && a.Merges.GroupIds.SequenceEqual(expected),
                $"occupied={occupied}: the merge made before the first sync was lost");
            Check(a.Dropped == 0 && a.Count(SharedRowTold.Replaced) == 0, $"occupied={occupied}: A's merges");
            await Until(() => b.Merges.Find(mine) is not null, "A's merge on B");

            // B unmerges it: A takes B's merges and keeps nothing of its own to make again over them.
            await b.Merges.UnmergeAsync(mine).WaitAsync(Limit);
            await b.Merges.Settled.WaitAsync(Limit);
            await b.SettledAsync("B's unmerge sent");
            await Until(() => a.Merges.Find(mine) is null, "B's unmerge on A");
            await a.Merges.Settled.WaitAsync(Limit);
            await a.SettledAsync("A caught up");
            Check(a.Merges.Find(mine) is null && (await HostMergesAsync(host)).All(group => group.Id != mine), $"occupied={occupied}: the unmerged merge came back");
            Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
            Console.WriteLine($"PASS A merge made before the first sync survives onto {(occupied ? "another device's merges, made again over them" : "an empty server, by confirmation alone")}, and unmerged on the other device stays unmerged ({clock.ElapsedMilliseconds} ms)");
        }
    }

    // ---- A change that leaves the merges as they were ----

    // The same title, muting a muted merge, a change that changes nothing and unmerging a merge that is not there write
    // nothing and notify nothing; merging a conversation already merged keeps its refusal, and writes nothing either.
    private static async Task EqualMergeChangeAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"), adapter: true);
        await a.ConnectedAsync(0);
        var adapter = a.Adapter;
        var merges = a.Merges;
        await merges.EnsureLoadedAsync().WaitAsync(Limit);
        var first = Person("messenger:e1");
        var id = await merges.MergeAsync("Same", [first, Person("messenger:e2")]).WaitAsync(Limit);
        await merges.SetMutedAsync(id, true, null).WaitAsync(Limit);
        await merges.Settled.WaitAsync(Limit);
        var landed = adapter.Landed(MergesKey).Count;
        var notified = 0;
        merges.Changed += (_, _) => Interlocked.Increment(ref notified);
        var before = JsonSerializer.Serialize(merges.Find(id));
        await merges.SetAsync(id, group => group with { Title = "Same" }).WaitAsync(Limit);
        await merges.SetMutedAsync(id, true, null).WaitAsync(Limit);
        await merges.SetAsync(id, group => group).WaitAsync(Limit);
        await merges.UnmergeAsync("merged:none").WaitAsync(Limit);
        string? refusal = null;
        try { await merges.MergeAsync("Again", [first, Person("messenger:e3")]).WaitAsync(Limit); }
        catch (InvalidOperationException error) { refusal = error.Message; }
        Check(refusal == "A selected conversation is already merged.", $"merging a merged conversation was answered {refusal ?? "with nothing"}");
        // Settled at once: no write was even scheduled.
        Check(merges.Settled.IsCompleted && Volatile.Read(ref notified) == 0 && adapter.Landed(MergesKey).Count == landed
            && JsonSerializer.Serialize(merges.Find(id)) == before && merges.GroupIds.Count == 1, "an equal change was written or notified");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS A merge change that leaves the merges as they were (the same title, muting a muted merge, unmerging none) writes and notifies nothing, and merging a merged conversation keeps its refusal ({clock.ElapsedMilliseconds} ms)");
    }

    // ---- Merges while they are read again ----

    // The replica could not bring the merges to the server's (a catch-up that fails), so they are read again before
    // they take a change: until then each change that does not read them first is refused with the agreed words, as
    // they are, in the window's handlers (MergedConversations.FailureWords) and in the menu's and mlink's preferences
    // (ConversationPreferences), and nothing is written. A new merge reads them again first, and goes.
    private static async Task MergesRefusedAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"), adapter: true);
        await a.ReadyAsync();
        await b.ConnectedAsync(0);
        var adapter = b.Adapter;
        var state = b.State;
        var merges = b.Merges;
        await merges.EnsureLoadedAsync().WaitAsync(Limit);
        var mine = await merges.MergeAsync("Mine", [Person("messenger:rr1"), Person("messenger:rr2")]).WaitAsync(Limit);
        await merges.Settled.WaitAsync(Limit);
        await b.SettledAsync("B's merge sent");
        await Until(() => a.Merges.Find(mine) is not null, "B's merge on A");

        adapter.FailNextCatchUp(MergesKey);
        await a.Merges.MergeAsync("Theirs", [Person("messenger:rr3"), Person("messenger:rr4")]).WaitAsync(Limit);
        // A probe that changes nothing while the merges are there, and is refused once they are being read again.
        async Task<bool> RefusingAsync()
        {
            try { await merges.UnmergeAsync("merged:probe").WaitAsync(Limit); return false; }
            catch (InvalidOperationException) { return true; }
        }
        await UntilAsync(RefusingAsync, "B's merges to be read again");
        await merges.Settled.WaitAsync(Limit);
        var landed = adapter.Landed(MergesKey).Count;
        async Task<string?> RefusalAsync(Func<Task> change)
        {
            try { await change().WaitAsync(Limit); return null; }
            catch (InvalidOperationException error) { return error.Message; }
        }
        Check(MergedConversations.Refused == "Reconnect before changing merged conversations." && await RefusalAsync(() => merges.SetMutedAsync(mine, true, null)) == MergedConversations.Refused
            && await RefusalAsync(() => merges.UnmergeAsync(mine)) == MergedConversations.Refused
            && await RefusalAsync(() => merges.SetAsync(mine, group => group with { Title = "Other" })) == MergedConversations.Refused, "a change was not refused");
        // The window's handlers say the refusal as it is, and anything else in their own words.
        Check(MergedConversations.FailureWords(new InvalidOperationException(MergedConversations.Refused), "Could not merge these conversations.") == MergedConversations.Refused
            && MergedConversations.FailureWords(new IOException("disk"), "Could not merge these conversations.") == "Could not merge these conversations.", "the window's words");
        // The menu's and mlink's pin, mute and reminder say it too.
        using var list = new ChatListViewModel(new Counted([]), state, merges);
        var preferences = new ConversationPreferences(b.Preferences, b.Snoozes, merges, list, b.Tokens, _ => { });
        var summary = merges.Summary(mine);
        var refused = new ConsoleActionResult(ConsoleActionOutcome.Refused, MergedConversations.Refused);
        var pinned = await preferences.SetAsync(summary, ChatSetting.Pinned, true).WaitAsync(Limit);
        var muted = await preferences.MuteAsync(summary, true, null).WaitAsync(Limit);
        Check(pinned == refused && muted == refused, $"the menu and mlink were told {pinned} and {muted}");
        Check(adapter.Landed(MergesKey).Count == landed && adapter.FailedCatchUps(MergesKey) == 1 && merges.Find(mine)?.Pinned == false, "a refused change was written");

        // A new merge, an add or a removal reads the merges again first (EnsureLoadedAsync, as the window and mlink do
        // before they offer one), and goes.
        var made = await merges.MergeAsync("New", [Person("messenger:rr5"), Person("messenger:rr6")]).WaitAsync(Limit);
        Check(merges.GroupIds.Count == 3 && merges.Find(made) is not null, "the merges read again");
        Check(await preferences.SetAsync(merges.Summary(mine), ChatSetting.Pinned, true).WaitAsync(Limit) == ConsoleActionResult.Done, "the merges read again take changes");
        await merges.Settled.WaitAsync(Limit);
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS While the merges are read again each change that does not read them first (a mute, a title, an unmerge, the menu's and mlink's pin and mute) is refused with \"{MergedConversations.Refused}\", in the window's words and the menu's and mlink's, and nothing is written; a new merge reads them again first, and the rest go once read ({clock.ElapsedMilliseconds} ms)");
    }

    // ---- In process ----

    private static void InProcess()
    {
        // state.db shares nothing: the merges and labels over it keep no changes to make again and register no
        // follower, so they write as they always did.
        Check(!typeof(ISharedRows).IsAssignableFrom(typeof(SqlitePrivateStateStore)) && typeof(ISharedRows).IsAssignableFrom(typeof(ReplicatedStateStore)));
        var folder = Path.Combine(Path.GetTempPath(), "messages-merges-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var state = new PrivateState(new SqlitePrivateStateStore(Path.Combine(folder, "state.db"), new ProtocolTransportChecks.ClientProtector()), new Tokens(LocalKey));
            Check(state.Shared is null);
            var merges = new MergedConversations(state);
            var id = merges.MergeAsync("Plain", [Person("messenger:i1"), Person("messenger:i2")]).GetAwaiter().GetResult();
            var stored = state.ReadAsync<MergedConversation[]>(Profile, "merges", "groups").GetAwaiter().GetResult();
            Check(stored is [{ } group] && group.Id == id && JsonSerializer.Serialize(stored) == JsonSerializer.Serialize(new[] { merges.Find(id) }));
            // Nothing is ever on its way, so the incoming unarchive is decided as before.
            Check(!merges.ServerMayHold("messenger:i1") && !state.Shares(Profile, "merges", "groups"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
        // The client composition gives SharedListChanges the merges, the labels and, where the list draws them, the
        // read-here marks, only where it has one (over a replica).
        var client = Regex.Replace(AppSource.Client(RepositoryRoot()), "//[^\\r\\n]*", "");
        Check(client.Contains("shared?.Follows(merges.Value, labels.Value, readHere?.Value, reader);", StringComparison.Ordinal));
        // And says what was left out in its action notice.
        var window = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.App", "MainWindow.SharedChanges.cs"));
        Check(window.Contains("told: message => { if (!closed) ShowActionNotice(message); }", StringComparison.Ordinal));
        // Its Merge, Add, Remove and Unmerge say a refusal in its own words (MergedConversations.FailureWords), not
        // their generic ones.
        var handlers = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.App", "MainWindow.MergedConversations.cs"));
        Check(Regex.Matches(handlers, @"catch \(Exception failure\) \{ ShowChatListNotice\(MergedConversations\.FailureWords\(failure, ").Count == 4
            && !Regex.IsMatch(handlers, @"catch \(Exception\) \{ ShowChatListNotice"), "a merge handler says generic words for a refusal");
        Console.WriteLine("PASS In process the merges and labels write state.db as before, with nothing shared, kept or followed");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
