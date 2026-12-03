using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using static ProtocolTransportChecks;

// The persistent journal: an OperationJournal over a store survives a "restart" (a new journal over the same store),
// answers what it answered, calls what was running unknown, never runs a known id again, and keeps no request and no
// message text on disk. The protector here passes bytes through so the tests can read what would have been written; no
// provider or real store is touched.
internal static class ProtocolJournalChecks
{
    public static async Task RunAsync()
    {
        await RoundTripAsync();
        await RunningAtCrashAsync();
        await ReplayAsync();
        await FullReplayAsync();
        await ResultsAsync();
        await PruningAsync();
        await DamagedAsync();
        await FlushPolicyAsync();
        await NoRequestOnDiskAsync();
        await WireAsync();
        await UnpublishedSendSurvivesAsync();
        await StuckPublicationHoldsNothingUpAsync();
        await SuccessAfterFailedWriteAsync();
        await ConcurrentFailuresBothPublishedAsync();
        await RemembersFromAsync();
        await DurableStartAsync();
    }

    private static Task<byte[]> Answers(CancellationToken _) => Task.FromResult(new byte[] { (byte)'1' });

    // Since when an id the journal does not know was certainly never started. Its first start, kept across a restart; a
    // blob written before it was kept, or one that can't be read, only from its load; the last drop made for room; and
    // never more than MaxAge back.
    private static async Task RemembersFromAsync()
    {
        var store = new MemoryStore(); var clock = new Clock(); var first = clock.Now;
        using (var journal = Open(store, clock: clock))
        {
            Check(journal.RemembersFrom == first);
            await journal.ExecuteAsync("remembered", "fp", Answers, CancellationToken.None);
            await journal.FlushAsync();
        }
        clock.Now += TimeSpan.FromHours(1);
        using (var restarted = Open(store, clock: clock)) Check(restarted.RemembersFrom == first, "a restart forgot since when its journal remembers");
        store.Blob = Encoding.UTF8.GetBytes(Regex.Replace(Encoding.UTF8.GetString(store.Blob!), "\"since\":[0-9]+,", ""));
        using (var older = Open(store, clock: clock)) Check(older.RemembersFrom == clock.Now, "a blob that kept no since was trusted from before its load");
        store.Blob = Encoding.UTF8.GetBytes("not a journal");
        using (var damaged = Open(store, clock: clock)) Check(damaged.RemembersFrom == clock.Now);
        using (var full = Open(new MemoryStore(), clock: clock))
        {
            full.MaxEntries = 2;
            var opened = clock.Now;
            for (var op = 0; op < 2; op++) { clock.Now += TimeSpan.FromMinutes(1); await full.ExecuteAsync("full-" + op, "fp", Answers, CancellationToken.None); }
            Check(full.RemembersFrom == opened);
            clock.Now += TimeSpan.FromMinutes(1);
            await full.ExecuteAsync("full-2", "fp", Answers, CancellationToken.None);
            Check(full.RemembersFrom == clock.Now && full.Lookup("full-0").State == OpState.Unknown, "a drop made for room left the journal trusted before it");
            clock.Now += TimeSpan.FromHours(30);
            Check(full.RemembersFrom == clock.Now - full.MaxAge);
        }
        // A journal with no blob writes its since at once, so a stop before its first start still finds it; and
        // one set back in time keeps the since it wrote.
        var fresh = new MemoryStore();
        clock.Now = first;
        using (Open(fresh, clock: clock)) Check(fresh.Blob is { } written && Encoding.UTF8.GetString(written).Contains("\"since\":", StringComparison.Ordinal), "a new journal wrote no since");
        using (var dropping = Open(fresh, clock: clock))
        {
            dropping.MaxEntries = 1;
            await dropping.ExecuteAsync("dropped-0", "fp", Answers, CancellationToken.None);
            clock.Now += TimeSpan.FromMinutes(1);
            await dropping.ExecuteAsync("dropped-1", "fp", Answers, CancellationToken.None);
        }
        var dropped = clock.Now;
        clock.Now = first - TimeSpan.FromHours(1);
        using (var setBack = Open(fresh, clock: clock)) Check(setBack.RemembersFrom >= dropped, "a clock set back made the journal trusted from before a drop");
        // An entry dropped for age counts its own time too: a clock set back after the drop never trusts the journal
        // from before it.
        clock.Now = first - TimeSpan.FromHours(1);
        using (var aging = Open(new MemoryStore(), clock: clock))
        {
            clock.Now = first;
            await aging.ExecuteAsync("aged", "fp", Answers, CancellationToken.None);
            clock.Now = first + TimeSpan.FromHours(25);
            Check(aging.Lookup("aged").State == OpState.Unknown);
            clock.Now = first + TimeSpan.FromMinutes(10);
            Check(aging.RemembersFrom >= first, "an entry dropped for age left the journal trusted from before it");
        }
        // A durable start that goes leaves nothing before now trusted: a clock that stepped back between the save
        // before it and its start put its time before that save.
        clock.Now = first;
        using (var durable = Open(new MemoryStore(), clock: clock))
        {
            await durable.ExecuteAsync("durable-aged", "fp", Answers, CancellationToken.None, durableStart: true);
            clock.Now = first + TimeSpan.FromHours(25);
            Check(durable.Lookup("durable-aged").State == OpState.Unknown && durable.RemembersFrom == clock.Now, "a durable start that aged out left the journal trusted before now");
        }
        Console.WriteLine("PASS Journal: since when an unknown id was never started is kept across a restart, and moves to a load that found no such moment and to a drop made for room");
    }

    // A start the journal could not write is never made when the caller asks for a durable start: it ends as never made
    // (cancelled), the call not asked. Without it the call is made, at most once in this process.
    private static async Task DurableStartAsync()
    {
        var store = new MemoryStore { FailWrites = true };
        using var journal = Open(store, clock: new Clock());
        var calls = 0;
        Task<byte[]> Counted(CancellationToken _) { Interlocked.Increment(ref calls); return Task.FromResult(new byte[] { (byte)'1' }); }
        var refused = await Catch(() => journal.ExecuteAsync("durable", "fp", Counted, CancellationToken.None, durableStart: true));
        Check(refused is ProtocolException { Error: { Code: ProtocolErrorCodes.Cancelled, OutcomeUnknown: false } } && calls == 0, "a start that was not written was made");
        Check(journal.Lookup("durable") is { State: OpState.Failed, Error.Code: ProtocolErrorCodes.Cancelled });
        await journal.ExecuteAsync("ordinary", "fp", Counted, CancellationToken.None);
        Check(calls == 1);
        // Only an entry started durably answers for such an id; another request that took it reads as one that
        // may have been made, across a restart too.
        Check(journal.LookupDurable("durable") is { State: OpState.Failed, Error.Code: ProtocolErrorCodes.Cancelled } && journal.LookupDurable("ordinary").State == OpState.Running);
        var kept = new MemoryStore(); var clock = new Clock();
        using (var first = Open(kept, clock: clock))
        {
            await Catch(() => first.ExecuteAsync("kept-durable", "fp", Counted, new CancellationToken(canceled: true), durableStart: true));
            await Catch(() => first.ExecuteAsync("kept-ordinary", "fp", Counted, new CancellationToken(canceled: true)));
            await first.FlushAsync();
        }
        using (var restarted = Open(kept, clock: clock))
            Check(restarted.LookupDurable("kept-durable").State == OpState.Failed && restarted.LookupDurable("kept-ordinary").State == OpState.Running, "a restart forgot which entry was started durably");
        Console.WriteLine("PASS Journal: a durable start that could not be written is never made, and answers cancelled");
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class PassThrough : IStateProtector
    {
        public bool Fail;
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult((byte[])value.Clone());
        public Task<byte[]> UnprotectAsync(byte[] value) => Fail ? throw new InvalidDataException("not this user's") : Task.FromResult((byte[])value.Clone());
    }

    private sealed class MemoryStore : IOperationJournalStore
    {
        public byte[]? Blob;
        public int Writes;
        public bool FailWrites;
        public Task<byte[]?> ReadAsync() => Task.FromResult(Blob is null ? null : (byte[]?)Blob.Clone());
        public Task WriteAsync(byte[] value)
        {
            if (FailWrites) throw new IOException("disk full");
            Blob = (byte[])value.Clone();
            Interlocked.Increment(ref Writes);
            return Task.CompletedTask;
        }
    }

    private sealed class Folder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "messages-journal-" + Guid.NewGuid().ToString("N"));
        public string File => System.IO.Path.Combine(Path, "nested", "journal.protected");
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
    }

    private static readonly byte[] Receipt = """{"chatId":"chat-1","pendingMessageId":"p-1","pendingMessageIds":["p-1","p-2"]}"""u8.ToArray();
    private static Func<CancellationToken, Task<byte[]>> Returns(byte[] result, Action? ran = null) => _ => { ran?.Invoke(); return Task.FromResult(result); };

    private static OperationJournal Open(IOperationJournalStore store, List<string>? lines = null, TimeProvider? clock = null) =>
        new(clock, lines is null ? null : line => { lock (lines) lines.Add(line); }, store) { FlushDelay = TimeSpan.FromHours(1) };

    private static async Task<Exception?> Fails(Func<Task> call) => await Catch(call);

    private static async Task UnpublishedSendSurvivesAsync()
    {
        var store = new MemoryStore(); var clock = new Clock(); var calls = 0; var attempts = 0;
        using var first = Open(store, clock: clock);
        first.UnsettledSendRecorder = _ => { Interlocked.Increment(ref attempts); throw new IOException("Synthetic shared store unavailable"); };
        Check(await Fails(() => first.ExecuteAsync("unpublished-send", "fp", _ => { calls++; throw new SendException(true, "Synthetic words never persisted") { Done = true }; },
            CancellationToken.None, "synthetic-chat")) is ProtocolException);
        // The answer does not wait for publication; the attempt runs behind it and fails.
        await Until(() => Volatile.Read(ref attempts) == 1, "the failed warning write");
        await first.PublishUnsettledSendsAsync();
        await first.FlushAsync();
        Check(!Encoding.UTF8.GetString(store.Blob!).Contains("Synthetic words", StringComparison.Ordinal));
        clock.Now += TimeSpan.FromDays(2);
        using var restarted = Open(store, clock: clock);
        UnsettledSendOperation? published = null;
        restarted.UnsettledSendRecorder = operation => { published = operation; return Task.CompletedTask; };
        await restarted.PublishUnsettledSendsAsync();
        Check(published is { OperationId: "unpublished-send", ChatId: "synthetic-chat", OutcomeUnknown: true } && calls == 1,
            "an unpublished warning outlives the normal journal window without resubmitting");
        await restarted.FlushAsync(); published = null;
        using var again = Open(store, clock: clock);
        again.UnsettledSendRecorder = operation => { published = operation; return Task.CompletedTask; };
        await again.PublishUnsettledSendsAsync();
        Check(published is null && calls == 1, "a published warning is not published again after restart");
        Console.WriteLine("PASS Finding 2: failed warning publication keeps only identifiers across restart and retention, then publishes once without resending");
    }

    private static Task<byte[]> FailsUnsure(CancellationToken _) => throw new SendException(true, "Synthetic") { Done = true };

    private static async Task<bool> Within(Task task, double seconds = 5) => await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds))) == task;

    // A warning write that never finishes holds up no answer and no Ended: every completion signals publication, and
    // none may wait on a stuck shared write, the failure being published included (its own answer can wait too).
    private static async Task StuckPublicationHoldsNothingUpAsync()
    {
        using var journal = Open(new MemoryStore(), clock: new Clock());
        var stuck = new TaskCompletionSource();
        var entered = 0;
        journal.UnsettledSendRecorder = _ => { Interlocked.Increment(ref entered); return stuck.Task; };
        var first = journal.ExecuteAsync("stuck-send", "fp", FailsUnsure, CancellationToken.None, "synthetic-chat");
        Check(await Within(Catch(() => first)), "a failure's own answer waited behind its stuck warning write");
        await Until(() => Volatile.Read(ref entered) == 1, "the stuck warning write to begin");
        var repeat = journal.ExecuteAsync("stuck-send", "fp", FailsUnsure, CancellationToken.None, "synthetic-chat");
        Check(await Within(Catch(() => repeat)), "a stuck warning write held up Ended: a repeat of the failed send never answered");
        var ordinary = journal.ExecuteAsync("ordinary-send", "fp", _ => Task.FromResult(new byte[] { 1 }), CancellationToken.None, "synthetic-chat");
        Check(await Within(ordinary), "an ordinary answer waited behind a stuck warning write");
        var second = journal.ExecuteAsync("second-failure", "fp", FailsUnsure, CancellationToken.None, "synthetic-chat");
        Check(await Within(Catch(() => second)), "a second failure waited behind a stuck warning write");
        stuck.SetResult();
        Console.WriteLine("PASS A warning write that never finishes holds up no answer and no Ended");
    }

    // An earlier write failed and kept its metadata; the shared store is now stuck. A later successful send must still
    // answer and end (its completion can take up publishing the earlier failure and wait on the stuck write).
    private static async Task SuccessAfterFailedWriteAsync()
    {
        using var after = Open(new MemoryStore(), clock: new Clock());
        var failing = true; var hung = new TaskCompletionSource(); var tries = 0;
        after.UnsettledSendRecorder = _ => { Interlocked.Increment(ref tries); return Volatile.Read(ref failing) ? Task.FromException(new IOException("Synthetic")) : hung.Task; };
        Check(await Within(Catch(() => after.ExecuteAsync("failed-write", "fp", FailsUnsure, CancellationToken.None, "synthetic-chat"))));
        await Until(() => Volatile.Read(ref tries) == 1, "the first warning write to fail");
        await Until(() => after.RunningCount == 0, "the failed send to finish");
        Volatile.Write(ref failing, false);
        var success = after.ExecuteAsync("later-success", "fp", _ => Task.FromResult(new byte[] { 1 }), CancellationToken.None, "synthetic-chat");
        Check(await Within(success), "a successful answer waited on republishing an earlier failure into a stuck store");
        var successRepeat = after.ExecuteAsync("later-success", "fp", _ => Task.FromResult(new byte[] { 2 }), CancellationToken.None, "synthetic-chat");
        Check(await Within(successRepeat) && successRepeat.Result[0] == 1, "a stuck warning write held up the successful send's Ended");
        await Until(() => Volatile.Read(ref tries) == 2, "the earlier failure's warning to be tried again");
        hung.SetResult();
        Console.WriteLine("PASS A successful send after a failed warning write answers and ends while the retried write is stuck");
    }

    // Two failures, the second while the first's warning write is still under way: both are published, without a third
    // completion or a restart (the second can find publication busy, return, and be left for nobody).
    private static async Task ConcurrentFailuresBothPublishedAsync()
    {
        using var journal = Open(new MemoryStore(), clock: new Clock());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new List<string>();
        journal.UnsettledSendRecorder = async operation =>
        {
            if (operation.OperationId == "failure-a") { entered.TrySetResult(); await release.Task; }
            lock (published) published.Add(operation.OperationId);
        };
        var a = journal.ExecuteAsync("failure-a", "fp", FailsUnsure, CancellationToken.None, "synthetic-chat");
        Check(await Within(entered.Task), "the first warning write to begin");
        Check(await Fails(() => journal.ExecuteAsync("failure-b", "fp", FailsUnsure, CancellationToken.None, "synthetic-chat")) is ProtocolException);
        release.SetResult();
        Check(await Fails(() => a) is ProtocolException);
        await Until(() => { lock (published) return published.Count >= 2; }, "both warnings to be published");
        await Task.Delay(50);
        lock (published) Check(published.Order(StringComparer.Ordinal).SequenceEqual(["failure-a", "failure-b"]), "each warning published exactly once: " + published.Count);
        Console.WriteLine("PASS Two failures whose warnings overlap are both published, each once");
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Waited too long for " + what);
            await Task.Delay(3);
        }
    }

    // ---- Finished operations ----

    private static async Task RoundTripAsync()
    {
        using var folder = new Folder();
        var store = new ProtectedFileJournalStore(folder.File, new PassThrough());
        var lines = new List<string>();
        var first = Open(store, lines);
        Check(lines.Single() == "journal loaded entries=0 interrupted=0", "no file is an empty journal: " + string.Join("|", lines));
        await first.ExecuteAsync("sent", "fp-1", Returns(Receipt), CancellationToken.None);
        await first.ExecuteAsync("empty", "fp-2", Returns("{}"u8.ToArray()), CancellationToken.None);
        await first.ExecuteAsync("count", "fp-3", Returns("12"u8.ToArray()), CancellationToken.None);
        Check(await Fails(() => first.ExecuteAsync("refused", "fp-4", _ => throw new SendException(false, "That did not send."), CancellationToken.None)) is ProtocolException);
        Check(await Fails(() => first.ExecuteAsync("unsure", "fp-5", _ => throw new SendException(true, "Maybe."), CancellationToken.None)) is ProtocolException);
        await first.FlushAsync();

        lines.Clear();
        var second = Open(store, lines);
        Check(lines.Single() == "journal loaded entries=5 interrupted=0", string.Join("|", lines));
        Check(second.Count == 5);
        var sent = second.Lookup("sent");
        Check(sent.State == OpState.Done && sent.Result?.GetProperty("chatId").GetString() == "chat-1" && sent.Result?.GetProperty("pendingMessageIds").GetArrayLength() == 2, "a finished send answers as it did");
        Check(second.Lookup("empty").State == OpState.Done && second.Lookup("count").Result?.GetInt32() == 12);
        var refused = second.Lookup("refused");
        // The code survives a restart, its sentence does not: a sentence can name a contact.
        Check(refused.State == OpState.Failed && refused.Error is { Code: ProtocolErrorCodes.SendFailed, Message: "This did not go through before the host restarted.", OutcomeUnknown: false });
        var unsure = second.Lookup("unsure");
        Check(unsure.State == OpState.Failed && unsure.Error is { Code: ProtocolErrorCodes.OutcomeUnknown, OutcomeUnknown: true });
        Check(second.Lookup("never-heard-of").State == OpState.Unknown);
        Check(File.Exists(folder.File) && !File.Exists(folder.File + ".tmp"), "the file is replaced, no temporary one left");
        Console.WriteLine("PASS A journal over a store gives a restarted one the same answers: done with its result, failed with its error, an unknown id still unknown");
    }

    // ---- Running at the crash ----

    private static async Task RunningAtCrashAsync()
    {
        var store = new MemoryStore();
        var first = Open(store);
        // Counted from here: a new journal writes its since at once.
        var opened = store.Writes;
        var entered = new TaskCompletionSource();
        var stuck = first.ExecuteAsync("mid-send", "fp", async ct => { entered.SetResult(); await Task.Delay(Timeout.Infinite, ct); return []; }, CancellationToken.None);
        await Within(entered.Task);
        Check(store.Writes == opened + 1, "an operation is on disk as started before the provider is asked: " + store.Writes);

        // The process dies here: nothing more of `first` is written (its flush is an hour away).
        var lines = new List<string>();
        var second = Open(store, lines);
        Check(lines.Single() == "journal loaded entries=1 interrupted=1", string.Join("|", lines));
        var status = second.Lookup("mid-send");
        Check(status.State == OpState.Failed && status.Error is { Code: ProtocolErrorCodes.OutcomeUnknown, OutcomeUnknown: true } && status.Error.Message == OperationJournal.UnknownSentence, "one that was running is outcome_unknown");
        var ran = 0;
        var again = await Fails(() => second.ExecuteAsync("mid-send", "fp", Returns(Receipt, () => ran++), CancellationToken.None));
        Check(again is ProtocolException { Error.OutcomeUnknown: true } && ran == 0, "and a repeat is told so, and nothing runs");

        // The change made by loading was written, so another restart finds the same and nothing is interrupted again.
        lines.Clear();
        var third = Open(store, lines);
        Check(lines.Single() == "journal loaded entries=1 interrupted=0" && third.Lookup("mid-send").Error?.OutcomeUnknown == true, string.Join("|", lines));
        Check(!stuck.IsCompleted);
        Console.WriteLine("PASS An operation that was running when the host died is on disk as started, and a restarted journal calls it outcome_unknown without running it");
    }

    // ---- Replay ----

    private static async Task ReplayAsync()
    {
        var store = new MemoryStore();
        var first = Open(store);
        var runs = 0;
        var answer = await first.ExecuteAsync("op", "fp-a", Returns(Receipt, () => runs++), CancellationToken.None);
        Check(runs == 1);
        await first.FlushAsync();

        var second = Open(store);
        var replay = await second.ExecuteAsync("op", "fp-a", Returns("{}"u8.ToArray(), () => runs++), CancellationToken.None);
        Check(runs == 1 && replay.AsSpan().SequenceEqual(answer), "a repeat after a restart gets the stored answer and the operation does not run again");
        var different = await Fails(() => second.ExecuteAsync("op", "fp-b", Returns(Receipt, () => runs++), CancellationToken.None));
        Check(different is ProtocolException { Error.Code: ProtocolErrorCodes.InvalidRequest } && runs == 1, "the same id for a different request is refused after a restart too");
        var failedRuns = 0;
        await Fails(() => first.ExecuteAsync("bad", "fp", _ => { failedRuns++; throw new SendException(false, "No."); }, CancellationToken.None));
        await first.FlushAsync();
        var third = Open(store);
        var failedAgain = await Fails(() => third.ExecuteAsync("bad", "fp", Returns(Receipt, () => failedRuns++), CancellationToken.None));
        Check(failedAgain is ProtocolException { Error: { Code: ProtocolErrorCodes.SendFailed, Message: "This did not go through before the host restarted." } } && failedRuns == 1,
            "a stored failure is answered again (its code, with a fixed sentence), not retried");
        Console.WriteLine("PASS After a restart a repeated id gets the stored answer or the stored error and is never run again, and a different request under it is refused");
    }

    // A full journal makes room for a new id, never by dropping the one being repeated: that repeat would run again.
    private static async Task FullReplayAsync()
    {
        var journal = new OperationJournal() { MaxEntries = 3 };
        var runs = 0;
        foreach (var id in new[] { "oldest", "middle", "newest" })
            await journal.ExecuteAsync(id, "fp-" + id, Returns(Receipt, () => runs++), CancellationToken.None);
        Check(runs == 3);
        var replay = await journal.ExecuteAsync("oldest", "fp-oldest", Returns(Receipt, () => runs++), CancellationToken.None);
        Check(runs == 3 && replay.AsSpan().SequenceEqual(Receipt), "repeating the oldest id in a full journal ran it again");
        // A new id still makes room, dropping the oldest finished one.
        await journal.ExecuteAsync("fourth", "fp-fourth", Returns(Receipt, () => runs++), CancellationToken.None);
        Check(runs == 4 && journal.Lookup("oldest").State == OpState.Unknown && journal.Lookup("fourth").State == OpState.Done);
        Console.WriteLine("PASS A full journal answers a repeated id from its entry and makes room only for a new one, so a repeat is never run twice");
    }

    // ---- Which results are kept ----

    private static async Task ResultsAsync()
    {
        var store = new MemoryStore();
        var first = Open(store);
        const string marker = "MARKER-first-message-words";
        var chat = Encoding.UTF8.GetBytes($$"""{"id":"c1","title":"Dana","preview":{"text":"{{marker}}"},"participants":[{"name":"Dana","phone":"+1555"}]}""");
        await first.ExecuteAsync("started", "fp", Returns(chat), CancellationToken.None);
        await first.ExecuteAsync("plain", "fp", Returns(Receipt), CancellationToken.None);
        await first.FlushAsync();
        var text = Encoding.UTF8.GetString(store.Blob!);
        Check(!text.Contains(marker) && !text.Contains("Dana") && !text.Contains("+1555"), "a chat in an answer (its latest message, its people) is not written");
        // A failure's sentence can name a contact (Instagram's first-message one does); only its code is written.
        Check(await Fails(() => first.ExecuteAsync("named", "fp", _ => throw new FirstMessageRequiredException("You and Dana have no Instagram conversation yet."), CancellationToken.None)) is not null);
        await first.FlushAsync();
        text = Encoding.UTF8.GetString(store.Blob!);
        Check(text.Contains("\"named\"") && !text.Contains("Dana"), "a failure's sentence, with the contact it names, is written");

        var second = Open(store);
        var started = second.Lookup("started");
        Check(started.State == OpState.Done && started.Result is null, "it is still recorded as done");
        var ran = 0;
        var replay = await Fails(() => second.ExecuteAsync("started", "fp", Returns(chat, () => ran++), CancellationToken.None));
        Check(replay is ProtocolException { Error.Code: ProtocolErrorCodes.Internal } && ran == 0, "a repeat says the answer is gone rather than running it again or inventing one");
        Check(second.Lookup("plain").Result is not null, "ids are kept");
        Console.WriteLine("PASS Only ids and numbers are kept as an answer; a chat's answer is recorded as done without its text, and a repeat is told it was not kept");
    }

    // ---- Retention ----

    private static async Task PruningAsync()
    {
        var store = new MemoryStore();
        var clock = new Clock();
        var first = Open(store, clock: clock);
        await first.ExecuteAsync("old", "fp", Returns(Receipt), CancellationToken.None);
        clock.Now += TimeSpan.FromHours(23);
        await first.ExecuteAsync("newer", "fp", Returns(Receipt), CancellationToken.None);
        await first.FlushAsync();

        clock.Now += TimeSpan.FromHours(2);
        var lines = new List<string>();
        var second = new OperationJournal(clock, lines.Add, store) { FlushDelay = TimeSpan.FromHours(1) };
        Check(lines.Single() == "journal loaded entries=1 interrupted=0", "the one finished 25 hours ago is dropped at load: " + string.Join("|", lines));
        Check(second.Lookup("old").State == OpState.Unknown && second.Lookup("newer").State == OpState.Done);
        Check(!Encoding.UTF8.GetString(store.Blob!).Contains("\"old\""), "and dropping it was written");

        // By age, on write: what aged out while the server ran is not in the next file.
        var running = new MemoryStore();
        var clock2 = new Clock();
        var host = Open(running, clock: clock2);
        host.MaxAge = TimeSpan.FromHours(1);
        await host.ExecuteAsync("a", "fp", Returns(Receipt), CancellationToken.None);
        clock2.Now += TimeSpan.FromHours(2);
        await host.ExecuteAsync("b", "fp", Returns(Receipt), CancellationToken.None);
        await host.FlushAsync();
        var text = Encoding.UTF8.GetString(running.Blob!);
        Check(!text.Contains("\"a\"") && text.Contains("\"b\""), "an entry past MaxAge is left out of the next write");

        // By count, on write and at load.
        var counted = new MemoryStore();
        var many = Open(counted);
        many.MaxEntries = 3;
        for (var i = 0; i < 6; i++) await many.ExecuteAsync("op-" + i, "fp", Returns(Receipt), CancellationToken.None);
        await many.FlushAsync();
        var onDisk = Open(counted);
        Check(onDisk.Count == 3 && onDisk.Lookup("op-2").State == OpState.Unknown && Enumerable.Range(3, 3).All(i => onDisk.Lookup("op-" + i).State == OpState.Done), "the file holds only what the journal holds");

        // By count, at load: a file holding more than the bound is cut to it, oldest finished first.
        var bigClock = new Clock();
        var builder = new StringBuilder("{\"v\":1,\"entries\":[");
        const int stored = 10_010;
        for (var i = 0; i < stored; i++)
            builder.Append(i == 0 ? "" : ",").Append($"{{\"id\":\"e-{i}\",\"fp\":\"f\",\"state\":\"done\",\"at\":{bigClock.Now.ToUnixTimeMilliseconds() - 100_000 + i},\"result\":{{}}}}");
        builder.Append("]}");
        var big = new MemoryStore { Blob = Encoding.UTF8.GetBytes(builder.ToString()) };
        var bigLines = new List<string>();
        var loaded = new OperationJournal(bigClock, bigLines.Add, big) { FlushDelay = TimeSpan.FromHours(1) };
        Check(bigLines.Single() == "journal loaded entries=10000 interrupted=0" && loaded.Count == 10_000, string.Join("|", bigLines));
        Check(loaded.Lookup("e-9").State == OpState.Unknown && loaded.Lookup("e-10").State == OpState.Done, "the oldest ten are dropped");

        // The defaults a server gets are the in-memory journal's.
        var defaults = Open(new MemoryStore());
        Check(defaults.MaxAge == TimeSpan.FromHours(24) && defaults.MaxEntries == 10_000);
        Console.WriteLine("PASS A stored journal is pruned by age and count at load and on write, with the same limits as the in-memory one");
    }

    // ---- Damaged files ----

    private static async Task DamagedAsync()
    {
        foreach (var (what, bytes, word) in new (string, byte[], string)[]
        {
            ("garbage", "not json at all"u8.ToArray(), "corrupt"),
            ("truncated", """{"v":1,"entries":[{"id":"a","fp":"f","sta"""u8.ToArray(), "corrupt"),
            ("an empty file", [], "corrupt"),
            ("the wrong shape", """[1,2]"""u8.ToArray(), "corrupt"),
            ("a missing member", """{"v":1,"entries":[{"id":"a","state":"done","at":1}]}"""u8.ToArray(), "corrupt"),
            ("an unknown state", """{"v":1,"entries":[{"id":"a","fp":"f","state":"maybe","at":1}]}"""u8.ToArray(), "corrupt"),
            ("a failure without an error", """{"v":1,"entries":[{"id":"a","fp":"f","state":"failed","at":1}]}"""u8.ToArray(), "corrupt"),
            ("a repeated id", """{"v":1,"entries":[{"id":"a","fp":"f","state":"done","at":1},{"id":"a","fp":"f","state":"done","at":2}]}"""u8.ToArray(), "corrupt"),
            ("a newer format", """{"v":2,"entries":[]}"""u8.ToArray(), "version"),
        })
        {
            var store = new MemoryStore { Blob = bytes };
            var lines = new List<string>();
            var journal = Open(store, lines);
            Check(lines.Single() == "journal load failed reason=" + word && journal.Count == 0, what + ": " + string.Join("|", lines));
            var answer = await journal.ExecuteAsync("fresh", "fp", Returns(Receipt), CancellationToken.None);
            await journal.FlushAsync();
            Check(answer.Length > 0 && Open(store).Lookup("fresh").State == OpState.Done, what + ": it carries on and replaces the file");
        }

        // A file this Windows user cannot unprotect, or a store that throws.
        using var folder = new Folder();
        var protector = new PassThrough();
        var real = Open(new ProtectedFileJournalStore(folder.File, protector));
        await real.ExecuteAsync("a", "fp", Returns(Receipt), CancellationToken.None);
        await real.FlushAsync();
        protector.Fail = true;
        var lines2 = new List<string>();
        var unreadable = Open(new ProtectedFileJournalStore(folder.File, protector), lines2);
        Check(lines2.Single() == "journal load failed reason=unreadable" && unreadable.Count == 0, string.Join("|", lines2));
        Check(Regex.IsMatch(lines2.Single(), "^journal load failed reason=[a-z]+$"));
        Console.WriteLine("PASS A corrupt, truncated, mismatched, newer or unreadable file logs one fixed-word line and the journal starts empty without throwing");
    }

    // ---- When it writes ----

    private static async Task FlushPolicyAsync()
    {
        // A start is written before the call; finishes wait for FlushDelay, and a burst shares one write.
        var store = new MemoryStore();
        var journal = Open(store);
        // Counted from here: a new journal writes its since at once.
        store.Writes = 0;
        for (var i = 0; i < 10; i++) await journal.ExecuteAsync("op-" + i, "fp", Returns(Receipt), CancellationToken.None);
        Check(store.Writes == 10, "one write per start, none yet for the finishes: " + store.Writes);
        await journal.FlushAsync();
        Check(store.Writes == 11 && Open(store).Lookup("op-9").State == OpState.Done, "one write for all the finishes");
        await journal.FlushAsync();
        Check(store.Writes == 11, "nothing changed, nothing written");

        // With the real delay, a finish reaches the disk by itself, and a burst of them in one write.
        var timed = new MemoryStore();
        var live = new OperationJournal(store: timed);
        Check(live.FlushDelay == TimeSpan.FromMilliseconds(200));
        live.FlushDelay = TimeSpan.FromMilliseconds(100);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => live.ExecuteAsync("burst-" + i, "fp", Returns(Receipt), CancellationToken.None)));
        await WaitFor(() => Open(timed).Lookup("burst-19").State == OpState.Done);
        Check(timed.Writes <= 20 + 3, "the finishes of a burst share a few writes: " + timed.Writes);

        // Disposing writes what is left.
        var kept = new MemoryStore();
        var closing = Open(kept);
        await closing.ExecuteAsync("last", "fp", Returns(Receipt), CancellationToken.None);
        closing.Dispose();
        Check(Open(kept).Lookup("last").State == OpState.Done, "a host that stops cleanly loses nothing");

        // A store that cannot write does not stop the operation.
        var failing = new MemoryStore { FailWrites = true };
        var lines = new List<string>();
        var careless = Open(failing, lines);
        var ran = 0;
        var result = await careless.ExecuteAsync("still-runs", "fp", Returns(Receipt, () => ran++), CancellationToken.None);
        Check(ran == 1 && result.Length > 0 && lines.Contains("journal write failed reason=io"), "a failed write is logged and the send goes on: " + string.Join("|", lines));
        var repeat = await careless.ExecuteAsync("still-runs", "fp", Returns(Receipt, () => ran++), CancellationToken.None);
        Check(ran == 1 && repeat.Length > 0, "and in this process it still happens once");
        failing.FailWrites = false;
        await careless.FlushAsync();
        Check(Open(failing).Lookup("still-runs").State == OpState.Done, "the next write catches up");

        // What a start costs a send, with a full journal: one serialize, one write.
        using var folder = new Folder();
        var disk = new ProtectedFileJournalStore(folder.File, new PassThrough());
        var full = Open(disk);
        for (var i = 0; i < 1000; i++) await full.ExecuteAsync("fill-" + i, "fingerprint-" + i, Returns(Receipt), CancellationToken.None);
        await full.FlushAsync();
        var clock = Stopwatch.StartNew();
        const int starts = 20;
        for (var i = 0; i < starts; i++) await full.ExecuteAsync("timed-" + i, "fp", Returns(Receipt), CancellationToken.None);
        var each = clock.Elapsed.TotalMilliseconds / starts;
        Check(each < 250, $"a start on a journal of 1,000 took {each:0.0} ms");
        Console.WriteLine($"PASS A start is on disk before the call and costs a send {each:0.0} ms with 1,000 entries; finishes are written once per {live.FlushDelay.TotalMilliseconds:0} ms, a failed write is logged and harmless, Dispose writes the rest");
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("a condition the test waits for never held");
            await Task.Delay(5);
        }
    }

    // ---- No request on disk ----

    private sealed class CleanSender : IMessageSender
    {
        public int Sent;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, "ok"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Sent);
            return Task.FromResult(new SendReceipt(chatId, "pending-" + Sent));
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static async Task NoRequestOnDiskAsync()
    {
        using var folder = new Folder();
        var store = new ProtectedFileJournalStore(folder.File, new PassThrough());
        var lines = new List<string>();
        var journal = Open(store, lines);
        var sender = new CleanSender();
        const string marker = "MARKER-secret-words-7731";
        using (var protocol = LoopbackProtocol.Start(new ProtocolServices(Sender: sender), "0.0.0-test", journal: journal))
        {
            var proxy = new MessagingProxy(protocol.Client, new ServerStateCache());
            await proxy.SendTextAsync("chat-1", marker + " and a second line");
            await proxy.SendTextAsync("chat-1", "something else");
            await journal.FlushAsync();
        }
        Check(sender.Sent == 2);
        var bytes = await File.ReadAllBytesAsync(folder.File);
        Check(bytes.Length > 0 && !Encoding.UTF8.GetString(bytes).Contains("MARKER") && !Encoding.UTF8.GetString(bytes).Contains("second line") && !Encoding.UTF8.GetString(bytes).Contains("something else"), "no word of a send's text is in the persisted bytes");
        using var document = JsonDocument.Parse(bytes);
        var entry = document.RootElement.GetProperty("entries")[0];
        Check(entry.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["at", "fp", "id", "result", "state"]) && entry.GetProperty("fp").GetString()!.Length == 64,
            "an entry is an id, a fingerprint, a state, a time and an answer: " + string.Join(",", entry.EnumerateObject().Select(p => p.Name)));
        foreach (var line in lines) Check(Regex.IsMatch(line, @"^journal (loaded entries=\d+ interrupted=\d+|load failed reason=[a-z]+|write failed reason=[a-z]+)$"), line);
        Console.WriteLine("PASS A marker placed in a send's text never reaches the persisted journal: only ids, fingerprints, states and answers, and its log lines are fixed words");
    }

    // ---- Over the wire, across a server restart ----

    private static async Task WireAsync()
    {
        var store = new MemoryStore();
        var firstSender = new CleanSender();
        var first = Open(store);
        using (var protocol = LoopbackProtocol.Start(new ProtocolServices(Sender: firstSender), "0.0.0-test", journal: first))
            await protocol.Client.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, new("op-wire", "chat-1", "hello"));
        await first.FlushAsync();
        Check(firstSender.Sent == 1);

        // A new server process: a new journal over the same store, a new connection, the same operation id.
        var secondSender = new CleanSender();
        using var restarted = LoopbackProtocol.Start(new ProtocolServices(Sender: secondSender), "0.0.0-test", journal: Open(store));
        var status = await restarted.Client.OperationStatusAsync("op-wire");
        Check(status.State == OpState.Done && status.Result?.GetProperty("chatId").GetString() == "chat-1", "ops.status after a host restart finds the send: " + status.State);
        var again = await restarted.Client.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, new("op-wire", "chat-1", "hello"));
        Check(again.PendingMessageId == "pending-1" && secondSender.Sent == 0, "and the same send, asked again, is answered and not made");
        var unknown = await restarted.Client.OperationStatusAsync("op-other");
        Check(unknown.State == OpState.Unknown);
        Console.WriteLine("PASS Across a host restart ops.status finds a finished send and the same send asked again is answered from the journal, never made twice");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolJournalChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
