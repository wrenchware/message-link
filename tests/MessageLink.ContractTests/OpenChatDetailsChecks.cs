using System.Runtime.CompilerServices;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// The open conversation's details (OpenChatDetails): a name given while a read of the conversation is out is not put
// back by what the read brings. Made-up conversations only; nothing reaches a provider.
internal static class OpenChatDetailsChecks
{
    public static async Task RunAsync()
    {
        Module();
        await OpenLoadAsync();
        await ChatChangedAsync();
        await WarmCacheAsync();
    }

    private static void Module()
    {
        var titles = 0;
        var details = new OpenChatDetails(() => titles++);
        details.Open(Chat("c", "Provider"));
        var before = details.BeginRead();
        Check(details.Shared(Shared("c", "Named")) && details.Current!.Title == "Named" && titles == 2);
        Check(details.Took(Chat("c", "Provider"), before).Title == "Named" && details.Current!.Title == "Named" && titles == 2);
        Console.WriteLine("PASS A read begun before a shared name keeps the name");

        var after = details.BeginRead();
        Check(details.Took(Chat("c", "Provider again"), after).Title == "Provider again" && titles == 3);
        Console.WriteLine("PASS A read begun after a shared name is taken as it is");

        // A settings change, which knows no names, lays its mute over an older read and leaves the read's name.
        var muting = details.BeginRead();
        Check(details.Shared(new(Chat("c", "Unnamed") with { IsMuted = true }, 0, Names: false)) && details.Current!.Title == "Provider again");
        var read = details.Took(Chat("c", "Provider again"), muting);
        Check(read.IsMuted && read.Title == "Provider again");
        // Both kinds since one read: each laid over it in the order they came.
        var both = details.BeginRead();
        details.Shared(new(Chat("c", "Second name") with { IsMuted = true }, 0, Names: true));
        details.Shared(new(Chat("c", "Unnamed") with { IsMuted = false }, 0, Names: false));
        read = details.Took(Chat("c", "Provider again"), both);
        Check(!read.IsMuted && read.Title == "Second name");
        Console.WriteLine("PASS A settings change since a read is laid over it, names only when it carries them");

        // A named change carries the reader's older copy: its names are laid over the read, not who is in it or who is
        // a contact.
        var people = details.BeginRead();
        details.Shared(new(Chat("c", "Group name") with { Participants = [new("p1", "Given name", IsContact: true), new("left", "Gone", IsContact: true)] }, 0, Names: true));
        read = details.Took(Chat("c", "Provider") with { Participants = [new("p1", "Provider name", IsContact: false), new("joined", "New")] }, people);
        Check(read.Title == "Group name" && read.Participants is [{ Id: "p1", DisplayName: "Given name", IsContact: false }, { Id: "joined", DisplayName: "New" }]);
        Console.WriteLine("PASS A named change laid over a read takes its names, and the read's people and contacts");

        details.Open(Chat("a", "First"));
        var stamp = details.BeginRead();
        Check(!details.Shared(Shared("b", "Other")) && details.Current!.Title == "First");
        Check(details.Took(Chat("a", "First"), stamp).Title == "First");
        Console.WriteLine("PASS Another conversation's change is not taken");

        // Opening again begins anew: a change taken in the visit before is not laid over this one's reads.
        var visit = details.BeginRead();
        details.Shared(Shared("a", "Named before"));
        details.Open(Chat("a", "Listed"));
        Check(details.Took(Chat("a", "Listed"), visit).Title == "Listed");
        details.Close();
        Check(details.Current is null);
        Console.WriteLine("PASS Opening again or closing lets go of the changes taken");
    }

    // A custom name given (ConversationNames' ShowNamedAsync, or another device's) while the history's first read is
    // out.
    private static async Task OpenLoadAsync()
    {
        var held = new TaskCompletionSource();
        var reader = new Reader { Hold = held };
        using var history = new ConversationViewModel(reader, new ConversationCache());
        var opening = history.OpenAsync(Chat("c", "Provider"));
        await reader.Asked.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(history.ApplyShared(Shared("c", "Named")) && history.Title == "Named");
        held.SetResult();
        await opening;
        Check(history.Messages.Count == 1, "loaded");
        Check(history.Title == "Named" && history.CurrentChat?.Title == "Named", $"{history.Title} / {history.CurrentChat?.Title}");
        Console.WriteLine("PASS A name given while the history loads stays on the header, Details and Copy name");
    }

    // The same while a ChatChanged event's read of the conversation is out.
    private static async Task ChatChangedAsync()
    {
        var reader = new Reader();
        using var history = new ConversationViewModel(reader, new ConversationCache());
        await history.OpenAsync(Chat("c", "Provider"));
        var held = new TaskCompletionSource();
        reader.Asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        reader.Hold = held;
        var applying = history.ApplyEventsAsync(reader, [new(RealtimeKind.ChatChanged, null, ["c"])], false, default);
        await reader.Asked.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(history.ApplyShared(Shared("c", "Named")));
        held.SetResult();
        await applying;
        Check(history.Title == "Named" && history.CurrentChat?.Title == "Named", $"{history.Title} / {history.CurrentChat?.Title}");
        Console.WriteLine("PASS A name given while a conversation change is read stays");
    }

    // A conversation opened again from the cache keeps there what it shows, so a name given while it is open is the
    // cache's too.
    private static async Task WarmCacheAsync()
    {
        var cache = new ConversationCache();
        using var history = new ConversationViewModel(new Reader(), cache);
        await history.OpenAsync(Chat("a", "Provider")); await history.OpenAsync(Chat("b", "Provider")); await history.OpenAsync(Chat("a", "Listed"));
        Check(history.ApplyShared(Shared("a", "Named")) && history.Title == "Named");
        Check(cache.Get("a")?.Chat.Title == "Named", cache.Get("a")?.Chat.Title);
        Console.WriteLine("PASS A name given to a conversation opened from the cache reaches the cache");
    }

    private static ReappliedChat Shared(string id, string title) => new(Chat(id, title), 0, Names: true);

    private static ChatSummary Chat(string id, string title) =>
        new(id, "account", title, "Network", "single", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);

    // Reads the provider's title ("Provider") for every conversation; Hold keeps the next details read waiting, after
    // Asked.
    private sealed class Reader : IChatReader, IMessageSender
    {
        public TaskCompletionSource? Hold;
        public TaskCompletionSource Asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref Hold, null) is { } hold) { Asked.TrySetResult(); await hold.Task; }
            return Chat(chatId, "Provider");
        }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>([Message(chatId)], false, null, null));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(false, "Synthetic reader"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.FromResult(Message(chatId));
        private static ChatMessage Message(string chatId) => new("1", chatId, "sender", "Sender", DateTimeOffset.Parse("2026-09-09T12:00:00Z"), "1", "Text", "TEXT",
            false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at OpenChatDetailsChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
