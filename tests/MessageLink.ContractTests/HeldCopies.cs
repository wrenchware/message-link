using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

// Thread copies a check sets by hand (IThreadCopies): each conversation's messages as a server's client would hold them,
// stale or fresh, with nothing read from any server. Reading on hands over the rows a check set aside for it.
internal sealed class HeldCopies : IThreadCopies
{
    private readonly Dictionary<string, ThreadCopyView> held = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<(ChatMessage[] Rows, bool More)>> older = new(StringComparer.Ordinal);

    public void Hold(string chatId, IEnumerable<ChatMessage> messages, bool moreOlder = false, bool fresh = false)
    {
        lock (held) held[chatId] = new([.. messages.OrderBy(m => m.Timestamp).ThenBy(m => m.SortKey, StringComparer.Ordinal)], moreOlder, false, fresh, "check.1");
    }

    // The next older page of a conversation: its rows, and whether more lie before them.
    public void Older(string chatId, IEnumerable<ChatMessage> rows, bool more)
    {
        lock (held)
        {
            if (!older.TryGetValue(chatId, out var pages)) older[chatId] = pages = new();
            pages.Enqueue(([.. rows], more));
        }
    }

    public ThreadCopyView? Copy(string chatId) { lock (held) return held.GetValueOrDefault(chatId); }
    // While set, a recall waits for it, as one read from this device's store does.
    public TaskCompletionSource? RecallHold;
    public async Task<ThreadCopyView?> RecallAsync(string chatId, CancellationToken cancellationToken = default)
    {
        if (RecallHold is { } hold) await hold.Task.WaitAsync(cancellationToken);
        return Copy(chatId);
    }
    public Task<IReadOnlyList<ChatMessage>?> KeptAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Copy(chatId)?.Messages);

    // How many times an older page was asked of the copies.
    public int OlderReads;
    public Task<ThreadCopyView?> OlderAsync(string chatId, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref OlderReads);
        lock (held)
        {
            if (!held.TryGetValue(chatId, out var copy)) return Task.FromResult<ThreadCopyView?>(null);
            if (!older.TryGetValue(chatId, out var pages) || !pages.TryDequeue(out var page)) return Task.FromResult<ThreadCopyView?>(copy);
            held[chatId] = copy = copy with { Messages = [.. page.Rows.Concat(copy.Messages)], MoreOlder = page.More };
            return Task.FromResult<ThreadCopyView?>(copy);
        }
    }

    // Each conversation read ahead, in order, and what the server answers for it (kept unless the check says otherwise). A
    // copy kept is current from then on.
    public readonly List<string> AskedAhead = [];
    public Func<string, ReadAhead> AheadAnswer = _ => ReadAhead.Kept;
    // While set, a read ahead waits for it, as one out to the server does.
    public TaskCompletionSource? AheadHold;
    public async Task<ReadAhead> ReadAheadAsync(string chatId, CancellationToken cancellationToken = default)
    {
        lock (held) AskedAhead.Add(chatId);
        if (AheadHold is { } hold) await hold.Task.WaitAsync(cancellationToken);
        var answer = AheadAnswer(chatId);
        if (answer == ReadAhead.Kept)
            lock (held) held[chatId] = held.TryGetValue(chatId, out var copy) ? copy with { Fresh = true } : new([], false, false, true, "check.1");
        return answer;
    }

    public void Forget(string chatId) { lock (held) held.Remove(chatId); }
#pragma warning disable CS0067 // Nothing here changes a copy by itself: a check holds it again.
    public event Action<string>? Changed;
#pragma warning restore CS0067
    public Task FlushAsync() => Task.CompletedTask;
}
