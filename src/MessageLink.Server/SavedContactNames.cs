using MessageLink.App.Services;
using MessageLink.Core.Messaging;

namespace MessageLink.Server;

/// <summary>
/// The name a person just saved through their phone (Add to contacts), shown at once on every one-to-one Google Messages
/// and Google Voice conversation with that number, on every device, until the service shows a name of its own or for
/// <see cref="Kept"/>, whichever comes first. Google Messages takes minutes to sync a new contact from the phone to the
/// web, and reading it again sooner shows nothing new.
/// </summary>
/// <remarks>
/// <para><b>Where.</b> The history's list rows (<see cref="HistoryRows"/>) put each service row through
/// <see cref="Apply"/> as they build it, so the row every client reads (a list read, a row event, <c>history.feed</c>)
/// carries the name, and the providers' own reader is left as it is. Once a name is noted, or its hour ends, the history
/// builds the rows with that number again and tells the clients they changed. It applies only while the service shows
/// the person by a bare number (no letters, the same test as Add to contacts' offers), so a name the service gives always
/// wins, and a custom name set in Message Link still wins on the clients.</para>
/// <para><b>Kept.</b> The names and their hours are in memory only, and a restart forgets them. A row built with a name
/// is kept in the history's list copy like any row, until it is built again without it.</para>
/// <para><b>Logs.</b> Fixed words and counts only: never a name or a number.</para>
/// </remarks>
internal sealed class SavedContactNames
{
    /// <summary>How long a noted name is shown while the service still shows the number.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromHours(1);

    private sealed class Entry(string name)
    {
        public string Name { get; } = name;
        // The conversations with the number the service still shows bare, as far as this knows: once none is left the
        // service has named the person everywhere, and the name goes.
        public HashSet<string> Bare { get; } = new(StringComparer.Ordinal);
        // Those it has been shown on: logged once each, and built again when it ends.
        public HashSet<string> Shown { get; } = new(StringComparer.Ordinal);
        public ITimer? Expiry { get; set; }
    }

    private readonly TimeProvider time;
    private readonly Action<string> log;
    private readonly Func<string, Task<IReadOnlyList<string>>> find;
    private readonly Action<IReadOnlyList<string>> rebuild;
    private readonly Lock gate = new();
    // By canonical number.
    private readonly Dictionary<string, Entry> names = new(StringComparer.Ordinal);

    /// <param name="find">The conversations the history holds with a canonical number.</param>
    /// <param name="rebuild">Builds those rows again and tells the clients.</param>
    public SavedContactNames(TimeProvider time, Action<string> log, Func<string, Task<IReadOnlyList<string>>> find, Action<IReadOnlyList<string>> rebuild)
    {
        this.time = time; this.log = log; this.find = find; this.rebuild = rebuild;
    }

    /// <summary>The phone saved <paramref name="phone"/> under <paramref name="name"/>: shown from now on. A blank name,
    /// or a number that cannot be put in international form, is ignored.</summary>
    public async Task NoteAsync(string phone, string name)
    {
        if (PhoneNumbers.Canonical(phone) is not { } number || string.IsNullOrWhiteSpace(name)) return;
        IReadOnlyList<string> chats;
        try { chats = await find(number).ConfigureAwait(false); }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            log($"saved contact name failed error={failure.GetType().Name}");
            return;
        }
        lock (gate)
        {
            if (names.Remove(number, out var was)) was.Expiry?.Dispose();
            var entry = new Entry(name.Trim());
            entry.Bare.UnionWith(chats);
            names[number] = entry;
            entry.Expiry = time.CreateTimer(_ => Expire(number, entry), null, Kept, Timeout.InfiniteTimeSpan);
        }
        log($"saved contact name noted chats={chats.Count}");
        if (chats.Count > 0) rebuild(chats);
    }

    /// <summary>A service's row as the clients are to see it: named, while a noted name holds for its number and the
    /// service shows only the number.</summary>
    public ChatSummary Apply(ChatSummary row)
    {
        if (NumberOf(row) is not { } number) return row;
        string? name = null;
        var shown = false;
        var dropped = false;
        lock (gate)
        {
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
            Participants = [.. row.Participants.Select(person => person.IsSelf != true && PhoneNumbers.Canonical(person.Phone ?? "") == number && !Named(person.DisplayName)
                ? person with { DisplayName = name } : person)],
        };
    }

    /// <summary>The person's number in a one-to-one Google Messages or Google Voice conversation; null for anything
    /// else. Google keeps hidden participants with no number, some not marked as this account, so only those with a
    /// number count.</summary>
    public static string? NumberOf(ChatSummary row)
    {
        if (row.Type != "single" || row.Network is not (DirectTextRoutes.GoogleMessagesNetwork or GoogleVoiceIds.Network)) return null;
        var numbers = row.Participants.Where(person => person.IsSelf != true).Select(person => PhoneNumbers.Canonical(person.Phone ?? "")).OfType<string>()
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return numbers is [var number] ? number : null;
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
        if (shown.Length > 0) rebuild(shown);
    }

    // Add to contacts' test: a name has a letter in it; a bare number has none.
    private static bool Named(string? value) => !string.IsNullOrWhiteSpace(value) && value.Any(char.IsLetter);
}
