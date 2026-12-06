using System.Diagnostics;
using System.Text.Json;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Helpers;

/// <summary>A call to one service's helper, however that service reaches it.</summary>
internal delegate Task<JsonElement> HelperCall(string method, object parameters, CancellationToken cancellationToken);

/// <summary>What a download whose total is 0 means. Each service's helper answers it differently.</summary>
internal enum EmptyMedia
{
    /// <summary>An empty file, written as such.</summary>
    File,
    /// <summary>A malformed answer.</summary>
    Invalid,
    /// <summary>Not ready yet: nothing comes of it, so the next read asks again.</summary>
    NotYet,
}

/// <summary>One service's media rules, which follow what its helper does.</summary>
/// <param name="Chunk">The most one helper line carries each way.</param>
/// <param name="ReadLimit">The largest file a download accepts.</param>
/// <param name="StageLimit">The largest file an upload stages.</param>
/// <param name="Deadline">How long a download may take in all, when the helper can keep answering "pending".</param>
internal sealed record HelperMediaRules(int Chunk, int ReadLimit, long StageLimit, EmptyMedia Empty, TimeSpan? Deadline = null);

/// <summary>One file to stage: the length it was offered with, and how to read it.</summary>
internal sealed record HelperMediaFile(long Length, Func<CancellationToken, Task<Stream>> Open)
{
    public static HelperMediaFile Of(AttachmentFile file) => new(file.Length, file.OpenRead);
    public static HelperMediaFile Of(byte[] bytes) => new(bytes.Length, _ => Task.FromResult<Stream>(new MemoryStream(bytes, false)));
}

/// <summary>A file that never reached the helper whole, so its send never began: nothing was sent, whatever failed
/// (<see cref="HelperFailure.Outcome"/>). A definite refusal while staging is passed on as the helper gave it.</summary>
internal sealed class HelperStageException(Exception cause) : IOException("The file was not staged.", cause);

/// <summary>
/// Media to and from a helper, in chunks: the pipe carries a line of JSON at a time, so a photograph in one piece would
/// be a line of megabytes. Every service reads and stages through here; each gives its own rules and parameters.
/// </summary>
/// <remarks>
/// A helper has one staging buffer, reset by a chunk at offset zero, and its send takes whatever the buffer holds. Two
/// files in flight at once would therefore interleave: one could be sent holding the other's bytes, to the wrong
/// person. So an upload takes this service's turn before its first chunk and gives it back only once the send has been
/// answered or has failed, and no two can overlap. The turn is held through a failure and a cancellation too; a helper
/// runs its calls in order, so whatever a cancelled upload left queued has run or been dropped by the time the next
/// one's first chunk is answered.
/// </remarks>
internal sealed class HelperMediaTransfer(HelperMediaRules rules)
{
    /// <summary>The helper call that stages one chunk of the file at <c>index</c>.</summary>
    public delegate (string Method, object Parameters) Stage(int index, int offset, string data);

    private static readonly Stage OneFile = (_, offset, data) => ("ui.mediaStage", new { offset, data });
    private static readonly TimeSpan PendingPause = TimeSpan.FromMilliseconds(500);
    private readonly SemaphoreSlim turn = new(1, 1);

    /// <summary>
    /// Copies one file from the helper's ui.mediaRead to <paramref name="destination"/>, and returns how long the helper
    /// took to have it ready (before the first chunk). The total must not change between chunks: a file fetched again
    /// half way through would otherwise be stitched together from two different downloads.
    /// </summary>
    /// <param name="parameters">The call's parameters for a chunk at an offset.</param>
    /// <param name="relearn">Given the first chunk's failure, whether the file's reference was learned again and is
    /// worth one more read.</param>
    public static async Task<TimeSpan> ReadAsync(HelperMediaRules rules, HelperCall call, Func<int, object> parameters, Stream destination,
        CancellationToken cancellationToken, Func<Exception, CancellationToken, Task<bool>>? relearn = null)
    {
        var began = Stopwatch.GetTimestamp();
        TimeSpan? ready = null;
        var offset = 0;
        var size = -1;
        var relearned = false;
        while (true)
        {
            if (rules.Deadline is { } deadline && Stopwatch.GetElapsedTime(began) >= deadline)
                throw new BackendException(BackendFailure.Unavailable, $"This attachment is taking too long to download. Try again shortly.");
            JsonElement response;
            try { response = await call("ui.mediaRead", parameters(offset), cancellationToken); }
            catch (Exception failure) when (relearn is not null && offset == 0 && !relearned && failure is not OperationCanceledException)
            {
                relearned = true;
                if (!await relearn(failure, cancellationToken)) throw;
                continue;
            }
            if (response.TryGetProperty("pending", out var pending) && pending.ValueKind == JsonValueKind.True)
            {
                await Task.Delay(PendingPause, cancellationToken);
                continue;
            }
            ready ??= Stopwatch.GetElapsedTime(began);
            var total = response.GetProperty("total").GetInt32();
            // Cached as the file, an empty answer would stand for it from then on.
            if (total == 0 && rules.Empty == EmptyMedia.NotYet)
                throw new BackendException(BackendFailure.Unavailable, $"This attachment came back empty. Try again shortly.");
            var next = response.GetProperty("next").GetInt32();
            var bytes = response.GetProperty("data").GetBytesFromBase64();
            if (size < 0) size = total;
            if (total < 0 || total == 0 && rules.Empty == EmptyMedia.Invalid || total > rules.ReadLimit || total != size
                || bytes.Length > rules.Chunk || next != offset + bytes.Length || next > total || bytes.Length == 0 && offset != total)
                throw new IOException("Invalid media chunk.");
            await destination.WriteAsync(bytes, cancellationToken);
            offset = next;
            if (offset == total) return ready.Value;
        }
    }

    /// <summary>
    /// Stages <paramref name="files"/> in order, then sends them, holding this service's turn throughout. A failure
    /// before <paramref name="send"/> begins, a cancellation or a helper closing while staging included, is a
    /// <see cref="HelperStageException"/>, or the helper's definite refusal; after, it is whatever the send threw.
    /// <paramref name="afterward"/> runs last inside the turn, and must not throw.
    /// </summary>
    public async Task<T> SendAsync<T>(HelperCall call, IReadOnlyList<HelperMediaFile> files, Func<CancellationToken, Task<T>> send,
        CancellationToken cancellationToken, Stage? stage = null, Func<Task>? afterward = null)
    {
        var held = false;
        try
        {
            // Passed on as a cancellation, a failure here would read as a send that may have gone (OperationJournal).
            try
            {
                await turn.WaitAsync(cancellationToken);
                held = true;
                for (var index = 0; index < files.Count; index++)
                    await StageAsync(call, stage ?? OneFile, index, files[index], cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception failure) when (HelperFailure.Outcome(failure) != HelperOutcome.Refused)
            {
                throw new HelperStageException(failure);
            }
            return await send(cancellationToken);
        }
        finally
        {
            if (held)
            {
                try { if (afterward is not null) await afterward(); }
                finally { turn.Release(); }
            }
        }
    }

    private async Task StageAsync(HelperCall call, Stage stage, int index, HelperMediaFile file, CancellationToken cancellationToken)
    {
        await using var source = await file.Open(cancellationToken);
        var buffer = new byte[rules.Chunk];
        var offset = 0;
        int count;
        while ((count = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (offset + count > rules.StageLimit || offset + count > file.Length) throw new IOException("File changed or too large.");
            var (method, parameters) = stage(index, offset, Convert.ToBase64String(buffer, 0, count));
            var staged = await call(method, parameters, cancellationToken);
            offset += count;
            // The helper says how much it holds; a disagreement means the two sides are building different files.
            if (staged.GetProperty("next").GetInt32() != offset) throw new IOException("Upload offset mismatch.");
        }
        if (offset == 0 || offset != file.Length) throw new IOException("File changed.");
    }
}
