using System.Threading.Channels;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Server;

/// <summary>
/// The name a person just saved through their phone (Add to contacts), shown at once on every one-to-one Google Messages
/// and Google Voice conversation with that number, on every device, until the service shows a name of its own or for
/// <see cref="Kept"/>, whichever comes first. Google Messages takes minutes to sync a new contact from the phone to the
/// web, and reading it again sooner shows nothing new.
/// </summary>
/// <remarks>
/// <para><b>Where.</b> It stands between the providers and the server's history (<see cref="ProtocolServer.Compose"/>):
/// every row a client is served is read through it, and once a name is noted it puts a <see cref="RealtimeKind.ChatChanged"/>
/// for the conversations it knows with that number into the providers' feed, so the history builds their rows again and
/// every client reads them. It applies only while the service shows the person by a bare number (no letters, the same
/// test as Add to contacts' offers), so a name the service gives always wins, and a custom name set in Message Link still
/// wins on the clients.</para>
/// <para><b>Kept in memory only.</b> Nothing is stored or backed up; a restart forgets every name.</para>
/// <para><b>Logs.</b> Fixed words and counts only: never a name or a number.</para>
/// </remarks>
internal sealed class SavedContactNames : IChatReader
{
    /// <summary>How long a noted name is shown while the service still shows the number.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromHours(1);

    private sealed class Entry(string name)
    {
        public string Name { get; } = name;
        // The conversations with the number the service still shows bare, as far as this knows: once none is left the
        // service has named the person everywhere, and the name goes.
        public HashSet<string> Bare { get; } = new(StringComparer.Ordinal);
        // Those it has been shown on, each logged once.
        public HashSet<string> Shown { get; } = new(StringComparer.Ordinal);
        public ITimer? Expiry { get; set; }
    }

    private readonly IChatReader inner;
    private readonly TimeProvider time;
    private readonly Action<string> log;
    private readonly Lock gate = new();
    // By canonical number.
    private readonly Dictionary<string, Entry> names = new(StringComparer.Ordinal);
    // Every one-to-one Google Messages and Google Voice conversation read, with its person's canonical number, so a name
    // noted finds the conversations to build again.
    private readonly Dictionary<string, string> numbers = new(StringComparer.Ordinal);
    private readonly Channel<RealtimeEvent> changes = Channel.CreateUnbounded<RealtimeEvent>(new UnboundedChannelOptions { SingleReader = true });

    public SavedContactNames(IChatReader inner, TimeProvider time, Action<string> log)
    {
        this.inner = inner; this.time = time; this.log = log;
    }

    /// <summary>The phone saved <paramref name="phone"/> under <paramref name="name"/>: shown from now on. A name with no
    /// letters, or a number that cannot be put in international form, is ignored.</summary>
    public void Note(string phone, string name)
    {
        if (PhoneNumbers.Canonical(phone) is not { } number || !Named(name)) return;
        string[] chats;
        lock (gate)
        {
            if (names.Remove(number, out var was)) was.Expiry?.Dispose();
            var entry = new Entry(name.Trim());
            chats = [.. numbers.Where(known => known.Value == number).Select(known => known.Key)];
            entry.Bare.UnionWith(chats);
            names[number] = entry;
            entry.Expiry = time.CreateTimer(_ => Expire(number, entry), null, Kept, Timeout.InfiniteTimeSpan);
        }
        log($"saved contact name noted chats={chats.Length}");
        Announce(chats);
    }

    /// <summary>The providers' feed with this module's own row changes put in it, one event at a time.</summary>
    public IRealtimeFeed Over(IRealtimeFeed feed) => new Feed(this, feed);

    public async Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
    {
        var page = await inner.GetChatsAsync(olderThan, cancellationToken).ConfigureAwait(false);
        return page with { Items = [.. page.Items.Select(Apply)] };
    }

    public async Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) =>
        Apply(await inner.GetChatAsync(chatId, cancellationToken).ConfigureAwait(false));

    public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
        inner.GetMessagesAsync(chatId, olderThan, cancellationToken);

    private ChatSummary Apply(ChatSummary row)
    {
        if (NumberOf(row) is not { } number) return row;
        string? name = null;
        var shown = false;
        var dropped = false;
        lock (gate)
        {
            numbers[row.Id] = number;
            if (!names.TryGetValue(number, out var entry)) return row;
            if (Named(row.Title))
            {
                entry.Bare.Remove(row.Id);
                if (entry.Bare.Count == 0)
                {
                    names.Remove(number);
                    entry.Expiry?.Dispose();
                    dropped = true;
                }
            }
            else
            {
                entry.Bare.Add(row.Id);
                shown = entry.Shown.Add(row.Id);
                name = entry.Name;
            }
        }
        if (dropped) log("saved contact name dropped reason=service");
        if (name is null) return row;
        if (shown) log("saved contact name applied chats=1");
        return row with
        {
            Title = name,
            Participants = [.. row.Participants.Select(person => person.IsSelf != true && !Named(person.DisplayName) ? person with { DisplayName = name } : person)],
        };
    }

    private void Expire(string number, Entry entry)
    {
        string[] shown;
        lock (gate)
        {
            if (!names.TryGetValue(number, out var current) || !ReferenceEquals(current, entry)) return;
            names.Remove(number);
            shown = [.. entry.Shown];
        }
        log($"saved contact name dropped reason=expired chats={shown.Length}");
        // Built again without it: the rows the clients hold still carry it.
        Announce(shown);
    }

    private void Announce(string[] chats)
    {
        if (chats.Length > 0) changes.Writer.TryWrite(new RealtimeEvent(RealtimeKind.ChatChanged, Ids: chats, ReceivedAt: time.GetUtcNow()));
    }

    // The person's number in a one-to-one Google Messages or Google Voice conversation; null for anything else.
    private static string? NumberOf(ChatSummary row)
    {
        if (row.Type != "single" || row.Network is not (DirectTextRoutes.GoogleMessagesNetwork or GoogleVoiceIds.Network)) return null;
        var others = row.Participants.Where(person => person.IsSelf != true).Select(person => person.Phone is { } phone ? PhoneNumbers.Canonical(phone) : null)
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return others is [{ } number] ? number : null;
    }

    // Add to contacts' test: a name has a letter in it; a bare number has none.
    private static bool Named(string? value) => !string.IsNullOrWhiteSpace(value) && value.Any(char.IsLetter);

    private sealed class Feed(SavedContactNames owner, IRealtimeFeed inner) : IRealtimeFeed
    {
        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            using var turn = new SemaphoreSlim(1, 1);
            async Task Deliver(RealtimeEvent change, CancellationToken token)
            {
                await turn.WaitAsync(token).ConfigureAwait(false);
                try { await receive(change, token).ConfigureAwait(false); }
                finally { turn.Release(); }
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var own = Task.Run(async () =>
            {
                await foreach (var change in owner.changes.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false)) await Deliver(change, stop.Token).ConfigureAwait(false);
            }, CancellationToken.None);
            try { await inner.RunAsync(Deliver, cancellationToken).ConfigureAwait(false); }
            finally
            {
                await stop.CancelAsync().ConfigureAwait(false);
                try { await own.ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
        }
    }
}
