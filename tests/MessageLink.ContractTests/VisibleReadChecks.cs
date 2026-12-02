using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Protocol;

// An open conversation's read, without a window: VisibleRead decides from what the view says it sees (active, covered,
// at the newest message) and the conversation's own state, and keeps the list's pending and acknowledged reads. Every
// marker goes to a counting writer and nothing reaches a service.
internal static class VisibleReadChecks
{
    private static readonly DateTimeOffset At = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await ReadsOnlyWhenSeenAsync();
        await HeldUntilEngagedAsync();
        await AwayHoldsReadsAsync();
        await WaitsForReloadAsync();
        await GoogleShownFirstAsync();
        await OthersShownWhenTakenAsync();
        await LostReadToldAgainAsync();
        await MergedAsync();
    }

    // Each condition the view reports, and the conversation's own (connected, busy), stops the read alone; with all of
    // them met the newest message is marked once.
    private static async Task ReadsOnlyWhenSeenAsync()
    {
        var chat = Chat("messenger:sal", "Messenger", 5, unread: 1);
        await using var f = await Fixture.OpenAsync([chat], chat);
        f.Screen.Active = false;
        await f.Read.ScheduleAsync();
        f.Screen.Active = true; f.Screen.Obscured = true;
        await f.Read.ScheduleAsync();
        f.Screen.Obscured = false; f.Screen.AtNewest = false;
        await f.Read.ScheduleAsync();
        f.Screen.AtNewest = true; f.Screen.OpeningSearchResult = true;
        await f.Read.ScheduleAsync();
        f.Screen.OpeningSearchResult = false; f.Connected = false;
        await f.Read.ScheduleAsync();
        f.Connected = true; f.Screen.Closed = true;
        await f.Read.ScheduleAsync();
        Check(f.Reads.Marks.Count == 0 && f.Reads.Asks == 0 && f.Chats.UnreadChatCount == 1);
        f.Screen.Closed = false;
        Check(f.Read.CanRead());
        await f.Read.ScheduleAsync();
        Check(f.Reads.Marks.SequenceEqual([(chat.Id, "sal-newest")]) && f.Chats.UnreadChatCount == 0);
        Console.WriteLine("PASS Inactive, covered, scrolled up, opening a search result, not connected or closed: no read; all met: one marker through the newest message");
    }

    // A share brings the window forward over an open conversation: nothing is read until the user engages, and the hold
    // names only that conversation.
    private static async Task HeldUntilEngagedAsync()
    {
        var chat = Chat("messenger:sal", "Messenger", 5, unread: 1);
        await using var f = await Fixture.OpenAsync([chat], chat);
        Check(f.Read.HoldUntilEngaged());
        await f.Read.ScheduleAsync();
        Check(f.Reads.Marks.Count == 0 && !f.Read.CanRead());
        Check(f.Read.Engaged() && !f.Read.Engaged());
        await f.Read.ScheduleAsync();
        Check(f.Reads.Marks.Count == 1);
        Console.WriteLine("PASS A held conversation reads nothing until engaged, and then reads");
    }

    // Nobody at the PC (locked, screen saver, no input lately; a presence check that fails counts as that): nothing is
    // read, and once someone is back the open conversation is read without any viewing activity. Away beginning between
    // the first look and the settle stops that read too, and it is made on the return. A merged conversation takes the
    // same rule.
    private static async Task AwayHoldsReadsAsync()
    {
        var chat = Chat("messenger:sal", "Messenger", 5, unread: 1);
        await using (var f = await Fixture.OpenAsync([chat], chat))
        {
            f.Present = () => throw new InvalidOperationException("Synthetic presence failure.");
            await f.Read.ScheduleAsync();
            f.Present = () => false;
            await f.Read.ScheduleAsync();
            await Task.Delay(100);
            Check(f.Reads.Marks.Count == 0 && f.Reads.Asks == 0 && !f.Read.CanRead() && f.Chats.UnreadChatCount == 1);
            f.Present = () => true;
            Check(await Until(() => f.Reads.Marks.Count == 1 && f.Chats.UnreadChatCount == 0));
        }
        await using (var f = await Fixture.OpenAsync([chat], chat))
        {
            var looks = 0;
            f.Present = () => ++looks == 1;
            await f.Read.ScheduleAsync();
            Check(looks >= 2 && f.Reads.Marks.Count == 0 && f.Reads.Asks == 0);
            f.Present = () => true;
            Check(await Until(() => f.Reads.Marks.Count == 1 && f.Chats.UnreadChatCount == 0));
        }
        var other = Chat("google-direct:pat", "Google Messages", 30, unread: 1);
        var member = Chat("messenger:pat", "Messenger", 20, unread: 2);
        await using (var f = await Fixture.OpenMergedAsync([other, member]))
        {
            f.Present = () => false;
            await f.Read.ScheduleAsync();
            await Task.Delay(100);
            Check(f.Reads.Marks.Count == 0 && f.Chats.UnreadChats.Single().UnreadCount == 3);
            f.Present = () => true;
            Check(await Until(() => f.Reads.Marks.Count == 2 && f.Chats.UnreadChatCount == 0 && f.Logged.Any(l => l.StartsWith("merged read ", StringComparison.Ordinal))));
        }
        Console.WriteLine("PASS Nobody at the PC: no read, a merged one too; someone back: read with no viewing activity, also when away began during the settle");
    }

    private static async Task<bool> Until(Func<bool> condition)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && waited.ElapsedMilliseconds < 1500) await Task.Delay(10);
        return condition();
    }

    // A service that connects after the conversation loaded holds the read until the reload it starts has settled.
    private static async Task WaitsForReloadAsync()
    {
        var chat = Chat("messenger:sal", "Messenger", 5, unread: 1);
        await using var f = await Fixture.OpenAsync([chat], chat);
        f.Read.HistorySettled();
        Check(!f.Read.ServiceConnected(ProviderScopes.Instagram));
        Check(f.Read.ServiceConnected(ProviderScopes.Messenger));
        await f.Read.ScheduleAsync();
        Check(f.Reads.Marks.Count == 0 && f.Reads.Asks == 0);
        f.Read.HistorySettled();
        await f.Read.ScheduleAsync();
        Check(f.Reads.Marks.Count == 1);
        Console.WriteLine("PASS A read waits for the reload its service's connection starts, and is told once it settles");
    }

    // Google's read is shown before its service is told and put back if the marker fails; nothing asks Google whether
    // it may.
    private static async Task GoogleShownFirstAsync()
    {
        var chat = Chat("google-direct:lauren", "Google Messages", 5, unread: 2);
        await using var f = await Fixture.OpenAsync([chat], chat);
        var during = -1;
        f.Reads.During = () => during = f.Chats.UnreadChatCount;
        f.Reads.Throw.Add(chat.Id);
        await f.Read.ScheduleAsync();
        Check(during == 0 && f.Chats.UnreadChatCount == 1 && f.Reads.Asks == 0);
        f.Reads.Throw.Clear(); during = -1;
        await f.Read.ScheduleAsync();
        Check(during == 0 && f.Chats.UnreadChatCount == 0 && f.Reads.Marks.Count == 2);
        // The same newest message again: shown read, not told twice.
        await f.Read.ScheduleAsync();
        Check(f.Reads.Marks.Count == 2 && f.Chats.UnreadChatCount == 0);
        Console.WriteLine("PASS Google's read is shown first, put back when it fails, and the same newest message is told once");

        await UncoveredAsync();
    }

    // Closing what covered the conversation (New chat, Settings, the viewer, a dialog) asks the rule again once the
    // uncovering has settled, and only for the conversation still open: choosing another conversation closes New chat
    // first, and a read scheduled then would undo the one being left's Mark unread at once.
    private static async Task UncoveredAsync()
    {
        var left = Chat("google-direct:left", "Google Messages", 5, unread: 1) with { IsMarkedUnread = true };
        var next = Chat("google-direct:next", "Google Messages", 6);
        await using (var f = await Fixture.OpenAsync([left, next], left))
        {
            var uncovered = f.Read.UncoveredAsync();
            await f.History.OpenAsync(next);
            await uncovered;
            Check(f.Reads.Marks.Count == 0 && f.Chats.AllLoadedChats.Single(c => c.Id == left.Id).IsMarkedUnread);
        }
        await using (var f = await Fixture.OpenAsync([left, next], left))
        {
            f.Screen.Obscured = true;
            await f.Read.ScheduleAsync();
            Check(f.Reads.Marks.Count == 0);
            f.Screen.Obscured = false;
            await f.Read.UncoveredAsync();
            Check(f.Reads.Marks.SequenceEqual([(left.Id, "left-newest")]) && !f.Chats.AllLoadedChats.Single(c => c.Id == left.Id).IsMarkedUnread);
        }
        Console.WriteLine("PASS Uncovering reads the conversation still open once it settles, and never the one being left");
    }

    // Any other service is asked first; a refusal or a failed marker never shows the row read, and the row shows read
    // only once the marker was taken. Mark unread is undone by seeing it either way.
    private static async Task OthersShownWhenTakenAsync()
    {
        var chat = Chat("instagram:request", "Instagram", 5, unread: 1);
        await using var f = await Fixture.OpenAsync([chat], chat);
        f.Reads.Unavailable.Add(chat.Id);
        await f.Read.ScheduleAsync();
        Check(f.Reads.Asks == 1 && f.Reads.Marks.Count == 0 && f.Chats.UnreadChatCount == 1);
        f.Reads.Unavailable.Clear(); f.Reads.Throw.Add(chat.Id);
        var during = -1;
        f.Reads.During = () => during = f.Chats.UnreadChatCount;
        await f.Read.ScheduleAsync();
        Check(during == 1 && f.Chats.UnreadChatCount == 1);
        f.Reads.Throw.Clear();
        await f.Read.ScheduleAsync();
        Check(during == 1 && f.Chats.UnreadChatCount == 0 && f.Reads.Marks.Count == 2);
        Console.WriteLine("PASS Another service's read is asked first, never shown when refused or failed, and shown once taken");
    }

    // A read the service took and then lost: within the grace it is not told again; once the grace is over and the
    // service still says unread for the same newest message, it is told again.
    private static async Task LostReadToldAgainAsync()
    {
        var grace = ChatListViewModel.ReadTrustGrace;
        ChatListViewModel.ReadTrustGrace = TimeSpan.FromMilliseconds(150);
        try
        {
            var chat = Chat("messenger:sal", "Messenger", 5, unread: 1);
            await using var f = await Fixture.OpenAsync([chat], chat);
            await f.Read.ScheduleAsync();
            Check(f.Reads.Marks.Count == 1 && f.Chats.UnreadChatCount == 0);
            await f.Read.ScheduleAsync();
            Check(f.Reads.Marks.Count == 1);
            // The service went on saying unread (the reader's copy is unchanged), so the list shows it unread after the
            // grace.
            for (var waited = 0; f.Chats.UnreadChatCount == 0 && waited < 3000; waited += 25) await Task.Delay(25);
            Check(f.Chats.UnreadChatCount == 1);
            await f.Read.ScheduleAsync();
            Check(f.Reads.Marks.Count == 2 && f.Chats.UnreadChatCount == 0);
        }
        finally { ChatListViewModel.ReadTrustGrace = grace; }
        Console.WriteLine("PASS A read the service lost is told again once the grace is over, and not within it");
    }

    // A merged conversation: each member through its own service's rule, the unread ones told first, a refusal counted
    // and never shown read, the merge's Mark unread cleared, and leaving stops the members still waiting.
    private static async Task MergedAsync()
    {
        var read = Chat("google-direct:pat", "Google Messages", 30);
        var voice = Chat("messenger:pat", "Messenger", 20, unread: 2);
        var insta = Chat("instagram:pat", "Instagram", 10, unread: 1);
        await using (var f = await Fixture.OpenMergedAsync([read, voice, insta], markedUnread: true))
        {
            Check(f.Chats.UnreadChats.Single().UnreadCount == 3);
            f.Reads.Unavailable.Add(insta.Id);
            await f.Read.ScheduleAsync();
            Check(f.Reads.Marks.Select(m => m.Chat).SequenceEqual([voice.Id, read.Id]));
            // Instagram's one unread is all the merged row still shows.
            Check(f.Chats.UnreadChats.Single().UnreadCount == 1);
            Check(f.Merges.Find(f.DisplayId) is { MarkedUnread: false });
            Check(f.Logged.Single(l => l.StartsWith("merged read ", StringComparison.Ordinal)) is var line &&
                line.Contains(" marked=2 known=0 refused=1 failed=0 stopped=none ", StringComparison.Ordinal));
        }
        Console.WriteLine("PASS A merged read tells the unread members first, counts a refusal, never shows it read, and clears Mark unread");

        await using (var f = await Fixture.OpenMergedAsync([read, voice, insta]))
        {
            f.Reads.During = () => f.Screen.Closed = true;
            await f.Read.ScheduleAsync();
            Check(f.Reads.Marks.Count == 1 && f.Logged.Any(l => l.Contains(" marked=1 ", StringComparison.Ordinal) && l.Contains(" stopped=left ", StringComparison.Ordinal)));
            // Instagram, shown read before the first member was told and never told itself, is shown unread again.
            Check(f.Chats.UnreadChats.Single().UnreadCount == 1);
        }
        Console.WriteLine("PASS Leaving a merged conversation stops the members still waiting, and they stay unread");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public readonly Screen Screen = new();
        public readonly Reads Reads = new();
        public readonly Reader Reader = new();
        public readonly List<string> Logged = [];
        public readonly MergedConversations Merges;
        public readonly ChatListViewModel Chats;
        public readonly ConversationViewModel History;
        public readonly VisibleRead Read;
        public bool Connected = true;
        public Func<bool> Present = () => true;
        public string DisplayId = "";

        private Fixture(ChatSummary[] rows)
        {
            Reader.Chats = rows;
            var state = new PrivateState(new Store(), new Tokens());
            Merges = new(state);
            Chats = new(Reader, state, Merges);
            History = new(new MergedChatReader(Reader, Merges), new(), merges: Merges);
            Read = new(History, Chats, new Tokens(), Screen, new VisibleReadPorts(
                Reads: () => Reads,
                ServiceConnected: _ => Connected,
                ScopeOf: ProviderScopes.OfChat,
                GoogleScope: ProviderScopes.Google,
                Merges: () => Merges,
                Snoozes: () => new Snoozes(),
                PrivateReading: () => null,
                Present: () => Present(),
                Log: Logged.Add))
            { Settle = TimeSpan.Zero, PresenceEvery = TimeSpan.FromMilliseconds(20), UncoverWait = TimeSpan.FromMilliseconds(50) };
        }

        public static async Task<Fixture> OpenAsync(ChatSummary[] rows, ChatSummary open)
        {
            var f = new Fixture(rows);
            await f.Merges.EnsureLoadedAsync();
            await f.Chats.RefreshCommand.ExecuteAsync(null);
            await f.History.OpenAsync(open);
            Check(f.History.ActiveChatId == open.Id && !f.History.IsBusy && f.History.Messages.Count > 0);
            return f;
        }

        public static async Task<Fixture> OpenMergedAsync(ChatSummary[] members, bool markedUnread = false)
        {
            var f = new Fixture(members);
            await f.Merges.EnsureLoadedAsync();
            f.DisplayId = await f.Merges.MergeAsync("Pat", members);
            if (markedUnread) await f.Merges.SetAsync(f.DisplayId, g => g with { MarkedUnread = true });
            await f.Chats.RefreshCommand.ExecuteAsync(null);
            await f.History.OpenAsync(f.Merges.Summary(f.DisplayId));
            if (!(f.History.IsMerged && !f.History.IsBusy && f.History.DisplayedReadTargets().Count == members.Length))
                throw new Exception($"merged open: merged={f.History.IsMerged} busy={f.History.IsBusy} messages={f.History.Messages.Count} targets={f.History.DisplayedReadTargets().Count} status={f.History.Status}");
            return f;
        }

        // Closed rather than Read.Cancel(): a read finishing on the pool disposes its own token source, which a cancel
        // from here could race; a closed screen ends the presence wait at its next look.
        public ValueTask DisposeAsync() { Screen.Closed = true; History.Dispose(); Chats.Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class Screen : IVisibleReadScreen
    {
        public bool Closed { get; set; }
        public bool OpeningSearchResult { get; set; }
        public bool Active { get; set; } = true;
        public bool Obscured { get; set; }
        public bool AtNewest { get; set; } = true;
    }

    // Counts every question and every marker, and never reaches anything.
    private sealed class Reads : IReadStateWriter
    {
        public readonly HashSet<string> Unavailable = [];
        public readonly HashSet<string> Throw = [];
        public readonly List<(string Chat, string Message)> Marks = [];
        public int Asks;
        public Action? During;
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default)
        { Asks++; return Task.FromResult(!Unavailable.Contains(chatId)); }
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            Marks.Add((chatId, messageId));
            During?.Invoke();
            return Throw.Contains(chatId) ? Task.FromException(new InvalidOperationException("Synthetic marker failure.")) : Task.CompletedTask;
        }
    }

    // Each conversation's history is its one incoming newest message; its row never changes, as a service that lost a
    // read.
    private sealed class Reader : IChatReader
    {
        public ChatSummary[] Chats = [];
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Chats.Single(c => c.Id == chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(Chats.Where(c => c.Id == chatId).Select(c => c.Preview!).ToArray(), false, null, null));
    }

    private sealed class Snoozes : IChatSnoozes
    {
        public Task<DateTimeOffset?> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);
        public Task SetAsync(string profile, string chatId, DateTimeOffset? until, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<ChatSnooze>> ListAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ChatSnooze>>([]);
    }

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-visible-read-profile");
    }

    private sealed class Store : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))]);
    }

    private static ChatMessage Said(string chatId, string id, int minutesAgo) =>
        new(id, chatId, "them", null, At.AddMinutes(-minutesAgo), id, "Synthetic", "text", false,
            false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    // A conversation whose newest activity is its one incoming message, "<name>-newest".
    private static ChatSummary Chat(string id, string network, int minutesAgo, int unread = 0) =>
        new(id, "account:" + network, id, network, "single", At.AddMinutes(-minutesAgo), unread, false, false, false, false, null,
            Said(id, id[(id.IndexOf(':') + 1)..] + "-newest", minutesAgo), [], null, null, ChatCapabilities.Unknown,
            [new("me", "Me", IsSelf: true), new(id + ":person", id, null, false, null)], 2);

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Visible read assertion failed at VisibleReadChecks.cs:{line}");
    }
}
