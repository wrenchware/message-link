using System.Text.Json;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Two things the phone already tells Google Messages, used read-only. Whether Google Messages is the phone's default
// SMS app, which the composer and Settings say when it is not (and say nothing while unknown). And the phone's own
// ranking of who this account writes to most, offered first in New chat — asked for at most once per opening, never
// waited for long, and never pushed in above rows already on screen.
internal static class GoogleDefaultSmsFrequentChecks
{
    private const string Google = GoogleModels.Account;
    private const string Messenger = "messenger:account";
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    public static async Task RunAsync()
    {
        var count = 0;
        void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
        {
            if (!condition) throw new Exception($"Google default SMS / frequent check failed at line {line}.");
        }
        void Pass(string what) { count++; Console.WriteLine("PASS Google default SMS / frequent: " + what); }

        // ---- Default SMS app ----

        var state = new GoogleDefaultSmsApp();
        Check(state.IsDefault is null && state.Caution is null && state.Line is null);
        Check(!state.Apply(Json("""{"defaultSmsApp":"false"}""")) && !state.Apply(Json("""{}""")) && !state.Apply(Json("null")));
        Check(state.IsDefault is null && state.Caution is null);
        Pass("unknown says nothing, and only a real true or false is an answer");

        Check(state.Apply(Json("""{"defaultSmsApp":false}""")));
        Check(state.IsDefault == false && state.Caution == GoogleDefaultSmsApp.ComposerNotice && state.Line == GoogleDefaultSmsApp.SettingsLine);
        Check(state.Caution!.Contains("isn't the default SMS app", StringComparison.Ordinal) && state.Caution.Contains("SMS, MMS and RCS", StringComparison.Ordinal));
        Check(!state.Apply(Json("""{"defaultSmsApp":false}""")));
        // An event that leaves the field out is not an answer: the last one stands, as upstream keeps it.
        Check(!state.Apply(Json("""{}""")) && state.IsDefault == false);
        Pass("a phone that says it is not the default is said in the composer and Settings, and a silent event does not undo it");

        Check(state.Apply(Json("""{"defaultSmsApp":true}""")) && state.Caution is null && state.Line is null);
        Check(state.Refused() && state.IsDefault == false && !state.Refused());
        Check(state.Forget() && state.IsDefault is null && !state.Forget());
        Pass("the default says nothing; a send refused for it is the same answer; a new pairing starts over unknown");

        // The helper's send permission says why in its own words, which reach a person only as the app's same words.
        GoogleSendRefusal.HelperPermission Said(string json) => JsonSerializer.Deserialize<GoogleSendRefusal.HelperPermission>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Check(GoogleSendRefusal.Permission(Said("""{"allowed":false,"reason":"This conversation is read-only.","maxTextLength":65536}""")) is { Allowed: false, MaxTextLength: 65536 } readOnly
            && readOnly.Reason.Text == "This conversation is read-only.");
        Check(GoogleSendRefusal.Permission(Said("""{"allowed":false,"reason":"C:\\Users\\someone\\state.db for +1 555 0100"}""")).Reason.Text
            == "Google Messages rejected the message. Check the conversation before trying again.");
        Check(GoogleSendRefusal.Permission(Said("""{"allowed":true,"reason":"anything","maxTextLength":65536}""")) is { Allowed: true, MaxTextLength: 65536 } allowed && allowed.Reason.Text == "");
        Check(GoogleSendRefusal.Permission(null) is { Allowed: false } unread && unread.Reason.Text == "Couldn't verify Google Messages send permission.");
        Pass("the helper's send permission reaches a person in the app's words, and words the app doesn't know as its general line");

        // The composer shows a caution as a notice where it would otherwise show the quiet keyboard hint, and still
        // sends.
        var cautious = new Sender(new SendPermission(true, $"", 65536, Caution: GoogleDefaultSmsApp.ComposerNotice));
        using (var outbox = new Outbox(cautious, []))
        using (var composer = new ComposerViewModel(cautious, outbox) { IsLive = true })
        {
            await composer.SelectAsync("google-direct:chat");
            Check(composer.Status == GoogleDefaultSmsApp.ComposerNotice && !composer.StatusIsAdvisory && !composer.IsChecking);
            composer.Text = "words";
            Check(composer.SendCommand.CanExecute(null));
        }
        var plain = new Sender(new SendPermission(true, $"", 65536));
        using (var outbox = new Outbox(plain, []))
        using (var composer = new ComposerViewModel(plain, outbox) { IsLive = true })
        {
            await composer.SelectAsync("google-direct:chat");
            Check(composer.StatusIsAdvisory && composer.Status.StartsWith("Enter to send", StringComparison.Ordinal));
        }
        Pass("the composer shows the caution as a notice and still lets the message go; without one it keeps the quiet hint");

        // ---- Frequent contacts ----

        // The phone's order is the ranking. A number is offered once however it was written, and one that is no number
        // at all is dropped, because a Google Messages chat is started by number.
        var mapped = GoogleDirectory.Frequent([
            new("a", "Second", "+1 202 555 0102"), new("b", "First", "+12025550101"), new("c", "Twice", "(202) 555-0102"),
            new("d", "Nobody", "not a number"), new("e", "", "2025550103"),
        ]);
        Check(mapped.Select(p => p.Name).SequenceEqual(["Second", "First", "2025550103"]));
        Check(mapped.All(p => p.AccountId == GoogleModels.Account && p.Phone == p.Id && !p.CannotMessage));
        Check(GoogleDirectory.Frequent(Enumerable.Range(0, 20).Select(i => new GoogleContact($"{i}", $"P{i}", $"+1202555{1000 + i}"))).Count == GoogleDirectory.FrequentCount);
        Pass("the phone's ranking keeps its order, offers a number once and drops rows with no usable number");

        // The conversation already here goes with the person, so picking them opens it; not a group or an archived one.
        var withChat = Person("+12025550101", "Ann Frequent");
        var archivedOnly = Person("+12025550102", "Bea Archived");
        var existing = Chat("google-direct:ann", "p-ann", "Ann Frequent", 5, phone: "+12025550101");
        var archived = Chat("google-direct:bea", "p-bea", "Bea Archived", 5, archived: true);
        var destinations = NewChatDirectory.Frequent([withChat, archivedOnly, withChat with { Id = "+1 202 555 0101" }], "Google Messages",
            person => person.Phone == withChat.Phone || person.Id == "+1 202 555 0101" ? existing : person == archivedOnly ? archived : null);
        Check(destinations.Count == 2 && destinations[0].Conversation == existing && destinations[1].Conversation is null);
        Pass("a frequent person carries their conversation when there is one, and the same conversation is offered once");

        // New chat draws Frequent first, from Google Messages only, then Suggested and Recent without repeating
        // anybody.
        var ann = Person("+12025550101", "Ann Frequent");
        var cal = Person("+12025550103", "Cal Frequent");
        var backend = new Directory { Ranking = [cal, ann] };
        backend.Existing[ann.Phone!] = existing;
        var chats = new[]
        {
            existing,
            Chat("google-direct:dee", "p-dee", "Dee Local", 1, outgoing: true),
            Chat("messenger:eve", "p-eve", "Eve Messenger", 0, account: Messenger, network: "Messenger"),
        };
        using (var model = Model(backend, chats))
        {
            await model.SelectAllServicesAsync();
            var rows = model.Rows;
            Check(rows[0].Header == "Frequent");
            Check(rows[1].Destination?.Name == "Cal Frequent" && rows[2].Destination?.Name == "Ann Frequent");
            Check(rows[2].Destination?.Conversation == existing && model.ConversationFor(ann) == existing);
            Check(rows.Count(row => row.Destination?.Conversation?.Id == existing.Id) == 1);
            Check(rows.Skip(3).Any(row => row.Header == "Suggested"));
            Check(rows.Where(row => row.Destination is not null).All(row => row.Destination!.AccountId == Google || row.Destination.AccountId == Messenger));
            Check(model.CanStart(cal) && model.CanStart(ann));
            Check(backend.Asked.SequenceEqual([Google]));
            Pass("New chat puts the phone's frequent people first, picks them with their conversation, and repeats nobody below");

            // Moving between services within one New chat does not ask again.
            await model.SelectAccountAsync(Google);
            Check(model.Rows[0].Header == "Frequent");
            await model.SelectAllServicesAsync();
            await model.SelectAccountAsync(Messenger);
            Check(model.Rows.All(row => row.Header != "Frequent"));
            Check(backend.Asked.SequenceEqual([Google]));
            Pass("the ranking is asked for once per New chat, and a service without one shows no Frequent section");

            // Typed words: a frequent person who matches comes before a local exact match, and only once.
            await model.SelectAllServicesAsync();
            await model.SearchLocalAsync("Ann");
            var found = model.Rows.Where(row => row.Destination is not null).Select(row => row.Destination!).ToArray();
            Check(found.Length > 0 && found[0].Name == "Ann Frequent" && found.Count(d => d.Name == "Ann Frequent") == 1);
            await model.SearchLocalAsync("Frequent");
            found = [.. model.Rows.Where(row => row.Destination is not null).Select(row => row.Destination!)];
            Check(found.Take(2).Select(d => d.Name).SequenceEqual(["Cal Frequent", "Ann Frequent"]));
            Pass("typing finds matching frequent people first, in the phone's order, without repeating them");
        }

        // A slow phone does not hold the list back: the defaults are drawn without Frequent after the wait, and the
        // late answer is not pushed in above them. It is there when the defaults are drawn again from scratch.
        var clock = new ManualClock(Now);
        var slow = new Directory { Pending = new TaskCompletionSource<IReadOnlyList<ContactPerson>?>() };
        using (var model = Model(slow, chats, clock))
        {
            var opening = model.SelectAllServicesAsync();
            // Until the wait's timer exists there is nothing for the clock to move.
            for (var turn = 0; turn < 10_000 && clock.Timers == 0; turn++) await Task.Yield();
            Check(!opening.IsCompleted && clock.Timers == 1);
            clock.Advance(NewChatViewModel.FrequentWait - TimeSpan.FromMilliseconds(1));
            Check(!opening.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await Within(opening);
            Check(model.Rows.Count > 0 && model.Rows.All(row => row.Header != "Frequent"));
            slow.Pending.SetResult([ann]);
            await Task.Yield();
            Check(model.Rows.All(row => row.Header != "Frequent"));
            model.ResetToDefaults();
            Check(model.Rows[0].Header == "Frequent" && slow.Asked.Count == 1);
        }
        Pass("a slow answer never holds the list for more than the wait, and never lands above rows already drawn");

        // Unknown is nothing: a failed or empty answer draws no section; the group dialog, which has no default
        // sections, never asks at all.
        using (var model = Model(new Directory { Ranking = null }, chats))
        {
            await model.SelectAllServicesAsync();
            Check(model.Rows.All(row => row.Header != "Frequent"));
        }
        var groupDialog = new Directory { Ranking = [ann] };
        using (var model = new NewChatViewModel(groupDialog, new NoTokens(), null, null, new ManualClock(Now)))
        {
            model.SetAvailableAccounts(Accounts);
            await model.SelectAccountAsync(Google);
            Check(groupDialog.Asked.Count == 0);
        }
        Pass("no answer draws no section, and a New chat without default sections never asks");

        Console.WriteLine($"{count} Google default SMS / frequent checks passed.");
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static ContactPerson Person(string phone, string name) => new(Google, phone, name, null, phone, null, false);

    private static ChatSummary Chat(string id, string person, string name, double daysAgo, bool outgoing = false,
        bool archived = false, string account = Google, string network = "Google Messages", string? phone = null) =>
        new(id, account, name, network, "single", Now.AddDays(-daysAgo), 0, false, false, archived, false, null,
            new(id + ":m", id, outgoing ? "me" : person, null, Now.AddDays(-daysAgo), "", "hi", "text", outgoing,
                false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>())),
            [], null, null, ChatCapabilities.Unknown, [new("me", "The Account", null, true), new(person, name, null, false, phone)], 2);

    private static readonly ChatAccount[] Accounts =
    [
        new(Google, "Google Messages", "Google Messages", "Connected", "", "google"),
        new(Messenger, "Messenger", "Facebook Messenger", "Connected", "", "messenger"),
    ];

    private static NewChatViewModel Model(Directory backend, IReadOnlyList<ChatSummary> chats, TimeProvider? clock = null)
    {
        var model = new NewChatViewModel(backend, new NoTokens(), null, () => chats, clock ?? new ManualClock(Now));
        model.SetAvailableAccounts(Accounts);
        return model;
    }

    // Google Messages has a ranking; Messenger has none, as the router answers.
    private sealed class Directory : IContactBackend, IFrequentContacts, IDirectChatLookup
    {
        public IReadOnlyList<ContactPerson>? Ranking { get; init; }
        public TaskCompletionSource<IReadOnlyList<ContactPerson>?>? Pending { get; init; }
        public List<string> Asked { get; } = [];
        public Dictionary<string, ChatSummary> Existing { get; } = [];
        public Task<ContactOptions> GetContactOptionsAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(new ContactOptions(true, true, "Search."));
        public Task<IReadOnlyList<ContactPerson>> FindContactsAsync(string accountId, string query, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ContactPerson>>([]);
        public Task<ChatSummary> StartDirectAsync(ContactPerson contact, bool allowInvite, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Nothing here starts a conversation.");
        public Task<IReadOnlyList<ContactPerson>?> GetFrequentContactsAsync(string accountId, CancellationToken cancellationToken = default)
        {
            if (accountId != Google) return Task.FromResult<IReadOnlyList<ContactPerson>?>(null);
            Asked.Add(accountId);
            return Pending?.Task ?? Task.FromResult(Ranking);
        }
        public ChatSummary? FindDirectChat(ContactPerson contact) => contact.Phone is { } phone && Existing.TryGetValue(phone, out var chat) ? chat : null;
    }

    private sealed class Sender(SendPermission permission) : IMessageSender
    {
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(permission);
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException("Nothing is sent here.");
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class NoTokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(null);
    }

    // Time moves only when a check advances it; a timer fires when its moment is passed.
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private readonly object gate = new();
        private DateTimeOffset now = start;
        private readonly List<Timer> timers = [];
        public override DateTimeOffset GetUtcNow() { lock (gate) return now; }
        public int Timers { get { lock (gate) return timers.Count; } }
        public void Advance(TimeSpan by)
        {
            Timer[] due;
            lock (gate)
            {
                now += by;
                due = [.. timers.Where(t => t.Due <= now)];
                foreach (var timer in due) timers.Remove(timer);
            }
            foreach (var timer in due) timer.Fire();
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }
        private sealed class Timer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset Due { get; private set; }
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock.gate)
                {
                    clock.timers.Remove(this);
                    if (dueTime == Timeout.InfiniteTimeSpan) return true;
                    Due = clock.now + dueTime;
                    clock.timers.Add(this);
                }
                return true;
            }
            public void Dispose() { lock (clock.gate) clock.timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
