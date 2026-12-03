namespace MessageLink.Server.Network;

/// <summary>The least a file's transfer through the door must keep up, either way: <see cref="BytesPerSecond"/>,
/// measured over each <see cref="Grace"/>.</summary>
internal readonly record struct TransferPace(int BytesPerSecond, TimeSpan Grace)
{
    /// <summary>The bytes each <see cref="Grace"/> must move.</summary>
    public long Block => Math.Max(1, (long)(BytesPerSecond * Grace.TotalSeconds));
}

/// <summary>How long a file's bytes may take through the door, either way: all of them within the transfer's limit,
/// and each block of <see cref="TransferPace.Block"/> bytes within the grace of the block before it (the first within
/// the grace of the start). <see cref="Token"/> is cancelled when either runs out, or when the peer leaves.</summary>
/// <remarks>A transfer that falls below the rate is cut off within one grace, and a fast start banks no time for a
/// stall after it. Kestrel's own minimum rates can't say this: a request body's is an average since the read began, so
/// a burst buys a long trickle, and a response's gives each write its whole length's time, so the file written at once
/// was one long allowance. A transfer holds the one place a file's bytes take in memory, so a slow one would keep
/// every other profile's files out.</remarks>
internal sealed class TransferDeadline : IDisposable
{
    // The two timers stand alone, not linked to the peer's token, so whether either ran out can be read from them
    // directly: a callback on the shared token may run after the read or write it cancelled has already resumed, and a
    // cancelled write makes Kestrel abort the connection, which cancels the peer's token too.
    private readonly CancellationTokenSource whole, window, either;
    private readonly TransferPace pace;
    private long sinceBlock;

    public TransferDeadline(CancellationToken aborted, TimeSpan limit, TransferPace pace)
    {
        this.pace = pace;
        whole = new CancellationTokenSource(limit);
        window = new CancellationTokenSource(pace.Grace);
        either = CancellationTokenSource.CreateLinkedTokenSource(aborted, whole.Token, window.Token);
    }

    public CancellationToken Token => either.Token;

    /// <summary>Cut off for being too slow, as against the peer leaving.</summary>
    public bool Expired => whole.IsCancellationRequested || window.IsCancellationRequested;

    /// <summary>Counts bytes that moved; each whole block starts the next grace.</summary>
    public void Moved(int count)
    {
        sinceBlock += count;
        if (sinceBlock < pace.Block) return;
        sinceBlock %= pace.Block;
        window.CancelAfter(pace.Grace);
    }

    /// <summary>Writes <paramref name="bytes"/> in pieces of a quarter block at most, each counted as it is taken: a
    /// piece larger than a block could never be taken within the grace at the rate itself.</summary>
    public async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> bytes)
    {
        var piece = (int)Math.Clamp(pace.Block / 4, 1, 64 * 1024);
        for (var at = 0; at < bytes.Length; at += piece)
        {
            var count = Math.Min(piece, bytes.Length - at);
            await stream.WriteAsync(bytes.Slice(at, count), Token).ConfigureAwait(false);
            // Kestrel answers a flush cancelled by the token by aborting the connection, and the write returns as if
            // it went.
            Token.ThrowIfCancellationRequested();
            Moved(count);
        }
    }

    public void Dispose()
    {
        either.Dispose();
        window.Dispose();
        whole.Dispose();
    }
}
