using System.Text.Json;
using MessageLink.App.Services.Instagram;

// A conversation's newest page is a GetThread on the real Instagram account each time it is read. After a server
// restart the server's logs showed 7 to 16 of them for one conversation within 30 s, so reads that overlap share one
// helper call, and one asked again within five seconds with nothing announced for the conversation since is answered
// with the page just read (InstagramNewestReads). A fake helper counts ui.messages; nothing here starts a helper or
// contacts Instagram.
internal static class InstagramNewestReadsChecks
{
    private static readonly DateTimeOffset Start = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await BurstAsync();
        await AnnouncedAsync();
        await AgedAsync();
        await ReconnectAsync();
        await FailureAndCancelAsync();
        Sources();
        Console.WriteLine("PASS Instagram's newest page: ten reads in two seconds are one request, and a read after an announcement, after five seconds or on another connection asks again");
    }

    // The helper's ui.messages as the fake has it: counted, held at a gate while the check says, and answered with a
    // page naming the call.
    private sealed class FakeHelper
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public int Cancelled;
        public TaskCompletionSource? Gate;
        public Exception? Fails;

        public async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            if (method != "ui.messages") throw new InvalidOperationException("unexpected_method");
            var n = Interlocked.Increment(ref calls);
            try { if (Gate is { } gate) await gate.Task.WaitAsync(token); }
            catch (OperationCanceledException) { Interlocked.Increment(ref Cancelled); throw; }
            if (Fails is { } failure) throw failure;
            return JsonSerializer.SerializeToElement(new
            {
                messages = new[] { new { id = "m" + n, chatId = "t1", sender = "456", at = 1000L + n, outgoing = false } },
                hasMore = true, cursor = "c" + n,
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }

        public Func<CancellationToken, Task<InstagramMessagePage>> Read(string chat) => async token =>
            (await CallAsync("ui.messages", new { chatId = chat }, token)).Deserialize<InstagramMessagePage>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private static async Task BurstAsync()
    {
        var now = Start;
        var reads = new InstagramNewestReads(new InstagramSessionKnowledge(), () => now);
        var helper = new FakeHelper { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var connection = new object();
        // Five at once while Instagram is answering: one request between them.
        var together = Enumerable.Range(0, 5).Select(_ => reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None)).ToArray();
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(20);
        Check(helper.Calls == 1, "overlapping reads asked " + helper.Calls + " times");
        helper.Gate.SetResult();
        var answered = await Task.WhenAll(together);
        Check(answered.All(item => item.Page.Messages[0].Id == "m1") && answered.Count(item => item.Answer == InstagramNewestAnswer.Asked) == 1
            && answered.Count(item => item.Answer == InstagramNewestAnswer.Shared) == 4, string.Join(",", answered.Select(item => item.Answer)));
        // Five more over the next two seconds: the page just read. Ten reads, one request.
        for (var i = 1; i <= 5; i++)
        {
            now = Start.AddMilliseconds(400 * i);
            var again = await reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None);
            Check(again.Answer == InstagramNewestAnswer.Held && again.Page.Messages[0].Id == "m1", "read " + i + " was " + again.Answer);
        }
        Check(helper.Calls == 1, "ten reads in two seconds asked " + helper.Calls + " times");
        // Another conversation, and the same one on another helper connection, are their own.
        Check((await reads.ReadAsync(connection, "chat-2", helper.Read("t2"), CancellationToken.None)).Answer == InstagramNewestAnswer.Asked && helper.Calls == 2);
        Check((await reads.ReadAsync(new object(), "chat-1", helper.Read("t1"), CancellationToken.None)).Answer == InstagramNewestAnswer.Asked && helper.Calls == 3);
    }

    private static async Task AnnouncedAsync()
    {
        var now = Start;
        var reads = new InstagramNewestReads(new InstagramSessionKnowledge(), () => now);
        var helper = new FakeHelper();
        var connection = new object();
        await reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None);
        Check(helper.Calls == 1);
        // A poll found it moved (or an arrival, or this app's own send): the next read asks, a second later or not.
        reads.Announced("chat-1");
        now = now.AddSeconds(1);
        var after = await reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None);
        Check(after.Answer == InstagramNewestAnswer.Asked && after.Page.Messages[0].Id == "m2" && helper.Calls == 2, "a read after an announcement was " + after.Answer);
        // Another conversation's announcement leaves this one's page.
        reads.Announced("chat-9");
        Check((await reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None)).Answer == InstagramNewestAnswer.Held && helper.Calls == 2);

        // A read that began before an announcement is not shared with a reader after it, and is not held.
        helper.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        reads.Announced("chat-1");
        var early = reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None);
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(20);
        reads.Announced("chat-1");
        var late = reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None);
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(20);
        Check(helper.Calls == 4, "a read after an announcement joined one from before it: " + helper.Calls);
        var gate = helper.Gate;
        helper.Gate = null;
        gate.SetResult();
        Check((await early).Answer == InstagramNewestAnswer.Asked && (await late).Answer == InstagramNewestAnswer.Asked);
        // Whichever finished last, the later read says it began later (the knowledge holds its page), and so does its
        // reuse.
        var next = await reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None);
        Check(next.Answer == InstagramNewestAnswer.Held && next.Page.Messages[0].Id == "m4" && helper.Calls == 4, "the page held was " + next.Page.Messages[0].Id);
        Check((await late).Started > (await early).Started && next.Started == (await late).Started);
    }

    private static async Task AgedAsync()
    {
        var now = Start;
        var reads = new InstagramNewestReads(new InstagramSessionKnowledge(), () => now);
        var helper = new FakeHelper();
        var connection = new object();
        await reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None);
        now = Start.AddMilliseconds(4999);
        Check((await reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None)).Answer == InstagramNewestAnswer.Held && helper.Calls == 1);
        // Five seconds after the page was read: asked again.
        now = Start.AddSeconds(5);
        Check((await reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None)).Answer == InstagramNewestAnswer.Asked && helper.Calls == 2, "a read after five seconds was reused");
        // A clock that went back does not make a page fresher.
        now = Start.AddSeconds(-30);
        Check((await reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None)).Answer == InstagramNewestAnswer.Asked && helper.Calls == 3);
        reads.Clear();
        Check((await reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None)).Answer == InstagramNewestAnswer.Asked && helper.Calls == 4);
    }

    // The helper is replaced while a read of the old one is still out: its answer, coming after the clear and after the
    // new helper's own read of the same conversation, is not held in place of the new page, so the next read on the new
    // helper is answered without asking Instagram again.
    private static async Task ReconnectAsync()
    {
        var now = Start;
        var knowledge = new InstagramSessionKnowledge();
        var reads = new InstagramNewestReads(knowledge, () => now);
        var old = new FakeHelper { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var oldConnection = new object();
        var late = reads.ReadAsync(oldConnection, "chat-1", old.Read("t1"), CancellationToken.None);
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(20);
        reads.Clear();
        var fresh = new FakeHelper();
        var connection = new object();
        var first = await reads.ReadAsync(connection, "chat-1", fresh.Read("t1"), CancellationToken.None);
        Check(first.Answer == InstagramNewestAnswer.Asked && !knowledge.Retired(first.Started) && fresh.Calls == 1);
        old.Gate.SetResult();
        var answered = await late;
        Check(knowledge.Retired(answered.Started), "the read begun before the clear is not counted as retired");
        var next = await reads.ReadAsync(connection, "chat-1", fresh.Read("t1"), CancellationToken.None);
        Check(next.Answer == InstagramNewestAnswer.Held && fresh.Calls == 1, "the old helper's late answer replaced the new one's page: " + next.Answer);

        // Answered after the clear with nothing read since: held for nobody.
        var alone = new InstagramSessionKnowledge();
        var lone = new InstagramNewestReads(alone, () => now);
        old.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = lone.ReadAsync(oldConnection, "chat-2", old.Read("t2"), CancellationToken.None);
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(20);
        lone.Clear();
        old.Gate.SetResult();
        await pending;
        var calls = old.Calls;
        Check((await lone.ReadAsync(oldConnection, "chat-2", old.Read("t2"), CancellationToken.None)).Answer == InstagramNewestAnswer.Asked && old.Calls == calls + 1,
            "a read retired by the clear was held");
    }

    private static async Task FailureAndCancelAsync()
    {
        var now = Start;
        var reads = new InstagramNewestReads(new InstagramSessionKnowledge(), () => now);
        var helper = new FakeHelper { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously), Fails = new InvalidOperationException("request_timeout") };
        var connection = new object();
        // A failure fails everyone waiting on it, and nothing is held from it.
        var both = new[] { reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None), reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None) };
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(20);
        helper.Gate.SetResult();
        foreach (var read in both) Check(await Catch(read) is InvalidOperationException { Message: "request_timeout" });
        Check(helper.Calls == 1);
        helper.Fails = null;
        Check((await reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None)).Answer == InstagramNewestAnswer.Asked && helper.Calls == 2);

        // One reader giving up leaves the read to the others; the last one giving up stops it, as it would stop a
        // reader's own read.
        reads.Announced("chat-1");
        helper.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var one = reads.ReadAsync(connection, "chat-1", helper.Read("t1"), first.Token);
        var two = reads.ReadAsync(connection, "chat-1", helper.Read("t1"), second.Token);
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(20);
        first.Cancel();
        Check(await Catch(one) is OperationCanceledException);
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(20);
        Check(Volatile.Read(ref helper.Cancelled) == 0 && !two.IsCompleted, "one reader giving up stopped the read for the other");
        second.Cancel();
        Check(await Catch(two) is OperationCanceledException);
        await Until(() => Volatile.Read(ref helper.Cancelled) != 0);
        Check(Volatile.Read(ref helper.Cancelled) == 1, "the read went on with nobody waiting");
        helper.Gate = null;
        Check((await reads.ReadAsync(connection, "chat-1", helper.Read("t1"), CancellationToken.None)).Answer == InstagramNewestAnswer.Asked && helper.Calls == 4);
    }

    // The backend's wiring, read as text: newest reads go through the sharing, every change this app makes to a
    // conversation announces it, and the poll announces what moved before it announces or reads anything.
    private static void Sources()
    {
        string Read(string name) => File.ReadAllText(Path.Combine(Root(), "src", "MessageLink.Backends", "Services", "Instagram", name)).ReplaceLineEndings("\n");
        var backend = Read("InstagramBackend.cs");
        Check(backend.Contains("await newestReads.ReadAsync(started, chatId, AskAsync, cancellationToken)", StringComparison.Ordinal), "newest reads bypass the sharing");
        Check(backend.Split("finally { Announced(chatId); }").Length - 1 == 5, "a send, reply, file, change or mark-read does not announce its conversation");
        foreach (var method in new[] { "\"ui.sendText\", new", "InstagramMediaTransfer.RunAsync(", "parameters(known.NativeChat(chatId))", "\"ui.markRead\"" })
        {
            var at = backend.IndexOf(method, StringComparison.Ordinal);
            Check(at > 0 && backend.IndexOf("finally { Announced(chatId); }", at, StringComparison.Ordinal) is var announced and > 0
                && announced - at < 2000, method + " is not followed by its announcement");
        }
        var poll = backend.IndexOf("foreach (var chat in changed) Announced(known.Chat(chat.Id));", StringComparison.Ordinal);
        Check(poll > 0 && poll < backend.IndexOf("realtime.Writer.TryWrite(new(RealtimeKind.ChatChanged", StringComparison.Ordinal)
            && poll < backend.IndexOf("await ReadArrivalsAsync(started, known, partial, cancellationToken)", StringComparison.Ordinal), "the poll announces after it reads or tells");
        Check(Read("InstagramBackend.Directory.cs").Contains("Announced(owner.Chat(chat.Id));", StringComparison.Ordinal), "a first message or a new group does not announce its conversation");
    }

    private static async Task<Exception?> Catch<T>(Task<T> task)
    {
        try { await task; return null; }
        catch (Exception failure) { return failure; }
    }

    private static string Root()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at InstagramNewestReadsChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
