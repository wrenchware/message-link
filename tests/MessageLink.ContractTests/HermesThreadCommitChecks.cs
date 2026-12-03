using System.Runtime.CompilerServices;
using MessageLink.App.Services.Hermes;
using MessageLink.Core.Services;
using static HermesChecks;

// The Hermes thread commit: every change to a Hermes thread is saved, then held in memory, then told to clients from
// what it changed. A change put in memory first would let a failed save leave the thread changed here and unchanged
// on disk: a read mark clients see move and a restart moves back, a session the saved thread never had.
internal static class HermesThreadCommitChecks
{
    public static async Task RunAsync()
    {
        await ToldAsync();
        await DeclinedAsync();
        await FailedSaveAsync();
        await RemovedProfileAsync();
        await FilesAsync();
        await DeleteFilesAsync();
        await FillAsync();
        await OpenAsync();
        await ClosedBookAsync();
        await BackendFailedSaveAsync();
        await OpenRunUnsavedAsync();
        await ReadAgainUnsavedAsync();
        await BusySaveAsync();
        Console.WriteLine("PASS Hermes thread commit: saved, then held, then told from what changed; a failed or declined change leaves everything as it was");
    }

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesThreadCommitChecks.cs:{line} {what}");
    }

    private const string Chat = "hermes:mltest";

    private static async Task Until(Func<Task<bool>> condition, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!await condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(4)) throw new TimeoutException("Waited too long for " + what);
            await Task.Delay(5);
        }
    }

    // A save while another process has the thread file open for a moment (an indexer, a backup, a second store reading
    // it) is tried again before it is refused. Refused at once, the request's save would end the turn as uncertain and
    // close the request while Hermes still waits on it.
    private static async Task BusySaveAsync()
    {
        await using var rig = await Rig.StartAsync();
        // Long enough that the file is let go well before the second try.
        rig.Store.RetryDelay = TimeSpan.FromSeconds(1);
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => [FakeHermes.Delta("I'll clean up."), "HOLD", HermesApprovalChecks.Request(), "STALL"];
        await rig.Backend.SendTextAsync(Chat, "clean up");
        await Until(async () => (await rig.MessagesAsync()).Any(m => !m.IsOutgoing && m.Text == "I'll clean up."), "the words before the request");
        rig.Log.Clear();
        using (new FileStream(Path.Combine(rig.Root, "threads", "mltest.protected"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            rig.Hermes.HoldBeforeEnd.SetResult();
            await Until(() => Task.FromResult(rig.Log.Any(l => l.StartsWith("hermes store busy file=thread step=replace outcome=retry", StringComparison.Ordinal))),
                "a save finding the file open");
        }
        string? card = null;
        await Until(async () => (card = (await rig.MessagesAsync()).LastOrDefault(m => m.Type == "approval")?.Id) is not null, "the request in the thread");
        await Until(async () => (await rig.SavedAsync())!.Messages.Any(m => m.Id == card), "the request saved");
        var saved = (await rig.SavedAsync())!;
        Check(saved.Messages.Single(m => m.Id == card).Approval?.State == MessageLink.Core.Messaging.AgentApprovalStates.Pending
            && (await rig.Backend.ResolveMessageAsync(Chat, card!)).Approval?.State == MessageLink.Core.Messaging.AgentApprovalStates.Pending, "the request did not stay pending");
        Check(saved.Messages.Single(m => m.Outgoing) is { State: HermesMessageState.Sent, Run.Id: not null }, "the turn did not go on");
    }

    /// <summary>A commit over its own folder, with what it told kept in order and the profiles counted as set
    /// up.</summary>
    private sealed class Bench : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-hermes-commit-" + Guid.NewGuid().ToString("N"));
        public Protector Sealer { get; } = new();
        public List<RealtimeEvent> Told { get; } = [];
        public HashSet<string> SetUp { get; } = new(StringComparer.Ordinal) { "mltest" };
        public HermesStore Store { get; }
        public HermesThreadCommit Commit { get; }

        public Bench()
        {
            Store = new HermesStore(Root, Sealer);
            Commit = new HermesThreadCommit(Store, SetUp.Contains, profile => new HermesThread(profile, "session-new", []), change => { lock (Told) Told.Add(change); }, TimeProvider.System, _ => { });
        }

        public string MediaPath(string id) => Path.Combine(Root, "media", id + ".protected");
        public string ThreadPath(string profile = "mltest") => Path.Combine(Root, "threads", profile + ".protected");
        public byte[] Saved(string profile = "mltest") => File.Exists(ThreadPath(profile)) ? File.ReadAllBytes(ThreadPath(profile)) : [];
        public Task<HermesThread?> OnDiskAsync(string profile = "mltest") => new HermesStore(Root, Sealer).ReadThreadAsync(profile);
        public Task<HermesThread> HeldAsync(string profile = "mltest") => Commit.HoldAsync(book => book.Thread(profile));

        public string Said()
        {
            lock (Told)
            {
                var said = string.Join(" ", Told.Select(e => e.Kind switch
                {
                    RealtimeKind.MessageChanged => (e.IsNewMessage == true ? "new:" : "changed:") + e.Ids![0][(e.Ids[0].LastIndexOf(':') + 1)..],
                    RealtimeKind.MessageDeleted => "deleted:" + e.Ids![0][(e.Ids[0].LastIndexOf(':') + 1)..],
                    RealtimeKind.ChatChanged => "row:" + e.Ids![0],
                    _ => e.Kind.ToString(),
                }));
                Told.Clear();
                return said;
            }
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, true); } catch (IOException) { }
        }
    }

    private static HermesStoredMessage Note(string id) => new(Chat + ":" + id, DateTimeOffset.UnixEpoch.AddMinutes(id.Length), false, "words " + id, Kind: "note", State: HermesMessageState.Done);

    private static HermesStoredMessage Named(string id, HermesFile file) =>
        new(id, DateTimeOffset.UnixEpoch, false, null, State: HermesMessageState.Done, Files: [new(file.Id, file.MimeType, file.Size, Name: file.Name)]);

    private static Task<HermesThread?> AddAsync(Bench bench, HermesStoredMessage message) =>
        bench.Commit.ChangeAsync("mltest", thread => thread with { Messages = [.. thread.Messages, message] });

    private static Task<HermesThread?> EditAsync(Bench bench, string id, Func<HermesStoredMessage, HermesStoredMessage> change) =>
        bench.Commit.ChangeAsync("mltest", thread => thread with { Messages = [.. thread.Messages.Select(m => m.Id == Chat + ":" + id ? change(m) : m)] });

    // What a client sees changed is told, once, in the thread's order, and the row after it; what only this side uses
    // is not.
    private static async Task ToldAsync()
    {
        using var bench = new Bench();
        await AddAsync(bench, Note("a"));
        Check(bench.Said() == "changed:a row:hermes:mltest", "a new line is told, then its row");
        Check((await bench.OnDiskAsync())?.Messages.Single().Id == Chat + ":a", "the line is saved");

        // A person's message whose turn Hermes hasn't taken: only the send's receipt names it.
        var sent = new HermesStoredMessage(Chat + ":s", DateTimeOffset.UnixEpoch, true, "hello", Run: new(null, Chat + ":r"));
        await AddAsync(bench, sent);
        Check(bench.Said() == "", "a message whose turn wasn't taken yet was told");
        await EditAsync(bench, "s", m => m with { Run = m.Run! with { Id = "run_1" } });
        Check(bench.Said() == "changed:s row:hermes:mltest", "the message whose turn Hermes took was not told");
        await EditAsync(bench, "s", m => m with { Run = m.Run! with { Seq = 4, StopAsked = true } });
        Check(bench.Said() == "", "the run's own state was told as a change");

        // A whole reply arrives: told as new, so it notifies.
        var reply = new HermesStoredMessage(Chat + ":r", DateTimeOffset.UnixEpoch, false, "hi", State: HermesMessageState.Done);
        await bench.Commit.HoldAsync(async book => await book.CommitAsync(book.Thread("mltest") with { Messages = [.. book.Thread("mltest").Messages, reply] }, [reply.Id]));
        Check(bench.Said() == "new:r row:hermes:mltest", "an arrival was not told as new");

        await bench.Commit.ChangeAsync("mltest", thread => thread with { ReadUpTo = reply.At.AddMinutes(1) });
        Check(bench.Said() == "row:hermes:mltest", "a read mark moves the row alone");
        await bench.Commit.ChangeAsync("mltest", thread => thread with { SessionId = "session-2", NextReportSeq = 3, Handoff = "[]" });
        Check(bench.Said() == "", "the session and the report sequence were told");

        await bench.Commit.ChangeAsync("mltest", thread => thread with { Messages = [.. thread.Messages.Where(m => m.Id != reply.Id)] });
        Check(bench.Said() == "deleted:r row:hermes:mltest", "a message taken out was not told deleted");
        // A message taken out before it was ever shown is told deleted (a receipt may name it), and moves no row.
        await AddAsync(bench, sent with { Id = Chat + ":t" });
        bench.Said();
        await bench.Commit.ChangeAsync("mltest", thread => thread with { Messages = [.. thread.Messages.Where(m => m.Id != Chat + ":t")] });
        Check(bench.Said() == "deleted:t", "a message never shown moved the row when it was taken out");
        // A message the send's receipt named before Hermes took its turn: a file of it deleted on the page is told all
        // the same.
        await AddAsync(bench, sent with { Id = Chat + ":f", Files = [new("0123456789abcdef0123456789abcdef", "text/plain", 3, Name: "a.txt")] });
        Check(bench.Said() == "", "a message whose turn wasn't taken yet was told");
        await EditAsync(bench, "f", m => m with { Files = [m.Files![0] with { Deleted = DateTimeOffset.UnixEpoch }] });
        Check(bench.Said() == "changed:f row:hermes:mltest", "a file deleted from a message not yet shown was not told");
    }

    // A change that declines saves nothing and tells nothing.
    private static async Task DeclinedAsync()
    {
        using var bench = new Bench();
        await AddAsync(bench, Note("a"));
        bench.Said();
        var saved = bench.Saved();
        var written = File.GetLastWriteTimeUtc(bench.ThreadPath());
        await Task.Delay(20);
        Check(await bench.Commit.ChangeAsync("mltest", _ => null) is null, "a declined change answered a thread");
        Check(await bench.Commit.ChangeAsync("mltest", thread => thread) is null, "the same thread answered was taken for a change");
        Check(bench.Said() == "" && bench.Saved().SequenceEqual(saved) && File.GetLastWriteTimeUtc(bench.ThreadPath()) == written, "a declined change was saved or told");
    }

    // A save that fails leaves the thread on disk, in memory and on every client as it was.
    private static async Task FailedSaveAsync()
    {
        using var bench = new Bench();
        await AddAsync(bench, Note("a"));
        bench.Said();
        var before = await bench.HeldAsync();
        var saved = bench.Saved();
        bench.Sealer.Fail = new IOException("disk full");
        try { await AddAsync(bench, Note("bb")); throw new Exception("A failed save answered"); }
        catch (IOException) { }
        try { await bench.Commit.ChangeAsync("mltest", thread => thread with { ReadUpTo = DateTimeOffset.UnixEpoch.AddDays(1), SessionId = "session-2" }); throw new Exception("A failed save answered"); }
        catch (IOException) { }
        bench.Sealer.Fail = null;
        Check(ReferenceEquals(await bench.HeldAsync(), before), "a failed save changed the thread in memory");
        Check(bench.Said() == "" && bench.Saved().SequenceEqual(saved), "a failed save was told or written");
        await AddAsync(bench, Note("ccc"));
        Check(bench.Said() == "changed:ccc row:hermes:mltest", "the commit after a failed one was not saved and told");
    }

    // A removed profile's file deleted on the page: its thread is changed on disk only (never held, never told), and
    // the file goes with it.
    private static async Task RemovedProfileAsync()
    {
        using var bench = new Bench();
        bench.SetUp.Add("gone");
        Check(await bench.Commit.FilesReadyAsync(), "the files were not ready");
        HermesFile file;
        await using (var keeping = bench.Commit.Keep("gone"))
        {
            file = (await keeping.AddAsync("a.txt", "text/plain", true, [1, 2]))!;
            await bench.Commit.ChangeAsync("gone", thread => thread with { Messages = [Named("hermes:gone:a", file)] });
        }
        bench.SetUp.Remove("gone");
        var fresh = new HermesThreadCommit(bench.Store, bench.SetUp.Contains, profile => new HermesThread(profile, "x", []), change => { lock (bench.Told) bench.Told.Add(change); },
            TimeProvider.System, _ => { });
        bench.Said();
        Check(await fresh.FilesReadyAsync() && fresh.FindFile(file.Id) is not null, "a removed profile's file was not listed");
        // A conversation of the removed profile drawn meanwhile (a client asking for it) is no thread of its: the
        // delete still marks the saved one.
        await fresh.HoldAsync(book => book.Thread("gone"));
        Check((await fresh.DeleteFilesAsync([file.Id])).Deleted == 1, "a removed profile's file was not deleted");
        Check(await fresh.HoldAsync(book => book.Find("gone")) is null, "a removed profile's thread was taken into memory");
        Check(bench.Said() == "", "a removed profile's thread was told");
        Check((await bench.OnDiskAsync("gone"))?.Messages.Single().Files!.Single().Deleted is not null && fresh.FindFile(file.Id) is null && !File.Exists(bench.MediaPath(file.Id)),
            "a removed profile's message was not marked, or its file kept");
    }

    // A file belongs to the message that names it: listed once that message is saved, removed when the message is taken
    // out, and removed when its keeping ends with no saved message naming it (a send that stopped short, a save that
    // failed).
    private static async Task FilesAsync()
    {
        using var bench = new Bench();
        Check(await bench.Commit.FilesReadyAsync(), "the files were not ready");
        HermesFile named, unnamed, failed;
        await using (var keeping = bench.Commit.Keep("mltest"))
        {
            named = (await keeping.AddAsync("named.txt", "text/plain", false, [1]))!;
            unnamed = (await keeping.AddAsync("unnamed.txt", "text/plain", false, [2, 2]))!;
            Check(bench.Commit.ListFiles().Count == 0 && bench.Commit.FilesUsage.Used == 3, "files kept were listed before a message named them, or not counted");
            await AddAsync(bench, Named(Chat + ":n", named));
            Check(bench.Commit.ListFiles().Single().Id == named.Id, "the file a saved message names was not listed");
        }
        Check(bench.Commit.FindFile(unnamed.Id) is null && !File.Exists(bench.MediaPath(unnamed.Id)) && bench.Commit.FilesUsage.Used == 1, "a file no message named outlived its keeping");
        await using (var keeping = bench.Commit.Keep("mltest"))
        {
            failed = (await keeping.AddAsync("failed.txt", "text/plain", false, [3]))!;
            bench.Sealer.Fail = new IOException("disk full");
            try { await AddAsync(bench, Named(Chat + ":f", failed)); throw new Exception("A failed save answered"); }
            catch (IOException) { }
            bench.Sealer.Fail = null;
        }
        Check(bench.Commit.ListFiles().Single().Id == named.Id && !File.Exists(bench.MediaPath(failed.Id)) && bench.Commit.FilesUsage.Used == 1, "a file whose message failed to save was kept");
        // A keeping that ends while its index can't be written: the bytes go, and the file with them, never listed or
        // counted without its bytes.
        HermesFile orphan;
        var keepingFailing = bench.Commit.Keep("mltest");
        orphan = (await keepingFailing.AddAsync("orphan.txt", "text/plain", false, [4]))!;
        bench.Sealer.Fail = new IOException("disk full");
        await keepingFailing.DisposeAsync();
        bench.Sealer.Fail = null;
        Check(!File.Exists(bench.MediaPath(orphan.Id)) && bench.Commit.ListFiles().All(f => f.Id != orphan.Id) && bench.Commit.FilesUsage.Used == 1,
            "a file whose bytes were removed was listed or counted when its index couldn't be written");
        // A keeping that ends while a commit naming its file is under way waits for it: the file is then named, and
        // kept.
        HermesFile racing;
        var keepingRacing = bench.Commit.Keep("mltest");
        racing = (await keepingRacing.AddAsync("racing.txt", "text/plain", false, [5]))!;
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit = bench.Commit.HoldAsync(async book =>
        {
            holding.SetResult();
            await release.Task;
            await book.CommitAsync(book.Thread("mltest") with { Messages = [.. book.Thread("mltest").Messages, Named(Chat + ":r", racing)] });
        });
        await holding.Task;
        var ending = keepingRacing.DisposeAsync().AsTask();
        await Task.Delay(50);
        release.SetResult();
        await commit;
        await ending;
        Check(File.Exists(bench.MediaPath(racing.Id)) && bench.Commit.ListFiles().Any(f => f.Id == racing.Id), "a keeping that ended during the commit naming its file removed it");
        await bench.Commit.ChangeAsync("mltest", thread => thread with { Messages = [.. thread.Messages.Where(m => m.Id != Chat + ":r")] });
        // The message taken out (a send Hermes refused before it answered) takes its file with it.
        await bench.Commit.ChangeAsync("mltest", thread => thread with { Messages = [.. thread.Messages.Where(m => m.Id != Chat + ":n")] });
        Check(bench.Commit.ListFiles().Count == 0 && !File.Exists(bench.MediaPath(named.Id)) && bench.Commit.FilesUsage.Used == 0, "a file whose message was taken out was kept");
    }

    // Deleting files on the page, several at once: each thread naming some is saved once and the index written once for
    // the whole selection, not once a file. A thread that can't be saved fails only its own files and changes nothing
    // of them; an id no longer kept is counted gone; bytes that can't go leave their message marked and told, the file
    // listed to delete again; bytes gone are a file deleted, even when the index can't be written then.
    private static async Task DeleteFilesAsync()
    {
        using var bench = new Bench();
        bench.SetUp.Add("other");
        Check(await bench.Commit.FilesReadyAsync(), "the files were not ready");
        static HermesStoredMessage Carrying(string id, params HermesFile[] files) =>
            new(id, DateTimeOffset.UnixEpoch, false, null, State: HermesMessageState.Done, Files: [.. files.Select(f => new HermesStoredFile(f.Id, f.MimeType, f.Size, Name: f.Name))]);
        var mine = new HermesFile[4];
        var theirs = new HermesFile[2];
        await using (var keeping = bench.Commit.Keep("mltest"))
        {
            for (var i = 0; i < mine.Length; i++) mine[i] = (await keeping.AddAsync($"{i}.txt", "text/plain", true, [1]))!;
            await AddAsync(bench, Carrying(Chat + ":m", mine[0], mine[1]));
            await AddAsync(bench, Carrying(Chat + ":n", mine[2]));
            await AddAsync(bench, Carrying(Chat + ":p", mine[3]));
        }
        await using (var keeping = bench.Commit.Keep("other"))
        {
            for (var i = 0; i < theirs.Length; i++) theirs[i] = (await keeping.AddAsync($"t{i}.txt", "text/plain", true, [1]))!;
            await bench.Commit.ChangeAsync("other", thread => thread with { Messages = [Carrying("hermes:other:o", theirs)] });
        }
        bench.Said();
        var saves = new List<string>();
        int Saves(string start) => saves.Count(s => s.StartsWith(start, StringComparison.Ordinal));
        string Seen() => string.Join(" ", saves.Select(s => s[..Math.Min(20, s.Length)]));
        bench.Sealer.FailWhen = value =>
        {
            var text = System.Text.Encoding.UTF8.GetString(value);
            saves.Add(text);
            return text.StartsWith("{\"profile\":\"other\"", StringComparison.Ordinal);
        };
        // A thread's save refused as the server's key-file protector refuses a key file of the wrong mode.
        bench.Sealer.FailAs = new InvalidDataException("key file mode");
        var outcome = await bench.Commit.DeleteFilesAsync([mine[0].Id, mine[1].Id, mine[2].Id, theirs[0].Id, mine[0].Id, new string('0', 32)]);
        bench.Sealer.FailWhen = null;
        bench.Sealer.FailAs = null;
        Check(outcome == new MessageLink.Core.Services.HermesFilesDeleted(3, 1, 1, "InvalidDataException"), $"the counts: {outcome}");
        Check(Saves("{\"profile\":\"mltest\"") == 1 && Saves("{\"files\":") == 1, $"not one save of the thread and one of the index: {Seen()}");
        Check(mine[..3].All(f => bench.Commit.FindFile(f.Id) is null && !File.Exists(bench.MediaPath(f.Id)))
            && (await bench.OnDiskAsync())!.Messages.Where(m => m.Id != Chat + ":p").SelectMany(m => m.Files!).All(f => f.Deleted is not null), "a thread's files were not all deleted");
        Check(theirs.All(f => bench.Commit.FindFile(f.Id) is not null && File.Exists(bench.MediaPath(f.Id)))
            && (await bench.HeldAsync("other")).Messages.Single().Files!.All(f => f.Deleted is null), "a thread whose save failed changed something");
        Check(bench.Said() == "changed:m changed:n row:hermes:mltest", "the marked messages were not told once, then the row, or the failed thread was told");

        var media = bench.MediaPath(theirs[0].Id);
        using (new FileStream(media, FileMode.Open, FileAccess.Read, FileShare.None))
            Check(await bench.Commit.DeleteFilesAsync([theirs[0].Id]) is { Deleted: 0, Failed: 1, Failure: "IOException" }, "a delete whose bytes couldn't go answered");
        Check(bench.Said() == "changed:o row:hermes:other" && bench.Commit.FindFile(theirs[0].Id) is not null
            && (await bench.OnDiskAsync("other"))!.Messages.Single().Files![0].Deleted is not null, "a delete whose bytes couldn't go didn't tell the marked message, or hid the file");

        // Two threads saved, one file left from that try with another newly marked: still one index write, here
        // refused, which costs no file its delete.
        saves.Clear();
        bench.Sealer.FailWhen = value =>
        {
            var text = System.Text.Encoding.UTF8.GetString(value);
            saves.Add(text);
            return text.StartsWith("{\"files\":", StringComparison.Ordinal);
        };
        outcome = await bench.Commit.DeleteFilesAsync([theirs[0].Id, theirs[1].Id, mine[3].Id]);
        bench.Sealer.FailWhen = null;
        Check(outcome is { Deleted: 3, Gone: 0, Failed: 0 }, $"the counts with the index refused: {outcome}");
        Check(Saves("{\"profile\":\"mltest\"") == 1 && Saves("{\"profile\":\"other\"") == 1 && Saves("{\"files\":") == 1, $"not one save of each thread and one of the index: {Seen()}");
        Check(theirs.Append(mine[3]).All(f => bench.Commit.FindFile(f.Id) is null && !File.Exists(bench.MediaPath(f.Id))), "a file whose bytes went is still listed");
        // The index on disk still names them; the next start forgets them.
        var next = new HermesThreadCommit(bench.Store, _ => false, profile => new HermesThread(profile, "x", []), _ => { }, TimeProvider.System, _ => { });
        Check(await next.FilesReadyAsync() && next.ListFiles().Count == 0, "the next start listed files whose bytes went");
    }

    // A reply filling in is shown, not saved; the next commit saves it with the cursor.
    private static async Task FillAsync()
    {
        using var bench = new Bench();
        var sent = new HermesStoredMessage(Chat + ":s", DateTimeOffset.UnixEpoch, true, "hello", Run: new("run_1", Chat + ":r"));
        await AddAsync(bench, sent);
        bench.Said();
        var saved = bench.Saved();
        await bench.Commit.FillAsync("mltest", sent.Id, "run_1", 7, new(Chat + ":r", DateTimeOffset.UnixEpoch, false, "Hel", State: HermesMessageState.Streaming));
        Check(bench.Said() == "changed:r", "a filling reply was not shown, or moved the row");
        Check(bench.Saved().SequenceEqual(saved), "a filling reply was saved");
        var held = await bench.HeldAsync();
        Check(held.Messages.Count == 2 && held.Messages[0].Run!.Seq == 7, "the fill was not held");
        await bench.Commit.ChangeAsync("mltest", thread => thread with { ReadUpTo = DateTimeOffset.UnixEpoch });
        Check((await bench.OnDiskAsync())?.Messages is [{ Run.Seq: 7 }, { Text: "Hel" }], "the next commit did not save the fill");
    }

    // A thread read from its file is settled and saved as it opens, and replaces a stand-in clients drew.
    private static async Task OpenAsync()
    {
        using var bench = new Bench();
        var lost = new HermesStoredMessage(Chat + ":s", DateTimeOffset.UnixEpoch, true, "hello", Run: new(null, Chat + ":r"));
        await bench.Store.SaveThreadAsync(new("mltest", "session-1", [lost]));
        var stand = await bench.HeldAsync();
        Check(stand.Messages.Count == 0, "the stand-in was not empty");
        var opened = await bench.Commit.HoldAsync(book => book.OpenAsync("mltest", thread =>
            thread with { Messages = [.. thread.Messages.Select(m => m with { Run = null, State = HermesMessageState.Unknown })] }));
        Check(opened?.Messages.Single().State == HermesMessageState.Unknown && (await bench.OnDiskAsync())?.Messages.Single().State == HermesMessageState.Unknown,
            "the opened thread was not held and saved");
        Check(bench.Said() == "changed:s row:hermes:mltest", "the settled message was not told, then the row");
        // A stand-in replaced whose settling can't be saved: the thread is held as read, and its row told, so clients
        // don't keep drawing the stand-in.
        await bench.Store.SaveThreadAsync(new("mltest", "session-1", [lost]));
        await bench.Commit.HoldAsync(book => book.Find("mltest") is null ? throw new Exception("no thread held") : 0);
        bench.Sealer.Fail = new IOException("disk full");
        try
        {
            await bench.Commit.HoldAsync(book => book.OpenAsync("mltest", thread => thread with { Messages = [.. thread.Messages.Select(m => m with { Run = null })] }));
            throw new Exception("A settling whose save failed answered");
        }
        catch (IOException) { }
        bench.Sealer.Fail = null;
        Check((await bench.HeldAsync()).Messages.Single().Run is { Id: null }, "a settling whose save failed was held");
        Check(bench.Said() == "row:hermes:mltest", "a stand-in replaced was not told when its settling failed");
        // Opened again with nothing to settle: the stand-in's row is told all the same.
        await bench.Commit.HoldAsync(book => book.OpenAsync("mltest", thread => thread));
        Check(bench.Said() == "row:hermes:mltest", "a thread that replaced the one held was not told as its row");
    }

    // The threads can't be reached once their gate is let go.
    private static async Task ClosedBookAsync()
    {
        using var bench = new Bench();
        var kept = await bench.Commit.HoldAsync(book => book);
        try { kept.Thread("mltest"); throw new Exception("The threads were read after their gate was let go"); }
        catch (InvalidOperationException) { }
        try { await kept.CommitAsync(new("mltest", "s", [])); throw new Exception("A thread was committed after its gate was let go"); }
        catch (InvalidOperationException) { }
        Check(!File.Exists(bench.ThreadPath()), "a commit after the gate was saved");
    }

    // Through the backend: marking read must not move the thread in memory before its save, or a failed save leaves
    // the reply read on every client until a restart.
    private static async Task BackendFailedSaveAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Backend.SendTextAsync(Chat, "hi");
        string? reply = null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while ((reply = (await rig.MessagesAsync()).FirstOrDefault(m => !m.IsOutgoing && m.Text == "Hello there")?.Id) is null || (await rig.Backend.GetChatAsync(Chat)).UnreadCount != 1)
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("Waited too long for the reply");
            await Task.Delay(5);
        }
        await Task.Delay(50);
        rig.Events.Clear();
        rig.Sealer.Fail = new IOException("disk full");
        try { await rig.Backend.MarkReadAsync(Chat, reply); throw new Exception("A read mark whose save failed answered"); }
        catch (IOException) { }
        rig.Sealer.Fail = null;
        Check((await rig.Backend.GetChatAsync(Chat)).UnreadCount == 1, "a read mark whose save failed was kept in memory");
        Check(!rig.Events.Any(), "a read mark whose save failed was told");
        await rig.Backend.MarkReadAsync(Chat, reply);
        Check((await rig.Backend.GetChatAsync(Chat)).UnreadCount == 0, "the read mark after it was not kept");
        // The feed is drained on its own task: the row comes a moment after the call answers.
        clock.Restart();
        while (!rig.Events.Any(e => e.Kind == RealtimeKind.ChatChanged))
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("Waited too long for the read mark's row");
            await Task.Delay(5);
        }
    }

    // A thread that couldn't be read at the start and reads now, while nothing can be saved: its file reads, so nothing
    // would ask for it again. It is held as read, its open run followed, and the send's permission answered; the
    // settling waits for the next start.
    private static async Task ReadAgainUnsavedAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Backend.CloseAsync();
        var threadPath = Path.Combine(rig.Root, "threads", "mltest.protected");
        var thread = await new HermesStore(rig.Root, new Protector()).ReadThreadAsync("mltest");
        // A run still open, and a start whose answer never came: the second needs settling as the thread opens.
        await new HermesStore(rig.Root, new Protector()).SaveThreadAsync(thread! with
        {
            Messages = [.. thread.Messages, new(Chat + ":open", DateTimeOffset.UtcNow, true, "one", Run: new("run_gone", Chat + ":r1")),
                new(Chat + ":lost", DateTimeOffset.UtcNow, true, "two", Run: new(null, Chat + ":r2"))],
        });
        rig.Log.Clear();
        using (new FileStream(threadPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            rig.Boot();
            await rig.Backend.GetMessagesAsync(Chat);
        }
        rig.Sealer.Fail = new IOException("disk full");
        try
        {
            await rig.Backend.GetSendPermissionAsync(Chat);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!rig.Log.Any(l => l.StartsWith("hermes run resumed", StringComparison.Ordinal)))
            {
                if (clock.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("Waited too long for the run followed again");
                await Task.Delay(5);
            }
        }
        finally { rig.Sealer.Fail = null; }
        Check(rig.Log.Contains("hermes thread_open_failed profile=" + HermesBackend.Tag("mltest") + " error=IOException"), "the settling that couldn't be saved was not logged");
        Check((await rig.MessagesAsync()).Any(m => m.Id == Chat + ":lost"), "the thread read again was not held as read");
    }

    // A run still open when the server stopped is followed again at the next start even when nothing can be saved:
    // opening its thread settles nothing, so the load saves nothing (with a copy of the thread saved and a failing
    // disk, a save in the load would fault it before the run is followed).
    private static async Task OpenRunUnsavedAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.Backend.SendTextAsync(Chat, "hi");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!(await rig.MessagesAsync()).Any(m => !m.IsOutgoing && m.Text == "Hello"))
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("Waited too long for the half reply");
            await Task.Delay(5);
        }
        await rig.Backend.CloseAsync();
        rig.Log.Clear();
        rig.Sealer.Fail = new IOException("disk full");
        rig.Boot();
        await rig.Backend.LoadAsync();
        clock.Restart();
        while (!rig.Log.Any(l => l.StartsWith("hermes run resumed", StringComparison.Ordinal)))
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("Waited too long for the run followed again");
            await Task.Delay(5);
        }
        rig.Sealer.Fail = null;
        rig.Hermes.HoldBeforeEnd.SetResult();
        clock.Restart();
        while (!(await rig.MessagesAsync()).Any(m => !m.IsOutgoing && m.Text == "Hello there"))
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("Waited too long for the whole reply");
            await Task.Delay(5);
        }
    }
}
