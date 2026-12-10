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
        await QueueAsync();
    }

    private static ChatParticipant Person(string id, string name, string? phone, bool self = false) => new(id, name, null, self, phone);

    private static ChatSummary Chat(string id, string network, string type, string title, params ChatParticipant[] people) =>
        new(id, "account", title, network, type, null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown,
            [Person("me", "Me", Self, self: true), .. people], people.Length + 1);

    private static async Task ShownAsync()
    {
        var clock = new ManualClock();
        var lines = new List<string>();
        void Add(string line) { lock (lines) lines.Add(line); }
        var google = Chat("google-direct:1", "Google Messages", "single", "(312) 555-0199", Person("p1", "(312) 555-0199", "+13125550199"));
        var voice = Chat("gvoice:k:t.1", GoogleVoiceIds.Network, "single", "+1 312-555-0199", Person("p2", "+1 312-555-0199", "+13125550199"));
        var group = Chat("google-direct:2", "Google Messages", "group", "(312) 555-0199, Bo", Person("p1", "(312) 555-0199", "+13125550199"), Person("p3", "Bo", "+13125550100"));
        var messenger = Chat("messenger:1", "Messenger", "single", "3125550199", Person("m1", "3125550199", "+13125550199"));
        var other = Chat("google-direct:3", "Google Messages", "single", "(312) 555-0100", Person("p4", "(312) 555-0100", "+13125550100"));
        var provider = new ListedChats(google, voice, group, messenger, other);
        using var server = new HarnessServer(new HarnessServerOptions { Provider = provider, Clock = clock, Log = Add });
        using var client = new ProtocolClient(server.Connect, "0.0.0-test");
        await Within(client.ConnectAsync());
        var chats = new MessagingProxy(client, new ServerStateCache());
        // Every conversation read once, as the server's list read does at its start.
        await Within(chats.GetChatsAsync());
        var feed = await Within(client.SubscribeEventsAsync(null, null));
        var told = new List<EventItem>();
        var listening = Task.Run(async () => { while (await feed.ReadAsync() is { } item) lock (told) told.Add(item); });
        // The rows a client of chats.sync is sent, as the server's log holds them.
        using var rows = server.Log.Subscribe();
        var built = new List<HistoryRowChange>();
        using var stopRows = new CancellationTokenSource();
        var readingRows = Task.Run(async () =>
        {
            try { while (await rows.ReadAsync(stopRows.Token) is { } item) if (item.Row is { } row) lock (built) built.Add(row); }
            catch (OperationCanceledException) { }
        });
        bool Heard(string id) { lock (told) return told.Any(item => item.Event is { Kind: RealtimeKind.ChatChanged } change && change.Ids?.Contains(id) == true); }
        bool RowSaid(string id, string title) { lock (built) return built.Any(row => row.ChatId == id && row.Row?.Title == title); }

        server.Server.SavedContactNames.Note("312.555.0199", "Ann Lee");
        await Until(() => Heard(google.Id) && Heard(voice.Id), "a ChatChanged for both conversations with the number");
        Check(!Heard(group.Id) && !Heard(messenger.Id) && !Heard(other.Id), "a ChatChanged for a group, another service or another number");
        var shown = await Within(chats.GetChatAsync(google.Id));
        Check(shown.Title == "Ann Lee" && shown.Participants.Single(p => p.IsSelf != true).DisplayName == "Ann Lee" && shown.Participants.Single(p => p.IsSelf == true).DisplayName == "Me",
            "the Google Messages conversation's name: " + shown.Title);
        Check((await Within(chats.GetChatAsync(voice.Id))).Title == "Ann Lee", "the Google Voice conversation's name");
        Check((await Within(chats.GetChatAsync(group.Id))).Title == group.Title, "a group took the name");
        Check((await Within(chats.GetChatAsync(messenger.Id))).Title == messenger.Title, "Messenger took the name");
        Check((await Within(chats.GetChatAsync(other.Id))).Title == other.Title, "another number took the name");
        Check((await Within(chats.GetChatsAsync())).Items.Single(row => row.Id == google.Id).Title == "Ann Lee", "the list's row");
        // The row every client of chats.sync keeps (Android, mlink) is built again with it.
        await Until(() => RowSaid(google.Id, "Ann Lee"), "the feed's row with the name");

        // The service names the person in one conversation: its own name wins there, the other keeps the saved one.
        provider.Chats = [google with { Title = "Ann L." }, voice, group, messenger, other];
        Check((await Within(chats.GetChatAsync(google.Id))).Title == "Ann L.", "the service's name lost");
        Check((await Within(chats.GetChatAsync(voice.Id))).Title == "Ann Lee", "the saved name left a conversation the service still shows bare");
        Check(!lines.Any(line => line.Contains("dropped", StringComparison.Ordinal)), "dropped while a conversation is still bare");

        // An hour on, the bare number is back, and the clients are told.
        lock (told) told.Clear();
        clock.Advance(SavedContactNames.Kept);
        await Until(() => Heard(voice.Id), "a ChatChanged once the name expired");
        Check((await Within(chats.GetChatAsync(voice.Id))).Title == voice.Title, "the name outlived its hour");
        Check(lines.Contains("saved contact name dropped reason=expired chats=2"), "the expiry's line");

        // Named by the service everywhere: dropped at once, with no hour to wait.
        server.Server.SavedContactNames.Note("+1 312 555 0100", "Bo Ek");
        Check((await Within(chats.GetChatAsync(other.Id))).Title == "Bo Ek", "the second name");
        provider.Chats = [google, voice, group, messenger, other with { Title = "Bo" }];
        Check((await Within(chats.GetChatAsync(other.Id))).Title == "Bo", "the service's own name");
        Check(lines.Contains("saved contact name dropped reason=service"), "the service's drop line");
        provider.Chats = [google, voice, group, messenger, other];
        Check((await Within(chats.GetChatAsync(other.Id))).Title == other.Title, "a dropped name came back");

        // A name with no letters, or a number with no form, is not noted.
        server.Server.SavedContactNames.Note("+1 312 555 0100", "555");
        server.Server.SavedContactNames.Note("12", "Cy");
        Check((await Within(chats.GetChatAsync(other.Id))).Title == other.Title, "a name with no letters was shown");

        // Fixed words and counts only.
        lock (lines) Check(lines.Where(line => line.StartsWith("saved contact name", StringComparison.Ordinal))
            .All(line => !line.Contains("Ann", StringComparison.Ordinal) && !line.Contains("Bo", StringComparison.Ordinal) && !line.Contains("555", StringComparison.Ordinal)), "a name or number in a log line");
        Check(lines.Contains("saved contact name noted chats=2"), "the noted line");
        client.Dispose();
        await stopRows.CancelAsync();
        try { await Task.WhenAll(listening, readingRows).WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        Console.WriteLine("PASS A contact saved through the phone names its one-to-one Google Messages and Google Voice conversations at once, on every client, until the service names the person or an hour passes; groups, other services and other numbers are left as they are");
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
            queue.Saved = (phone, name) => saved.Add((phone, name));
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
