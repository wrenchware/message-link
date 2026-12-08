using System.Threading.Channels;
using MessageLink.Core.Services;

// The realtime feeds the suites share. A feed that scripts its start, its failures or its events for one suite stays in
// that suite.

/// <summary>A feed with nothing to say: it waits until it is stopped.</summary>
internal sealed class IdleFeed : IRealtimeFeed
{
    public Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
}

/// <summary>A feed that hands its receiver each event a check queues, in order, until it is stopped.</summary>
internal sealed class QueuedFeed : IRealtimeFeed
{
    public Channel<RealtimeEvent> Events { get; } = Channel.CreateUnbounded<RealtimeEvent>();

    public void Emit(RealtimeEvent change) => Events.Writer.TryWrite(change);

    public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
    {
        await foreach (var change in Events.Reader.ReadAllAsync(cancellationToken)) await receive(change, cancellationToken);
    }
}
