using System.Runtime.CompilerServices;
using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

// The server's view of its shared space (SharedSpaceView): the profile comes from the store, rows are named by id, and nothing stored changes. Rows written the
// way each feature wrote them before the view read back through it unchanged, and the view writes the same keys and bytes. A real store on a scratch folder;
// no server is stood up.
internal static class SharedSpaceViewChecks
{
    private const string Key = "google-direct:synthetic-view";
    private const string OtherKey = "google-direct:synthetic-other";
    private static readonly string Profile = NotificationIdentity.ProfileOf(Key)!;
    private static readonly string Other = NotificationIdentity.ProfileOf(OtherKey)!;
    private static readonly DateTimeOffset At = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await EarlierRowsAsync();
        await ProfileAsync();
        await CompareAndSetAsync();
        await LabelsAsync();
        Console.WriteLine("4 shared-space view checks passed.");
    }

    // Each feature's rows as it wrote them before the view (its own key, System.Text.Json's or the snooze files'
    // bytes): read through the view they are the same values and bytes, another profile's rows and the in-process
    // whole-list rows are passed over, and a write through the view keeps the old key and bytes.
    private static async Task EarlierRowsAsync()
    {
        using var space = new Space();
        var store = space.Attach(Profile);
        var send = new ScheduledSend("sched-a", "messenger:chat", "Synthetic words", At.AddHours(1), At);
        var repeat = new RepeatingSend("rep-a", "hermes:mltest", "Morning brief", RepeatRule.Weekdays, 7 * 60, At, At.AddDays(1));
        var outbox = new SharedUnsettledSend("op-a", "messenger:chat", null, UnsettledStates.Unknown, At, RecordedAt: At);
        var snooze = new ChatSnooze(Other, "gm:snoozed", At.AddDays(2));
        await store.WriteOwnBatchAsync([
            (SharedCategories.KeyOf(Profile, SharedCategories.Scheduled, send.Id), JsonSerializer.SerializeToUtf8Bytes(send)),
            (SharedCategories.KeyOf(Other, SharedCategories.Scheduled, "sched-other"), JsonSerializer.SerializeToUtf8Bytes(send with { Id = "sched-other" })),
            (SharedCategories.KeyOf(Profile, SharedCategories.Scheduled, SharedCategories.ScheduledLegacyRow), JsonSerializer.SerializeToUtf8Bytes(new[] { send })),
            (SharedCategories.KeyOf(Profile, SharedCategories.Repeat, repeat.Id), JsonSerializer.SerializeToUtf8Bytes(repeat)),
            (SharedCategories.KeyOf(Profile, SharedCategories.Refused, outbox.OperationId), JsonSerializer.SerializeToUtf8Bytes(outbox)),
            (SharedRows.SnoozeKey(Other, snooze.ChatId), SharedRows.SnoozeValue(snooze)),
        ]);
        var scheduled = await store.View<ScheduledSend>(SharedCategories.Scheduled, item => item is { Id.Length: > 0, ChatId.Length: > 0 } ? item.Id : null,
            ServerScheduledSends.RowValue, ScheduledRowJson.ReadSaved).FiledAsync();
        var rows = await scheduled!.RowsAsync();
        Check(rows is [{ Id: "sched-a" }], "a scheduled row, alone of its profile");
        var only = rows[0];
        Check(only.Bytes.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(send)) && only.Value.Text == send.Text && only.Rev > 0, "a scheduled row reads back as it was");
        Check(await scheduled.RevAsync("sched-a") == only.Rev && await scheduled.RevAsync("none") == 0, "a row's rev");
        var repeats = await (await store.View<RepeatingSend>(SharedCategories.Repeat, item => item.Id).FiledAsync())!.RowsAsync();
        Check(repeats is [{ Value: var readRepeat }] && readRepeat == repeat, "a repeat reads back as it was");
        var unsettled = await (await ServerUnsettledSends.Rows(store).FiledAsync())!.RowsAsync();
        Check(unsettled is [{ Value: var readOutbox }] && readOutbox == outbox, "an unsettled send reads back as it was");
        var snoozes = store.View<ChatSnooze>(SharedCategories.Snooze, item => item.ChatId, SharedRows.SnoozeValue, value => SharedRows.ReadSnooze(value));
        Check((await snoozes.Under(Other).ReadAsync(snooze.ChatId))?.Value == snooze && (await snoozes.EveryProfileAsync()).SequenceEqual([snooze]),
            "a snooze reads back under the profile its client gave");

        // Written through the view: the key and the bytes each feature wrote itself.
        var changed = send with { Text = "Other synthetic words" };
        Check(await scheduled.WriteAsync([(changed.Id, changed)], pin: true) > 0, "a write commits");
        Check((await store.ReadLiveAsync(SharedCategories.KeyOf(Profile, SharedCategories.Scheduled, changed.Id)))!.SequenceEqual(ServerScheduledSends.RowValue(changed)),
            "a write keeps the old key and bytes");
        var later = snooze with { Until = At.AddDays(3) };
        await snoozes.Under(Other).WriteAsync([(later.ChatId, later)]);
        Check((await store.ReadLiveAsync(SharedRows.SnoozeKey(Other, later.ChatId)))!.SequenceEqual(SharedRows.SnoozeValue(later)), "a snooze keeps its file's bytes");
        // A delete of a row that is not there commits nothing.
        Check(await scheduled.WriteAsync([("none", null)]) == 0 && await scheduled.WriteAsync([(changed.Id, null)]) > 0 && (await scheduled.RowsAsync()).Count == 0,
            "a delete");
        Console.WriteLine("PASS Shared-space view: rows written before it read back the same, another profile's and the whole-list rows are passed over, and a write keeps the old key and bytes");
    }

    // The profile is the store's: the one it was attached with, or its space key's (the live key until a first write
    // pins it, then the pinned one). A store no server has attached says nothing rather than "no profile".
    private static async Task ProfileAsync()
    {
        using var space = new Space();
        var bare = space.Store;
        var view = bare.View<RepeatingSend>(SharedCategories.Repeat, item => item.Id);
        Check(await Throws<InvalidOperationException>(() => view.FiledAsync()), "an unattached store names no profile");
        var live = new StateImportChecks.Live(null);
        bare.AttachSpace(null, live);
        Check(await view.FiledAsync() is null, "nothing signed in and nothing pinned: no profile");
        live.Key = Key;
        var filed = await view.FiledAsync();
        Check(filed?.Profile == Profile, "the live key's profile before a pin");
        await filed!.WriteAsync([("rep-a", new RepeatingSend("rep-a", "hermes:mltest", "Brief", RepeatRule.Weekdays, 420, At, At))], pin: true);
        live.Key = OtherKey;
        Check((await view.FiledAsync())?.Profile == Profile && (await (await view.FiledAsync())!.RowsAsync()).Count == 1, "the pinned key's profile after a write pinned it");
        // Every server write is a commit the store's watchers hear, as a put is.
        var heard = 0;
        bare.Committed += (_, _) => heard++;
        await filed.WriteAsync([("rep-a", null)]);
        Check(heard == 1, "a host write is heard as a commit");
        Console.WriteLine("PASS Shared-space view: the profile is the store's, the live key's until a write pins it and the pinned one after, and a host write is a commit");
    }

    // A write held to a rev: 0 creates only, any other holds only at that rev; one that does not hold keeps nothing.
    private static async Task CompareAndSetAsync()
    {
        using var space = new Space();
        var store = space.Attach(Profile);
        var filed = (await store.View<LabelBook>(SharedCategories.Labels).FiledAsync())!;
        var first = LabelBook.Of([new("w", "Work", "red")], []);
        Check(await filed.WriteIfAsync(SharedCategories.LabelsRow, first, 0), "created at 0");
        var created = (await filed.ReadAsync(SharedCategories.LabelsRow))!;
        Check(!await filed.WriteIfAsync(SharedCategories.LabelsRow, new LabelBook(), 0), "0 creates only");
        Check(!await filed.WriteIfAsync(SharedCategories.LabelsRow, new LabelBook(), created.Rev + 7), "another rev does not hold");
        Check((await filed.ReadAsync(SharedCategories.LabelsRow))!.Rev == created.Rev, "a write that did not hold kept nothing");
        Check(await filed.WriteIfAsync(SharedCategories.LabelsRow, new LabelBook(), created.Rev), "the rev it was read at holds");
        // A category's one row is kept only under the profile it is filed under; a key of another profile's is refused.
        Check(await Throws<ArgumentException>(() => store.WriteOwnBatchAsync([(SharedCategories.KeyOf(Other, SharedCategories.Labels, SharedCategories.LabelsRow), "{}"u8.ToArray())],
            filedUnder: Profile)), "another profile's book is refused");
        // A writer that read the profile before the space was filed under another keeps nothing under the old one, as a
        // put is refused.
        var current = Profile;
        store.Attach(null, _ => Task.FromResult<string?>(current));
        var stale = (await store.View<LabelBook>(SharedCategories.Labels).FiledAsync())!;
        current = Other;
        var before = (await stale.ReadAsync(SharedCategories.LabelsRow))!.Rev;
        Check(await Throws<ArgumentException>(() => stale.WriteIfAsync(SharedCategories.LabelsRow, first, before)) && (await stale.ReadAsync(SharedCategories.LabelsRow))!.Rev == before,
            "a book filed under a profile the space no longer files under is refused");

        // On a space nothing has pinned yet, a write that does not hold pins nothing; and only such a write, not the
        // server's own rows, gives private reading's defaults.
        using var fresh = new Space();
        var live = new StateImportChecks.Live(Key);
        fresh.Store.AttachSpace(null, live);
        fresh.Store.GiveReadingDefaults();
        var book = (await fresh.Store.View<LabelBook>(SharedCategories.Labels).FiledAsync())!;
        Check(!await book.WriteIfAsync(SharedCategories.LabelsRow, first, 1), "a write held to a rev the row is not at");
        live.Key = OtherKey;
        Check((await fresh.Store.View<LabelBook>(SharedCategories.Labels).FiledAsync())?.Profile == Other, "a write that did not hold pinned the space");
        live.Key = Key;
        var repeats = (await fresh.Store.View<RepeatingSend>(SharedCategories.Repeat, item => item.Id).FiledAsync())!;
        await repeats.WriteAsync([("rep-a", new RepeatingSend("rep-a", "hermes:mltest", "Brief", RepeatRule.Weekdays, 420, At, At))], pin: true);
        Check(await fresh.Store.ReadLiveAsync(SharedCategories.PrivateReadingKey(Profile, SharedCategories.PrivateReadingWords[0])) is null, "the host's own row gives no defaults");
        // Held to a rev is not the same as written as a client would: the host's own row held to one gives none either.
        await fresh.Store.WriteOwnBatchAsync([(SharedCategories.KeyOf(Profile, SharedCategories.Repeat, "rep-b"),
            JsonSerializer.SerializeToUtf8Bytes(new RepeatingSend("rep-b", "hermes:mltest", "Brief", RepeatRule.Weekdays, 420, At, At)))], pin: true, ifRevs: [0]);
        Check(await fresh.Store.ReadLiveAsync(SharedCategories.PrivateReadingKey(Profile, SharedCategories.PrivateReadingWords[0])) is null, "the host's own row held to a rev gives no defaults");
        Check(await book.WriteIfAsync(SharedCategories.LabelsRow, first, 0)
            && await fresh.Store.ReadLiveAsync(SharedCategories.PrivateReadingKey(Profile, SharedCategories.PrivateReadingWords[0])) is { } off && off.SequenceEqual("false"u8.ToArray()),
            "a client's row written by the host gives them, as a put does");
        Console.WriteLine("PASS Shared-space view: a write held to a rev creates only at 0, holds only at the rev it was read at, keeps and pins nothing when it does not, is refused under a stale profile, and alone gives private reading's defaults");
    }

    // The labels' book as a client's state.put writes it reads back through the view as the same book, and the server's
    // write is the bytes a put would keep.
    private static async Task LabelsAsync()
    {
        using var space = new Space();
        var store = space.Attach(Profile);
        var key = SharedCategories.KeyOf(Profile, SharedCategories.Labels, SharedCategories.LabelsRow);
        var book = LabelBook.Of([new("w", "Work", "red")], new() { ["gm:one"] = ["w"] });
        var put = await store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(), [new SharedWrite(key, JsonSerializer.SerializeToElement(book), 0)]));
        Check(put.Results.Single().Status == SharedWriteStatus.Written, "a client's put");
        var filed = (await store.View<LabelBook>(SharedCategories.Labels).FiledAsync())!;
        var read = (await filed.ReadAsync(SharedCategories.LabelsRow))!;
        Check(read.Rev == put.Rev && read.Bytes.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(book)) && read.Value.SameAs(book),
            "a client's book reads back the same");
        var written = book.Copy();
        Check(written.Replace("w", label => label with { Name = "Job" }) == true, "the rename to write");
        Check(await filed.WriteIfAsync(SharedCategories.LabelsRow, written, read.Rev), "the host's write");
        Check((await store.ReadLiveAsync(key))!.SequenceEqual(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.SerializeToElement(written).GetRawText())),
            "the host keeps the bytes a put of the same book keeps");
        Console.WriteLine("PASS Shared-space view: a client's label book reads back the same, and the host's write keeps the bytes a put would");
    }

    private sealed class Space : IDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "messages-view-" + Guid.NewGuid().ToString("N"));
        public SharedStateStore Store { get; }

        public Space()
        {
            Directory.CreateDirectory(folder);
            Store = new SharedStateStore(Path.Combine(folder, SharedStateStore.FileName), new ProtocolTransportChecks.ClientProtector());
        }

        public SharedStateStore Attach(string profile)
        {
            Store.Attach(null, _ => Task.FromResult<string?>(profile));
            return Store;
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    private static async Task<bool> Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); return false; }
        catch (T) { return true; }
    }

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Shared-space view assertion failed (line {line}): {what}");
    }
}
