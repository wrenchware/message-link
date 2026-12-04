using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using MessageLink.App.Services.Helpers;

internal static class HelperConcurrencyChecks
{
    public static async Task RunAsync()
    {
        Check(HelperRequests.TimeoutFor("pair.finish") > TimeSpan.FromMinutes(6) && HelperRequests.TimeoutFor("ui.messages") == TimeSpan.FromSeconds(135));
        Console.WriteLine("PASS Helper IPC gives phone pairing its full advertised challenge window");
        var frames = Channel.CreateUnbounded<JsonElement>();
        var writing = 0;
        var failures = 0;
        var requests = new HelperRequests(async (frame, token) =>
        {
            if (Interlocked.Increment(ref writing) != 1) throw new Exception("Frames overlapped");
            await Task.Yield();
            frames.Writer.TryWrite(JsonSerializer.Deserialize<JsonElement>(frame));
            Interlocked.Decrement(ref writing);
        }, () => Interlocked.Increment(ref failures));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var methods = new[] { "ui.messagePage", "ui.mediaRead", "ui.avatar", "ui.linkPreviews" };
        var calls = methods.Select(m => requests.CallAsync(m, new { value = m }, token)).ToArray();
        var sent = new List<JsonElement>();
        for (var i = 0; i < calls.Length; i++) sent.Add(await frames.Reader.ReadAsync(token));
        foreach (var frame in sent.AsEnumerable().Reverse())
            requests.Accept(JsonSerializer.SerializeToElement(new { id = frame.GetProperty("id").GetInt32(), result = frame.GetProperty("method").GetString() }));
        for (var i = 0; i < calls.Length; i++) Check((await calls[i]).GetProperty("result").GetString() == methods[i]);

        using var abandoned = new CancellationTokenSource();
        var cancelled = requests.CallAsync("ui.messagePage", null, abandoned.Token);
        var cancelledFrame = await frames.Reader.ReadAsync(token);
        abandoned.Cancel();
        await Cancelled(cancelled);
        var cancelFrame = await frames.Reader.ReadAsync(token);
        Check(cancelFrame.GetProperty("cancel").GetInt32() == cancelledFrame.GetProperty("id").GetInt32());
        var healthy = requests.CallAsync("ui.avatar", null, token);
        var healthyFrame = await frames.Reader.ReadAsync(token);
        Reply(requests, healthyFrame, "healthy");
        Check((await healthy).GetProperty("result").GetString() == "healthy");
        Reply(requests, cancelledFrame, "late");
        Check(failures == 0);

        // Cancelling a submitted send neither emits cancellation nor retries the mutation.
        using var sendCancellation = new CancellationTokenSource();
        var send = requests.CallAsync("ui.sendText", new { text = "synthetic" }, sendCancellation.Token, true);
        var sendFrame = await frames.Reader.ReadAsync(token);
        sendCancellation.Cancel();
        await Cancelled(send);
        Check(!frames.Reader.TryRead(out _));
        Reply(requests, sendFrame, "accepted");

        var backlog = Enumerable.Range(0, 64).Select(_ => requests.CallAsync("ui.mediaRead", null, token)).ToArray();
        var backlogFrames = new List<JsonElement>();
        for (var i = 0; i < 64; i++) backlogFrames.Add(await frames.Reader.ReadAsync(token));
        var skipped = await requests.CallAsync("ui.typing", null, token, skipIfBusy: true);
        Check(skipped.GetProperty("skipped").GetBoolean());
        using var queuedCancellation = new CancellationTokenSource();
        var queued = requests.CallAsync("ui.avatar", null, queuedCancellation.Token);
        queuedCancellation.Cancel();
        await Cancelled(queued);
        Check(!frames.Reader.TryRead(out _));
        requests.Close();
        foreach (var call in backlog) await Disconnected(call);

        // A replacement has its own correlation table. Old-generation completion cannot reach it.
        var replacementFrames = Channel.CreateUnbounded<JsonElement>();
        var replacement = new HelperRequests((frame, _) =>
        { replacementFrames.Writer.TryWrite(JsonSerializer.Deserialize<JsonElement>(frame)); return Task.CompletedTask; }, () => { });
        var newCall = replacement.CallAsync("hello", null, token);
        var newFrame = await replacementFrames.Reader.ReadAsync(token);
        requests.Accept(JsonSerializer.SerializeToElement(new { id = newFrame.GetProperty("id").GetInt32(), result = "stale" }));
        Check(!newCall.IsCompleted);
        Reply(replacement, newFrame, "new");
        Check((await newCall).GetProperty("result").GetString() == "new");
        replacement.Close();

        var failedWrite = new HelperRequests((_, _) => throw new IOException("synthetic partial write"), () => Interlocked.Increment(ref failures));
        await Disconnected(failedWrite.CallAsync("ui.sendText", null, token));
        Check(failures == 1);
        var timeoutFailures = 0;
        var timeoutStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mute = new HelperRequests((_, _) => Task.CompletedTask, () => { Interlocked.Increment(ref timeoutFailures); timeoutStopped.TrySetResult(); }, TimeSpan.FromMilliseconds(30));
        var silentCalls = new[] { mute.CallAsync("ui.mediaRead", null, token), mute.CallAsync("ui.sendText", null, token) };
        foreach (var call in silentCalls) await Disconnected(call);
        await timeoutStopped.Task.WaitAsync(token);
        // Close's transition is atomic even when multiple reply deadlines expire together.
        Check(timeoutFailures == 1);
        Console.WriteLine("PASS Concurrent helper correlation, frame serialization, isolated cancellation, bounded backlog, uncertain sends and generation teardown");

        await UserActionsPassReadsAsync(token);
        await GroupChangesCountAsync(token);
        MethodTableMatchesHelpers();
    }

    // Edit, unsend and batch photos are mutations, so they never wait behind a history crawl's reads. Called as the
    // backends call them, with no priority given, they go ahead of the queued reads, in their own order.
    private static async Task UserActionsPassReadsAsync(CancellationToken token)
    {
        var frames = Channel.CreateUnbounded<string>();
        using var step = new SemaphoreSlim(0);
        var requests = new HelperRequests(async (frame, writeToken) =>
        {
            frames.Writer.TryWrite(JsonSerializer.Deserialize<JsonElement>(frame).GetProperty("method").GetString()!);
            await step.WaitAsync(writeToken);
        }, () => { });
        var holding = requests.CallAsync("ui.messagePage", null, token);
        Check(await frames.Reader.ReadAsync(token) == "ui.messagePage", "the first read was not written");
        var reads = new[] { "ui.mediaRead", "ui.avatar" };
        var users = new[] { "ui.editMessage", "ui.deleteMessage", "ui.mediaBatchStage", "ui.sendMediaBatch" };
        var calls = reads.Concat(users).Select(method => requests.CallAsync(method, null, token)).Prepend(holding).ToArray();
        step.Release(calls.Length);
        var order = new List<string>();
        for (var i = 1; i < calls.Length; i++) order.Add(await frames.Reader.ReadAsync(token));
        Check(order.SequenceEqual(users.Concat(reads)), "a user action waited behind a background read: " + string.Join(",", order));
        Check(requests.MutationsInFlight == 3, $"{requests.MutationsInFlight} mutations counted, not edit, delete and batch send");
        requests.Close();
        foreach (var call in calls) await Disconnected(call);
        Check(!HelperMethods.IsPriority("ui.typing") && !HelperMethods.IsMutation("ui.typing") && HelperMethods.IsPriority("ui.sendPermission")
            && !HelperMethods.IsMutation("ui.sendPermission") && !HelperMethods.IsPriority("ui.mediaBatchDiscard") && !HelperMethods.IsPriority("ui.messagePage"),
            "typing, permission, discard or a read changed column");
        Console.WriteLine("PASS An edit, an unsend and a batch photo send go ahead of queued background reads, and count as sends");
    }

    // Messenger's group changes are counted too, or a restart's idle seal and shutdown's wait for sends could cut one
    // off with its outcome unknown. Held unanswered, each keeps the seal refused and shutdown's wait open
    // until it is answered.
    private static async Task GroupChangesCountAsync(CancellationToken token)
    {
        var frames = Channel.CreateUnbounded<JsonElement>();
        var requests = new HelperRequests((frame, _) =>
        {
            frames.Writer.TryWrite(JsonSerializer.Deserialize<JsonElement>(frame));
            return Task.CompletedTask;
        }, () => { });
        var methods = new[] { "ui.renameGroup", "ui.addGroupMembers", "ui.removeGroupMember" };
        var calls = methods.Select(method => requests.CallAsync(method, new { chatId = "synthetic" }, token)).ToArray();
        var sent = new List<JsonElement>();
        foreach (var _ in methods) sent.Add(await frames.Reader.ReadAsync(token));
        Check(requests.MutationsInFlight == 3 && !requests.CloseIfIdle(), "a group change in flight let the helper be sealed");
        var settled = requests.WhenMutationsSettledAsync(TimeSpan.FromSeconds(3));
        for (var i = 0; i < sent.Count; i++)
        {
            // Fixed: the shutdown wait gives no signal that it is still waiting; stopping early would show after a moment.
            await Task.Delay(60, token);
            Check(!settled.IsCompleted, $"shutdown stopped waiting with {sent.Count - i} group changes unanswered");
            Reply(requests, sent[i], "done");
        }
        Check(await settled, "shutdown's wait ran out after every group change was answered");
        foreach (var call in calls) Check((await call).GetProperty("result").GetString() == "done", "a group change lost its answer");
        Check(requests.MutationsInFlight == 0 && requests.CloseIfIdle(), "the helper stayed unsealable once the group changes were answered");
        Console.WriteLine("PASS A group rename or member change in flight refuses a restart's seal, and shutdown waits for its answer");
    }

    // Each helper's mutationMethod (dispatch.go) is what it queues with the sends. Every one of those is a mutation
    // here unless it is one the other side never sees, and every mutation here is one some helper queues, so a method
    // added on either side without the other fails here instead of being cut off at a restart.
    private static void MethodTableMatchesHelpers()
    {
        var root = RepositoryRoot();
        var queued = new HashSet<string>(StringComparer.Ordinal);
        foreach (var helper in new[] { "GoogleMessages", "Messenger", "GoogleVoice", "Instagram" })
        {
            var source = File.ReadAllText(Path.Combine(root, "helpers", helper, "helper", "dispatch.go")).ReplaceLineEndings("\n");
            var body = System.Text.RegularExpressions.Regex.Match(source, @"func mutationMethod\(method string\) bool \{\n(.*?)\n\}", System.Text.RegularExpressions.RegexOptions.Singleline);
            Check(body.Success, $"{helper}'s mutationMethod was not found");
            var methods = System.Text.RegularExpressions.Regex.Matches(body.Groups[1].Value, "\"([^\"]+)\"").Select(match => match.Groups[1].Value).ToArray();
            Check(methods.Length > 0, $"{helper}'s mutationMethod lists nothing");
            foreach (var method in methods)
                Check(HelperMethods.IsMutation(method) || HelperMethods.HelperQueuedOnly.Contains(method),
                    $"{helper} queues {method} with its sends, but the transport doesn't count it (HelperMethods)");
            queued.UnionWith(methods);
        }
        foreach (var method in HelperMethods.Mutations)
            Check(queued.Contains(method), $"{method} is counted as a mutation, but no helper queues it");
        foreach (var method in HelperMethods.HelperQueuedOnly)
            Check(!HelperMethods.IsMutation(method), $"{method} is both a mutation and queued-only");
        Console.WriteLine("PASS The transport's method table counts every send each helper queues with its sends");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Reply(HelperRequests requests, JsonElement frame, string result) => requests.Accept(JsonSerializer.SerializeToElement(new { id = frame.GetProperty("id").GetInt32(), result }));
    private static async Task Cancelled(Task task) { try { await task; throw new Exception("Cancellation ignored"); } catch (OperationCanceledException) { } }
    private static async Task Disconnected(Task task) { try { await task; throw new Exception("Disconnect ignored"); } catch (IOException) { } }
    private static void Check(bool condition, string? what = null) { if (!condition) throw new Exception("Helper concurrency regression" + (what is null ? "" : ": " + what)); }
}
