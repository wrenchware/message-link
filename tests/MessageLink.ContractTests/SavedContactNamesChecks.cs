using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using MessageLink.Server;
using MessageLink.Server.Network;

// A contact saved through the phone shows its name at once (SavedContactNames): the phone's "saved" tells the server
// the number and the name, and every one-to-one Google Messages and Google Voice conversation with that number is served
// with the name, a client told the row changed, until the service names the person or an hour passes. Groups and other
// services keep what the service shows. Over the harness's server, read by a client as every device reads it.
internal static class SavedContactNamesChecks
{
    private const string Self = "+15550000000";

    public static async Task RunAsync()
    {
        await ShownAsync();
        await KeptRowAsync();
        await QueueAsync();
    }

    private static ChatParticipant Person(string id, string name, string? phone, bool? self = null) => new(id, name, null, self, phone);

    private static ChatSummary Chat(string id, string network, string type, string title, params ChatParticipant[] people) =>
        new(id, "account", title, network, type, null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown,
            [Person("me", "Me", Self, self: true), .. people], people.Length + 1);

    // The provider's conversations: the list gives those listed, and a read of one finds any.
    private sealed class Book(params ChatSummary[] chats) : IChatReader
    {
        private volatile ChatSummary[] all = chats;
        private volatile HashSet<string>? listed;
        public ChatSummary[] All { get => all; set => all = value; }
        /// <summary>Those the list gives; all of them when null.</summary>
        public HashSet<string>? Listed { get => listed; set => listed = value; }
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(All.Single(chat => chat.Id == chatId));
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>([.. All.Where(chat => Listed?.Contains(chat.Id) != false)], false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }

    // What a client and the server's log say, read as they come.
    private sealed class Listener : IDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly List<RealtimeEvent> heard = [];
        private readonly List<HistoryRowChange> rows = [];
        private readonly EventSubscription log;
        private readonly Task reading;

        public Listener(HarnessServer server, ClientEvents feed)
        {
            log = server.Log.Subscribe();
            reading = Task.WhenAll(Task.Run(async () =>
            {
                try { while (await feed.ReadAsync(stop.Token) is { } item) if (item.Event is { } change) lock (heard) heard.Add(change); }
                catch (OperationCanceledException) { }
            }), Task.Run(async () =>
            {
                try { while (await log.ReadAsync(stop.Token) is { } item) if (item.Row is { } row) lock (rows) rows.Add(row); }
                catch (OperationCanceledException) { }
            }));
        }

        /// <summary>A client was told the conversation changed.</summary>
        public bool Heard(string id) { lock (heard) return heard.Any(change => change.Kind == RealtimeKind.ChatChanged && change.Ids?.Contains(id) == true); }
        /// <summary>The row a client of history.feed is sent (Windows, Android, mlink) said this title.</summary>
        public bool RowSaid(string id, string title) { lock (rows) return rows.Any(row => row.ChatId == id && row.Row?.Title == title); }
        public void Clear() { lock (heard) heard.Clear(); lock (rows) rows.Clear(); }

        public void Dispose()
        {
            stop.Cancel();
            try { reading.Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
            log.Dispose();
        }
    }

    private static async Task ShownAsync()
    {
        var clock = new ManualClock();
        var lines = new List<string>();
        void Add(string line) { lock (lines) lines.Add(line); }
        bool Logged(string line) { lock (lines) return lines.Contains(line); }
        // Google keeps hidden participants with no number, some not marked as this account.
        var google = Chat("google-direct:1", "Google Messages", "single", "(312) 555-0199", Person("p1", "(312) 555-0199", "+13125550199"), Person("hidden", "", null));
        var voice = Chat("gvoice:k:t.1", GoogleVoiceIds.Network, "single", "+1 312-555-0199", Person("p2", "+1 312-555-0199", "+13125550199", self: false));
        var group = Chat("google-direct:2", "Google Messages", "group", "(312) 555-0199, Bo", Person("p1", "(312) 555-0199", "+13125550199"), Person("p3", "Bo", "+13125550100"));
        var messenger = Chat("messenger:1", "Messenger", "single", "3125550199", Person("m1", "3125550199", "+13125550199"));
        var other = Chat("google-direct:3", "Google Messages", "single", "(312) 555-0100", Person("p4", "(312) 555-0100", "+13125550100"));
        var provider = new Book(google, voice, group, messenger, other);
        using var server = new HarnessServer(new HarnessServerOptions { Provider = provider, Clock = clock, Log = Add });
        using var client = new ProtocolClient(server.Connect, "0.0.0-test");
        await Within(client.ConnectAsync());
        var chats = new MessagingProxy(client, new ServerStateCache());
        // In the server's list copy, as the start's list read keeps it.
        await Until(() => client.CallAsync<HistoryFeedParams, HistoryFeedResult>(ProtocolMethods.HistoryFeed, new()).Result.Rows.Count == 5, "the list kept");
        using var listener = new Listener(server, await Within(client.SubscribeEventsAsync(null, null)));
        var names = server.Server.SavedContactNames;

        await Within(names.NoteAsync("312.555.0199", "Ann Lee"));
        await Until(() => listener.Heard(google.Id) && listener.Heard(voice.Id), "a ChatChanged for both conversations with the number");
        Check(!listener.Heard(group.Id) && !listener.Heard(messenger.Id) && !listener.Heard(other.Id), "a ChatChanged for a group, another service or another number");
        // The row every client follows is built again with it.
        await Until(() => listener.RowSaid(google.Id, "Ann Lee") && listener.RowSaid(voice.Id, "Ann Lee"), "the feed's rows with the name");
        var shown = await Within(chats.GetChatAsync(google.Id));
        Check(shown.Title == "Ann Lee" && shown.Participants.Single(p => p.Id == "p1").DisplayName == "Ann Lee" && shown.Participants.Single(p => p.Id == "me").DisplayName == "Me"
            && shown.Participants.Single(p => p.Id == "hidden").DisplayName == "", "the Google Messages conversation's name: " + shown.Title);
        Check((await Within(chats.GetChatAsync(voice.Id))).Title == "Ann Lee", "the Google Voice conversation's name");
        Check((await Within(chats.GetChatAsync(group.Id))).Title == group.Title, "a group took the name");
        Check((await Within(chats.GetChatAsync(messenger.Id))).Title == messenger.Title, "Messenger took the name");
        Check((await Within(chats.GetChatAsync(other.Id))).Title == other.Title, "another number took the name");
        Check((await Within(chats.GetChatsAsync())).Items.Single(row => row.Id == google.Id).Title == "Ann Lee", "the list's row");

        // The service names the person in one conversation: its own name wins there, the other keeps the saved one.
        provider.All = [google with { Title = "Ann L." }, voice, group, messenger, other];
        Check((await Within(chats.GetChatAsync(google.Id))).Title == "Ann L.", "the service's name lost");
        Check((await Within(chats.GetChatAsync(voice.Id))).Title == "Ann Lee", "the saved name left a conversation the service still shows bare");
        lock (lines) Check(!lines.Any(line => line.Contains("dropped", StringComparison.Ordinal)), "dropped while a conversation is still bare");

        // An hour on, the bare number is back, built again and the clients told.
        listener.Clear();
        clock.Advance(SavedContactNames.Kept);
        await Until(() => listener.Heard(voice.Id) && listener.RowSaid(voice.Id, voice.Title), "the row built again once the name expired");
        Check((await Within(chats.GetChatAsync(voice.Id))).Title == voice.Title, "the name outlived its hour");
        Check(Logged("saved contact name dropped reason=expired chats=2"), "the expiry's line");

        // Named by the service everywhere: dropped at once, with no hour to wait. A name with no letters is a name too.
        await Within(names.NoteAsync("+1 312 555 0100", "24/7"));
        Check((await Within(chats.GetChatAsync(other.Id))).Title == "24/7", "a saved name with no letters");
        provider.All = [google, voice, group, messenger, other with { Title = "Bo" }];
        Check((await Within(chats.GetChatAsync(other.Id))).Title == "Bo", "the service's own name");
        Check(Logged("saved contact name dropped reason=service"), "the service's drop line");
        provider.All = [google, voice, group, messenger, other];
        Check((await Within(chats.GetChatAsync(other.Id))).Title == other.Title, "a dropped name came back");

        // A blank name, or a number with no international form, is not noted.
        await Within(names.NoteAsync("+1 312 555 0100", " "));
        await Within(names.NoteAsync("12", "Cy"));
        Check((await Within(chats.GetChatAsync(other.Id))).Title == other.Title, "a blank name was shown");

        // Fixed words and counts only.
        lock (lines) Check(lines.Where(line => line.StartsWith("saved contact name", StringComparison.Ordinal))
            .All(line => !line.Contains("Ann", StringComparison.Ordinal) && !line.Contains("24/7", StringComparison.Ordinal) && !line.Contains("555", StringComparison.Ordinal)), "a name or number in a log line");
        Check(Logged("saved contact name noted chats=2"), "the noted line");
        Console.WriteLine("PASS A contact saved through the phone names its one-to-one Google Messages and Google Voice conversations at once, on every client, until the service names the person or an hour passes; groups, other services and other numbers are left as they are");
    }

    // A conversation the server kept from before its restart, on a page its list read no longer reaches, is named too.
    private static async Task KeptRowAsync()
    {
        var lines = new List<string>();
        void Add(string line) { lock (lines) lines.Add(line); }
        var older = Chat("google-direct:9", "Google Messages", "single", "(312) 555-0199", Person("p9", "(312) 555-0199", "+13125550199"));
        var newer = Chat("google-direct:8", "Google Messages", "single", "(312) 555-0188", Person("p8", "(312) 555-0188", "+13125550188"));
        var provider = new Book(older, newer);
        using var server = new HarnessServer(new HarnessServerOptions { Provider = provider, Log = Add });
        using (var client = new ProtocolClient(server.Connect, "0.0.0-test"))
        {
            await Within(client.ConnectAsync());

            // In the server's list copy, as history.feed serves it.
            await Until(() => client.CallAsync<HistoryFeedParams, HistoryFeedResult>(ProtocolMethods.HistoryFeed, new()).Result.Rows.Any(row => row.Id == older.Id), "the older row kept");
        }
        provider.Listed = [newer.Id];
        server.Restart();
        using var again = new ProtocolClient(server.Connect, "0.0.0-test");
        await Within(again.ConnectAsync());
        using var listener = new Listener(server, await Within(again.SubscribeEventsAsync(null, null)));
        await Within(server.Server.SavedContactNames.NoteAsync("+13125550199", "Ann Lee"));
        await Until(() => listener.Heard(older.Id) && listener.RowSaid(older.Id, "Ann Lee"), "the kept row named");
        lock (lines) Check(lines.Contains("saved contact name noted chats=1"), "the kept row was not found");
        Console.WriteLine("PASS A saved contact's name reaches a conversation the server kept from before a restart, beyond the pages its list read reaches");
    }

    // The queue tells the server the number and name of each contact the phone saved: the phone's name when it gives
    // one, the name asked for when not; nothing for a photo, a search or a refusal.
    private static async Task QueueAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-contacts-saved-" + Guid.NewGuid().ToString("N"));
        try
        {
            var queue = await PhoneContactsQueue.LoadAsync(folder, new XorProtector(), _ => true, _ => "Pixel", _ => false, _ => false,
                (_, _) => Task.FromResult(false), () => { }, TimeProvider.System, _ => { });
            var saved = new List<(string Phone, string Name)>();
            queue.Saved = (phone, name) => { saved.Add((phone, name)); return Task.CompletedTask; };
            await queue.OfferAsync("phone", new(true, "account@example.com"));
            await queue.SubmitAsync(new("a", PhoneContactKinds.New, "Ann", "Lee", "+1 312 555 0199", "mobile"));
            await queue.SubmitAsync(new("b", PhoneContactKinds.New, "Bo", null, "+1 312 555 0100", "mobile", "Acme"));
            await queue.SubmitAsync(new("c", PhoneContactKinds.New, null, null, "+1 312 555 0101", "work", "Acme"));
            await queue.SubmitAsync(new("d", PhoneContactKinds.Photo, Phone: "+1 312 555 0102", Photo: "AAAA"));
            await queue.SubmitAsync(new("e", PhoneContactKinds.New, "Ed", null, "+1 312 555 0103", "mobile"));
            Check((await queue.TakeAsync("phone")).Requests.Count == 5);
            await queue.DoneAsync("phone", new("a", PhoneContactStates.Saved, "Ann Lee (work)"));
            await queue.DoneAsync("phone", new("b", PhoneContactStates.Saved));
            await queue.DoneAsync("phone", new("c", PhoneContactStates.Saved));
            await queue.DoneAsync("phone", new("d", PhoneContactStates.Saved));
            await queue.DoneAsync("phone", new("e", PhoneContactStates.Failed));
            Check(saved.SequenceEqual([("+1 312 555 0199", "Ann Lee (work)"), ("+1 312 555 0100", "Bo"), ("+1 312 555 0101", "Acme")]),
                "the names told: " + string.Join(", ", saved.Select(entry => entry.Name)));
            Console.WriteLine("PASS The phone's saved contacts tell the server their number and name, the phone's own or the one asked for, and nothing else does");
        }
        finally { try { Directory.Delete(folder, true); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { } }
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at SavedContactNamesChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
