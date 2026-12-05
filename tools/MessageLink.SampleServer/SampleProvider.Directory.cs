using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.SampleServer;

/// <summary>
/// New chat on the sample: each account's people (those already written to, and a few made-up ones nobody has written to yet), finding one, opening a
/// conversation with them, Instagram's first message, and groups. Nobody here is anybody; numbers are from the range kept for fiction.
/// </summary>
internal sealed partial class SampleProvider : IContactBackend, IFrequentContacts, IDirectChatLookup, IGroupBackend, IFirstMessageStarter
{
    /// <summary>People nobody has written to yet, one or two on each account.</summary>
    private static readonly ContactPerson[] Newcomers =
    [
        new(SampleWorld.GoogleAccount, "+13125550150", "Olivia Hart", null, "+13125550150", null, false),
        new(SampleWorld.GoogleAccount, "+13125550161", "Marcus Lee", null, "+13125550161", null, false),
        new(SampleWorld.MessengerAccount, SampleWorld.Messenger("person:ben"), "Ben Carter", null, null, null, false),
        new(SampleWorld.InstagramAccount, SampleWorld.Instagram("person:jules"), "Jules Romero", "jules.romero", null, null, false),
        new(SampleWorld.VoiceAccount, SampleWorld.Voice("person:+13125550172"), "Riverside Dental", null, "+13125550172", null, false),
    ];

    public const string FirstMessageWords = "Instagram starts a conversation with its first message.";

    public Task<ContactOptions> GetContactOptionsAsync(string accountId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ContactOptions(true, true, "", RemoteSearch: accountId is SampleWorld.MessengerAccount or SampleWorld.InstagramAccount));

    /// <summary>Everyone on the account whose name, number or username holds the words; a number typed whole is somebody to text too, as Google's own search offers.</summary>
    public Task<IReadOnlyList<ContactPerson>> FindContactsAsync(string accountId, string query, CancellationToken cancellationToken = default)
    {
        var words = query.Trim();
        var found = People(accountId).Where(person => person.Name.Contains(words, StringComparison.OrdinalIgnoreCase)
            || person.Username?.Contains(words, StringComparison.OrdinalIgnoreCase) == true
            || (person.Phone is { } phone && Digits(words).Length >= 3 && Digits(phone).Contains(Digits(words), StringComparison.Ordinal))).ToList();
        var typed = Digits(words);
        if (typed.Length >= 10 && accountId is SampleWorld.GoogleAccount && found.All(person => Digits(person.Phone ?? "") != typed))
        {
            var number = "+" + (typed.Length == 10 ? "1" + typed : typed);
            found.Add(new ContactPerson(accountId, number, number, null, number, null, false));
        }
        return Task.FromResult<IReadOnlyList<ContactPerson>>(found);
    }

    public Task<IReadOnlyList<ContactPerson>?> GetFrequentContactsAsync(string accountId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ContactPerson>?>(accountId == SampleWorld.GoogleAccount ? People(accountId).Take(3).ToArray() : null);

    public ChatSummary? FindDirectChat(ContactPerson contact) =>
        world.All().FirstOrDefault(chat => !chat.Group && chat.AccountId == contact.AccountId && chat.People.Any(person => person.Id == contact.Id)) is { } found
            ? world.Summary(found.Id) : null;

    public Task<ChatSummary> StartDirectAsync(ContactPerson contact, bool allowInvite, CancellationToken cancellationToken = default)
    {
        if (FindDirectChat(contact) is { } existing) return Task.FromResult(existing);
        if (contact.AccountId == SampleWorld.InstagramAccount) throw new FirstMessageRequiredException(Sentence.Of(FirstMessageWords));
        return Task.FromResult(Open(contact));
    }

    public int MaxFirstMessageLength => 1000;

    public Task<ChatSummary> StartDirectWithMessageAsync(ContactPerson contact, string text, CancellationToken cancellationToken = default)
    {
        var chat = FindDirectChat(contact) ?? Open(contact);
        var made = world.Find(chat.Id)!;
        var message = world.Add(chat.Id, (id, at) => new ChatMessage(id, chat.Id, Self(made), "You", at, SampleWorld.SortKey(at), text, "text", true, false, false, null, null,
            [], [], new MessageDelivery("SUCCESS", null, null, null, new Dictionary<string, bool?>()), made.Transport));
        if (message is not null) Raise(new RealtimeEvent(RealtimeKind.MessageChanged, chat.Id, [message.Id], IsNewMessage: false));
        Raise(new RealtimeEvent(RealtimeKind.ChatChanged, chat.Id, [chat.Id]));
        return Task.FromResult(world.Summary(chat.Id)!);
    }

    public Task<GroupOptions> GetGroupOptionsAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult(accountId switch
    {
        SampleWorld.MessengerAccount => new GroupOptions(true, $"", 2, 250, NameAllowed: true, NameMaximum: 100),
        SampleWorld.InstagramAccount => new GroupOptions(true, $"", 2, 32, NameAllowed: true, NameMaximum: 100),
        SampleWorld.GoogleAccount => new GroupOptions(true, $"", 2, 20),
        _ => new GroupOptions(false, $"Groups can't be started on Google Voice."),
    });

    public async Task<ChatSummary> CreateGroupAsync(string accountId, IReadOnlyList<ContactPerson> people, string title, CancellationToken cancellationToken = default)
    {
        var options = await GetGroupOptionsAsync(accountId, cancellationToken).ConfigureAwait(false);
        if (options.Validate(people, accountId, title) is { } refusal) throw new BackendException(BackendFailure.Unavailable, refusal);
        var (network, id) = Where(accountId, "group-" + Guid.NewGuid().ToString("N")[..8]);
        var name = title.Length > 0 ? title : string.Join(", ", people.Select(person => person.Name.Split(' ')[0]));
        world.Create(id, accountId, network, name, [.. people.Select(Participant)], group: true, transport: accountId == SampleWorld.GoogleAccount ? "RCS" : null);
        Raise(new RealtimeEvent(RealtimeKind.ChatChanged, id, [id]));
        return world.Summary(id)!;
    }

    // A one-to-one conversation with nothing in it yet, as Google and Messenger open one.
    private ChatSummary Open(ContactPerson contact)
    {
        var (network, id) = Where(contact.AccountId, "with-" + new string([.. contact.Id.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]));
        world.Create(id, contact.AccountId, network, contact.Name, [Participant(contact)], transport: contact.AccountId == SampleWorld.GoogleAccount ? "RCS" : null);
        Raise(new RealtimeEvent(RealtimeKind.ChatChanged, id, [id]));
        return world.Summary(id)!;
    }

    private static (string Network, string Id) Where(string accountId, string key) => accountId switch
    {
        SampleWorld.GoogleAccount => (SampleWorld.GoogleNetwork, SampleWorld.Google(key)),
        SampleWorld.MessengerAccount => (SampleWorld.MessengerNetwork, SampleWorld.Messenger(key)),
        SampleWorld.InstagramAccount => (SampleWorld.InstagramNetwork, SampleWorld.Instagram(key)),
        _ => (GoogleVoiceIds.Network, SampleWorld.Voice("t." + key)),
    };

    private static ChatParticipant Participant(ContactPerson person) => new(person.Id, person.Name, Phone: person.Phone, Username: person.Username);

    // The account's people: everyone in its conversations (once each), then the newcomers.
    private IEnumerable<ContactPerson> People(string accountId) =>
        world.All().Where(chat => chat.AccountId == accountId).SelectMany(chat => chat.People)
            .Where(person => person.IsSelf != true)
            .DistinctBy(person => person.Id)
            .Select(person => new ContactPerson(accountId, person.Id, person.DisplayName, person.Username, person.Phone, null, false))
            .Concat(Newcomers.Where(person => person.AccountId == accountId))
            .DistinctBy(person => person.Id);

    private static string Digits(string text) => new([.. text.Where(char.IsAsciiDigit)]);
}
