using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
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

// The shared state: the read-here marks (one row, compare-and-set, the later moment per conversation and then the cap)
// and the private reading choice (one setting for every device, one row a service), protocol version 7. Two clients on
// one server (SharedRig's test server, each device a client composed by the client composition), each of which can be
// cut off to make its changes from an older row. The choice's safety direction is the point of most of the checks: a
// device that does not know the shared value is private for every service. Nothing touches a provider, an account or
// the person's data.
internal static class ProtocolSharedReadChecks
{
    public static async Task RunAsync()
    {
        Categories();
        await MarksMergeAsync();
        await CapAsync();
        await BoldAsync();
        await OffChosenInOneSpaceIsLostInTheNextAsync();
        await ChoiceAsync();
        await ConcurrentChoiceAsync();
        await UnknownAsync();
        await OlderHostAsync();
        await LaunchAsync();
        await DowngradeAsync();
        await WritesAsync();
        await RaceAsync();
        await DialogAsync();
        await SettleAsync();
        await FakeRowsAsync();
        await UnreadableAsync();
        await UnreadableThenCaughtUpAsync();
        await BatchingAsync();
        await WriteNowAsync();
        await FailedWriteHeldAsync();
        await HeldForgetAsync();
        await UpgradeAcrossRestartAsync();
        await UpgradeOntoEmptyAsync();
        await UpgradeBeforeLoadAsync(failFirstFold: false);
        await UpgradeBeforeLoadAsync(failFirstFold: true);
        await LostAnswerReadBackAsync();
        await ReadBackStoppedAsync();
        await WaitingFoldRestartAsync();
        await QueuedBehindOfferRestartAsync();
        await ConflictStoppedBeforeTakenAsync();
        await ConfirmedDuringLoadAsync();
        await CopyGoesWithAnEarlierConfirmationAsync();
        await SeedOutlastsAnEarlierWriteAsync();
        await AbandonThenReloadAsync();
        await QuietAsync();
        await DelayedAckAsync();
        await ImmediatePrivateAsync();
        await PendingOffDoesNotHideNewerPrivateAsync();
        await PendingOffSurvivesAReconnectAndARestartAsync();
        await NewerPrivateFirstSeenAfterARestartAsync();
        await SharedBeforeAsync();
        await StaleLookAsync();
        await InProcessAsync();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolSharedReadChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static DateTimeOffset At(int minutes) => Start.AddMinutes(minutes);
    private static readonly string ReadHereKey = PrivateState.KeyOf(Profile, "preferences", "read-here");
    private static string ChoiceKey(ReadService service) => PrivateState.KeyOf(Profile, "preferences", "private-reading." + PrivateReading.Word(service));

    // ---- What is shared ----

    private static void Categories()
    {
        var added = SharedCategories.All.Where(category => category.Since == ProtocolVersion.SharedReading).ToList();
        Check(added.Count == 5 && ProtocolVersion.SharedReading == 7, "the categories of version 7");
        Check(added.Count(category => category is { Category: "preferences", Row: "read-here", Policy: SharedConflictPolicy.CompareAndSet }) == 1);
        // One row a service, last writer wins, named by the words the log and the saved preference use.
        Check(added.Count(category => category.Policy == SharedConflictPolicy.LastWriterWins) == 4 && PrivateReading.All.Count == 4);
        foreach (var service in PrivateReading.All)
        {
            Check(added.Any(category => category.Row == "private-reading." + PrivateReading.Word(service)), PrivateReading.Word(service) + " has no row");
            Check(SharedCategories.PrivateReadingKey(Profile, PrivateReading.Word(service)) == ChoiceKey(service), "the key is not the one PrivateState files");
        }
        Check(SharedCategories.PrivateReadingWords.Order().SequenceEqual(PrivateReading.All.Select(PrivateReading.Word).Order()), "the words differ from PrivateReading's");
        // Filed exactly as ReadHereMarks files it, and shared with a peer of version 7 or later only.
        Check(SharedCategories.ReadHere.KeyOf(Profile) == ReadHereKey);
        Check(SharedCategories.Match(ReadHereKey, Profile, protocol: 6) is null && SharedCategories.Match(ReadHereKey, Profile, protocol: 7) is { Policy: SharedConflictPolicy.CompareAndSet });
        foreach (var service in PrivateReading.All)
            Check(SharedCategories.Match(ChoiceKey(service), Profile, protocol: 6) is null && SharedCategories.SinceOf(ChoiceKey(service), Profile) == 7);
        // The older rows of the same category keep their own policy: the pinned order and the quick replies are still
        // last writer wins, and a key beside the rows is no row.
        Check(SharedCategories.Match(PrivateState.KeyOf(Profile, "preferences", "pinned-order"), Profile) is { Policy: SharedConflictPolicy.LastWriterWins });
        Check(SharedCategories.Match(PrivateState.KeyOf(Profile, "preferences", "private-reading.other"), Profile) is null
            && SharedCategories.Match(PrivateState.KeyOf(Profile, "preferences", "read-here-2"), Profile) is null
            && SharedCategories.Match(ReadHereKey, NotificationIdentity.ProfileOf("local:unpaired")) is null);
        Console.WriteLine("PASS Version 7 shares the read-here marks (one compare-and-set row) and the private reading choice (one last-writer-wins row a service), filed as ReadHereMarks and PrivateState file them, and none of them below version 7");
    }

    // ---- A client that can be cut off, with the window's side of private reading ----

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

    // What the gate sends to: counts the read markers and typing starts that reached the service.
    private sealed class Service : IReadStateWriter, ITypingService
    {
        public int Reads, Typing;
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) { Interlocked.Increment(ref Reads); return Task.CompletedTask; }
        public bool CanReceive => false;
        public bool CanSend => true;
        public async IAsyncEnumerable<TypingUpdate> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) { Interlocked.Increment(ref Typing); return Task.CompletedTask; }
    }

    // A client of the server as the client composition composes one, with the window's side of private reading
    // (App.xaml.cs, ClientPortRegistrations.AddLocal): the choice private for every service until SharedPrivateReading
    // decides it, the gate over a service that counts, the composition's marks over the replica, and the list as the
    // window holds it, with the followers the composition wired attached.
    private sealed class Peer : IDisposable
    {
        public TestClient Device { get; }
        public Lines Lines => Device.Lines;
        public Ui Ui { get; } = new();
        public PrivateReading Reading { get; }
        public SharedPrivateReading Shared { get; }
        public ReadHereMarks Marks { get; }
        public Service Service { get; } = new();
        public PrivateReadingGate Gate { get; }
        public ChatListViewModel List { get; }
        public SharedListChanges Changes { get; }
        // What this device's own saved choice (app-preferences.json) holds, and what it was told to save.
        public volatile IReadOnlyList<ReadService> LocalChoice = [];
        public int LocalSaves;

        // What the replica told of the compare-and-set rows (held, replaced).
        public List<SharedRowTold> Told { get; } = [];

        // `adapter`: the stores read the replica through the shared-rows adapter.
        public Peer(TestServer host, string folder, IReadOnlyList<ChatSummary>? chats = null, IReadOnlyList<ReadService>? local = null, bool adapter = false,
            IStateProtector? protector = null)
        {
            LocalChoice = local ?? [];
            // As App.xaml.cs makes it for a client of a server: every service private, whatever this PC saved.
            Reading = new PrivateReading(PrivateReading.All, line => Device?.Lines.Add(line), services => { LocalChoice = [.. services]; Interlocked.Increment(ref LocalSaves); });
            // Its list draws the read-here marks, which it writes at most once in 10 ms.
            Device = new TestClient(host, folder, chats: new Chats(chats ?? []), reading: Reading, drawsReadHere: true, readHereDelay: TimeSpan.FromMilliseconds(10),
                adapter: adapter, protector: protector);
            Shared = new SharedPrivateReading(Device.Replica, Reading, Device.Tokens, () => LocalChoice, services => { LocalChoice = [.. services]; Interlocked.Increment(ref LocalSaves); }, Device.Lines.Add);
            Device.Replica.Told += (_, what) => { lock (Told) Told.Add(what); };
            Marks = Device.Marks;
            Gate = new PrivateReadingGate(Service, Service, Reading);
            List = new ChatListViewModel(new InboxState(Device.Reader, Device.State, readHere: Marks));
            Changes = Device.Followers;
            Changes.Quiet = TimeSpan.FromMilliseconds(20);
        }

        public async Task ReadyAsync(bool list = false)
        {
            await Device.SyncedAsync();
            await Until(() => Shared.SourceWord == "rows", "the choice read from the rows");
            if (list)
            {
                await Ui.InvokeAsync(() => List.RefreshCommand.ExecuteAsync(null));
                Changes.Attach(Ui, List.Inbox);
            }
            await Marks.EnsureLoadedAsync();
        }

        public void Cut() => Device.Cut();

        public void Mend() => Device.Mend();

        // Everything this device was asked to keep has been written (the marks are written a moment after they are
        // made) and sent on: the marks by their settled signal, the private reading choice by the replica having
        // nothing waiting.
        public async Task SettledAsync(string what)
        {
            await Within(Marks.Settled);
            await Until(async () => await Device.Replica.PendingCountAsync() == 0, what);
        }

        public bool AllPrivate => PrivateReading.All.All(Reading.IsOn);

        public void Dispose()
        {
            Changes.Detach(List.Inbox);
            Shared.Dispose();
            List.Dispose();
            Device.Dispose();
        }
    }

    // Read with state.get: the row can be larger than a sync page carries inline.
    private static async Task<Dictionary<string, DateTimeOffset>?> HostMarksAsync(TestServer host) =>
        (await host.Store.GetAsync(new StateGetParams([ReadHereKey]))).Rows.FirstOrDefault(row => row is { Deleted: false, Value: not null })?.Value is { } value
            ? JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(value.GetRawText()) : null;

    private static async Task<bool?> HostChoiceAsync(TestServer host, ReadService service) => Choice(await host.RowsAsync(), service);

    private static bool? Choice(IReadOnlyList<SharedRow> rows, ReadService service) =>
        rows.FirstOrDefault(row => row.Key == ChoiceKey(service))?.Value is { } value ? value.GetBoolean() : null;

    private static bool Holds(ReadHereMarks marks, params (string Chat, DateTimeOffset At)[] expected) =>
        marks.Count == expected.Length && expected.All(pair => marks.Through(pair.Chat) == pair.At);

    private static ChatSummary Read(string id) => Chat(id, "Messenger");

    // ---- The marks of two devices merge ----

    private static async Task MarksMergeAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        a.Marks.Mark("messenger:x", At(10));
        a.Marks.Mark("messenger:y", At(20));
        // A's marks reach B's with no reload, and B draws them from its own memory.
        await Until(() => Holds(b.Marks, ("messenger:x", At(10)), ("messenger:y", At(20))), "A's marks on B");
        await a.SettledAsync("A's marks sent");
        Check((await HostMarksAsync(host))!.Count == 2);

        // B is cut off; A moves two marks on and drops one the service caught up with, and B, from the row before,
        // makes its own: an older moment for a conversation A read later, a conversation of its own, and a newer read
        // of the conversation A dropped.
        b.Cut();
        a.Marks.Mark("messenger:x", At(30));
        a.Marks.Mark("messenger:z", At(5));
        a.Marks.Settle([Read("messenger:y")]);
        await a.SettledAsync("A's changes sent");
        b.Marks.Mark("messenger:x", At(25));
        b.Marks.Mark("messenger:w", At(7));
        b.Marks.Mark("messenger:y", At(50));
        Check(b.Marks.Unconfirmed == 3, $"B keeps {b.Marks.Unconfirmed} changes");
        b.Mend();
        // Merged by the later moment per conversation: A's 30 beats B's 25 although B's write came later, and B's 50
        // stays over the 20 A dropped.
        var expected = new[] { ("messenger:x", At(30)), ("messenger:z", At(5)), ("messenger:w", At(7)), ("messenger:y", At(50)) };
        await Until(() => Holds(a.Marks, expected) && Holds(b.Marks, expected), "both devices holding the merged marks");
        await b.SettledAsync("B's write sent");
        await a.SettledAsync("A caught up");
        var held = await HostMarksAsync(host);
        Check(held is not null && held.Count == 4 && expected.All(pair => held[pair.Item1] == pair.Item2), "the host's row is not the merge");
        // Two orders are right, and which one happens is timing: B's write meets A's newer row at the server (a
        // conflict, then B makes its merge again over it), or B's reconnect reads A's row first and B's write goes out
        // already merged. The outcome above is the check; here only that a conflict is always followed by the merge.
        Check(!b.Lines.Has("^shared put n=1 conflicts=1 ms=\\d+") || b.Lines.Has("^shared reapply n=1$"), string.Join(" | ", b.Lines.All.Where(line => line.StartsWith("shared", StringComparison.Ordinal))));
        await Until(() => b.Marks.Unconfirmed == 0 && a.Marks.Unconfirmed == 0, "both devices' changes taken");

        // The other way round: the later read is B's, made while A was cut off.
        a.Cut();
        b.Marks.Mark("messenger:x", At(60));
        await b.SettledAsync("B's mark sent");
        a.Marks.Mark("messenger:x", At(55));
        a.Mend();
        await Until(() => a.Marks.Through("messenger:x") == At(60) && b.Marks.Through("messenger:x") == At(60), "B's later mark on both devices");
        await a.SettledAsync("A caught up again");
        Check((await HostMarksAsync(host))!["messenger:x"] == At(60));
        // Counts and fixed words only: no conversation id, no moment.
        foreach (var line in a.Lines.All.Concat(b.Lines.All)) Check(!line.Contains("messenger:", StringComparison.Ordinal) && !Regex.IsMatch(line, "[0-9A-F]{40}"), line);
        Console.WriteLine("PASS Two devices' read-here marks merge by the later moment per conversation, whichever write the host took last: A's later read beats B's older one, B's newer read stays over a mark A dropped, and both devices and the host end with the same four marks");
    }

    // ---- The cap ----

    private static async Task CapAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        // A server row of exactly the cap, larger than a value travels in an event or a page (it comes by its size and
        // is read with state.get).
        var seeded = Enumerable.Range(1, ReadHereMarks.Kept).ToDictionary(index => "messenger:old-" + index, index => At(index));
        var json = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(seeded));
        Check(JsonSerializer.SerializeToUtf8Bytes(seeded).Length > SharedLimits.InlineBytes, "the seeded row is not larger than a value is carried inline");
        await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(), [new SharedWrite(ReadHereKey, json)]));
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        Check(a.Marks.Count == ReadHereMarks.Kept && b.Marks.Count == ReadHereMarks.Kept, $"{a.Marks.Count} and {b.Marks.Count} marks loaded");
        b.Cut();
        a.Marks.Mark("messenger:new-a", At(5000));
        await a.SettledAsync("A's mark sent");
        b.Marks.Mark("messenger:new-b", At(6000));
        b.Mend();
        // The merge has 2,002 marks and keeps the 2,000 read most recently: the two oldest are gone, from both devices
        // and from the server.
        await Until(() => a.Marks.Count == ReadHereMarks.Kept && b.Marks.Count == ReadHereMarks.Kept && a.Marks.Through("messenger:new-b") == At(6000)
            && b.Marks.Through("messenger:new-a") == At(5000), "both devices at the cap with both marks");
        await b.SettledAsync("B's write sent");
        await a.SettledAsync("A caught up");
        var held = (await HostMarksAsync(host))!;
        Check(held.Count == ReadHereMarks.Kept && held.ContainsKey("messenger:new-a") && held.ContainsKey("messenger:new-b")
            && !held.ContainsKey("messenger:old-1") && !held.ContainsKey("messenger:old-2") && held.ContainsKey("messenger:old-3"), $"the host holds {held.Count}");
        Check(a.Marks.Through("messenger:old-1") is null && b.Marks.Through("messenger:old-2") is null && a.Marks.Through("messenger:old-3") == At(3));
        Console.WriteLine("PASS The merged read-here marks keep the 2,000 read most recently: two devices' marks over a full row (larger than a value travels inline) leave the same 2,000 on both and on the host, the two oldest gone");
    }

    // ---- A private read on A clears the row's bold on B ----

    private static async Task BoldAsync()
    {
        var at = At(100);
        var chats = new[] { Read("messenger:x") with { UnreadCount = 1, LastActivity = at }, Read("messenger:y") with { UnreadCount = 2, LastActivity = at } };
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"), chats);
        using var b = new Peer(host, root.Sub("b"), chats);
        await a.ReadyAsync(list: true);
        await b.ReadyAsync(list: true);
        async Task<int> Unread(Peer peer, string id) => await peer.Ui.ReadAsync(() => peer.List.Chats.Single(item => item.Chat.Id == id).Chat.UnreadCount);
        Check(await Unread(b, "messenger:x") == 1 && await Unread(b, "messenger:y") == 2 && a.AllPrivate && b.AllPrivate);

        // A reads x privately: the gate keeps the marker from the service, and the list marks the conversation read
        // here.
        await a.Gate.MarkReadAsync("messenger:x", "m1");
        await a.Ui.InvokeAsync(() => { a.List.Inbox.ApplyAcknowledgedRead("messenger:x", at); return Task.CompletedTask; });
        Check(a.Service.Reads == 0 && a.Reading.WithheldReads == 1 && await Unread(a, "messenger:x") == 0);
        // B's row is not bold any more, with no reload and without B asking its service anything; y, which nobody read,
        // still is.
        await Until(async () => await Unread(b, "messenger:x") == 0, "A's private read on B's list");
        Check(await Unread(b, "messenger:y") == 2 && b.Marks.Through("messenger:x") == at && b.Service.Reads == 0);
        // The service still says unread, which is what the other person and the phone see; only the marks differ.
        Check((await b.Ui.ReadAsync(() => b.List.Inbox.AllLoadedChats.Single(chat => chat.Id == "messenger:x"))).UnreadCount == 1);
        Check(b.Lines.Has("^shared list applied rows=\\d+ chats=\\d+ ms=\\d+$"), string.Join(" | ", b.Lines.All.Where(line => line.StartsWith("shared", StringComparison.Ordinal))));
        Check(await Unread(b, "messenger:y") == 2 && !(await b.Ui.ReadAsync(() => b.List.Inbox.UnreadChats.All(chat => chat.Id != "messenger:y"))));
        Console.WriteLine("PASS A private read on A clears the row's bold on B with no reload: A's gate sends nothing to its service, B's list shows the conversation read while its service still says unread, and the conversation nobody read stays unread");
    }

    // ---- One setting for every device ----

    // From condition read to queue: the person turns a service off against the row shown (private, rev 1 of space A);
    // the server's space is made anew and also holds private at rev 1; the replica takes that snapshot before the write
    // is queued. The write must be queued with the epoch its rev was read in, so the server answers it
    // as lost, not with the replica's epoch by then, which would let it match the new space's rev 1.
    private static async Task OffChosenInOneSpaceIsLostInTheNextAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        var key = ChoiceKey(ReadService.Messenger);
        await host.Store.PutAsync(new StatePutParams("op-a", [new SharedWrite(key, JsonSerializer.Deserialize<JsonElement>("true"))]));
        using var a = new Peer(host, root.Sub("a"));
        await a.ReadyAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var real = a.Shared.Writer;
        a.Shared.Writer = async (writeKey, bytes, rev, epoch) => { entered.TrySetResult(); await release.Task; await real(writeKey, bytes, rev, epoch); };
        a.Reading.Set(ReadService.Messenger, false);
        await Within(entered.Task);
        // The write is suspended between the choice and the queue. The server's file is made anew (rev 1 again,
        // private) and the replica takes its snapshot.
        host.Down = true;
        host.Sever();
        await Until(() => !a.Device.Client.IsConnected, "the connection to end");
        var fresh = host.Replace();
        await fresh.PutAsync(new StatePutParams("op-b", [new SharedWrite(key, JsonSerializer.Deserialize<JsonElement>("true"))]));
        host.Down = false;
        await Until(() => a.Lines.Count("^shared sync reset=true") == 2, "the snapshot of the new space");
        release.SetResult();
        await Until(async () => await a.Device.Replica.PendingCountAsync() == 0, "the write being answered");
        Check(await HostChoiceAsync(host, ReadService.Messenger) == true, "a choice made against the old space turned reading off in the new one");
        await Until(() => a.Reading.IsOn(ReadService.Messenger), "the device showing the host's private row");
        Console.WriteLine("PASS A \"not private\" choice made against a row of one space is queued with that space's epoch, so a snapshot of a new space between the choice and the queue cannot make it match the new space's row of the same number");
    }

    private static async Task ChoiceAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        // Each device's own saved choice differs from the other's, and from what the server will hold: neither is read
        // while the server keeps the rows.
        using var a = new Peer(host, root.Sub("a"), local: [ReadService.Instagram]);
        using var b = new Peer(host, root.Sub("b"), local: []);
        await a.ReadyAsync();
        await b.ReadyAsync();
        // No device has chosen: every service private on both, as a device that does not know would be.
        Check(a.AllPrivate && b.AllPrivate && a.Shared.SourceWord == "rows" && a.LocalChoice.Count == 4 && b.LocalChoice.Count == 4, "the shared answer is not kept in the saved choice");

        // Messenger off at A: off at B, the others untouched, and B's gate now sends the read.
        a.Reading.Set(ReadService.Messenger, false);
        await Until(() => !b.Reading.IsOn(ReadService.Messenger), "A's change on B");
        Check(a.Reading.IsOn(ReadService.Instagram) && b.Reading.IsOn(ReadService.Instagram) && b.Reading.IsOn(ReadService.GoogleMessages) && b.Reading.IsOn(ReadService.GoogleVoice));
        await a.SettledAsync("A's choice sent");
        Check(await HostChoiceAsync(host, ReadService.Messenger) == false && await HostChoiceAsync(host, ReadService.Instagram) is null);
        await b.Gate.MarkReadAsync("messenger:x", "m1");
        await a.Gate.MarkReadAsync("messenger:x", "m1");
        Check(b.Service.Reads == 1 && a.Service.Reads == 1);

        // Messenger back on at A: B withholds the next read marker and the typing start at once.
        a.Reading.Set(ReadService.Messenger, true);
        await Until(() => b.Reading.IsOn(ReadService.Messenger), "A's private reading on B");
        await b.Gate.MarkReadAsync("messenger:x", "m2");
        await b.Gate.SetTypingAsync("messenger:x", true);
        Check(b.Service.Reads == 1 && b.Service.Typing == 0 && b.Reading.WithheldReads == 1 && b.Reading.WithheldTypingCount == 1, "B told the service");
        await a.SettledAsync("A's choice sent again");
        Check(await HostChoiceAsync(host, ReadService.Messenger) == true);

        // Turned on at B comes back: another device's change reaches A as B's reached B, and this device's saved choice
        // was never written.
        b.Reading.Set(ReadService.Instagram, false);
        await Until(() => !a.Reading.IsOn(ReadService.Instagram), "B's change on A");
        // Every shared answer is kept in each device's own saved choice as well (what a rollback or the in-process app
        // would read), and nothing else is saved there.
        await Until(() => b.LocalChoice.Order().SequenceEqual(PrivateReading.All.Where(b.Reading.IsOn).Order()) && a.LocalChoice.Order().SequenceEqual(PrivateReading.All.Where(a.Reading.IsOn).Order()), "the saved choices following the shared one");
        Check(!a.LocalChoice.Contains(ReadService.Instagram) && !b.LocalChoice.Contains(ReadService.Instagram) && a.LocalChoice.Contains(ReadService.Messenger), "the saved choice is stale");
        // What was logged: the source once, the person's own change as a plain change, another device's as a change
        // from the rows.
        Check(a.Lines.Has("^private-reading source=rows on=4$") && a.Lines.Has("^private-reading service=messenger off$") && b.Lines.Has("^private-reading service=messenger off source=rows$"), string.Join(" | ", b.Lines.All.Where(line => line.StartsWith("private-reading", StringComparison.Ordinal))));
        foreach (var line in a.Lines.All.Concat(b.Lines.All).Where(line => line.StartsWith("private-reading", StringComparison.Ordinal)))
            Check(!line.Contains("messenger:", StringComparison.Ordinal) && !Regex.IsMatch(line, "[0-9A-F]{40}"), line);
        Console.WriteLine("PASS Private reading is one setting for every device: Messenger turned off at A is off at B (B's gate sends the read), turned on at A it is on at B (B's gate withholds the read marker and the typing start), untouched services stay private, and no saved choice is written");
    }

    // ---- Toggles made at the same time, and a device that is offline ----

    private static async Task ConcurrentChoiceAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        a.Reading.Set(ReadService.Messenger, false);
        await Until(() => !b.Reading.IsOn(ReadService.Messenger), "A's change on B");

        // B is cut off: it keeps its last known value, and its own change waits. A turns Messenger back on and
        // Instagram off meanwhile.
        b.Cut();
        a.Reading.Set(ReadService.Messenger, true);
        a.Reading.Set(ReadService.Instagram, false);
        await a.SettledAsync("A's changes sent");
        // Fixed: B is cut off and nothing signals that a change did not reach it.
        await Task.Delay(50);
        Check(!b.Reading.IsOn(ReadService.Messenger) && b.Reading.IsOn(ReadService.Instagram), "B did not keep its last known value while offline");
        b.Reading.Set(ReadService.GoogleVoice, false);
        Check(!b.Reading.IsOn(ReadService.GoogleVoice) && b.Shared.SourceWord == "rows");
        b.Mend();
        // A toggle of one service never undoes a toggle of another made at the same time: every device ends with the
        // same three choices.
        await Until(() => b.Reading.IsOn(ReadService.Messenger) && !b.Reading.IsOn(ReadService.Instagram) && !a.Reading.IsOn(ReadService.GoogleVoice), "all three changes on both devices");
        Check(a.Reading.IsOn(ReadService.Messenger) && !a.Reading.IsOn(ReadService.Instagram) && !b.Reading.IsOn(ReadService.GoogleVoice) && a.Reading.IsOn(ReadService.GoogleMessages) && b.Reading.IsOn(ReadService.GoogleMessages));
        await b.SettledAsync("B's change sent");
        Check(await HostChoiceAsync(host, ReadService.Messenger) == true && await HostChoiceAsync(host, ReadService.Instagram) == false && await HostChoiceAsync(host, ReadService.GoogleVoice) == false);

        // Two devices change the same service at once. A "not private" answer is written against the rev it was chosen
        // against, so a queued one that reaches the server after another device's newer (private) write is dropped and
        // its device shows the server's answer: B turns Instagram private; A, cut off and still holding the old row,
        // turns it off, which arrives second and loses. The more private answer wins the race, not the later arrival.
        a.Cut();
        b.Reading.Set(ReadService.Instagram, true);
        await b.SettledAsync("B's change sent");
        a.Reading.Set(ReadService.Instagram, true);
        a.Reading.Set(ReadService.Instagram, false);
        Check(!a.Reading.IsOn(ReadService.Instagram), "A shows its own change while it is cut off");
        a.Mend();
        await a.SettledAsync("A's change sent");
        await Until(() => a.Reading.IsOn(ReadService.Instagram) && b.Reading.IsOn(ReadService.Instagram), "the host's answer on both devices");
        Check(await HostChoiceAsync(host, ReadService.Instagram) == true);
        Console.WriteLine("PASS Toggles made at the same time all survive (each service is its own row), an offline device keeps its last known value and its own change waits, and an older \"not private\" answer arriving after another device's newer one is dropped (the more private answer wins the race)");
    }

    // ---- Not knowing is private ----

    // Serves state.* but holds back the first sync until released, as a server that is slow to answer, so a connection
    // is up and not settled.
    private sealed class Held(ISharedState inner) : ISharedState
    {
        private volatile TaskCompletionSource? hold;
        public int Syncs;
        public void Hold() => hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => Interlocked.Exchange(ref hold, null)?.TrySetResult();
        public async Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Syncs);
            if (hold is { } held) await held.Task.WaitAsync(cancellationToken);
            return await inner.SyncAsync(request, protocol, cancellationToken);
        }
        public Task<StateGetResult> GetAsync(StateGetParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) => inner.GetAsync(request, protocol, cancellationToken);
        public Task<StatePutResult> PutAsync(StatePutParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) => inner.PutAsync(request, protocol, cancellationToken);
    }

    private static async Task UnknownAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        var held = new Held(host.Store);
        host.Serving = held;
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        a.Reading.Set(ReadService.Messenger, false);
        await Until(() => !b.Reading.IsOn(ReadService.Messenger), "A's change on B");
        await a.SettledAsync("A's choice sent");

        // B's connection comes back and its first sync is held: it knows a value from before, which may not be the
        // shared one now. Private for every service until the sync is applied, and its gate withholds in the meantime.
        b.Cut();
        await Until(() => !b.Device.Client.IsConnected, "B cut off");
        Check(!b.Reading.IsOn(ReadService.Messenger), "B lost its last known value just by going offline");
        held.Hold();
        var syncs = held.Syncs;
        b.Mend();
        await Until(() => b.Device.Replica.ServerNow.Settling && b.AllPrivate, "B private while its connection is not settled");
        await b.Gate.MarkReadAsync("messenger:x", "m1");
        Check(b.Service.Reads == 0 && b.Reading.WithheldReads == 1, "B told the service before it knew the shared choice");
        Check(b.Lines.Has("^private-reading source=unknown on=4$"));
        // A change in Settings now is not taken: it cannot be shared yet, and the dialog shows private again.
        b.Reading.Set(ReadService.Instagram, false);
        await Until(() => b.Reading.IsOn(ReadService.Instagram), "the refused change undone");
        Check(b.Lines.Has("^private-reading change refused reason=host_unknown$") && await HostChoiceAsync(host, ReadService.Instagram) is null);
        held.Release();
        await Until(() => b.Shared.SourceWord == "rows" && !b.Reading.IsOn(ReadService.Messenger), "B's choice read once settled");
        Check(b.Reading.IsOn(ReadService.Instagram) && held.Syncs > syncs);
        await b.Gate.MarkReadAsync("messenger:x", "m2");
        Check(b.Service.Reads == 1);

        // Never heard a server: private for every service, and a change is refused.
        using var down = new TestServer { Down = true };
        using var c = new Peer(down, root.Sub("c"), local: []);
        // Fixed: no server answers, so nothing signals that the peer has decided the host is unknown.
        await Task.Delay(100);
        Check(c.AllPrivate && c.Shared.SourceWord == "unknown", c.Shared.SourceWord);
        c.Reading.Set(ReadService.Messenger, false);
        await Until(() => c.Reading.IsOn(ReadService.Messenger) && c.Lines.Has("^private-reading change refused reason=host_unknown$"), "a change refused with no host heard");
        await c.Gate.MarkReadAsync("messenger:x", "m1");
        Check(c.Service.Reads == 0 && c.LocalSaves == 0 && c.LocalChoice.Count == 0, "the unknown state wrote or sent something");
        // A server that keeps no choice yet: private, and it becomes the rows of a server that does.
        down.Down = false;
        await Until(() => c.Shared.SourceWord == "rows", "C reading the rows");
        Check(c.AllPrivate, "no device has chosen, so every service is private");
        Console.WriteLine("PASS A device that does not know the shared choice is private for every service: while its connection is not settled, with no host ever heard, and with no row; its gate withholds, a change in Settings is refused, and it takes the host's values once it knows them");
    }

    // ---- A server without the store ----

    private static async Task OlderHostAsync()
    {
        using var root = new Folder();
        using var host = new TestServer { KeepsNone = true };
        using var a = new Peer(host, root.Sub("a"), local: [ReadService.Instagram]);
        using var b = new Peer(host, root.Sub("b"), local: []);
        await a.Device.ConnectedAsync(0);
        await b.Device.ConnectedAsync(0);
        await Until(() => a.Shared.SourceWord == "files" && b.Shared.SourceWord == "files" && a.Reading.IsOn(ReadService.Instagram) && !a.Reading.IsOn(ReadService.Messenger) && !b.AllPrivate, "both devices on their own saved choice");
        // Each device's own saved choice, as before: no row, no sharing, no private-for-all.
        Check(a.Reading.IsOn(ReadService.Instagram) && !a.Reading.IsOn(ReadService.Messenger) && !b.AllPrivate && !b.Reading.IsOn(ReadService.Instagram));
        a.Reading.Set(ReadService.Messenger, true);
        Check(a.LocalSaves == 1 && a.LocalChoice.Contains(ReadService.Messenger) && a.LocalChoice.Contains(ReadService.Instagram), "a change was not saved on this PC");
        // Fixed: without the store nothing is sent, so nothing signals that no row was shared.
        await Task.Delay(50);
        Check(!b.Reading.IsOn(ReadService.Messenger) && (await host.RowsAsync()).All(row => !row.Key.StartsWith("preferences:", StringComparison.Ordinal)), "a row was shared without the store");
        // The marks stay on this device too: the server never gets them, and the replica holds the write for a server
        // that keeps it.
        await a.Marks.EnsureLoadedAsync();
        await b.Marks.EnsureLoadedAsync();
        a.Marks.Mark("messenger:x", At(10));
        // Fixed: without the store nothing is sent, so nothing signals that the mark stayed here.
        await Task.Delay(100);
        Check(a.Marks.Through("messenger:x") == At(10) && b.Marks.Through("messenger:x") is null && await HostMarksAsync(host) is null && a.Marks.Unconfirmed == 0);
        // Two writes wait for a server that keeps them: the mark, and the row of the choice the person made (so a stale
        // shared answer is not kept over it later).
        Check(await a.Device.Replica.PendingCountAsync() == 2, "the mark and the choice were not held for a host that keeps them");

        // The server keeps it now: the mark made before is offered (create only) and kept, and the choice is the
        // server's, private for every service until chosen.
        host.KeepsNone = false;
        host.Sever();
        await Until(() => a.Shared.SourceWord == "rows" && b.Shared.SourceWord == "rows", "both devices on the rows");
        Check(a.AllPrivate && b.AllPrivate, "the saved choice of this PC was read from the rows");
        await Until(() => b.Marks.Through("messenger:x") == At(10), "A's earlier mark on B");
        Check((await HostMarksAsync(host))!["messenger:x"] == At(10));
        Console.WriteLine("PASS A host without the store keeps everything local: each device's own saved choice decides and is saved, no row is shared, and a mark stays on its device; once the host keeps it the earlier mark is shared and the choice becomes the server's (private for every service until chosen)");
    }

    // ---- A launch: last run's rows are not this run's ----

    private static async Task LaunchAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        var held = new Held(host.Store);
        host.Serving = held;
        using (var first = new Peer(host, root.Sub("a")))
        {
            await first.ReadyAsync();
            first.Reading.Set(ReadService.Messenger, false);
            await first.SettledAsync("the first run's choice sent");
        }
        // Another device turns Messenger private while this one is closed.
        using var other = new Peer(host, root.Sub("o"));
        await other.ReadyAsync();
        other.Reading.Set(ReadService.Messenger, true);
        await other.SettledAsync("the other device's choice sent");
        Check(await HostChoiceAsync(host, ReadService.Messenger) == true);

        // The launch: the replica holds the last run's rows (Messenger off) and the last server heard (7), and there is
        // no connection yet.
        host.Down = true;
        using (var offline = new Peer(host, root.Sub("a")))
        {
            // Fixed: the check is that nothing was decided without a connection, and no signal says the peer has stopped looking.
            await Task.Delay(150);
            Check(offline.AllPrivate && offline.Shared.SourceWord == "unknown", "the last run's row was used before a connection settled: " + offline.Shared.SourceWord);
            await offline.Gate.MarkReadAsync("messenger:x", "m1");
            Check(offline.Service.Reads == 0 && offline.Reading.WithheldReads == 1);
        }
        // The connection is up and its first sync is held: still unknown, and the read the launch makes goes nowhere.
        held.Hold();
        host.Down = false;
        using var again = new Peer(host, root.Sub("a"));
        await Until(() => again.Device.Client.IsConnected && again.Device.Replica.ServerNow.Settling, "a connection that is not settled");
        // Fixed: the check is that nothing was applied before the sync settled, and no signal says the peer has stopped looking.
        await Task.Delay(100);
        Check(again.AllPrivate && again.Shared.SourceWord == "unknown");
        await again.Gate.MarkReadAsync("messenger:x", "m2");
        Check(again.Service.Reads == 0, "a read receipt went out before the sync");
        held.Release();
        await Until(() => again.Shared.SourceWord == "rows" && again.Reading.IsOn(ReadService.Messenger), "the other device's answer");
        Console.WriteLine("PASS A launch stays private for every service until a connection has settled during this run, with the last run's rows and host version in the replica, offline or with the first sync held, and then takes the host's answer (another device's, not last run's)");
    }

    // ---- The saved choice follows the shared one, and is read when the server is older ----

    private static async Task DowngradeAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"), local: []);
        await a.ReadyAsync();
        a.Reading.Set(ReadService.Messenger, false);
        a.Reading.Set(ReadService.Messenger, true);
        a.Reading.Set(ReadService.Instagram, false);
        await a.SettledAsync("the choices sent");
        // Every shared answer is in the saved choice too: what a rollback or the in-process app reads.
        await Until(() => a.LocalChoice.Order().SequenceEqual(new[] { ReadService.GoogleMessages, ReadService.Messenger, ReadService.GoogleVoice }.Order()), "the saved choice following");
        // A saved choice that is stale (says nothing is private) and a server without the store: this device has
        // shared the choice, so it cannot know it and every service is private (SharedBeforeAsync); a service a row
        // says is private is among them.
        a.LocalChoice = [];
        host.KeepsNone = true;
        host.Sever();
        await Until(() => a.Shared.SourceWord == "files", "the host without the store");
        Check(a.AllPrivate, "the last rows were not honoured");
        // And the person can still turn it off there: the saved choice and the row both say so, so it is not private
        // again at the next look.
        a.Reading.Set(ReadService.Messenger, false);
        // Fixed: without the store nothing is sent, so nothing signals that the change stayed here.
        await Task.Delay(100);
        await a.Shared.RefreshAsync();
        Check(!a.Reading.IsOn(ReadService.Messenger) && !a.LocalChoice.Contains(ReadService.Messenger), "a service could not be turned off without the store");
        Console.WriteLine("PASS Every shared answer is kept in the saved choice; without the store a service is private if the saved choice or the last shared row says so, and turning it off there sticks");
    }

    // ---- Every toggle is written ----

    private static async Task WritesAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        // B turns Messenger off while cut off (written against "no row"). A turns it off and on again before that
        // arrives (the replica holds no row, which reads as private, so the answer is the one the row already "says"):
        // still written, so it is in the server's order and B's older "off" is dropped.
        b.Cut();
        b.Reading.Set(ReadService.Messenger, false);
        a.Reading.Set(ReadService.Messenger, false);
        a.Reading.Set(ReadService.Messenger, true);
        await a.SettledAsync("A's choice sent");
        Check(await HostChoiceAsync(host, ReadService.Messenger) == true, "A's private choice was not written");
        b.Mend();
        await b.SettledAsync("B's choice sent");
        await Until(() => b.Reading.IsOn(ReadService.Messenger), "the host's answer on B");
        Check(a.Reading.IsOn(ReadService.Messenger) && await HostChoiceAsync(host, ReadService.Messenger) == true);

        // A private choice that did not get written is kept and written at the next look; a "not private" one that did
        // not is let go.
        a.Reading.Set(ReadService.Instagram, false);
        await a.SettledAsync("A's Instagram sent");
        var real = a.Shared.Writer;
        a.Shared.Writer = (_, _, _, _) => throw new IOException("The replica cannot be written.");
        a.Reading.Set(ReadService.Instagram, true);
        await Until(() => a.Lines.Has("^private-reading write failed error=IOException$"), "the failed write");
        await a.Shared.RefreshAsync();
        Check(a.Reading.IsOn(ReadService.Instagram), "a private choice was undone by a write that failed");
        a.Reading.Set(ReadService.GoogleVoice, false);
        await Until(() => a.Reading.IsOn(ReadService.GoogleVoice), "a \"not private\" choice that could not be written let go");
        a.Shared.Writer = real;
        await a.Shared.RefreshAsync();
        await a.SettledAsync("the kept choice sent");
        // Waited for at the host, which is where the kept choice is written: B holds no Instagram row, which reads as
        // private already, and A's replica can report nothing pending before the kept write is queued (#5).
        await host.RowsWhenAsync(rows => Choice(rows, ReadService.Instagram) == true && Choice(rows, ReadService.GoogleVoice) is null,
            "the kept private choice on the host and no \"not private\" one");
        Console.WriteLine("PASS A private choice is always written (even over \"no row\"), a \"not private\" one is written against the rev it was chosen against and loses to a newer write, a private one that failed to write is kept and tried again, and a \"not private\" one that failed is let go");
    }

    // ---- A connection begins while the choice is being read ----

    private static async Task RaceAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        var held = new Held(host.Store);
        host.Serving = held;
        using var a = new Peer(host, root.Sub("a"));
        await a.ReadyAsync();
        a.Reading.Set(ReadService.Messenger, false);
        await a.SettledAsync("the choice sent");
        // The rows are read (Messenger off), and a connection begins before they are applied: they are last
        // connection's and must not be applied.
        a.Shared.AfterRead = async () =>
        {
            a.Shared.AfterRead = null;
            held.Hold();
            a.Cut();
            a.Mend();
            await Until(() => a.Device.Client.IsConnected && a.Device.Replica.ServerNow.Settling && a.AllPrivate, "a connection that began under the look");
        };
        await a.Shared.RefreshAsync();
        // Fixed: no signal says the look has finished ignoring the rows of the earlier connection.
        await Task.Delay(100);
        Check(a.AllPrivate && a.Shared.SourceWord == "unknown", "the rows of the last connection were applied over the one that began: " + a.Shared.SourceWord);
        held.Release();
        await Until(() => a.Shared.SourceWord == "rows" && !a.Reading.IsOn(ReadService.Messenger), "the settled connection's rows");
        // The count is taken before the connection number is, so a reader between the two sees an unsettled connection.
        var store = Clean("src/MessageLink.Client/ReplicatedStateStore.cs");
        Check(Regex.IsMatch(store, "Interlocked\\.Increment\\(ref connections\\);\\s*Volatile\\.Write\\(ref connectionSeen, connection\\.ConnectionNumber\\);"), "the count and the number are written in the wrong order");
        Console.WriteLine("PASS A connection that begins while the choice is being read is not overwritten with the last connection's rows (private until it settles), and the connection count is written before the number the replica compares it with");
    }

    // ---- The dialog and the Settings row follow the choice ----

    private static async Task DialogAsync()
    {
        using var root = new Folder();
        using var down = new TestServer { Down = true };
        using var c = new Peer(down, root.Sub("c"));
        // Fixed: no signal says the peer has finished starting against a server that is down.
        await Task.Delay(100);
        // A change refused while the server is unknown is put back at once, in the same call, not at the next look.
        c.Reading.Set(ReadService.Messenger, false);
        Check(c.Reading.IsOn(ReadService.Messenger), "a refused change stayed in view");
        // Both views follow the choice's own change event, and let go of it.
        var view = Clean("src/MessageLink.App/Views/PrivateReadingView.cs");
        Check(view.Contains("reading.Changed += Follow;") && view.Contains("Unloaded += (_, _) => reading.Changed -= Follow;") && view.Contains("toggle.IsOn != reading.IsOn(service)"));
        var window = Clean("src/MessageLink.App/MainWindow.PrivateReading.cs");
        Check(window.Contains("reading.Changed += changed;") && window.Contains("Closed += (_, _) => reading.Changed -= changed;") && window.Contains("DispatcherQueue.TryEnqueue(UpdatePrivateReadingRow)"));
        await Task.CompletedTask;
        Console.WriteLine("PASS A change refused while the server is unknown is undone in the same call, and the dialog's switches and the Settings row follow the choice's changes and let go of them");
    }

    // ---- A mark is dropped only once the service has caught up with it ----

    private static async Task SettleAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        a.Marks.Mark("messenger:x", At(10));
        await Until(() => b.Marks.Through("messenger:x") == At(10), "A's mark on B");
        // B's copy of the service's row is older than the read A made: nothing unread, but its newest activity is
        // before the mark. Not dropped, here or anywhere.
        b.Marks.Settle([Read("messenger:x") with { UnreadCount = 0, LastActivity = At(5) }]);
        await b.SettledAsync("B's settle sent");
        // Fixed: a copy that drops nothing sends nothing, so nothing signals that the mark stayed.
        await Task.Delay(100);
        Check(a.Marks.Through("messenger:x") == At(10) && b.Marks.Through("messenger:x") == At(10) && (await HostMarksAsync(host))!.ContainsKey("messenger:x"), "a mark was dropped by a copy older than it");
        // The service has caught up with the read: dropped, and gone from both devices.
        b.Marks.Settle([Read("messenger:x") with { UnreadCount = 0, LastActivity = At(10) }]);
        await Until(() => a.Marks.Through("messenger:x") is null && b.Marks.Through("messenger:x") is null, "the mark dropped on both devices");
        Console.WriteLine("PASS A mark is dropped (and so everywhere) only when this device's copy of the service's row has caught up with it: nothing unread and newest activity at or after the mark");
    }

    // ---- The marks with a store a check can steer ----

    // A store shared with a server, for the checks that need a read or a server row to arrive at a chosen moment.
    private sealed class Rows : IPrivateStateStore, ISharedRows
    {
        public readonly Dictionary<string, byte[]> Values = [];
        public readonly List<Dictionary<string, DateTimeOffset>> Written = [];
        public event EventHandler<IReadOnlyList<string>>? ServerChanged { add { } remove { } }
        public volatile ISharedRowFollower? Follower;
        public volatile bool SharesNow = true;
        // A write of this device's waits for the server: the row read is its own (FollowedRow.Waiting).
        public volatile bool WaitingNow;
        // Every write is confirmed as it lands, the last one; off, the check confirms them itself.
        public volatile bool ConfirmWrites = true;
        // A write that fails here (a disk problem).
        public volatile bool FailWrites;
        public volatile TaskCompletionSource? HoldRead;
        public readonly TaskCompletionSource Reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { lock (Values) Values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (Values) Values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. Values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]);
        public async Task<FollowedRow> FollowAsync(string key, ISharedRowFollower follower, CancellationToken cancellationToken = default)
        {
            Follower = follower;
            var read = Values.GetValueOrDefault(key);
            if (HoldRead is { } hold) { Reading.TrySetResult(); await hold.Task; }
            return new(read, WaitingNow);
        }
        public bool Shares(string key, string profile) => SharesNow;
        // A server that keeps the row takes every write, and says so.
        public Task WriteAsync(string key, byte[] value, long tag, CancellationToken cancellationToken = default)
        {
            if (FailWrites) throw new IOException("The write failed.");
            lock (Values) { Values[key] = value; Written.Add(JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(value)!); }
            if (SharesNow && ConfirmWrites) Follower?.Confirmed(tag, last: true);
            return Task.CompletedTask;
        }
    }

    private static byte[] Marked(params (string Chat, DateTimeOffset At)[] marks) => JsonSerializer.SerializeToUtf8Bytes(marks.ToDictionary(pair => pair.Chat, pair => pair.At));

    private static async Task FakeRowsAsync()
    {
        var delay = TimeSpan.FromMilliseconds(30);
        // (8) A newer server row handed over while the same profile's row is read again is not replaced by what that
        // read found. A load and a catch-up never overlap, so the catch-up waits for the read: it is started, the read
        // let go, and both are awaited.
        var rows = new Rows();
        rows.Values[ReadHereKey] = Marked(("messenger:x", At(1)));
        var marks = new ReadHereMarks(new PrivateState(rows, new Tokens(LocalKey)), null, delay);
        await marks.EnsureLoadedAsync();
        await rows.Follower!.AbandonAsync();
        rows.HoldRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var reload = marks.EnsureLoadedAsync();
        await Within(rows.Reading.Task);
        var caught = rows.Follower!.CatchUpAsync(Marked(("messenger:x", At(1)), ("messenger:y", At(9))), CancellationToken.None);
        rows.HoldRead.SetResult();
        await Within(Task.WhenAll(reload, caught));
        Check(!caught.Result.Wrote);
        Check(marks.Through("messenger:y") == At(9), "a newer host row was replaced by an older read");
        marks.Mark("messenger:z", At(3));
        await Within(marks.Settled);
        Check(rows.Written.Count > 0 && rows.Written[^1].ContainsKey("messenger:y") && rows.Written[^1].ContainsKey("messenger:z"), "the next write was made over the older row");

        // (9) Marks made while the row could not be brought up to date are held and written once it is read, and the
        // changes held when it was given up are too.
        rows = new Rows();
        rows.Values[ReadHereKey] = Marked(("messenger:x", At(1)));
        marks = new ReadHereMarks(new PrivateState(rows, new Tokens(LocalKey)), null, TimeSpan.FromMilliseconds(300));
        await marks.EnsureLoadedAsync();
        marks.Mark("messenger:b", At(4));
        Check(marks.Unconfirmed == 1);
        await rows.Follower!.AbandonAsync();
        marks.Mark("messenger:a", At(5));
        Check(marks.Through("messenger:a") == At(5) && marks.Through("messenger:b") == At(4) && marks.Unconfirmed == 2 && rows.Written.Count == 0, "a mark was let go, or written over a row given up");
        rows.Values[ReadHereKey] = Marked(("messenger:x", At(1)), ("messenger:h", At(2)));
        await marks.EnsureLoadedAsync();
        await Within(marks.Settled);
        Check(marks.Through("messenger:a") == At(5) && marks.Through("messenger:b") == At(4) && marks.Through("messenger:h") == At(2), "a mark made while stale, or held when given up, was lost");
        Check(rows.Written.Count == 1 && rows.Written[^1].Count == 4 && marks.Unconfirmed == 0, "they were not written over the row read");

        // (9) Marks made before the server kept the row merge in by the later moment, whatever the server's row says,
        // with nothing replaced.
        rows = new Rows { SharesNow = false };
        marks = new ReadHereMarks(new PrivateState(rows, new Tokens(LocalKey)), null, delay);
        await marks.EnsureLoadedAsync();
        marks.Mark("messenger:x", At(10));
        marks.Mark("messenger:w", At(2));
        Check(marks.Unconfirmed == 0, "a mark the server does not keep yet was counted as unconfirmed");
        rows.SharesNow = true;
        var merged = await Within(rows.Follower!.CatchUpAsync(Marked(("messenger:x", At(3)), ("messenger:y", At(4)), ("messenger:w", At(8))), CancellationToken.None));
        Check(merged.Wrote && marks.Through("messenger:x") == At(10) && marks.Through("messenger:y") == At(4) && marks.Through("messenger:w") == At(8), "pre-7 marks were not merged by the later moment");
        Check(rows.Written[^1].Count == 3 && rows.Written[^1]["messenger:x"] == At(10) && rows.Written[^1]["messenger:w"] == At(8));
        Console.WriteLine("PASS The marks keep a newer host row over a stale read, hold marks made while stale and those held when the row was given up and write them over the row read, and merge marks made before the host kept the row by the later moment");
    }

    // ---- A row that cannot be read ----

    // Marks made before the first load and while the row cannot be read (a newer build wrote it) are held for the
    // profile they were made under: shown at once, never written over that row, and made over the row and written once
    // a load can read it.
    private static async Task UnreadableAsync()
    {
        var unreadable = "\"a newer build's row\""u8.ToArray();
        var rows = new Rows();
        rows.Values[ReadHereKey] = unreadable;
        var marks = new ReadHereMarks(new PrivateState(rows, new Tokens(LocalKey)), null, TimeSpan.FromMilliseconds(10));
        marks.Mark("messenger:a", At(5));
        await marks.EnsureLoadedAsync();
        marks.Mark("messenger:b", At(6));
        await Within(marks.Settled);
        Check(marks.Through("messenger:a") == At(5) && marks.Through("messenger:b") == At(6) && marks.Unconfirmed == 2, "a held mark is not shown");
        Check(rows.Written.Count == 0 && rows.Values[ReadHereKey].AsSpan().SequenceEqual(unreadable), "marks were written over a row that could not be read");
        rows.Values[ReadHereKey] = Marked(("messenger:h", At(2)));
        await marks.EnsureLoadedAsync();
        await Within(marks.Settled);
        Check(marks.Through("messenger:a") == At(5) && marks.Through("messenger:b") == At(6) && marks.Through("messenger:h") == At(2), "the held marks were lost with the row that could not be read");
        Check(rows.Written.Count == 1 && rows.Written[^1].Count == 3 && marks.Unconfirmed == 0, "the held marks were not written over the row read");

        // A load that finds no profile (none signed in yet) names nobody: what was held stays shown, and goes to the
        // profile the next load finds.
        rows = new Rows();
        rows.Values[ReadHereKey] = Marked(("messenger:h", At(2)));
        string? signedIn = null;
        marks = new ReadHereMarks(new PrivateState(rows, () => Task.FromResult(signedIn)), null, TimeSpan.FromMilliseconds(10));
        marks.Mark("messenger:a", At(5));
        await marks.EnsureLoadedAsync();
        marks.Mark("messenger:b", At(6));
        Check(marks.Through("messenger:a") == At(5) && marks.Through("messenger:b") == At(6) && rows.Written.Count == 0, "a load with no profile let held marks go, or wrote them");
        signedIn = Profile;
        await marks.EnsureLoadedAsync();
        await Within(marks.Settled);
        Check(rows.Written.Count == 1 && rows.Written[^1].Count == 3 && marks.Unconfirmed == 0, "the marks held while no profile was known were not written for the profile found");
        Console.WriteLine("PASS Marks made before the first load and while the row cannot be read are held for their profile: shown at once, never written over that row, and written over the row once a load can read it; a load that finds no profile keeps them for the next one");
    }

    // A readable row from the server after a load that could not read the row: taken as a load would take it, the held
    // marks made over it and written, and the row loaded from then on, without waiting for the next load.
    private static async Task UnreadableThenCaughtUpAsync()
    {
        var rows = new Rows();
        rows.Values[ReadHereKey] = "\"a newer build's row\""u8.ToArray();
        var marks = new ReadHereMarks(new PrivateState(rows, new Tokens(LocalKey)), null, TimeSpan.FromMilliseconds(10));
        await marks.EnsureLoadedAsync();
        marks.Mark("messenger:a", At(5));
        var caught = await Within(rows.Follower!.CatchUpAsync(Marked(("messenger:h", At(2))), CancellationToken.None));
        await Within(marks.Settled);
        Check(caught.Wrote && marks.Through("messenger:a") == At(5) && marks.Through("messenger:h") == At(2), "the readable row did not recover the marks");
        Check(rows.Written.Count == 1 && rows.Written[^1].Count == 2 && marks.Unconfirmed == 0, "the held mark was not written over the readable row");
        // Loaded now: a mark made next is written at once, not held for a load.
        marks.Mark("messenger:c", At(7));
        await Within(marks.Settled);
        Check(rows.Written.Count == 2 && rows.Written[^1].Count == 3, "a mark after the recovery was held");
        Console.WriteLine("PASS A readable row from the host after a load that could not read it is taken as a load: the held marks are made over it and written, and marks made after are written as usual");
    }

    // ---- The write delay ----

    // A quit writes the marks still waiting out the delay: at once, with nothing waiting returning at once too.
    private static async Task WriteNowAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var rows = new Rows();
        var marks = new ReadHereMarks(new PrivateState(rows, new Tokens(LocalKey)), null, TimeSpan.FromSeconds(30));
        await marks.EnsureLoadedAsync();
        await Within(marks.WriteNowAsync());
        Check(rows.Written.Count == 0, "nothing waited, and something was written");
        marks.Mark("messenger:q", At(1));
        marks.Mark("messenger:r", At(2));
        Check(rows.Written.Count == 0, "the write did not wait out the delay");
        await Within(marks.WriteNowAsync());
        Check(rows.Written.Count == 1 && rows.Written[^1].Count == 2, "the marks waiting out the delay were not written");
        await Within(marks.Settled);
        // A write that fails says so, for the quit to log.
        rows.FailWrites = true;
        marks.Mark("messenger:s", At(3));
        Exception? failed = null;
        try { await Within(marks.WriteNowAsync()); }
        catch (IOException error) { failed = error; }
        Check(failed is not null && marks.Through("messenger:s") == At(3), "a write that failed was not reported");
        // Saved marks read from a server that does not keep the row are a seed no write takes until a mark is made:
        // nothing to wait for.
        rows = new Rows { SharesNow = false };
        rows.Values[ReadHereKey] = Marked(("messenger:t", At(4)));
        marks = new ReadHereMarks(new PrivateState(rows, new Tokens(LocalKey)), null, TimeSpan.FromSeconds(30));
        await marks.EnsureLoadedAsync();
        await Within(marks.WriteNowAsync());
        Check(rows.Written.Count == 0 && marks.Through("messenger:t") == At(4), "the seed of the row read was written");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS Writing now writes the marks waiting out the delay in one write, nothing when none wait, and reports a write that failed ({clock.ElapsedMilliseconds} ms)");
    }

    // A burst of marks is one write, and marks made one after another for longer than the delay are one write a delay
    // at most.
    private static async Task BatchingAsync()
    {
        var delay = TimeSpan.FromMilliseconds(150);
        var rows = new Rows();
        var marks = new ReadHereMarks(new PrivateState(rows, new Tokens(LocalKey)), null, delay);
        await marks.EnsureLoadedAsync();
        // Writes taken while marks come are at most one a delay from the first mark to the last, and one more after it:
        // the bound is from when the marks were made, not from when the writes were done with.
        static int Most(TimeSpan marking, TimeSpan delay) => (int)(marking / delay) + 1;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var index = 0; index < 40; index++) marks.Mark("messenger:burst-" + index, At(index + 1));
        var burst = clock.Elapsed;
        await Within(marks.Settled);
        Check(rows.Written.Count >= 1 && rows.Written.Count <= Most(burst, delay) && rows.Written[^1].Count == 40, $"{rows.Written.Count} writes for 40 marks in {burst.TotalMilliseconds:0} ms");
        var before = rows.Written.Count;
        clock.Restart();
        for (var index = 0; index < 20; index++)
        {
            marks.Mark("messenger:spread-" + index, At(100 + index));
            // Fixed: the marks are made at a set pace on purpose, to be written against real time.
            if (index < 19) await Task.Delay(25);
        }
        var spread = clock.Elapsed;
        await Within(marks.Settled);
        var writes = rows.Written.Count - before;
        Check(writes >= 2 && writes <= Most(spread, delay) && rows.Written[^1].Count == 60, $"{writes} writes for 20 marks over {spread.TotalMilliseconds:0} ms (at most {Most(spread, delay)})");
        Console.WriteLine($"PASS A burst of 40 marks is {before} write, and 20 marks over {spread.TotalMilliseconds:0} ms are {writes} writes, one a delay at most");
    }

    // ---- A write that fails ----

    // A mark whose local write fails (a disk problem) stays shown and held, its save says it failed, and the next load
    // writes it to the server.
    private static async Task FailedWriteHeldAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"), adapter: true);
        await a.Device.SyncedAsync();
        var adapter = a.Device.Adapter;
        var marks = a.Marks;
        await marks.EnsureLoadedAsync();
        _ = adapter.FailNextWrite(ReadHereKey);
        marks.Mark("messenger:f", At(1));
        Exception? failure = null;
        try { await Within(marks.LastSave); }
        catch (IOException error) { failure = error; }
        Check(failure is not null, "the failed write was not reported through the last save");
        await Within(marks.Settled);
        Check(marks.Through("messenger:f") == At(1) && marks.Unconfirmed == 1 && adapter.FailedWrites(ReadHereKey) == 1 && await HostMarksAsync(host) is null, "the mark whose write failed was not held");
        await marks.EnsureLoadedAsync();
        await Within(marks.Settled);
        Check(marks.Unconfirmed == 0 && (await HostMarksAsync(host))?.GetValueOrDefault("messenger:f") == At(1), "the held mark was not written at the next load");

        // Cut off: one mark reaches the replica and waits for the server, the next one's write fails. The next load
        // writes the held one here at once, without waiting for the server to take the one before it, so a quit before
        // the connection comes back does not lose it.
        a.Cut();
        marks.Mark("messenger:g", At(2));
        await Within(marks.LastSave);
        _ = adapter.FailNextWrite(ReadHereKey);
        marks.Mark("messenger:h", At(3));
        try { await Within(marks.LastSave); } catch (IOException) { }
        var landed = adapter.Landed(ReadHereKey).Count;
        await marks.EnsureLoadedAsync();
        await Until(() => adapter.Landed(ReadHereKey).Count != landed, "the held mark's write");
        var here = adapter.Landed(ReadHereKey) is { Count: > 0 } written ? JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(written[^1]) : null;
        Check(here?.GetValueOrDefault("messenger:h") == At(3) && here.GetValueOrDefault("messenger:g") == At(2), "a held mark waited behind one the server had not taken");
        a.Mend();
        await Within(marks.Settled);
        Check(marks.Unconfirmed == 0 && (await HostMarksAsync(host))?.GetValueOrDefault("messenger:h") == At(3), "the held mark did not reach the host");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS A mark whose local write failed stays shown and held, its save reports the failure, and the next load writes it, at once even while an earlier mark waits for the host ({clock.ElapsedMilliseconds} ms)");
    }

    // Against a server without the store nothing is confirmed. A forget whose write fails, then a newer read of the
    // same conversation whose write lands: that write carried the forget, so the next load does not make the forget
    // again over the newer mark.
    private static async Task HeldForgetAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer { KeepsNone = true };
        using var a = new Peer(host, root.Sub("a"), adapter: true);
        await a.Device.ConnectedAsync(0);
        var adapter = a.Device.Adapter;
        var marks = a.Marks;
        await marks.EnsureLoadedAsync();
        marks.Mark("messenger:f", At(1));
        await Within(marks.Settled);
        _ = adapter.FailNextWrite(ReadHereKey);
        marks.Forget(id => id == "messenger:f");
        try { await Within(marks.LastSave); } catch (IOException) { }
        marks.Mark("messenger:f", At(3));
        await Within(marks.LastSave);
        await marks.EnsureLoadedAsync();
        await Within(marks.Settled);
        var saved = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(adapter.Landed(ReadHereKey)[^1]);
        Check(marks.Through("messenger:f") == At(3) && saved?.GetValueOrDefault("messenger:f") == At(3), "an older forget held after its write failed was made again over a newer mark");
        Check(adapter.FailedWrites(ReadHereKey) == 1 && clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS A forget held after its write failed is carried by the newer read's write that follows, and a load does not make it again over the newer mark ({clock.ElapsedMilliseconds} ms)");
    }

    // ---- An upgrade across a restart ----

    // A's marks are made against a server without the store and kept on A. A closes; the server keeps it and B writes
    // the row. A starts again before its connection settles, so the marks it reads are its own from the run before,
    // whose changes went with that run: they are folded into B's row by the later moment per conversation when it
    // comes, with the changes A made since over them.
    private static async Task UpgradeAcrossRestartAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer { KeepsNone = true };
        var held = new Held(host.Store);
        host.Serving = held;
        using (var first = new Peer(host, root.Sub("a")))
        {
            await first.Device.ConnectedAsync(0);
            await first.Marks.EnsureLoadedAsync();
            first.Marks.Mark("messenger:x", At(10));
            first.Marks.Mark("messenger:w", At(2));
            first.Marks.Mark("messenger:v", At(1));
            first.Marks.Forget(id => id == "messenger:v");
            await Within(first.Marks.Settled);
            Check(await HostMarksAsync(host) is null, "a mark was shared without the store");
        }
        host.KeepsNone = false;
        using var b = new Peer(host, root.Sub("b"));
        await b.ReadyAsync();
        b.Marks.Mark("messenger:x", At(3));
        b.Marks.Mark("messenger:y", At(4));
        b.Marks.Mark("messenger:w", At(8));
        await b.SettledAsync("B's marks sent");
        // A starts again with its first sync held: the connection has not settled, so as far as A knows the server does
        // not keep the row yet.
        held.Hold();
        using var a = new Peer(host, root.Sub("a"));
        await Until(() => a.Device.Client.IsConnected && a.Device.Replica.ServerNow.Settling, "a connection that is not settled");
        await a.Marks.EnsureLoadedAsync();
        Check(Holds(a.Marks, ("messenger:x", At(10)), ("messenger:w", At(2))), "A's saved marks were not read");
        // Made since, over the saved marks: a new read, and a drop of A's own mark the service caught up with, which
        // leaves B's newer one.
        a.Marks.Mark("messenger:u", At(6));
        a.Marks.Settle([Read("messenger:w") with { UnreadCount = 0, LastActivity = At(2) }]);
        held.Release();
        var expected = new[] { ("messenger:x", At(10)), ("messenger:y", At(4)), ("messenger:w", At(8)), ("messenger:u", At(6)) };
        await Until(() => Holds(a.Marks, expected) && Holds(b.Marks, expected), "both devices holding the folded marks");
        await a.SettledAsync("A's marks sent");
        await b.SettledAsync("B caught up");
        var kept = await HostMarksAsync(host);
        Check(kept is not null && kept.Count == expected.Length && expected.All(pair => kept[pair.Item1] == pair.Item2), "the host's row is not the fold");
        Check(a.Marks.Unconfirmed == 0 && clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS Marks made against a host without the store are folded, after a restart, into another device's row by the later moment per conversation once the host keeps it, with the changes made since over them ({clock.ElapsedMilliseconds} ms)");
    }

    // As above, onto a server with no row yet: A's write from the run before is taken as it is, which holds the marks A
    // read at load, so they are not folded in again later over another device's row that has let one go (B forgets a
    // service).
    private static async Task UpgradeOntoEmptyAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer { KeepsNone = true };
        var held = new Held(host.Store);
        host.Serving = held;
        using (var first = new Peer(host, root.Sub("a")))
        {
            await first.Device.ConnectedAsync(0);
            await first.Marks.EnsureLoadedAsync();
            first.Marks.Mark("messenger:x", At(10));
            first.Marks.Mark("google-direct:y", At(4));
            await Within(first.Marks.Settled);
        }
        host.KeepsNone = false;
        held.Hold();
        using var a = new Peer(host, root.Sub("a"));
        await Until(() => a.Device.Client.IsConnected && a.Device.Replica.ServerNow.Settling, "a connection that is not settled");
        await a.Marks.EnsureLoadedAsync();
        held.Release();
        await Until(async () => await HostMarksAsync(host) is { Count: 2 }, "A's marks from the run before on the host");
        await Within(a.Marks.Settled);
        using var b = new Peer(host, root.Sub("b"));
        await b.ReadyAsync();
        b.Marks.Forget(id => id.StartsWith("google-direct:", StringComparison.Ordinal));
        await b.SettledAsync("B's forget sent");
        await Until(() => a.Marks.Through("google-direct:y") is null, "B's forget on A");
        await a.SettledAsync("A caught up");
        var kept = await HostMarksAsync(host);
        Check(kept is { Count: 1 } && kept["messenger:x"] == At(10) && a.Marks.Through("google-direct:y") is null && b.Marks.Through("google-direct:y") is null, "the marks A read at load were folded in again over B's row");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS Marks made against a host without the store reach the host keeping it with no row as they are, and once taken are not folded in again over another device's row that let one go ({clock.ElapsedMilliseconds} ms)");
    }

    // As the restart above, but A's first sync with the upgraded server is done (its saved marks offered, and lost to
    // B's row) before anything reads the marks : the replica keeps them, and the load folds them into B's row by the
    // later moment, with nothing said. `failFirstFold`: the fold's first local write fails, so the copy stays until a
    // later load's write of it is confirmed by the server.
    private static async Task UpgradeBeforeLoadAsync(bool failFirstFold)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer { KeepsNone = true };
        using (var first = new Peer(host, root.Sub("a")))
        {
            await first.Device.ConnectedAsync(0);
            await first.Marks.EnsureLoadedAsync();
            first.Marks.Mark("messenger:x", At(10));
            first.Marks.Mark("messenger:w", At(2));
            await Within(first.Marks.Settled);
        }
        host.KeepsNone = false;
        using var b = new Peer(host, root.Sub("b"));
        await b.ReadyAsync();
        b.Marks.Mark("messenger:x", At(3));
        b.Marks.Mark("messenger:y", At(4));
        b.Marks.Mark("messenger:w", At(8));
        await b.SettledAsync("B's marks sent");
        using var a = new Peer(host, root.Sub("a"), adapter: failFirstFold);
        await a.Device.SyncedAsync();
        await Until(async () => await a.Device.Replica.PendingCountAsync() == 0, "A's saved marks offered and answered");
        if (failFirstFold)
        {
            _ = a.Device.Adapter.FailNextWrite(ReadHereKey);
            await a.Marks.EnsureLoadedAsync();
            await Within(a.Marks.Settled);
            Check(a.Device.Adapter.FailedWrites(ReadHereKey) == 1 && a.Marks.Through("messenger:x") == At(10), "the fold's first write did not fail, or the fold was not held");
            // Fixed: a write that failed signals nothing more, so nothing says the copy was kept rather than not yet dropped.
            await Task.Delay(50);
            Check(await a.Device.Replica.ReadAsync(ISharedRows.ReplacedPrefix + ReadHereKey) is not null, "the copy went with a write that failed");
        }
        await a.Marks.EnsureLoadedAsync();
        var expected = new[] { ("messenger:x", At(10)), ("messenger:y", At(4)), ("messenger:w", At(8)) };
        await Until(() => Holds(a.Marks, expected) && Holds(b.Marks, expected), "both devices holding the folded marks");
        await a.SettledAsync("A's marks sent");
        await b.SettledAsync("B caught up");
        var kept = await HostMarksAsync(host);
        Check(kept is not null && kept.Count == expected.Length && expected.All(pair => kept[pair.Item1] == pair.Item2), "the host's row is not the fold");
        Check(a.Told.Count == 0 && !a.Lines.Has("^shared local replaced"), "a replacement of the marks was told");
        // Folded in and written, the copy goes, so a later load does not fold it in again over another device's row.
        await Until(async () => await a.Device.Replica.ReadAsync(ISharedRows.ReplacedPrefix + ReadHereKey) is null, "the copy let go once folded in");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS Marks made against a host without the store and replaced by another device's row in the first sync after the upgrade, before anything read them, are kept and folded in at the load{(failFirstFold ? ", the copy kept through a failed write of the fold until the server holds it" : "")} ({clock.ElapsedMilliseconds} ms)");
    }

    // A's write of a mark is committed and its answer lost; another device's row without the mark is committed after
    // it. A reconnects, its write is answered from the server's record, older than the row it passed over, and the row
    // is read back: a row read back is the server's, not words A held before the row was shared, so nothing of A's is
    // kept as a copy and the mark is not folded back over the other device's row.
    private static async Task LostAnswerReadBackAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer();
        var delayed = new DelayedAck(host.Store);
        host.Serving = delayed;
        using var a = new Peer(host, root.Sub("a"));
        await a.ReadyAsync();
        delayed.Arm();
        a.Marks.Mark("messenger:x", At(10));
        await Until(async () => (await HostMarksAsync(host))?.ContainsKey("messenger:x") == true, "A's mark committed");
        await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(), [new SharedWrite(ReadHereKey, JsonSerializer.SerializeToElement(new Dictionary<string, DateTimeOffset>
        {
            ["messenger:other"] = At(5),
        }))]));
        host.Sever();
        await Until(() => a.Marks.Through("messenger:other") == At(5), "the other device's row on A");
        await a.SettledAsync("A caught up");
        // Fixed: nothing signals that a row read back was not offered as this device's own.
        await Task.Delay(100);
        var kept = await HostMarksAsync(host);
        Check(kept is { Count: 1 } && !kept.ContainsKey("messenger:x") && a.Marks.Through("messenger:x") is null, "a mark the server's row let go was folded back");
        Check(await a.Device.Replica.ReadAsync(ISharedRows.ReplacedPrefix + ReadHereKey) is null && a.Told.Count == 0, "a row read back was kept as a copy");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS A write whose answer was lost, answered from the record after another device's newer row, reads that row back with nothing of this device's kept or folded back ({clock.ElapsedMilliseconds} ms)");
    }

    // As above, but the read-back stops between reading the row and taking it, as a quit there would: the row is left
    // to be read back again, never offered as words A held before the row was shared, so the mark the other device's
    // row let go does not come back in A's next run.
    private static async Task ReadBackStoppedAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer();
        var delayed = new DelayedAck(host.Store);
        var puts = new SteeredPuts(delayed);
        host.Serving = puts;
        var protector = new FailingProtector();
        using (var first = new Peer(host, root.Sub("a"), protector: protector))
        {
            await first.ReadyAsync();
            delayed.Arm();
            first.Marks.Mark("messenger:x", At(10));
            await Until(async () => (await HostMarksAsync(host))?.ContainsKey("messenger:x") == true, "A's mark committed");
            await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(), [new SharedWrite(ReadHereKey, JsonSerializer.SerializeToElement(new Dictionary<string, DateTimeOffset>
            {
                ["messenger:other"] = At(5),
            }))]));
            // The repeat of A's write is answered from the record, and the row read back after it cannot be kept.
            puts.Answered = () => protector.FailOnce(value => System.Text.Encoding.UTF8.GetString(value).Contains("messenger:other", StringComparison.Ordinal));
            host.Sever();
            await Until(() => protector.Failures == 1 && first.Lines.Has("^shared replica error"), "the read-back stopped");
        }
        using var a = new Peer(host, root.Sub("a"));
        await a.ReadyAsync();
        await Until(() => a.Marks.Through("messenger:other") == At(5), "the other device's row on A");
        await a.SettledAsync("A caught up");
        // Fixed: nothing signals that a stopped read-back did not fold the mark back.
        await Task.Delay(100);
        var kept = await HostMarksAsync(host);
        Check(kept is { Count: 1 } && !kept.ContainsKey("messenger:x") && a.Marks.Through("messenger:x") is null, "a mark the server's row let go was folded back after the read-back stopped");
        Check(await a.Device.Replica.ReadAsync(ISharedRows.ReplacedPrefix + ReadHereKey) is null && a.Told.Count == 0 && !a.Lines.Has("^shared local offered"),
            "the row left by the stopped read-back was offered as A's own");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS A read-back that stops before the row is taken leaves it to be read back again, never offered as this device's own, so nothing let go comes back ({clock.ElapsedMilliseconds} ms)");
    }

    // The fold of A's kept marks (UpgradeBeforeLoadAsync) has landed on A but the host has not taken it when A quits.
    // In the next run the load reads that waiting write, which holds the kept marks already, and B has written the row
    // meanwhile, so the write loses: the copy must still be there for the catch-up to fold in, since the load's row was
    // A's own and not the server's.
    private static async Task WaitingFoldRestartAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer { KeepsNone = true };
        var puts = new SteeredPuts(host.Store);
        host.Serving = puts;
        using (var first = new Peer(host, root.Sub("a")))
        {
            await first.Device.ConnectedAsync(0);
            await first.Marks.EnsureLoadedAsync();
            first.Marks.Mark("messenger:x", At(10));
            first.Marks.Mark("messenger:w", At(2));
            await Within(first.Marks.Settled);
        }
        host.KeepsNone = false;
        using var b = new Peer(host, root.Sub("b"));
        await b.ReadyAsync();
        b.Marks.Mark("messenger:x", At(3));
        b.Marks.Mark("messenger:y", At(4));
        b.Marks.Mark("messenger:w", At(8));
        await b.SettledAsync("B's marks sent");
        using (var second = new Peer(host, root.Sub("a")))
        {
            await second.Device.SyncedAsync();
            await Until(async () => await second.Device.Replica.PendingCountAsync() == 0
                && await second.Device.Replica.ReadAsync(ISharedRows.ReplacedPrefix + ReadHereKey) is not null, "A's saved marks offered, lost and kept");
            // The fold's write lands on A, and the host cannot take it before A quits.
            puts.Fail = true;
            await second.Marks.EnsureLoadedAsync();
            await Until(async () => await second.Device.Replica.PendingCountAsync() == 1 && second.Lines.Has("^shared put failed"), "the fold waiting for the host");
        }
        puts.Fail = false;
        b.Marks.Mark("messenger:z", At(6));
        await b.SettledAsync("B's newer mark sent");
        // A starts again, and its waiting write is held at the host until the marks have been loaded over it.
        var hold = puts.HoldPuts();
        using var a = new Peer(host, root.Sub("a"));
        await a.Device.SyncedAsync();
        await a.Marks.EnsureLoadedAsync();
        Check(a.Marks.Through("messenger:x") == At(10), "the waiting fold was not read");
        // Fixed: nothing signals that the held write did not go out early.
        await Task.Delay(50);
        hold.TrySetResult();
        var expected = new[] { ("messenger:x", At(10)), ("messenger:y", At(4)), ("messenger:w", At(8)), ("messenger:z", At(6)) };
        await Until(() => Holds(a.Marks, expected) && Holds(b.Marks, expected), "both devices holding the folded marks and B's newer one");
        await a.SettledAsync("A's marks sent");
        await b.SettledAsync("B caught up");
        var kept = await HostMarksAsync(host);
        Check(kept is not null && kept.Count == expected.Length && expected.All(pair => kept[pair.Item1] == pair.Item2), "the host's row lost A's kept marks");
        Check(a.Told.Count == 0, "a replacement of the marks was told");
        await Until(async () => await a.Device.Replica.ReadAsync(ISharedRows.ReplacedPrefix + ReadHereKey) is null, "the copy let go once the host held it");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS A fold of kept marks that waits for the host across a restart keeps its copy until the host holds it, so the write losing to another device's newer row loses none of them ({clock.ElapsedMilliseconds} ms)");
    }

    // A's offer of its saved marks to the upgraded host is sent and not answered, A makes a mark that waits behind it,
    // and A quits. In the next run the offer loses to B's row: what A keeps to fold in must hold the newer mark too,
    // which nothing else holds after the restart.
    private static async Task QueuedBehindOfferRestartAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer { KeepsNone = true };
        var puts = new SteeredPuts(host.Store);
        host.Serving = puts;
        using (var first = new Peer(host, root.Sub("a")))
        {
            await first.Device.ConnectedAsync(0);
            await first.Marks.EnsureLoadedAsync();
            first.Marks.Mark("messenger:x", At(10));
            first.Marks.Mark("messenger:w", At(2));
            await Within(first.Marks.Settled);
        }
        host.KeepsNone = false;
        using var b = new Peer(host, root.Sub("b"));
        await b.ReadyAsync();
        b.Marks.Mark("messenger:x", At(3));
        b.Marks.Mark("messenger:y", At(4));
        b.Marks.Mark("messenger:w", At(8));
        await b.SettledAsync("B's marks sent");
        puts.Fail = true;
        using (var second = new Peer(host, root.Sub("a")))
        {
            await second.Device.SyncedAsync();
            await Until(() => second.Lines.Has("^shared put failed"), "A's offer sent and not answered");
            await second.Marks.EnsureLoadedAsync();
            second.Marks.Mark("messenger:n", At(7));
            await Within(second.Marks.WriteNowAsync());
            Check(await second.Device.Replica.PendingCountAsync() == 2, "A's newer mark is not waiting behind the offer");
        }
        puts.Fail = false;
        // A starts again, and the offer is held at the host until the marks have been loaded: they then hold nothing of
        // their own to make again.
        var hold = puts.HoldPuts();
        using var a = new Peer(host, root.Sub("a"));
        await a.Device.SyncedAsync();
        await a.Marks.EnsureLoadedAsync();
        Check(a.Marks.Through("messenger:n") == At(7), "the newer mark waiting was not read");
        hold.TrySetResult();
        var expected = new[] { ("messenger:x", At(10)), ("messenger:y", At(4)), ("messenger:w", At(8)), ("messenger:n", At(7)) };
        await Until(() => Holds(a.Marks, expected) && Holds(b.Marks, expected), "both devices holding the folded marks and A's newer one");
        await a.SettledAsync("A's marks sent");
        await b.SettledAsync("B caught up");
        var kept = await HostMarksAsync(host);
        Check(kept is not null && kept.Count == expected.Length && expected.All(pair => kept[pair.Item1] == pair.Item2), "the host's row lost A's mark made behind the offer");
        Check(a.Told.Count == 0, "a replacement of the marks was told");
        await Until(async () => await a.Device.Replica.ReadAsync(ISharedRows.ReplacedPrefix + ReadHereKey) is null, "the copy let go once the host held it");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS An offer of saved marks that loses after a restart keeps the marks made behind it too, and folds them all into the other device's row ({clock.ElapsedMilliseconds} ms)");
    }

    // As WaitingFoldRestartAsync, but the waiting fold loses before anything follows the marks, and the replica stops
    // between letting the write go and taking the host's row, as a quit there would. The next run must not read A's own
    // words as the host's row: it reads the host's row back, and the copy is folded into it.
    private static async Task ConflictStoppedBeforeTakenAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer { KeepsNone = true };
        var puts = new SteeredPuts(host.Store);
        host.Serving = puts;
        using (var first = new Peer(host, root.Sub("a")))
        {
            await first.Device.ConnectedAsync(0);
            await first.Marks.EnsureLoadedAsync();
            first.Marks.Mark("messenger:x", At(10));
            first.Marks.Mark("messenger:w", At(2));
            await Within(first.Marks.Settled);
        }
        host.KeepsNone = false;
        using var b = new Peer(host, root.Sub("b"));
        await b.ReadyAsync();
        b.Marks.Mark("messenger:x", At(3));
        b.Marks.Mark("messenger:y", At(4));
        b.Marks.Mark("messenger:w", At(8));
        await b.SettledAsync("B's marks sent");
        using (var second = new Peer(host, root.Sub("a")))
        {
            await second.Device.SyncedAsync();
            await Until(async () => await second.Device.Replica.PendingCountAsync() == 0
                && await second.Device.Replica.ReadAsync(ISharedRows.ReplacedPrefix + ReadHereKey) is not null, "A's saved marks offered, lost and kept");
            puts.Fail = true;
            await second.Marks.EnsureLoadedAsync();
            await Until(async () => await second.Device.Replica.PendingCountAsync() == 1 && second.Lines.Has("^shared put failed"), "the fold waiting for the host");
        }
        puts.Fail = false;
        b.Marks.Mark("messenger:z", At(6));
        await b.SettledAsync("B's newer mark sent");
        // A starts again without loading the marks; the fold loses to B's newer row, and the replica stops before it
        // has taken that row.
        var protector = new FailingProtector();
        puts.Answered = () => protector.FailOnce(value => System.Text.Encoding.UTF8.GetString(value).Contains("messenger:z", StringComparison.Ordinal));
        using (var third = new Peer(host, root.Sub("a"), protector: protector))
            await Until(() => protector.Failures == 1 && third.Lines.Has("^shared replica error"), "the loss stopped before the host's row was taken");
        using var a = new Peer(host, root.Sub("a"));
        await a.ReadyAsync();
        var expected = new[] { ("messenger:x", At(10)), ("messenger:y", At(4)), ("messenger:w", At(8)), ("messenger:z", At(6)) };
        await Until(() => Holds(a.Marks, expected) && Holds(b.Marks, expected), "both devices holding the folded marks and B's newer one");
        await a.SettledAsync("A's marks sent");
        await b.SettledAsync("B caught up");
        var kept = await HostMarksAsync(host);
        Check(kept is not null && kept.Count == expected.Length && expected.All(pair => kept[pair.Item1] == pair.Item2), "the host's row lost A's kept marks");
        await Until(async () => await a.Device.Replica.ReadAsync(ISharedRows.ReplacedPrefix + ReadHereKey) is null, "the copy let go once the host held it");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS A write that loses and stops before the host's row is taken leaves that row to be read back, so the next run folds the kept marks into it ({clock.ElapsedMilliseconds} ms)");
    }

    // A load reads a waiting write that holds the copy, and that write is confirmed before the load has put the row in
    // place: the server holds the copy then, so it goes, nothing waits for a confirmation that has come already, and a
    // later row that let a mark go does not get it back.
    private static async Task ConfirmedDuringLoadAsync()
    {
        var copy = ISharedRows.ReplacedPrefix + ReadHereKey;
        var rows = new Rows { WaitingNow = true, HoldRead = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        rows.Values[ReadHereKey] = Marked(("messenger:x", At(10)), ("messenger:y", At(4)));
        rows.Values[copy] = Marked(("messenger:x", At(10)));
        var marks = new ReadHereMarks(new PrivateState(rows, new Tokens(LocalKey)), null, TimeSpan.Zero);
        var loading = marks.EnsureLoadedAsync();
        await Within(rows.Reading.Task);
        rows.Follower!.Confirmed(1, last: true);
        rows.HoldRead.TrySetResult();
        await Within(loading);
        Check(marks.Unconfirmed == 0, "the copy's seed waits for a confirmation that came during the load");
        await Within(marks.Settled);
        await Until(() => { lock (rows.Values) return !rows.Values.ContainsKey(copy); }, "the copy let go");
        var caught = await Within(rows.Follower!.CatchUpAsync(Marked(("messenger:y", At(4))), CancellationToken.None));
        Check(!caught.Wrote && marks.Through("messenger:x") is null, "a copy the server held was folded in again");
        Console.WriteLine("PASS A waiting write confirmed while the load reads it lets the copy go: nothing waits for it, and a row that let a mark go since does not get it back");
    }

    // After a restart the fold waits for the host and a new mark is written behind it. The fold is confirmed, not as
    // the row's last write: it carries the copy, so the copy goes then, and the new mark losing to a row that let a
    // copied mark go does not bring that one back.
    private static async Task CopyGoesWithAnEarlierConfirmationAsync()
    {
        var copy = ISharedRows.ReplacedPrefix + ReadHereKey;
        var rows = new Rows { WaitingNow = true, ConfirmWrites = false };
        rows.Values[ReadHereKey] = Marked(("messenger:x", At(10)), ("messenger:y", At(4)));
        rows.Values[copy] = Marked(("messenger:x", At(10)));
        var marks = new ReadHereMarks(new PrivateState(rows, new Tokens(LocalKey)), null, TimeSpan.Zero);
        await Within(marks.EnsureLoadedAsync());
        marks.Mark("messenger:n", At(7));
        await Within(marks.LastSave);
        rows.Follower!.Confirmed(1, last: false);
        await Until(() => { lock (rows.Values) return !rows.Values.ContainsKey(copy); }, "the copy let go with the confirmation of the write that carried it");
        var caught = await Within(rows.Follower!.CatchUpAsync(Marked(("messenger:y", At(4))), CancellationToken.None));
        Check(caught.Wrote && marks.Through("messenger:x") is null && marks.Through("messenger:n") == At(7), "a copied mark the server let go came back, or the new mark was lost");
        Console.WriteLine("PASS A copy goes with the confirmation of the waiting fold that carried it, even with a newer write behind it, so a row that let a copied mark go does not get it back");
    }

    // A protector that fails once, when armed, on a value it is told of: the replica's step that seals it stops there,
    // as a quit there would.
    private sealed class FailingProtector : IStateProtector
    {
        private Func<byte[], bool>? failOn;
        private int failures;
        public int Failures => Volatile.Read(ref failures);
        public void FailOnce(Func<byte[], bool> on) => Volatile.Write(ref failOn, on);
        public Task<byte[]> ProtectAsync(byte[] value)
        {
            if (Volatile.Read(ref failOn) is { } on && on(value) && Interlocked.CompareExchange(ref failOn, null, on) == on)
            {
                Interlocked.Increment(ref failures);
                throw new IOException("The process ended here.");
            }
            return Task.FromResult(value);
        }
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value);
    }

    // The host's puts of the read-here row as a check steers them: answered unavailable while `Fail` (the client keeps
    // the write for its next connection), held until the hold a check took is let go, and `Answered` run once after the
    // next one the host takes.
    private sealed class SteeredPuts(ISharedState inner) : ISharedState
    {
        private TaskCompletionSource? hold;
        public volatile bool Fail;
        public Action? Answered;
        public TaskCompletionSource HoldPuts()
        {
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref hold, held);
            return held;
        }
        public Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) => inner.SyncAsync(request, protocol, cancellationToken);
        public Task<StateGetResult> GetAsync(StateGetParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) => inner.GetAsync(request, protocol, cancellationToken);
        public async Task<StatePutResult> PutAsync(StatePutParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default)
        {
            if (!request.Writes.Any(write => write.Key == ReadHereKey)) return await inner.PutAsync(request, protocol, cancellationToken);
            if (Fail) throw new BackendException(BackendFailure.Unavailable, $"The host cannot take it now.");
            if (Volatile.Read(ref hold) is { } held) await held.Task.WaitAsync(cancellationToken);
            var result = await inner.PutAsync(request, protocol, cancellationToken);
            Interlocked.Exchange(ref Answered, null)?.Invoke();
            return result;
        }
    }

    // The fold seed outlasts the confirmation of a write sent before the restart while another of that run waits behind
    // it: the one sent goes again as it was, without the marks of the one behind, which the seed alone still holds
    // should that one lose. The row's last waiting write retires it.
    private static async Task SeedOutlastsAnEarlierWriteAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var rows = new Rows { SharesNow = false };
        rows.Values[ReadHereKey] = Marked(("messenger:a", At(2)), ("messenger:b", At(5)));
        var marks = new ReadHereMarks(new PrivateState(rows, new Tokens(LocalKey)), null, TimeSpan.Zero);
        await Within(marks.EnsureLoadedAsync());
        rows.SharesNow = true;
        // The write sent before the restart (a tag of that run) carried a only; the one with b waits behind it.
        rows.Follower!.Confirmed(1, last: false);
        // The one behind loses to another device's row: b is folded in from the seed.
        var caught = await Within(rows.Follower!.CatchUpAsync(Marked(("messenger:o", At(7))), CancellationToken.None));
        Check(caught.Wrote && marks.Through("messenger:b") == At(5) && marks.Through("messenger:o") == At(7), "a mark of the write behind the confirmed one was lost");
        await Within(marks.Settled);
        Check(rows.Written[^1].ContainsKey("messenger:b") && rows.Written[^1].ContainsKey("messenger:o"), "the fold was not written");

        // Confirmed as the row's last waiting write, the seed goes: another device's row that let b go since does not
        // get it back.
        rows = new Rows { SharesNow = false };
        rows.Values[ReadHereKey] = Marked(("messenger:b", At(5)));
        marks = new ReadHereMarks(new PrivateState(rows, new Tokens(LocalKey)), null, TimeSpan.Zero);
        await Within(marks.EnsureLoadedAsync());
        rows.SharesNow = true;
        rows.Follower!.Confirmed(1, last: true);
        caught = await Within(rows.Follower!.CatchUpAsync(Marked(("messenger:o", At(7))), CancellationToken.None));
        Check(!caught.Wrote && marks.Through("messenger:b") is null && marks.Through("messenger:o") == At(7), "a seed the server held was folded in again");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS The fold seed outlasts a confirmed write sent before the restart while another waits behind it, and goes with the row's last ({clock.ElapsedMilliseconds} ms)");
    }

    // ---- An abandon, and a reload at once ----

    // A's write loses to another device's row, and the marks cannot be brought to it (the catch-up fails), so the
    // replica abandons them. They are read again at once, before the replica has cleaned up after the abandon, and that
    // reload writes the mark it held over the row read: the recovery write. The cleanup drops only the abandoned work,
    // so the recovery write reaches the server.
    private static async Task AbandonThenReloadAsync()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"), adapter: true);
        await a.Device.SyncedAsync();
        // A's marks as the window holds them, over A's replica through the adapter.
        var adapter = a.Device.Adapter;
        var marks = a.Marks;
        await marks.EnsureLoadedAsync();
        marks.Mark("messenger:r1", At(1));
        await Within(marks.Settled);
        // Cut off, A reads another conversation; meanwhile another device writes the row.
        a.Cut();
        marks.Mark("messenger:r2", At(2));
        // Written here; the server cannot take it while A is cut off.
        await Within(marks.LastSave);
        await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(), [new SharedWrite(ReadHereKey, JsonSerializer.SerializeToElement(new Dictionary<string, DateTimeOffset>
        {
            ["messenger:r1"] = At(1), ["messenger:other"] = At(5),
        }))]));
        adapter.FailNextCatchUp(ReadHereKey);
        // The reload writes behind it: the step ends once that write has reached the replica, so the cleanup that
        // follows meets it.
        adapter.AfterNextAbandon(ReadHereKey, async () =>
        {
            var landed = adapter.Landed(ReadHereKey).Count;
            await marks.EnsureLoadedAsync();
            await Until(() => adapter.Landed(ReadHereKey).Count != landed, "the reload's write");
        });
        a.Mend();
        // The reload's write holds A's mark made again over the other device's row, and the server takes it.
        await Until(async () => await HostMarksAsync(host) is { } held && held.GetValueOrDefault("messenger:r2") == At(2) && held.GetValueOrDefault("messenger:other") == At(5),
            "the reload's recovery write on the host");
        await Within(marks.Settled);
        Check(marks.Through("messenger:r2") == At(2) && marks.Through("messenger:other") == At(5) && marks.Through("messenger:r1") == At(1) && marks.Unconfirmed == 0, "A's marks are not the host's");
        // It came that way, not by an ordinary catch-up: the catch-up failed, and the reload ran before the cleanup.
        Check(adapter.FailedCatchUps(ReadHereKey) == 1 && adapter.StepsAfterAbandon(ReadHereKey) == 1, "the abandon and the reload at once never happened");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.ElapsedMilliseconds} ms");
        Console.WriteLine($"PASS Marks abandoned and read again at once write the mark they held over the row read, and the replica's cleanup after the abandon leaves that recovery write to reach the host ({clock.ElapsedMilliseconds} ms)");
    }

    // The upgrade of a server, seen by two devices that both made marks before: merged, and nothing replaced or said.
    private static async Task QuietAsync()
    {
        using var root = new Folder();
        using var host = new TestServer { KeepsNone = true };
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.Device.ConnectedAsync(0);
        await b.Device.ConnectedAsync(0);
        await a.Marks.EnsureLoadedAsync();
        await b.Marks.EnsureLoadedAsync();
        a.Marks.Mark("messenger:x", At(10));
        b.Marks.Mark("messenger:y", At(20));
        b.Marks.Mark("messenger:x", At(5));
        await Within(Task.WhenAll(a.Marks.Settled, b.Marks.Settled));
        host.KeepsNone = false;
        host.Sever();
        var expected = new[] { ("messenger:x", At(10)), ("messenger:y", At(20)) };
        await Until(() => Holds(a.Marks, expected) && Holds(b.Marks, expected), "both devices holding both marks");
        await a.SettledAsync("A's marks sent");
        await b.SettledAsync("B's marks sent");
        var held = await HostMarksAsync(host);
        Check(held is { Count: 2 } && held["messenger:x"] == At(10) && held["messenger:y"] == At(20), "the host's row is not the merge");
        Check(a.Told.Count == 0 && b.Told.Count == 0 && !a.Lines.Has("^shared local replaced") && !b.Lines.Has("^shared local replaced"), "a replacement was told");
        // Only the choice's own rows make the choice look again: a mark changes another row of the same category.
        var looks = b.Shared.Refreshes;
        a.Marks.Mark("messenger:z", At(30));
        await Until(() => b.Marks.Through("messenger:z") == At(30), "A's mark on B");
        // Fixed: nothing signals that a mark did not make the choice look again.
        await Task.Delay(100);
        Check(b.Shared.Refreshes == looks, "a mark made the choice look again");
        a.Reading.Set(ReadService.Messenger, false);
        await Until(() => b.Shared.Refreshes > looks && !b.Reading.IsOn(ReadService.Messenger), "the choice's own row");
        Console.WriteLine("PASS Marks made on two devices before the host kept the row merge by the later moment when it does, with nothing replaced or said, and a mark does not make the private reading choice look again");
    }

    // ---- Three ways a receipt could still go out ----

    // Serves state.* but, once armed, returns the answer of the next state.put only when released: the write is
    // committed, the device does not know yet.
    private sealed class DelayedAck(ISharedState inner) : ISharedState
    {
        private volatile TaskCompletionSource? hold;
        private volatile TaskCompletionSource? armed;
        public void Arm() => hold = armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => hold?.TrySetResult();
        public Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) => inner.SyncAsync(request, protocol, cancellationToken);
        public Task<StateGetResult> GetAsync(StateGetParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) => inner.GetAsync(request, protocol, cancellationToken);
        public async Task<StatePutResult> PutAsync(StatePutParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default)
        {
            var result = await inner.PutAsync(request, protocol, cancellationToken);
            if (Interlocked.Exchange(ref armed, null) is { } held) await held.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    private static JsonElement Bool(bool value) => JsonSerializer.Deserialize<JsonElement>(value ? "true" : "false");

    // A's "off" is committed and its answer is late; A turns private on (queued behind it); another device commits
    // "off" at a later rev. The answer arrives: A's "on" is unconditional and must not be made conditional on the rev
    // that answer names, or it loses to the other device's and A is not private.
    private static async Task DelayedAckAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        var delayed = new DelayedAck(host.Store);
        host.Serving = delayed;
        using var a = new Peer(host, root.Sub("a"));
        await a.ReadyAsync();
        delayed.Arm();
        a.Reading.Set(ReadService.Messenger, false);
        await Until(() => HostChoiceAsync(host, ReadService.Messenger).GetAwaiter().GetResult() == false, "A's off committed");
        a.Reading.Set(ReadService.Messenger, true);
        await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(), [new SharedWrite(ChoiceKey(ReadService.Messenger), Bool(false))]));
        delayed.Release();
        await Until(() => HostChoiceAsync(host, ReadService.Messenger).GetAwaiter().GetResult() == true, "A's later private choice at the host");
        await a.SettledAsync("A's choice sent");
        Check(a.Reading.IsOn(ReadService.Messenger) && await HostChoiceAsync(host, ReadService.Messenger) == true);
        Console.WriteLine("PASS A write queued behind a conditional one is rebased onto its answer only when it is conditional itself: A's later private choice is not discarded by another device's off committed before the late answer");
    }

    // The replica takes a row that makes a service private while the look at the choice is waiting its turn (a write of
    // this device's holds the gate): the choice is private at once, not when the look gets to run. A look reads "not
    // private" and pauses; a newer private row arrives and is applied at once; the look then goes on. It must not put
    // "not private" back over the newer row, not even until the next look finishes (a receipt can go out in that time).
    private static async Task StaleLookAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        await a.ReadyAsync();
        a.Reading.Set(ReadService.Messenger, false);
        await a.SettledAsync("A's off sent");
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Shared.AfterRead = async () => { a.Shared.AfterRead = null; paused.TrySetResult(); await go.Task; };
        var look = a.Shared.RefreshAsync();
        await Within(paused.Task);
        // The other device's newer, private row reaches the replica while the look is paused with the older row.
        await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(), [new SharedWrite(ChoiceKey(ReadService.Messenger), Bool(true))]));
        await Until(() => a.Reading.IsOn(ReadService.Messenger), "the private row applied at once");
        var wentOff = false;
        a.Reading.Changed += (_, _) => { if (!a.Reading.IsOn(ReadService.Messenger)) wentOff = true; };
        go.SetResult();
        await look;
        // Fixed: nothing signals that the older look did not apply its row.
        await Task.Delay(150);
        Check(!wentOff, "an older look put \"not private\" back over a newer private row");
        Check(a.Reading.IsOn(ReadService.Messenger) && await HostChoiceAsync(host, ReadService.Messenger) == true);
        Console.WriteLine("PASS A look that read \"not private\" and was paused while a newer private row was applied does not put \"not private\" back: the row taken invalidates it");
    }

    // Serves state.* but, once armed, holds the next state.put before it reaches the server: the device's write is
    // queued and sent, and not yet taken.
    private sealed class HoldsPut(ISharedState inner) : ISharedState
    {
        private volatile TaskCompletionSource? hold;
        public volatile bool Entered;
        public void Arm() { Entered = false; hold = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        public void Release() => hold?.TrySetResult();
        public Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) => inner.SyncAsync(request, protocol, cancellationToken);
        public Task<StateGetResult> GetAsync(StateGetParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) => inner.GetAsync(request, protocol, cancellationToken);
        public async Task<StatePutResult> PutAsync(StatePutParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default)
        {
            if (hold is { } held) { Entered = true; await held.Task.WaitAsync(cancellationToken); }
            return await inner.PutAsync(request, protocol, cancellationToken);
        }
    }


    // A, cut off, chooses "not private" (a write conditional on the server's row, pending); another device commits
    // "private" at a newer rev; A reconnects. The replica takes the new row during its sync with its own write still
    // pending, and A's own write has not been answered yet (held here). Once the choice is read again A is private, and
    // a conversation it opens in that time sends no receipt: the other device's newer choice forbids it, and A's older
    // off is about to lose.
    private static async Task PendingOffDoesNotHideNewerPrivateAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        var holds = new HoldsPut(host.Store);
        host.Serving = holds;
        using var a = new Peer(host, root.Sub("a"));
        await a.ReadyAsync();
        holds.Arm();
        a.Cut();
        await Until(() => !a.Device.Client.IsConnected, "A cut off");
        a.Reading.Set(ReadService.Messenger, false);
        Check(!a.Reading.IsOn(ReadService.Messenger), "A's own off was not shown");
        await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(), [new SharedWrite(ChoiceKey(ReadService.Messenger), Bool(true))]));
        a.Mend();
        // The sync has settled and A's write is on its way (held): the choice is read from the rows again.
        await Until(() => holds.Entered && a.Shared.SourceWord == "rows", "A's connection settled with its own off still unanswered");
        // Fixed: nothing signals that the held private row was not hidden afterwards.
        await Task.Delay(200);
        Check(a.Reading.IsOn(ReadService.Messenger), "A's own pending off hid another device's newer private row");
        await a.Gate.MarkReadAsync("messenger:x", "m1");
        Check(a.Service.Reads == 0, "a receipt went out while a newer private row was held and A's own off was pending");
        holds.Release();
        await a.SettledAsync("A's off answered");
        Check(a.Reading.IsOn(ReadService.Messenger) && await HostChoiceAsync(host, ReadService.Messenger) == true, "A's older off won");
        Console.WriteLine("PASS A pending \"not private\" write does not hide another device's newer private row: once the choice is read again it is private, a read in the meantime sends no receipt, and A's off loses");
    }

    // The same, and then the connection drops (and the app restarts) before A's off is answered: the next sync starts
    // after the newer row and does not send it again, and the row the replica holds is still A's own off. A is private
    // all the same, and can still choose "not private" on purpose afterwards.
    private static async Task PendingOffSurvivesAReconnectAndARestartAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        var holds = new HoldsPut(host.Store);
        host.Serving = holds;
        var a = new Peer(host, root.Sub("a"));
        try
        {
            await a.ReadyAsync();
            holds.Arm();
            a.Cut();
            await Until(() => !a.Device.Client.IsConnected, "A cut off");
            a.Reading.Set(ReadService.Messenger, false);
            await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(), [new SharedWrite(ChoiceKey(ReadService.Messenger), Bool(true))]));
            a.Mend();
            await Until(() => holds.Entered && a.Shared.SourceWord == "rows", "A's connection settled with its own off unanswered");
            // Fixed: nothing signals that the newer private row was not hidden afterwards.
            await Task.Delay(200);
            Check(a.Reading.IsOn(ReadService.Messenger), "the newer private row was not applied");
            // The connection drops before the answer, and comes back: the server's row is not sent again.
            holds.Arm();
            a.Cut();
            await Until(() => !a.Device.Client.IsConnected, "A cut off again");
            a.Mend();
            await Until(() => holds.Entered && a.Shared.SourceWord == "rows", "A's second connection settled with its own off unanswered");
            // Fixed: nothing signals that the reconnect did not forget the newer private row.
            await Task.Delay(200);
            Check(a.Reading.IsOn(ReadService.Messenger), "a new connection forgot the newer private row");
            await a.Gate.MarkReadAsync("messenger:x", "m1");
            Check(a.Service.Reads == 0, "a receipt went out after a reconnect while A's own off was pending");

            // The app restarts with the write still unanswered.
            holds.Arm();
            a.Dispose();
            a = new Peer(host, root.Sub("a"));
            await Until(() => holds.Entered && a.Shared.SourceWord == "rows", "the restarted A settled with its own off unanswered");
            // Fixed: nothing signals that the restart did not forget the newer private row.
            await Task.Delay(200);
            Check(a.Reading.IsOn(ReadService.Messenger), "a restart forgot the newer private row");
            await a.Gate.MarkReadAsync("messenger:x", "m1");
            Check(a.Service.Reads == 0, "a receipt went out after a restart while A's own off was pending");

            // The person can still turn it off on purpose, and it stays off.
            a.Reading.Set(ReadService.Messenger, false);
            // Fixed: nothing signals that a deliberate off was not undone.
            await Task.Delay(300);
            Check(!a.Reading.IsOn(ReadService.Messenger), "a deliberate off was undone by the row it had already seen");
            holds.Release();
            await Until(() => HostChoiceAsync(host, ReadService.Messenger).GetAwaiter().GetResult() == false, "the deliberate off at the host");
            await a.SettledAsync("A's deliberate off sent");
            // Fixed: nothing signals that a deliberate off was not undone after it was sent.
            await Task.Delay(200);
            Check(!a.Reading.IsOn(ReadService.Messenger), "a deliberate off did not stay off");
            Console.WriteLine("PASS A newer private row passed over while A's own off was pending is still private after the connection drops and after a restart, and a deliberate off afterwards stays off");
        }
        finally { a.Dispose(); }
    }

    // A closes with its own "off" still pending; B turns private on while A is closed; A's first sync after the restart
    // is the first it sees of that row, before the choice has settled and registered a watcher. What the server said
    // must be kept all the same, so that once the choice settles it is private while A's put awaits its answer, and a
    // conversation opened then sends no receipt.
    private static async Task NewerPrivateFirstSeenAfterARestartAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        var holds = new HoldsPut(host.Store);
        host.Serving = holds;
        var a = new Peer(host, root.Sub("a"));
        try
        {
            await a.ReadyAsync();
            holds.Arm();
            a.Cut();
            await Until(() => !a.Device.Client.IsConnected, "A cut off");
            a.Reading.Set(ReadService.Messenger, false);
            // A closes while its "off" is pending and the server has not heard it; only now does B turn private on.
            a.Dispose();
            await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(), [new SharedWrite(ChoiceKey(ReadService.Messenger), Bool(true))]));

            holds.Arm();
            a = new Peer(host, root.Sub("a"));
            await Until(() => holds.Entered && a.Shared.SourceWord == "rows", "the restarted A settled with its own off unanswered");
            // Fixed: nothing signals that the restart did not forget the newer private row.
            await Task.Delay(200);
            Check(a.Reading.IsOn(ReadService.Messenger), "a newer private row first seen after a restart was forgotten while A's own off was pending");
            await a.Gate.MarkReadAsync("messenger:x", "m1");
            Check(a.Service.Reads == 0, "a receipt went out after a restart while a newer private row was held and A's own off was pending");
            holds.Release();
            await a.SettledAsync("A's off answered");
            Console.WriteLine("PASS A newer private row first seen in the first sync after a restart, while A's own off is pending, is private once the choice settles and no receipt goes out before A's put is answered");
        }
        finally { a.Dispose(); }
    }

    private static async Task ImmediatePrivateAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        a.Reading.Set(ReadService.Messenger, false);
        await a.SettledAsync("A's off sent");
        await Until(() => !b.Reading.IsOn(ReadService.Messenger), "A's off on B");
        // B's writes are held: its gate is taken, and every look waits behind it.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Shared.Writer = async (_, _, _, _) => { entered.TrySetResult(); await release.Task; };
        b.Reading.Set(ReadService.Instagram, false);
        await Within(entered.Task);
        // A turns Messenger private; B's replica takes the row. The look cannot run yet.
        a.Reading.Set(ReadService.Messenger, true);
        await Until(() => b.Reading.IsOn(ReadService.Messenger), "A's private choice on B while its look waits");
        Check(!b.Reading.IsOn(ReadService.Instagram), "B's own change was undone");
        await b.Gate.MarkReadAsync("messenger:x", "m1");
        Check(b.Service.Reads == 0, "a receipt went out after the replica held the private row");
        release.SetResult();
        await Until(() => b.Reading.IsOn(ReadService.Messenger), "settled");
        Console.WriteLine("PASS A move toward private is applied the moment the replica takes the row, before the look at the choice gets its turn: a read after that sends no receipt");
    }

    // A device that has shared the choice cannot know it from a server without the store: private for every
    // service, whatever it saved or last read.
    private static async Task SharedBeforeAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Peer(host, root.Sub("a"));
        using var b = new Peer(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        b.Reading.Set(ReadService.Messenger, false);
        await b.SettledAsync("B's off sent");
        await Until(() => !a.Reading.IsOn(ReadService.Messenger), "B's off on A");
        Check(!b.LocalChoice.Contains(ReadService.Messenger), "B's saved choice has Messenger off");
        // B is offline; A turns Messenger private; the server loses its store and B reconnects to it.
        b.Cut();
        a.Reading.Set(ReadService.Messenger, true);
        await a.SettledAsync("A's private choice sent");
        host.KeepsNone = true;
        host.Sever();
        b.Mend();
        await Until(() => b.Shared.SourceWord == "files", "B on the host without the store");
        Check(b.AllPrivate, "B resumed its old off without the store");
        await b.Gate.MarkReadAsync("messenger:x", "m1");
        Check(b.Service.Reads == 0, "a receipt went out from a device that cannot know the shared choice");
        // The person can still read normally: turn it off again, which is saved here and sticks.
        b.Reading.Set(ReadService.Messenger, false);
        // Fixed: nothing signals that an explicit off was not undone.
        await Task.Delay(100);
        await b.Shared.RefreshAsync();
        Check(!b.Reading.IsOn(ReadService.Messenger) && !b.LocalChoice.Contains(ReadService.Messenger) && b.Reading.IsOn(ReadService.Instagram), "an explicit off was not kept");
        await b.Gate.MarkReadAsync("messenger:x", "m2");
        Check(b.Service.Reads == 1);
        // The store again: the shared choice is the rows' (A's private choice, over B's off chosen against an older
        // row).
        host.KeepsNone = false;
        host.Sever();
        await Until(() => b.Shared.SourceWord == "rows" && b.Reading.IsOn(ReadService.Messenger), "the shared choice back");
        Check(await HostChoiceAsync(host, ReadService.Messenger) == true);
        // A device that never shared keeps its own saved choice there (OlderHostAsync).
        Console.WriteLine("PASS A device that has shared the choice is private for every service on a server without the store (its saved choice and last rows are not the shared choice); turning a service off there is kept, and the rows rule again once it keeps them");
    }

    // ---- In process, nothing changes ----

    private sealed class Store : IPrivateStateStore
    {
        public readonly Dictionary<string, byte[]> Values = [];
        public int Writes;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { lock (Values) { Values[key] = value; Writes++; } return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (Values) Values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. Values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]);
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static string Clean(string path) =>
        Regex.Replace(File.ReadAllText(Path.Combine(RepositoryRoot(), path.Replace('/', Path.DirectorySeparatorChar))), "//[^\\r\\n]*", "");

    private static async Task InProcessAsync()
    {
        // The marks over a store that shares nothing (state.db, in process and under the loopback): the same row,
        // written whole, with no tag and nothing kept.
        var store = new Store();
        var state = new PrivateState(store, new Tokens(LocalKey));
        var reading = new PrivateReading([ReadService.Messenger]);
        var marks = new ReadHereMarks(state, reading, TimeSpan.FromMilliseconds(10));
        Check(state.Shared is null);
        marks.Mark("messenger:early", At(1));
        await marks.EnsureLoadedAsync();
        marks.Mark("messenger:x", At(10));
        marks.Mark("messenger:y", At(20));
        marks.Mark("messenger:x", At(5));
        marks.Settle([Read("messenger:y") with { LastActivity = At(20) }]);
        await Within(marks.Settled);
        var expected = new Dictionary<string, DateTimeOffset> { ["messenger:early"] = At(1), ["messenger:x"] = At(10) };
        Check(JsonSerializer.SerializeToUtf8Bytes(expected).AsSpan().SequenceEqual(store.Values[ReadHereKey]), "the row is not what it always was");
        Check(marks.Unconfirmed == 0 && marks.Wants("messenger:z") && !marks.Wants("instagram:z"));
        marks.Forget(id => id.EndsWith("early", StringComparison.Ordinal));
        await Within(marks.Settled);
        Check(JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(store.Values[ReadHereKey])!.Keys.Single() == "messenger:x");

        // The choice: PrivateReading as it was made, saved by the saver it was given, never followed by anything.
        List<ReadService>? saved = null;
        var choice = new PrivateReading([ReadService.Instagram], null, services => saved = [.. services]);
        choice.Set(ReadService.Messenger, true);
        Check(saved is not null && saved.Order().SequenceEqual(new[] { ReadService.Messenger, ReadService.Instagram }.Order()) && !choice.Followed && choice.IsOn(ReadService.Messenger));

        // The wiring: the in-process app starts the choice from the saved one and saves a change there; only a client
        // of a server (LocalRequested) starts private for every service and hands the choice to SharedPrivateReading,
        // which only ClientPortRegistrations.AddLocal makes and only StartLocalProtocol starts.
        var app = Clean("src/MessageLink.App/App.xaml.cs");
        Check(app.Contains("new PrivateReading(LocalRequested ? PrivateReading.All : MessageLink.App.Services.AppPreferences.PrivateReading,") && app.Contains("services => MessageLink.App.Services.AppPreferences.PrivateReading = [.. services]"));
        Check(app.Contains("if (!LocalRequested) reading.LogState(\"launch\");") && app.Contains("if (reading.Followed) return;"));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories).Where(path => !path.Contains("\\obj\\") && !path.Contains("\\bin\\")))
        {
            var text = Clean(Path.GetRelativePath(RepositoryRoot(), file));
            var name = Path.GetFileName(file);
            if (name is "SharedPrivateReading.cs" or "ClientPortRegistrations.cs" or "App.Protocol.cs" or "PrivateReading.cs") continue;
            Check(!Regex.IsMatch(text, "\\bSharedPrivateReading\\b") && !Regex.IsMatch(text, "\\.Follow\\(\\s*\\w+\\s*\\)"), name + " names the shared choice");
        }
        var local = Clean("src/MessageLink.App/Services/ClientPortRegistrations.cs");
        var start = Clean("src/MessageLink.App/App.Protocol.cs");
        Check(Regex.IsMatch(local, "AddLocal[\\s\\S]*new SharedPrivateReading\\(") && !Regex.IsMatch(local.Split("public static WindowClient AddLocal")[0], "SharedPrivateReading"));
        Check(Regex.IsMatch(start, "StartLocalProtocol\\(IServiceProvider provider\\)\\s*\\{\\s*if \\(!LocalRequested\\) return;[\\s\\S]*GetRequiredService<SharedPrivateReading>\\(\\)"));
        Console.WriteLine("PASS In process nothing changes: the marks are written whole to the store they always had (the same row, nothing kept), the choice is saved by the saver it was made with, the app starts it from the saved choice, and the shared choice exists only in a client of a server");
    }
}
