using MessageLink.Core.Services;
using MessageLink.Presentation.ViewModels;

internal static class ContactChecks
{
    public static async Task RunAsync()
    {
        var passed = 0;
        var fake = new Fake();
        using (var vm = new NewChatViewModel(fake, new Tokens()))
        {
            await vm.SelectAccountAsync("a");
            var old = vm.SearchAsync("old");
            await vm.SelectAccountAsync("b");
            fake.Late.SetResult([new("a", "person", "Old", null, null, null, false)]); await old;
            Check(vm.Contacts.Count == 0); Console.WriteLine("PASS Contacts: stale account lookup discarded"); passed++;
            await vm.SearchAsync("new");
            var contact = vm.Contacts.Single();
            await vm.StartAsync(contact, false); await vm.StartAsync(contact, false);
            Check(fake.Starts == 1 && vm.OutcomeUnknown && !vm.CanStart(contact));
            Console.WriteLine("PASS Contacts: uncertain creation not repeated"); passed++;
        }
        using (var vm = new NewChatViewModel(new Fake(), new Tokens()))
        {
            await vm.SelectAccountAsync("a"); await vm.SearchAsync("first");
            var first = vm.Contacts.Single();
            Check(vm.AddRecipient(first) && !vm.AddRecipient(first));
            await vm.SearchAsync("second");
            Check(!vm.AddRecipient(vm.Contacts.Single()) && vm.Participants.Count == 1);
            vm.ClearLookup(); Check(vm.CanStart(first));
            Console.WriteLine("PASS Contacts: chosen recipient survives lookups; a second person needs group support"); passed++;
        }
        using (var vm = new NewChatViewModel(new Fake(), new Tokens(), new Fake()))
        {
            await vm.SelectAccountAsync("a"); await vm.SearchAsync("first"); Check(vm.AddRecipient(vm.Contacts.Single()));
            await vm.SearchAsync("second"); Check(vm.AddRecipient(vm.Contacts.Single()));
            // The fake network allows groups but not names at creation.
            Check(vm.Participants.Count == 2 && vm.CanCreateGroup("") && !vm.CanCreateGroup("Weekend"));
            Console.WriteLine("PASS Groups: pills add more people when group creation is available"); passed++;
        }
        var groupFake = new Fake();
        using (var vm = new NewChatViewModel(groupFake, new Tokens(), groupFake))
        {
            await vm.SelectAccountAsync("a"); await vm.SearchAsync("first"); vm.AddParticipant(vm.Contacts.Single());
            vm.AddParticipant(vm.Contacts.Single());
            await vm.SearchAsync("second"); vm.AddParticipant(vm.Contacts.Single());
            Check(vm.Participants.Count == 2 && vm.CanCreateGroup(""));
            Console.WriteLine("PASS Groups: selected contacts survive searches without duplicates"); passed++;
            await vm.CreateGroupAsync(""); await vm.CreateGroupAsync("");
            Check(groupFake.Starts == 1 && vm.OutcomeUnknown);
            await vm.SelectAccountAsync("b"); Check(vm.Participants.Count == 0);
            Console.WriteLine("PASS Groups: unknown creation blocked and account switch clears recipients"); passed++;
        }
        Console.WriteLine($"{passed} contact checks passed.");
    }
    private static void Check(bool value) { if (!value) throw new Exception("Contact assertion failed"); }
    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("token");
    }
    private sealed class Fake : IContactBackend, IGroupBackend
    {
        public TaskCompletionSource<IReadOnlyList<ContactPerson>> Late { get; } = new();
        public int Starts;
        public Task<ContactOptions> GetContactOptionsAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult(new ContactOptions(true, true, ""));
        public Task<IReadOnlyList<ContactPerson>> FindContactsAsync(string accountId, string query, CancellationToken cancellationToken = default) => query == "old" ? Late.Task : Task.FromResult<IReadOnlyList<ContactPerson>>([new(accountId, query, "Test", null, null, null, false)]);
        public Task<GroupOptions> GetGroupOptionsAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult(new GroupOptions(true, $""));
        public Task<MessageLink.Core.Messaging.ChatSummary> CreateGroupAsync(string accountId, IReadOnlyList<ContactPerson> people, string title, CancellationToken cancellationToken = default)
        { Starts++; throw new SendException(true, $"Unknown"); }
        public Task<MessageLink.Core.Messaging.ChatSummary> StartDirectAsync(ContactPerson contact, bool allowInvite, CancellationToken cancellationToken = default)
        { Starts++; throw new SendException(true, $"Unknown"); }
    }
}
