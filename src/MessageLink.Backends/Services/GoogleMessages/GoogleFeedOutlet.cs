using System.Threading.Channels;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.GoogleMessages;

// Where Google Messages' realtime feed is received while it runs, one delivery at a time. The realtime loop delivers
// what the helper published through the channel. A helper swap is told here directly (TellAsync) and is in the feed when
// the call returns. Every connect and the swap itself drain the channel. A loop waiting out its pause reads the channel
// only after it connects again, and by then a read may have connected first and been answered by the new helper.
internal sealed class GoogleFeedOutlet
{
    private readonly SemaphoreSlim turn = new(1, 1);
    private Opened? open;

    // The feed is received by this receiver until the returned run ends.
    public Opened Open(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken token)
    {
        var run = new Opened(this, receive, token);
        Volatile.Write(ref open, run);
        return run;
    }

    // Told to the feed now, if it runs. With none running nobody follows the feed, and the next run begins with a
    // connection of its own. Never throws: the sign-in that tells it has succeeded or failed on its own account.
    public async Task<bool> TellAsync(RealtimeEvent change)
    {
        if (Volatile.Read(ref open) is not { } run) return false;
        try
        {
            await run.DeliverAsync(change, run.Token);
            return true;
        }
        catch (Exception) { return false; }
    }

    internal sealed class Opened(GoogleFeedOutlet outlet, Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken token) : IDisposable
    {
        public CancellationToken Token => token;

        public async Task DeliverAsync(RealtimeEvent change, CancellationToken cancellationToken)
        {
            await outlet.turn.WaitAsync(cancellationToken);
            try { await receive(change, cancellationToken); }
            finally { outlet.turn.Release(); }
        }

        // Everything queued now, each taken from the channel within the turn: an event taken before a swap's drain is
        // delivered before the swap is told, never after it.
        public async Task DeliverQueuedAsync(ChannelReader<RealtimeEvent> queued, CancellationToken cancellationToken)
        {
            await outlet.turn.WaitAsync(cancellationToken);
            try { while (queued.TryRead(out var change)) await receive(change, cancellationToken); }
            finally { outlet.turn.Release(); }
        }

        public void Dispose() => Interlocked.CompareExchange(ref outlet.open, null, this);
    }
}
