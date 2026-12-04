using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using MessageLink.Protocol;

// The client end and the host's end of one new, real connection (a pipe, or TCP+TLS to Kestrel), for the suites the
// conformance runs re-run over a real wire. CreatePair is what LoopbackChannel.Transport points at.
//
// The host hands its ends over in the order the connections arrive, so connections are made one after another, each
// matched to the end that comes next. They are chained as tasks: nothing holds a lock or blocks a thread while one is
// made. A pair made through the synchronous CreatePair holds the two ends of a connection still on its way, and they
// become the real ends once it is made: frames go to and from the real socket as they are read and sent, with nothing
// buffered between, so a reader that stops reading stalls the socket as it would.
//
// (A pair once blocked its thread on the connection inside a lock. Under load each connection then queued behind the
// one before on a blocked pool thread, and the product's 5 s connect limit ran out: "The server did not answer in
// time".)
internal sealed class RealPairs(Func<CancellationToken, Task<IFrameChannel>> connect, ChannelReader<WebSocketFrameChannel> accepted)
{
    private Task turn = Task.CompletedTask;
    // A connection that failed may still have left its host end queued, which the next one would take: after one,
    // every later pair fails with its error instead of being matched to the wrong end.
    private Exception? broken;
    private readonly ConcurrentQueue<IFrameChannel> ends = new();
    private int pairs;

    public int Pairs => Volatile.Read(ref pairs);

    public async Task<(IFrameChannel Client, IFrameChannel Server)> CreatePairAsync()
    {
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var before = Interlocked.Exchange(ref turn, mine.Task);
        try
        {
            await before;
            if (broken is not null) throw new IOException("An earlier connection failed, so the host's ends can no longer be matched.", broken);
            try
            {
                var client = await connect(CancellationToken.None);
                ends.Enqueue(client);
                var server = await Within(accepted.ReadAsync().AsTask(), "the host's end of a new connection");
                ends.Enqueue(server);
                Interlocked.Increment(ref pairs);
                return (client, server);
            }
            catch (Exception failure) { broken = failure; throw; }
        }
        finally { mine.SetResult(); }
    }

    public (IFrameChannel Client, IFrameChannel Server) CreatePair()
    {
        var pair = CreatePairAsync();
        return (new PendingEnd(ClientOf(pair)), new PendingEnd(ServerOf(pair)));
    }

    public void CloseAll()
    {
        foreach (var end in ends) end.Close();
    }

    private static async Task<IFrameChannel> ClientOf(Task<(IFrameChannel Client, IFrameChannel Server)> pair) => (await pair).Client;
    private static async Task<IFrameChannel> ServerOf(Task<(IFrameChannel Client, IFrameChannel Server)> pair) => (await pair).Server;

    // An end whose connection is still being made. A connection that could not be made fails its reads and sends.
    private sealed class PendingEnd(Task<IFrameChannel> end) : IFrameChannel
    {
        public ChannelReader<string> Incoming { get; } = new PendingReader(end);

        // Sends made before the connection are sent in the order they were made: their continuations run in that order.
        public ValueTask SendAsync(string frame, CancellationToken cancellationToken = default) =>
            end.IsCompletedSuccessfully ? end.Result.SendAsync(frame, cancellationToken) : SendLaterAsync(frame, cancellationToken);

        private async ValueTask SendLaterAsync(string frame, CancellationToken cancellationToken) =>
            await (await end.WaitAsync(cancellationToken)).SendAsync(frame, cancellationToken);

        public void Close()
        {
            if (end.IsCompletedSuccessfully) end.Result.Close();
            else _ = end.ContinueWith(made => { if (made.IsCompletedSuccessfully) made.Result.Close(); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private sealed class PendingReader(Task<IFrameChannel> end) : ChannelReader<string>
    {
        private Task? completion;

        public override Task Completion => completion ??= CompletionAsync();

        private async Task CompletionAsync() => await (await end).Incoming.Completion;

        public override bool TryRead([MaybeNullWhen(false)] out string item)
        {
            if (end.IsCompletedSuccessfully) return end.Result.Incoming.TryRead(out item);
            item = null;
            return false;
        }

        public override bool CanPeek => true;

        public override bool TryPeek([MaybeNullWhen(false)] out string item)
        {
            if (end.IsCompletedSuccessfully) return end.Result.Incoming.TryPeek(out item);
            item = null;
            return false;
        }

        public override async ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) =>
            await (await end.WaitAsync(cancellationToken)).Incoming.WaitToReadAsync(cancellationToken);
    }
}
