using System.Collections.Concurrent;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// Older Google Messages history is read one page ahead once somebody pages back, so the phone's round trip happens
// while they read (MergedChatReader.ReadAhead; 0.4–1.1 s per page measured). Which conversations it reads
// ahead for, that a page read ahead is used once and not read again, and that nothing changes when it fails.
internal static class HistoryReadAheadChecks
{
    private const string Google = "google-direct:readahead";
    private const string Instagram = "instagram:readahead";

    public static async Task RunAsync()
    {
        await MergedTimingAsync();
        var phone = new Phone();
        var reader = new MergedChatReader(phone, new MergedConversations(new PrivateState(new Store(), new Tokens()))) { ReadsAhead = true };

        // Opening reads the newest page only: nobody has asked for older history yet.
        var newest = await reader.GetMessagesAsync(Google);
        await Task.Delay(150);
        Check(phone.Reads(Google).SequenceEqual([(string?)null]) && newest.HasMore);
        // Paging back once reads the page after it straight away, and asking for that page reads nothing more.
        var older = await reader.GetMessagesAsync(Google, newest.OldestCursor);
        await Eventually(() => phone.Reads(Google).Count == 3);
        Check(phone.Reads(Google)[2] == older.OldestCursor);
        var next = await reader.GetMessagesAsync(Google, older.OldestCursor);
        await Eventually(() => phone.Reads(Google).Count == 4);
        Check(next.Items.Count == 50 && next.Items.All(m => m.ChatId == Google) && phone.Reads(Google).Count(c => c == older.OldestCursor) == 1);
        Console.WriteLine("PASS Paging back in Google history reads the next page ahead and uses it instead of asking the phone again");

        // Reopening starts the paging afresh: what was read ahead for the old paging is not used.
        await reader.GetMessagesAsync(Google);
        var reads = phone.Reads(Google).Count;
        await reader.GetMessagesAsync(Google, next.OldestCursor);
        Check(phone.Reads(Google).Skip(reads).First() == next.OldestCursor);
        await Eventually(() => phone.Reads(Google).Count == reads + 2);

        // A read ahead that failed is simply read again when it is asked for.
        var fresh = new Phone { FailOnce = "400" };
        var failing = new MergedChatReader(fresh, new MergedConversations(new PrivateState(new Store(), new Tokens()))) { ReadsAhead = true };
        var first = await failing.GetMessagesAsync(Google);
        var second = await failing.GetMessagesAsync(Google, first.OldestCursor);
        await Eventually(() => fresh.Reads(Google).Count == 3);
        var third = await failing.GetMessagesAsync(Google, second.OldestCursor);
        Check(third.Items.Count == 50 && fresh.Reads(Google).Count(c => c == second.OldestCursor) == 2);
        Console.WriteLine("PASS A Google page read ahead is dropped on reopening, and one that failed is read again when asked for");

        // Never for another service (Instagram's reads are the account's to limit), and never unless turned on.
        var other = new Phone();
        var instagram = new MergedChatReader(other, new MergedConversations(new PrivateState(new Store(), new Tokens()))) { ReadsAhead = true };
        var page = await instagram.GetMessagesAsync(Instagram);
        await instagram.GetMessagesAsync(Instagram, page.OldestCursor);
        var off = new Phone();
        var quiet = new MergedChatReader(off, new MergedConversations(new PrivateState(new Store(), new Tokens())));
        var offPage = await quiet.GetMessagesAsync(Google);
        await quiet.GetMessagesAsync(Google, offPage.OldestCursor);
        await Task.Delay(150);
        Check(other.Reads(Instagram).Count == 2 && off.Reads(Google).Count == 2);
        Console.WriteLine("PASS Only Google history is read ahead, and only where the app turns it on");
    }

    // 500 messages per conversation, 50 a page, cursors that name a time as Google's do (not a position).
    private sealed class Phone : IChatReader
    {
        private readonly ConcurrentDictionary<string, List<string?>> reads = new();
        public string? FailOnce;
        public TimeSpan Delay { get; init; } = TimeSpan.FromMilliseconds(20);
        public int Completed;
        public List<string?> Reads(string chat) { lock (reads) return [.. reads.GetOrAdd(chat, _ => [])]; }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            lock (reads) reads.GetOrAdd(chatId, _ => []).Add(olderThan);
            await Task.Delay(chatId == Google ? Delay : TimeSpan.Zero, cancellationToken);
            if (olderThan is not null && olderThan == FailOnce) { FailOnce = null; throw new IOException("phone"); }
            var before = olderThan is null ? 500 : int.Parse(olderThan);
            var rows = Enumerable.Range(Math.Max(0, before - 50), Math.Min(50, before)).Select(n => Message(chatId, n)).ToArray();
            var oldest = before - rows.Length;
            Interlocked.Increment(ref Completed);
            return new(rows, oldest > 0, oldest > 0 ? oldest.ToString(System.Globalization.CultureInfo.InvariantCulture) : null, null);
        }
    }

    private static async Task MergedTimingAsync()
    {
        async Task<(long Ms, string[] Rows)> Measure(bool ahead)
        {
            var phone = new Phone { Delay = TimeSpan.FromMilliseconds(80) };
            var merges = new MergedConversations(new PrivateState(new Store(), new Tokens()));
            ChatSummary Chat(string id, string network) => new(id, network, "Synthetic", network, "single", DateTimeOffset.UnixEpoch, 0, false, false, false,
                false, null, null, [], null, null, ChatCapabilities.Unknown, [new(id + ":person", "Synthetic")], 1);
            var id = await merges.MergeAsync("Synthetic", [Chat(Google, "Google Messages"), Chat(Instagram, "Instagram")]);
            var lines = new List<string>();
            var reader = new MergedChatReader(phone, merges) { ReadsAhead = ahead, Timed = lines.Add };
            var page = await reader.GetMessagesAsync(id);
            page = await reader.GetMessagesAsync(id, page.OldestCursor);
            if (ahead) await Eventually(() => Volatile.Read(ref phone.Completed) >= 6);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var next = await reader.GetMessagesAsync(id, page.OldestCursor);
            var ms = clock.ElapsedMilliseconds;
            Check(next.Items.Count == 80 && next.Items.Select(MessageIdentity.Key).Distinct().Count() == 80);
            if (ahead) Check(lines.Last().Contains("ahead_used=", StringComparison.Ordinal) && !lines.Last().EndsWith("ahead_used=0", StringComparison.Ordinal));
            // Let the bounded two-page fill finish before checking that no cursor was requested twice.
            await Task.Delay(200);
            Check(phone.Reads(Google).GroupBy(c => c).All(g => g.Count() == 1));
            Check(phone.Reads(Instagram).Count <= 3);
            return (ms, next.Items.Select(MessageIdentity.Key).ToArray());
        }
        var baseline = await Measure(false);
        var prefetched = await Measure(true);
        Check(baseline.Rows.SequenceEqual(prefetched.Rows));
        Console.WriteLine($"MEASURE merged history fake_phone_ms=80 page_rows=50 baseline_ms={baseline.Ms} read_ahead_ms={prefetched.Ms} identical_rows=80");
    }

    private static ChatMessage Message(string chat, int n) => new($"{chat}:{n}", chat, "sender", "Synthetic",
        DateTimeOffset.UnixEpoch.AddMinutes(n), n.ToString("D6", System.Globalization.CultureInfo.InvariantCulture), "Synthetic", "text",
        false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private sealed class Store : IPrivateStateStore
    {
        private readonly ConcurrentDictionary<string, byte[]> values = new();
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.TryGetValue(key, out var v) ? v : null);
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.TryRemove(key, out _); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray());
    }

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("read-ahead-profile");
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var n = 0; n < 200 && !condition(); n++) await Task.Delay(10);
        Check(condition());
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"History read-ahead assertion failed at line {line}");
    }
}
