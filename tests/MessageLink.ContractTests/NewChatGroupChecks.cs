using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// What happens when somebody is already on the To line and another person is clicked. A group lives on one service,
// and no provider here can make one that spans two, so the second click either joins the group or is refused by name.
internal static class NewChatGroupChecks
{
    private const string Voice = "gvoice:1:account";
    private const string Google = "google:account";
    private const string Messenger = "messenger:account";

    private sealed class Directory(Dictionary<string, GroupOptions> groupOptions) : IContactBackend, IGroupBackend
    {
        public List<ContactPerson> People { get; } = [];
        public Task<ContactOptions> GetContactOptionsAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(new ContactOptions(true, true, "Search.", RemoteSearch: accountId == Messenger));
        // Asks of the service that searches over the network.
        public int Searches;
        public Task<IReadOnlyList<ContactPerson>> FindContactsAsync(string accountId, string query, CancellationToken cancellationToken = default)
        {
            if (accountId == Messenger) Searches++;
            return Task.FromResult<IReadOnlyList<ContactPerson>>([.. People.Where(person => person.AccountId == accountId)]);
        }
        public Task<ChatSummary> StartDirectAsync(ContactPerson contact, bool allowInvite, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<GroupOptions> GetGroupOptionsAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(groupOptions.TryGetValue(accountId, out var options) ? options : new GroupOptions(false, $"No groups here."));
        public Task<ChatSummary> CreateGroupAsync(string accountId, IReadOnlyList<ContactPerson> people, string title, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class NoTokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(null);
    }

    private static ContactPerson Person(string account, string id, string name) =>
        new(account, id, name, null, null, null, false);

    private static ChatSummary Conversation(string account, string person, string name) =>
        new("chat:" + person, account, name, "Google Messages", "single", DateTimeOffset.UtcNow, 0, false, false,
            false, false, null, null, [], null, null, ChatCapabilities.Unknown,
            [new("me", "The Account", null, true), new(person, name, null, false)], 2);

    // Messenger only answers the remote pass, so a test that only searched locally would never see its people and
    // would be testing the "not offered" guard instead of the cross-service rule.
    private const string Query = "ann";

    private static async Task Search(NewChatViewModel model)
    {
        await model.SearchLocalAsync(Query);
        await model.SearchRemoteAsync(Query);
    }

    private static async Task<(NewChatViewModel Model, Directory Backend)> AllServicesAsync()
    {
        var backend = new Directory(new()
        {
            // Google Messages, Messenger and Instagram make groups; Google Voice is the one that cannot, and says so
            // in its own words. The rule being tested is the same whichever service happens to be the odd one out.
            [Google] = new GroupOptions(true, $"Add people for a group.", Maximum: 20, NameAllowed: true),
            [Messenger] = new GroupOptions(true, $"Add people for a group.", Maximum: 50, NameAllowed: true),
            [Voice] = new GroupOptions(false, $"Google Voice group texts can't be started from New chat yet."),
        });
        var model = new NewChatViewModel(backend, new NoTokens(), backend, () => []);
        model.SetAvailableAccounts([
            new(Google, "Google Messages", "Google Messages", "Connected", "", "google"),
            new(Voice, "Google Voice", "Google Voice", "Connected", "", "gvoice"),
            new(Messenger, "Messenger", "Facebook Messenger", "Connected", "", "messenger"),
        ]);
        await model.SelectAllServicesAsync();
        return (model, backend);
    }

    public static async Task RunAsync()
    {
        var count = 0;

        // Somebody on another service is refused by name, and the refusal says both services rather than leaving
        // the click to appear broken.
        var (model, backend) = await AllServicesAsync();
        var onVoice = Person(Voice, "v1", "Jamie");
        var onMessenger = Person(Messenger, "m1", "Nico");
        backend.People.AddRange([onVoice, onMessenger]);
        await Search(model);
        Check(model.AddRecipient(onVoice));
        Check(model.Participants.Count == 1);
        Check(!model.AddRecipient(onMessenger));
        Check(model.Participants.Count == 1);
        Check(model.Status.Contains("Nico") && model.Status.Contains("Messenger") && model.Status.Contains("Google Voice"));
        Pass("a person on another service is refused, and the refusal names both services");

        // The To line now says which service a second person would have to be on.
        Check(model.LockedNetwork == "Google Voice");
        Pass("the chat says which service it is going to once somebody is on it");

        // Same service, but Google Voice cannot make groups, so the refusal is the provider's own reason — a
        // different problem from the one above and it must not be reported as the same thing.
        var (voice, voiceBackend) = await AllServicesAsync();
        var firstVoice = Person(Voice, "v1", "Jamie");
        var alsoVoice = Person(Voice, "v2", "James");
        voiceBackend.People.AddRange([firstVoice, alsoVoice]);
        await Search(voice);
        Check(voice.AddRecipient(firstVoice));
        Check(!voice.AddRecipient(alsoVoice));
        Check(voice.Participants.Count == 1);
        Check(voice.Status.Contains("Google Voice group texts"));
        Check(!voice.Status.Contains("has to be on one service"));
        Pass("a service that cannot make groups refuses for its own reason, not the cross-service one");

        // Google Messages can, so a second person on it joins.
        var (google, googleBackend) = await AllServicesAsync();
        var first = Person(Google, "g1", "Lauren");
        var second = Person(Google, "g2", "Brian");
        googleBackend.People.AddRange([first, second]);
        await Search(google);
        Check(google.AddRecipient(first));
        Check(google.AddRecipient(second));
        Check(google.Participants.Count == 2);
        Check(google.CanCreateGroup("A group"));
        Pass("two people on a service that makes groups become a group");

        // But a third from elsewhere still cannot join it. A fresh pane, because a provider's answer to a query it
        // has already been asked is served from memory rather than asked again — which is the point of the cache.
        var (mixed, mixedBackend) = await AllServicesAsync();
        var one = Person(Google, "g1", "Lauren");
        var two = Person(Google, "g2", "Brian");
        var elsewhere = Person(Messenger, "m2", "Maddy");
        mixedBackend.People.AddRange([one, two, elsewhere]);
        await Search(mixed);
        Check(mixed.AddRecipient(one) && mixed.AddRecipient(two));
        Check(mixed.Participants.Count == 2);
        Check(!mixed.AddRecipient(elsewhere));
        Check(mixed.Participants.Count == 2);
        Check(mixed.Status.Contains("Maddy") && mixed.Status.Contains("Google Messages"));
        Pass("a group already under way still refuses somebody from another service");

        // Somebody already in a conversation must still be pickable. A row built from the chat list with no person
        // behind it does nothing when clicked once anybody is on the To line, which would leave every person the
        // account already talks to unable to join a group, which is most of them.
        var (known, knownBackend) = await AllServicesAsync();
        var chats = new[] { Conversation(Google, "g7", "Lauren"), Conversation(Google, "g8", "Brian") };
        var withChats = new NewChatViewModel(knownBackend, new NoTokens(), knownBackend, () => chats);
        withChats.SetAvailableAccounts([new(Google, "Google Messages", "Google Messages", "Connected", "", "google")]);
        await withChats.SelectAllServicesAsync();
        _ = known;
        var offered = withChats.Rows.Where(row => !row.IsHeader).Select(row => row.Destination!).ToArray();
        Check(offered.Length == 2);
        Check(offered.All(destination => destination.Contact is not null && destination.Conversation is not null));
        // Both can be picked, and picking both is a group rather than two dead clicks.
        Check(withChats.AddRecipient(offered[0].Contact!));
        Check(withChats.AddRecipient(offered[1].Contact!));
        Check(withChats.Participants.Count == 2);
        // And the conversation each row carried is still the one that opens, without asking a provider for it.
        Check(withChats.ConversationFor(offered[0].Contact!)?.Id == offered[0].Conversation!.Id);
        Pass("somebody already in a conversation can be picked, not only opened");

        // Picking somebody must not make everybody still on screen unpickable. The pane clears the lookup after a
        // pick, which must not empty the set of people who could be chosen while their rows stay listed, or the second
        // person clicked in Suggested or Recent does nothing at all.
        var (spare, secondBackend) = await AllServicesAsync();
        _ = spare;
        var pair = new[] { Conversation(Google, "g9", "Lauren"), Conversation(Google, "g10", "Brian") };
        var picking = new NewChatViewModel(secondBackend, new NoTokens(), secondBackend, () => pair);
        picking.SetAvailableAccounts([new(Google, "Google Messages", "Google Messages", "Connected", "", "google")]);
        await picking.SelectAllServicesAsync();
        var firstPick = picking.Rows.First(row => !row.IsHeader).Destination!.Contact!;
        Check(picking.AddRecipient(firstPick));
        // What the pane does next, now that somebody has been chosen.
        picking.ResetToDefaults();
        var next = picking.Rows.Where(row => !row.IsHeader).Select(row => row.Destination!.Contact!)
            .First(person => person != firstPick);
        Check(picking.AddRecipient(next));
        Check(picking.Participants.Count == 2);
        Pass("picking somebody leaves everybody else on screen still pickable");

        // Whether a second person could ever join is known the moment the first is picked, rather than after a
        // round trip — which is what lets a service that can never make a group act on one person straight away.
        var (ready, _) = await AllServicesAsync();
        Check(!ready.GroupsAllowedOn(Voice));
        Check(ready.GroupsAllowedOn(Google) && ready.GroupsAllowedOn(Messenger));
        // An account nobody offered is not a service that makes groups.
        Check(!ready.GroupsAllowedOn("instagram:nobody:account"));
        Pass("whether a service can group at all is known before anybody is picked");

        // Clearing the To line releases the service, so the next person may be on any of them again.
        var (release, releaseBackend) = await AllServicesAsync();
        var voicePerson = Person(Voice, "v9", "Jamie");
        var messengerPerson = Person(Messenger, "m9", "Nico");
        releaseBackend.People.AddRange([voicePerson, messengerPerson]);
        await Search(release);
        Check(release.AddRecipient(voicePerson));
        Check(release.LockedNetwork == "Google Voice");
        release.RemoveRecipient(voicePerson);
        Check(release.Participants.Count == 0);
        Check(release.LockedNetwork is null);
        Check(release.AddRecipient(messengerPerson));
        Check(release.LockedNetwork == "Messenger");
        Pass("removing everybody releases the service so another one can be chosen");

        // Backspace on an empty box does the same thing, so the two ways of clearing agree.
        var (back, backBackend) = await AllServicesAsync();
        var someone = Person(Voice, "v8", "Jamie");
        backBackend.People.Add(someone);
        await Search(back);
        Check(back.AddRecipient(someone));
        back.RemoveLastRecipient();
        Check(back.Participants.Count == 0 && back.LockedNetwork is null);
        Pass("removing the last person by backspace releases the service too");

        // The Messenger card picked, somebody found only by Messenger's own search, put on the To line: Start chat
        // works.
        var (picked, pickedBackend) = await AllServicesAsync();
        var remoteOnly = Person(Messenger, "m11", "Annie");
        pickedBackend.People.Add(remoteOnly);
        await picked.SelectAccountAsync(Messenger);
        await Search(picked);
        Check(picked.AddRecipient(remoteOnly));
        picked.ResetToDefaults();
        Check(picked.CanStart(picked.Participants[0]));
        Pass("somebody found by Messenger's search can be started with from the Messenger card");

        // Somebody found by searching, whose conversation is too old for the default sections the pane redraws after a
        // pick, still opens that conversation. Losing it would send the provider a "start" for a conversation that
        // exists, under the conversation's form of the person's id, which Messenger refuses.
        var many = Enumerable.Range(0, 14).Select(index => Conversation(Messenger, "fb:" + (100 + index), index == 13 ? "Zebulon" : "Person " + index)
            with { LastActivity = DateTimeOffset.UtcNow.AddDays(-index) }).ToArray();
        var (_, oldBackend) = await AllServicesAsync();
        var old = new NewChatViewModel(oldBackend, new NoTokens(), oldBackend, () => many);
        old.SetAvailableAccounts([new(Messenger, "Messenger", "Facebook Messenger", "Connected", "", "messenger")]);
        await old.SelectAccountAsync(Messenger);
        await old.SearchLocalAsync("Zebulon");
        var found = old.Rows.Select(row => row.Destination).First(destination => destination?.Name == "Zebulon")!;
        Check(old.AddRecipient(found.Contact!));
        old.ResetToDefaults();
        Check(old.Rows.All(row => row.Destination?.Name != "Zebulon"));
        Check(old.ConversationFor(old.Participants[0])?.Id == found.Conversation!.Id);
        Pass("somebody found by search keeps their conversation after the list is redrawn");

        // The local pass says the search goes on; once the remote pass ends, whether it asked or answered from memory,
        // the footer says what was found instead of "still searching" beside the finished list.
        var (searching, searchingBackend) = await AllServicesAsync();
        searchingBackend.People.Add(Person(Messenger, "m9", "Annika"));
        await searching.SearchLocalAsync(Query);
        Check(searching.Status.Contains("still searching") || searching.Status == "Searching…");
        await searching.SearchRemoteAsync(Query);
        Check(searching.Rows.Count > 0 && searching.Status == $"{searching.Rows.Count} found.");
        await searching.SearchLocalAsync(Query);
        await searching.SearchRemoteAsync(Query);
        Check(searching.Rows.Count > 0 && searching.Status == $"{searching.Rows.Count} found.");
        Pass("the footer stops saying it is still searching once the remote pass ends");

        // Words the local pass refused are neither asked of a service nor answered for with the last query's rows.
        var asked = searchingBackend.Searches;
        var tooLong = new string('a', 1001);
        await searching.SearchLocalAsync(tooLong);
        var refused = searching.Status;
        await searching.SearchRemoteAsync(tooLong);
        Check(refused.StartsWith("Enter 1", StringComparison.Ordinal) && searching.Status == refused && searchingBackend.Searches == asked);
        Pass("the remote pass leaves the local pass's refusal on the footer and asks nothing");

        Console.WriteLine($"{count} New chat group checks passed.");

        void Check(bool condition)
        {
            if (!condition) throw new Exception("New chat group check failed.");
        }
        void Pass(string what) { count++; Console.WriteLine("PASS New chat group: " + what); }
    }
}
