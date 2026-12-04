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
        async Task Pump(ITypingService source, CancellationToken token)
        {
            try { await foreach (var update in source.WatchAsync(token)) await merged.Writer.WriteAsync(update, token); }
            catch (OperationCanceledException) { }
        }
        // One pump for each account's typing, started as the account appears and stopped as it goes, as the account
        // feed does with its own (ProviderAccounts.AccountFeed): a removed account's watch would otherwise keep its
        // timer polling until this watch ends. A window that showed its typing drops it as each report runs out.
        var pumps = new Dictionary<ITypingService, (CancellationTokenSource Stop, Task Task)>();
        List<(CancellationTokenSource Stop, Task Task)> stopped = [];
        var ended = false;
        void Changed()
        {
            lock (pumps)
            {
                // A change heard as the watch ends starts nothing it would not wait for.
                if (ended) return;
                var sources = Sources().ToHashSet();
                foreach (var gone in pumps.Keys.Where(source => !sources.Contains(source)).ToArray())
                {
                    pumps[gone].Stop.Cancel();
                    stopped.Add(pumps[gone]);
                    pumps.Remove(gone);
                }
                foreach (var source in sources.Where(source => !pumps.ContainsKey(source)))
                {
                    var own = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    pumps.Add(source, (own, Pump(source, own.Token)));
                }
            }
        }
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
            (CancellationTokenSource Stop, Task Task)[] all;
            lock (pumps)
            {
                ended = true;
                all = [.. pumps.Values, .. stopped];
            }
            await Task.WhenAll(all.Select(pump => pump.Task));
            foreach (var pump in all) pump.Stop.Dispose();
        }
    }
}
