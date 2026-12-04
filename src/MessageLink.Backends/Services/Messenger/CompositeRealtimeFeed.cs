using MessageLink.Core.Services;

namespace MessageLink.App.Services.Messenger;

// Each feed owns its lifetime. A failed helper reports its own scope and never cancels another provider's feed.
internal sealed class CompositeRealtimeFeed(Func<bool> googleMessagesExpected, params (string Scope, IRealtimeFeed Feed)[] feeds) : IRealtimeFeed
{
    public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
    {
        using var turn = new SemaphoreSlim(1, 1);
        async Task Deliver(RealtimeEvent change, CancellationToken token)
        {
            await turn.WaitAsync(token);
            try { await receive(change, token); }
            finally { turn.Release(); }
        }
        await Task.WhenAll(feeds.Where(feed => feed.Scope != "google-direct:" || googleMessagesExpected())
            .Select(feed => KeepRunningAsync(feed.Scope, feed.Feed, Deliver, cancellationToken)));
    }

    /// <summary>
    /// Runs one feed under its scope until <paramref name="cancellationToken"/> ends it. A feed that ends or fails is
    /// said under its scope (<see cref="RealtimeKind.AuthenticationRequired"/> when its service wants a sign-in,
    /// <see cref="RealtimeKind.Disconnected"/> otherwise) and run again after <paramref name="rerun"/> (3 s). Every
    /// account's feed goes through here (ProviderAccounts.Over), as each provider's in the composite does.
    /// </summary>
    internal static async Task KeepRunningAsync(string scope, IRealtimeFeed feed, Func<RealtimeEvent, CancellationToken, Task> deliver,
        CancellationToken cancellationToken, TimeSpan? rerun = null)
    {
        Task Scoped(RealtimeEvent change, CancellationToken token) => deliver(change with { Scope = change.Scope ?? scope }, token);
        while (!cancellationToken.IsCancellationRequested)
        {
            var failure = RealtimeKind.Disconnected;
            try { await feed.RunAsync(Scoped, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (MessageLink.Core.Backend.BackendException error) when (error.Failure == MessageLink.Core.Backend.BackendFailure.AuthenticationRequired)
            { failure = RealtimeKind.AuthenticationRequired; }
            catch (Exception) { }
            await Scoped(new(failure), cancellationToken);
            await Task.Delay(rerun ?? TimeSpan.FromSeconds(3), cancellationToken);
        }
    }
}
