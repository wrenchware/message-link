using System.Text.Json;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Backend;

// Media to and from a helper, the one chunk loop every service uses (HelperMediaTransfer), over a real HelperConnection
// whose other end is a stand-in helper (FakeHelperProcess) with the real ones' single staging buffer. Nothing here starts
// a helper or contacts a service.
internal static class HelperMediaTransferChecks
{
    // Small enough that a few bytes cross several chunks.
    private static readonly HelperMediaRules Rules = new(4, 16, 16, EmptyMedia.File);

    public static async Task RunAsync()
    {
        await ChunksAsync();
        await EmptyTotalAsync();
        await PendingAsync();
        await ConcurrentUploadsAsync();
        await StagingOutcomesAsync();
        await TurnIsGivenBackAsync();
    }

    // ---- Downloads
    // ------------------------------------------------------------------------------------------------------

    private static object Chunk(byte[] data, int total, int next) => new { data = Convert.ToBase64String(data), total, next };

    // A helper answering ui.mediaRead with the given chunks in turn, recording each offset asked for.
    private static async Task<(byte[]? Bytes, Exception? Failure, int Reads)> ReadAsync(HelperMediaRules rules, params object[] answers)
    {
        var reads = 0;
        var process = new FakeHelperProcess((method, _, _) => Task.FromResult<object?>(answers[Math.Min(Interlocked.Increment(ref reads) - 1, answers.Length - 1)]));
        await using var helper = HelperConnection.Over(process, "media-helper");
        using var into = new MemoryStream();
        try
        {
            await HelperMediaTransfer.ReadAsync(rules, Call(helper), offset => new { id = "m", offset }, into, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            return (into.ToArray(), null, reads);
        }
        catch (TimeoutException) { throw new Exception("Media transfer regression: a download never finished"); }
        catch (Exception failure) { return (null, failure, reads); }
    }

    // Every way a chunk can disagree with the file it belongs to is refused at that chunk, before its bytes are kept.
    private static async Task ChunksAsync()
    {
        var whole = await ReadAsync(Rules, Chunk([1, 2, 3, 4], 6, 4), Chunk([5, 6], 6, 6));
        Check(whole.Bytes is [1, 2, 3, 4, 5, 6] && whole.Reads == 2, "a file in two chunks");

        (string Case, object[] Answers, int Reads)[] refused =
        [
            ("next is not offset plus the chunk", [Chunk([1, 2], 6, 3)], 1),
            ("next past the total", [Chunk([1, 2], 1, 2)], 1),
            ("the total changes partway", [Chunk([1, 2], 6, 2), Chunk([3, 4], 7, 4), Chunk([5, 6, 7], 7, 7)], 2),
            ("the total over the limit", [Chunk([1, 2], 17, 2)], 1),
            ("a chunk larger than the chunk size", [Chunk([1, 2, 3, 4, 5], 6, 5)], 1),
            ("a negative total", [Chunk([], -1, 0)], 1),
            ("no bytes before the end", [Chunk([1, 2], 6, 2), Chunk([], 6, 2)], 2),
        ];
        foreach (var (name, answers, reads) in refused)
        {
            var read = await ReadAsync(Rules, answers);
            Check(read.Failure is IOException { Message: "Invalid media chunk." } && read.Reads == reads, name);
        }
        Console.WriteLine("PASS A media download refuses a chunk with the wrong offset or next, a changed size, a size over the limit or an oversized chunk");
    }

    // A total of 0 means what that service's helper means by it: an empty file, a malformed answer, or not yet.
    private static async Task EmptyTotalAsync()
    {
        var empty = Chunk([], 0, 0);
        Check((await ReadAsync(Rules, empty)).Bytes is [], "an empty file where the helper sends one");
        Check((await ReadAsync(Rules with { Empty = EmptyMedia.Invalid }, empty)).Failure is IOException { Message: "Invalid media chunk." },
            "an empty answer where the helper never sends one");
        Check((await ReadAsync(Rules with { Empty = EmptyMedia.NotYet }, empty)).Failure is BackendException { Failure: BackendFailure.Unavailable },
            "an empty answer where the file is not ready");
        Console.WriteLine("PASS A media download whose total is 0 is an empty file, a malformed answer or not yet, as the service's rules say");
    }

    // "pending" is asked again; a download that stays pending past its deadline gives up.
    private static async Task PendingAsync()
    {
        var pending = new { pending = true };
        var later = await ReadAsync(Rules, pending, Chunk([1], 1, 1));
        Check(later.Bytes is [1] && later.Reads == 2, "a file that was pending, then ready");
        var never = await ReadAsync(Rules with { Deadline = TimeSpan.FromMilliseconds(100) }, pending);
        Check(never.Failure is BackendException { Failure: BackendFailure.Unavailable }, "a file that stays pending");
        Console.WriteLine("PASS A pending media download asks again, and gives up at its deadline");
    }

    // ---- Uploads
    // --------------------------------------------------------------------------------------------------------

    // The helpers' staging as sendmedia.go has it: one buffer, reset by a chunk at offset zero, consumed by the send.
    private sealed class StagingHelper
    {
        private readonly object gate = new();
        private byte[] upload = [];
        public List<(string Chat, byte[] Bytes)> Sent { get; } = [];
        public Func<string, Task>? Pause { get; set; }
        public int Next { get; set; } = -1;

        public HelperConnection Connect() => HelperConnection.Over(new FakeHelperProcess(AnswerAsync), "staging-helper");

        private async Task<object?> AnswerAsync(string method, JsonElement parameters, CancellationToken token)
        {
            if (Pause is { } pause) await pause(method);
            lock (gate)
            {
                if (method == "ui.mediaStage")
                {
                    var offset = parameters.GetProperty("offset").GetInt32();
                    if (offset == 0) upload = [];
                    if (offset != upload.Length) throw new InvalidOperationException("invalid_params");
                    upload = [.. upload, .. parameters.GetProperty("data").GetBytesFromBase64()];
                    return new { next = Next >= 0 ? Next : upload.Length };
                }
                var file = upload;
                upload = [];
                if (file.Length == 0) throw new InvalidOperationException("no_media_staged");
                Sent.Add((parameters.GetProperty("chatId").GetString()!, file));
                return new { id = "m" + Sent.Count };
            }
        }
    }

    private static byte[] Bytes(byte fill, int length) => Enumerable.Repeat(fill, length).ToArray();

    private static Task<JsonElement> Upload(HelperMediaTransfer transfer, HelperConnection helper, string chat, byte[] bytes,
        CancellationToken token = default, long? length = null) =>
        transfer.SendAsync(Call(helper), [new HelperMediaFile(length ?? bytes.Length, _ => Task.FromResult<Stream>(new MemoryStream(bytes)))],
            send => helper.CallAsync("ui.sendMedia", new { chatId = chat }, send), token);

    private static async Task ConcurrentUploadsAsync()
    {
        var rules = new HelperMediaRules(1000, 10_000, 10_000, EmptyMedia.File);
        var sizes = new[] { 5000, 3000, 7000, 2500 };
        // Without a shared turn the fake does what the real helper would: one file is sent holding the other's bytes,
        // or a chunk lands on another's. If this control passed with the turn in place the check below would prove
        // nothing.
        var unguarded = new StagingHelper();
        await using (var helper = unguarded.Connect())
        {
            var tasks = sizes.Select((size, index) => Upload(new HelperMediaTransfer(rules), helper, "chat" + index, Bytes((byte)(index + 1), size))).ToArray();
            var mixed = false;
            try { await Task.WhenAll(tasks); } catch (Exception) { mixed = true; }
            mixed |= unguarded.Sent.Any(sent => { var index = int.Parse(sent.Chat[4..]); return sent.Bytes.Length != sizes[index] || sent.Bytes.Any(value => value != index + 1); });
            Check(mixed, "the control mixes files up without a turn");
        }

        var staging = new StagingHelper();
        await using (var helper = staging.Connect())
        {
            var transfer = new HelperMediaTransfer(rules);
            await Task.WhenAll(sizes.Select((size, index) => Upload(transfer, helper, "chat" + index, Bytes((byte)(index + 1), size))));
            Check(staging.Sent.Count == sizes.Length, "every file was sent");
            for (var index = 0; index < sizes.Length; index++)
            {
                var sent = staging.Sent.Single(item => item.Chat == "chat" + index);
                Check(sent.Bytes.Length == sizes[index] && sent.Bytes.All(value => value == index + 1), "file " + index + " holds its own bytes");
            }
        }
        Console.WriteLine("PASS Concurrent media uploads each deliver their own bytes to their own conversation (and the same fake mixes them up without the turn)");
    }

    // Until the send begins nothing was sent, whatever failed, and the send is never asked: the file changed, grew past
    // the limit, or the helper disagreed about what it holds. The helper's definite refusal passes on as it gave it.
    // Once the send began, its failure is the transport's to say.
    private static async Task StagingOutcomesAsync()
    {
        var staging = new StagingHelper();
        await using var helper = staging.Connect();
        var transfer = new HelperMediaTransfer(new HelperMediaRules(4, 16, 16, EmptyMedia.File));

        bool NotSent(Exception? failure, string cause) =>
            failure is HelperStageException { InnerException: IOException inner } && inner.Message == cause
            && HelperFailure.Outcome(failure) == HelperOutcome.Unwritten && !HelperFailure.MayHaveHappened(failure);

        Check(NotSent(await Failure(Upload(transfer, helper, "a", Bytes(1, 10), length: 12)), "File changed."), "a file shorter than offered");
        Check(NotSent(await Failure(Upload(transfer, helper, "a", Bytes(1, 10), length: 8)), "File changed or too large."), "a file longer than offered");
        Check(NotSent(await Failure(Upload(transfer, helper, "a", Bytes(1, 20))), "File changed or too large."), "a file over the limit");
        Check(NotSent(await Failure(Upload(transfer, helper, "a", [])), "File changed."), "an empty file");
        staging.Next = 1;
        Check(NotSent(await Failure(Upload(transfer, helper, "a", Bytes(1, 10))), "Upload offset mismatch."), "the helper holding something else");
        staging.Next = -1;
        Check(staging.Sent.Count == 0, "a file not staged whole was sent");

        staging.Pause = method => method == "ui.mediaStage" ? throw new InvalidOperationException("invalid_params") : Task.CompletedTask;
        Check(await Failure(Upload(transfer, helper, "a", Bytes(1, 10))) is HelperErrorException { Code: "invalid_params", Outcome: HelperOutcome.Refused },
            "the helper's refusal while staging");
        staging.Pause = method => method == "ui.mediaStage" ? throw new InvalidOperationException("internal_error") : Task.CompletedTask;
        Check(await Failure(Upload(transfer, helper, "a", Bytes(1, 10))) is HelperStageException { InnerException: HelperErrorException { Code: "internal_error" } } staged
            && HelperFailure.Outcome(staged) == HelperOutcome.Unwritten, "a staging call the helper failed");
        staging.Pause = method => method == "ui.sendMedia" ? throw new InvalidOperationException("internal_error") : Task.CompletedTask;
        Check(await Failure(Upload(transfer, helper, "a", Bytes(1, 10))) is HelperErrorException { Outcome: HelperOutcome.Unknown } sendFailed
            && HelperFailure.MayHaveHappened(sendFailed), "a send that failed after it began");

        // Cancelled, or the helper closing, while a chunk is on its way: still nothing sent, and never a cancellation
        // that would read as a send that may have gone.
        var gate = new TaskCompletionSource();
        staging.Pause = method => method == "ui.mediaStage" ? gate.Task : Task.CompletedTask;
        using (var cancel = new CancellationTokenSource())
        {
            var cancelled = Upload(transfer, helper, "a", Bytes(1, 10), cancel.Token);
            await Task.Delay(20);
            cancel.Cancel();
            Check(await Failure(cancelled) is HelperStageException { InnerException: OperationCanceledException } stopped && !HelperFailure.MayHaveHappened(stopped),
                "an upload cancelled while staging");
        }
        var closing = new StagingHelper { Pause = method => method == "ui.mediaStage" ? gate.Task : Task.CompletedTask };
        var closed = closing.Connect();
        var interrupted = Upload(transfer, closed, "a", Bytes(1, 10));
        await Task.Delay(20);
        await closed.DisposeAsync();
        Check(await Failure(interrupted) is HelperStageException gone && !HelperFailure.MayHaveHappened(gone), "an upload whose helper closed while staging");
        gate.SetResult();
        staging.Pause = null;
        Check(staging.Sent.Count == 0 && closing.Sent.Count == 0, "an interrupted upload was sent");
        Console.WriteLine("PASS A media upload that fails before its send is never sent and says so; one that fails after is the transport's to classify");
    }

    private static async Task TurnIsGivenBackAsync()
    {
        var staging = new StagingHelper();
        await using var helper = staging.Connect();
        var transfer = new HelperMediaTransfer(new HelperMediaRules(1000, 10_000, 10_000, EmptyMedia.File));

        // A failure while staging or sending gives the turn back, so the next file is not stuck behind it, and what runs
        // afterward runs inside it.
        var fail = true;
        staging.Pause = method => fail && method == "ui.sendMedia" ? throw new InvalidOperationException("upload_failed") : Task.CompletedTask;
        try { await Upload(transfer, helper, "a", Bytes(1, 10)); throw new Exception("expected a failure"); } catch (HelperErrorException) { }
        fail = false;
        await Upload(transfer, helper, "b", Bytes(2, 10));
        Check(staging.Sent.Single() is { Chat: "b" } only && only.Bytes.All(value => value == 2), "the next file after a failure");
        // An upload asked for while the last one cleans up waits until it has.
        Task<JsonElement>? queued = null;
        var cleanedInside = false;
        await transfer.SendAsync(Call(helper), [HelperMediaFile.Of(Bytes(3, 10))], token => helper.CallAsync("ui.sendMedia", new { chatId = "c" }, token),
            CancellationToken.None, afterward: async () =>
            {
                queued = Upload(transfer, helper, "x", Bytes(9, 1));
                await Task.Delay(20);
                cleanedInside = !queued.IsCompleted && staging.Sent.Count == 2;
            });
        await queued!;
        Check(cleanedInside, "what runs afterward runs inside the turn");

        // An upload cancelled while it waits never starts, and says it was not sent rather than that it may have been.
        var gate = new TaskCompletionSource();
        staging.Pause = method => method == "ui.mediaStage" ? gate.Task : Task.CompletedTask;
        var holder = Upload(transfer, helper, "d", Bytes(4, 10));
        using var cancel = new CancellationTokenSource();
        var waiting = Upload(transfer, helper, "e", Bytes(5, 10), cancel.Token);
        cancel.Cancel();
        Check(await Failure(waiting) is HelperStageException { InnerException: OperationCanceledException } cancelled && !HelperFailure.MayHaveHappened(cancelled), "a waiting upload cancelled");
        gate.SetResult();
        await holder;
        Check(staging.Sent.Select(item => item.Chat).SequenceEqual(["b", "c", "x", "d"]), "a cancelled waiting upload was sent");
        Console.WriteLine("PASS A failed, refused or cancelled media upload gives the turn back and a waiting one that is cancelled never starts");
    }

    private static async Task<Exception?> Failure(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); return null; }
        catch (TimeoutException) { throw new Exception("Media transfer regression: an upload never finished"); }
        catch (Exception failure) { return failure; }
    }

    private static HelperCall Call(HelperConnection helper) => (method, parameters, token) => helper.CallAsync(method, parameters, token);

    private static void Check(bool condition, string what) { if (!condition) throw new Exception("Media transfer regression: " + what); }
}
