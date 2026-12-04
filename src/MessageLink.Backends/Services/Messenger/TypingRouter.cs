using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Messenger;

// Typing from every network into the one indicator, and this account's typing out to whichever network owns the
// conversation (ConversationOwners). An id nobody owns goes nowhere, rather than falling through to
// Google Messages, whose id parsing would throw on every typing burst.
internal sealed class TypingRouter(ConversationOwners owners,
    MessageLink.Presentation.Services.ComposerActivity typing, MessageLink.Presentation.Services.PrivateReading? reading = null) : ITypingService, IComposerActivitySink
{
    internal ProviderAccounts? Accounts { get => owners.Accounts; set => owners.Accounts = value; }
    public bool CanReceive => Sources().Any(source => source.CanReceive);
    public bool CanSend => Sources().Any(source => source.CanSend);
    private IEnumerable<ITypingService> Sources() => owners.Services.SelectMany(service => service.TypingSources);

    // Every actual composer edit yields Google history indexing, including edits inside the five-second window
    // where the remote typing notification is deliberately throttled. Both are noted: Google yields its background
    // indexing, and the shared one lets the synchronization apply stand out of the way for every provider, not just
    // that one. Messenger and Instagram put off telling the other end the typing stopped.
    public void NoteComposerActivity(string? chatId)
    {
        foreach (var account in owners.Services.SelectMany(service => service.Accounts)) account.NoteComposerActivity(chatId);
        typing.Note(chatId);
    }

    // As MessagingRouter.MarkReadAsync: a typing start for a private-reading service that did not come through
    // PrivateReadingGate is refused and logged. A stop is never refused; it only ends a start that was sent.
    // A start that goes on to a provider is noted (TypingPings) for the send line's since_typing_ms.
    public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default)
    {
        if (isTyping && MessageLink.Presentation.Services.PrivateReadingGate.Refuses(reading, chatId, "typing")) return Task.CompletedTask;
        var owner = owners.ServiceOf(chatId);
        if (!owner.SendsTyping) return Task.CompletedTask;
        if (isTyping) MessageLink.Presentation.Services.TypingPings.Shared.Sent(chatId);
        return owner.Account(chatId).SetTypingAsync(chatId, isTyping, cancellationToken);
    }

    public async IAsyncEnumerable<TypingUpdate> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var merged = Channel.CreateUnbounded<TypingUpdate>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // A window that showed a removed account's typing drops it as each report runs out.
        var pumps = new TypingPumps(async (source, token) =>
        {
            try { await foreach (var update in source.WatchAsync(token)) await merged.Writer.WriteAsync(update, token); }
            catch (OperationCanceledException) { }
        }, stop.Token);
        void Changed() => pumps.Follow(Sources());
        var accounts = Accounts;
        if (accounts is not null) accounts.Changed += Changed;
        Changed();
        try
        {
            await foreach (var update in merged.Reader.ReadAllAsync(cancellationToken)) yield return update;
        }
        finally
        {
            if (accounts is not null) accounts.Changed -= Changed;
            stop.Cancel();
            await pumps.EndAsync();
        }
    }
}

/// <summary>
/// One pump for each account's typing, started as the account appears and stopped as it goes, as the account feed does
/// with its own (ProviderAccounts.AccountFeed): a removed account's watch would otherwise keep its timer polling until
/// the whole watch ends. A stopped pump is let go once it has finished, so accounts removed one after another leave
/// nothing behind.
/// </summary>
internal sealed class TypingPumps(Func<ITypingService, CancellationToken, Task> pump, CancellationToken stop)
{
    private sealed record Running(CancellationTokenSource Stop, Task Task);

    private readonly Dictionary<ITypingService, Running> running = [];
    // Stopped, and not yet finished.
    private readonly HashSet<Running> stopping = [];
    // What stopped pumps failed with, other than being stopped, for EndAsync to tell.
    private readonly List<Exception> failures = [];
    private bool ended;

    /// <summary>Pumps held now: those running, and those stopped that have not yet finished.</summary>
    public int Held { get { lock (running) return running.Count + stopping.Count; } }

    /// <summary>Starts a pump for each source new here and stops each one no longer listed.</summary>
    public void Follow(IEnumerable<ITypingService> sources)
    {
        lock (running)
        {
            // A change heard as the watch ends starts nothing it would not wait for.
            if (ended) return;
            var listed = sources.ToHashSet();
            foreach (var gone in running.Keys.Where(source => !listed.Contains(source)).ToArray())
            {
                var stopped = running[gone];
                running.Remove(gone);
                stopping.Add(stopped);
                stopped.Stop.Cancel();
                _ = stopped.Task.ContinueWith(_ => Finished(stopped), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
            foreach (var source in listed.Where(source => !running.ContainsKey(source)))
            {
                var own = CancellationTokenSource.CreateLinkedTokenSource(stop);
                running.Add(source, new(own, pump(source, own.Token)));
            }
        }
    }

    private void Finished(Running stopped)
    {
        lock (running)
        {
            // One that EndAsync already took is its to dispose, and its failure its to tell.
            if (!stopping.Remove(stopped)) return;
            // Disposed before the lock is let go, so a pump no longer held has nothing left undone that an end, which
            // takes only what is held, could return ahead of.
            stopped.Stop.Dispose();
            // A stopped pump that failed other than by being stopped is told when the watch ends, as one still running
            // would be.
            if (stopped.Task.Exception is { } failure) failures.AddRange(failure.InnerExceptions);
        }
    }

    /// <summary>
    /// Waits for every pump, running or stopping, once the caller has cancelled their shared stop, and disposes them
    /// all. A pump that failed, other than by being stopped, makes this fail with its exception once all are disposed.
    /// </summary>
    public async Task EndAsync()
    {
        Running[] all;
        lock (running)
        {
            ended = true;
            all = [.. running.Values, .. stopping];
            running.Clear();
            stopping.Clear();
        }
        try { await Task.WhenAll(all.Select(pump => pump.Task)); }
        catch (Exception) { /* every pump's failure is gathered below */ }
        finally { foreach (var pump in all) pump.Stop.Dispose(); }
        Exception[] failed;
        lock (running) failed = [.. failures, .. all.Where(pump => pump.Task.IsFaulted).SelectMany(pump => pump.Task.Exception!.InnerExceptions)];
        if (failed.Length == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed[0]);
        if (failed.Length > 1) throw new AggregateException(failed);
    }
}
