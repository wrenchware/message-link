using System.Text.Json;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Google Messages and Google Voice both text phone numbers. New chat offers a person either one knows on the other (the
// phone's contact list answered only 50 of about 410, while Voice's is the account's Google Contacts), and
// while every service is searched it shows each number once, on the service chosen for new texts.
internal static class NewChatTextingChecks
{
    private const string Google = GoogleModels.Account;
    private const string Voice = "gvoice:abc";
    private const string Messenger = "messenger:account";
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    public static async Task RunAsync()
    {
        var count = 0;
        void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
        {
            if (!condition) throw new Exception($"New chat texting check failed at line {line}.");
        }
        void Pass(string what) { count++; Console.WriteLine("PASS New chat texting: " + what); }

        // ---- Which service new texts go to ----

        Check(TextingServices.Default(null, Accounts) == Google);
        Check(TextingServices.Default(Voice, Accounts) == Voice);
        Check(TextingServices.Default("gvoice:gone", Accounts) == Google);
        Check(TextingServices.Default(null, [.. Accounts.Where(a => a.Id != Google)]) == Voice);
        Check(TextingServices.Default(Messenger, Accounts) == Google);
        Check(TextingServices.Default(null, [.. Accounts.Where(a => a.Id == Messenger)]) is null);
        Check(TextingServices.Accounts(Accounts).Select(a => a.Id).SequenceEqual([Google, Voice]));
        Pass("the chosen service when connected, otherwise Google Messages, otherwise Voice; never a service that does not text");

        // ---- Every service at once ----

        var jim = new ContactPerson(Voice, "+12025550111", "Jim Voiceonly", null, "+12025550111", null, false);
        var aaronVoice = new ContactPerson(Voice, "+12025550122", "Aaron Both", null, "+12025550122", null, false);
        var aaronGoogle = new ContactPerson(Google, "2025550122", "Aaron Both", null, "2025550122", null, false);
        var shortCode = new ContactPerson(Google, "61864", "Store Shortcode", null, "61864", null, false);
        var jimMessenger = new ContactPerson(Messenger, "fb-1", "Jim Messenger", "jim.m", null, null, false);
        var backend = new Directory();
        backend.People[Voice] = [jim, aaronVoice];
        backend.People[Google] = [aaronGoogle, shortCode];
        backend.People[Messenger] = [jimMessenger];
        using (var model = Model(backend, []))
        {
            await model.SelectAllServicesAsync();
            Check(model.TextingAccount == Google);
            await model.SearchLocalAsync("Jim");
            var rows = Destinations(model);
            var found = rows.Single(d => d.Name == "Jim Voiceonly");
            Check(found.AccountId == Google && found.Network == "Google Messages" && found.Phone == "+12025550111");
            Check(found.Contact is { AccountId: Google } contact && model.CanStart(contact));
            Check(rows.Any(d => d.AccountId == Messenger && d.Name == "Jim Messenger"));
            Pass("somebody only Voice knows is offered on Google Messages, and can be started there; Messenger is untouched");

            await model.SearchLocalAsync("Aaron");
            rows = Destinations(model);
            Check(rows.Count(d => d.Name == "Aaron Both") == 1 && rows.Single(d => d.Name == "Aaron Both").AccountId == Google);
            await model.SearchLocalAsync("Store");
            Check(Destinations(model).Single().AccountId == Google);
            Pass("a number both services know is one row, however each writes it; a short code stays where it is");

            model.TextingPreference = Voice;
            await model.SelectAllServicesAsync();
            await model.SearchLocalAsync("Aaron");
            rows = Destinations(model);
            Check(model.TextingAccount == Voice && rows.Count(d => d.Name == "Aaron Both") == 1);
            Check(rows.Single(d => d.Name == "Aaron Both") is { AccountId: Voice, Network: "Google Voice" });
            await model.SearchLocalAsync("Store");
            Check(Destinations(model).Single().AccountId == Google);
            Pass("choosing Voice for new texts moves every full number there, and a short code still stays on the phone");
        }

        // The conversation the target service already has goes with the person, so picking them opens it.
        var googleChat = Chat("google-direct:jim", Google, "Google Messages", "p-jim", "Jim Voiceonly", "+12025550111", 1);
        backend.Existing["+12025550111"] = googleChat;
        using (var model = Model(backend, [googleChat]))
        {
            await model.SelectAllServicesAsync();
            await model.SearchLocalAsync("Jim");
            var rows = Destinations(model);
            Check(rows.Count(d => d.Name == "Jim Voiceonly") == 1 && rows.Single(d => d.Name == "Jim Voiceonly").Conversation == googleChat);
            Pass("a person found on Voice who already has a Google Messages conversation is that conversation, once");
        }
        backend.Existing.Clear();

        // ---- The Start button's arrow ----

        using (var model = Model(backend, []))
        {
            await model.SelectAllServicesAsync();
            await model.SearchLocalAsync("Jim Voiceonly");
            var picked = Destinations(model).Single().Contact!;
            Check(model.AddRecipient(picked) && model.CanSwitchTexting && model.TextingRecipientAccount?.Id == Google);
            Check(!model.SwitchTexting(Messenger) && model.Participants.Single() == picked);
            Check(model.SwitchTexting(Voice));
            var moved = model.Participants.Single();
            Check(moved is { AccountId: Voice, Phone: "+12025550111", Name: "Jim Voiceonly" } && model.CanStart(moved));
            Check(model.TextingPreference == Voice && model.TextingAccount == Voice && model.TextingRecipientAccount?.Id == Voice);
            model.ResetToDefaults();
            Check(model.CanStart(model.Participants.Single()));
            Check(model.SwitchTexting(Google) && model.Participants.Single().AccountId == Google && model.TextingPreference == Google);
            Pass("the arrow moves the person on the To line to the other texting service and makes it the default");

            model.RemoveLastRecipient();
            await model.SearchLocalAsync("Store");
            Check(model.AddRecipient(Destinations(model).Single().Contact!) && !model.CanSwitchTexting);
            model.RemoveLastRecipient();
            await model.SearchLocalAsync("Jim Messenger");
            Check(model.AddRecipient(Destinations(model).Single().Contact!) && !model.CanSwitchTexting && model.TextingRecipientAccount is null);
            await model.SelectAccountAsync(Google);
            await model.SearchLocalAsync("Jim Voiceonly");
            Check(model.AddRecipient(Destinations(model).Single().Contact!) && !model.CanSwitchTexting);
            Pass("no arrow for a short code, a Messenger person, or a service card picked outright");
        }

        // ---- One texting service picked ----

        using (var model = Model(backend, []))
        {
            await model.SelectAccountAsync(Google);
            await model.SearchLocalAsync("Jim");
            var rows = Destinations(model);
            Check(rows.Length == 1 && rows[0] is { AccountId: Google, Name: "Jim Voiceonly" } && model.CanStart(rows[0].Contact));
            await model.SelectAccountAsync(Voice);
            await model.SearchLocalAsync("Aaron");
            rows = Destinations(model);
            Check(rows.Length == 1 && rows[0].AccountId == Voice);
            await model.SelectAccountAsync(Messenger);
            await model.SearchLocalAsync("Jim");
            Check(Destinations(model).All(d => d.AccountId == Messenger));
            Pass("the Google Messages card also searches Voice's contacts, and the other way round; Messenger only its own");
        }

        // ---- Before anything is typed ----

        // A Voice conversation and a Google Messages conversation with the same number are one row, on the chosen
        // service.
        var voiceChat = Chat("gvoice:abc:t.+12025550133", Voice, "Google Voice", "person:+12025550133", "Mia Twice", "+12025550133", 0);
        var googleMia = Chat("google-direct:mia", Google, "Google Messages", "p-mia", "Mia Twice", "2025550133", 2);
        var onlyVoice = Chat("gvoice:abc:t.+12025550144", Voice, "Google Voice", "person:+12025550144", "Ned Voice", "+12025550144", 3);
        backend.Existing["2025550133"] = googleMia;
        using (var model = Model(backend, [voiceChat, googleMia, onlyVoice]))
        {
            await model.SelectAllServicesAsync();
            var rows = Destinations(model);
            Check(rows.Count(d => d.Name == "Mia Twice") == 1);
            Check(rows.Where(d => d.Name is "Mia Twice" or "Ned Voice").All(d => d.AccountId == Google));
            Pass("the default sections show each number once, on the service new texts go to");
        }

        // ---- What the helper reports about the phone's list ----

        var (old, none) = GoogleDirectory.ReadContacts(Json("""[{"id":"1","name":"A","phone":"+12025550101"}]"""), Options);
        Check(old.Length == 1 && none == "");
        var (all, tries) = GoogleDirectory.ReadContacts(Json("""
            {"contacts":[{"id":"1","name":"A","phone":"+12025550101"},{"id":"2","name":"B","phone":"+12025550102"}],
             "tries":[{"i1":1,"i2":350,"i3":50,"rows":50,"fresh":50},{"i1":1,"i2":350,"i3":350,"rows":0,"fresh":0,"failed":true},
                      {"i1":2,"i2":350,"i3":50,"rows":50,"fresh":0,"unknown":"3:24"}]}
            """), Options);
        Check(all.Length == 2 && tries == "1/350/50:50+50,1/350/350:x,2/350/50:50+0?3:24");
        Pass("the log line says what each request to the phone brought back, as counts only");

        Console.WriteLine($"{count} New chat texting checks passed.");
    }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static ChatDestination[] Destinations(NewChatViewModel model) =>
        [.. model.Rows.Select(row => row.Destination).OfType<ChatDestination>()];

    private static ChatSummary Chat(string id, string account, string network, string person, string name, string phone, double daysAgo) =>
        new(id, account, name, network, "single", Now.AddDays(-daysAgo), 0, false, false, false, false, null,
            new(id + ":m", id, person, null, Now.AddDays(-daysAgo), "", "hi", "text", false,
                false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>())),
            [], null, null, ChatCapabilities.Unknown, [new("me", "The Account", null, true), new(person, name, null, false, phone)], 2);

    private static readonly ChatAccount[] Accounts =
    [
        new(Google, "Google Messages", "Google Messages", "Connected", "", "google"),
        new(Voice, "Google Voice", "Google Voice (202) 555-0100", "Connected", "", "gvoice"),
        new(Messenger, "Messenger", "Facebook Messenger", "Connected", "", "messenger"),
    ];

    private static NewChatViewModel Model(Directory backend, IReadOnlyList<ChatSummary> chats)
    {
        var model = new NewChatViewModel(backend, new NoTokens(), null, () => chats);
        model.SetAvailableAccounts(Accounts);
        return model;
    }

    // Every service searches what it holds on this PC; finding an existing conversation is by number, last ten digits.
    private sealed class Directory : IContactBackend, IDirectChatLookup
    {
        public Dictionary<string, ContactPerson[]> People { get; } = [];
        public Dictionary<string, ChatSummary> Existing { get; } = [];
        public Task<ContactOptions> GetContactOptionsAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(new ContactOptions(true, true, "Search."));
        public Task<IReadOnlyList<ContactPerson>> FindContactsAsync(string accountId, string query, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ContactPerson>>(People.TryGetValue(accountId, out var people)
                ? [.. people.Where(person => person.Name.Contains(query, StringComparison.OrdinalIgnoreCase))] : []);
        public Task<ChatSummary> StartDirectAsync(ContactPerson contact, bool allowInvite, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Nothing here starts a conversation.");
        public ChatSummary? FindDirectChat(ContactPerson contact) => Existing.Values.FirstOrDefault(chat => chat.AccountId == contact.AccountId &&
            chat.Participants.Any(p => p.IsSelf != true && NameMatch.PhoneKey(p.Phone) == NameMatch.PhoneKey(contact.Phone)));
    }

    private sealed class NoTokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(null);
    }
}
