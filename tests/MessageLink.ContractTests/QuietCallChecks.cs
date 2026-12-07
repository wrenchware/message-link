using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Google Voice keeps every call as a thread of its own, so a business that calls twice would be two rows of "Voice
// call". A call answered, made or not picked up has no row, unread or badge of its own; Calls lists it with the rest. A
// missed call and a voicemail keep theirs. The phone follows the same rule
// (LiveInboxTest.quietVoiceCallsHaveNoRowButAreFoundBySearching).
internal static class QuietCallChecks
{
    private static readonly DateTimeOffset At = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        var answered = Call("answered", "incoming", unread: 1);
        var made = Call("made", "outgoing");
        var unanswered = Call("unanswered", "unanswered");
        var missed = Call("missed", "missed", unread: 1);
        var voicemail = Call("voicemail", "voicemail", unread: 1);
        var texts = Call("t.texts", null, unread: 1) with { IsCallHistory = false };
        // A texting thread whose newest line is a call is still a conversation; only a call record is quiet.
        var talked = Call("t.talked", "incoming") with { IsCallHistory = false };
        var archived = Call("archived", "incoming", unread: 1) with { IsArchived = true };
        var reader = new Reader { Chats = [answered, made, unanswered, missed, voicemail, texts, talked, archived] };
        using var model = new ChatListViewModel(new InboxState(reader));
        await model.RefreshCommand.ExecuteAsync(null);
        Check(Ids(model).SequenceEqual(Sorted(missed, voicemail, texts, talked)));
        Check(model.Inbox.UnreadChatCount == 3 && model.Inbox.UnreadChats.All(c => !ShownUnread.IsQuietCall(c)));
        Check(model.Inbox.UnreadCountFor(null, "Google Voice") == 3);
        Check(model.Inbox.InboxChats.Select(c => c.Id).Order(StringComparer.Ordinal).SequenceEqual(Sorted(missed, voicemail, texts, talked)));
        model.Scope = InboxScope.Unread;
        Check(Ids(model).SequenceEqual(Sorted(missed, voicemail, texts)));
        model.Scope = InboxScope.Archived;
        Check(!model.Chats.Any());
        model.Scope = InboxScope.Inbox;
        // Calls lists every call, these included (and a conversation whose newest line is one);
        // Voicemails and Messages never held them.
        model.Kind = ChatKind.Calls;
        Check(Ids(model).SequenceEqual(Sorted(answered, made, unanswered, missed, talked)));
        model.Scope = InboxScope.Archived;
        Check(Ids(model).SequenceEqual(Sorted(archived)));
        model.Scope = InboxScope.Inbox;
        model.Kind = ChatKind.Voicemails;
        Check(Ids(model).SequenceEqual(Sorted(voicemail)));
        model.Kind = ChatKind.Messages;
        Check(Ids(model).SequenceEqual(Sorted(texts)));
        Check(ShownUnread.IsQuietCall(answered) && ShownUnread.IsQuietCall(made) && ShownUnread.IsQuietCall(unanswered) &&
            !ShownUnread.IsQuietCall(missed) && !ShownUnread.IsQuietCall(voicemail) && !ShownUnread.IsQuietCall(talked));
        Console.WriteLine("PASS A Voice call answered, made or not picked up has no row, unread or badge; Calls lists it, and missed calls and voicemail keep theirs");
    }

    private static IEnumerable<string> Ids(ChatListViewModel model) => model.Chats.Select(row => row.Chat.Id).Order(StringComparer.Ordinal);
    private static string[] Sorted(params ChatSummary[] chats) => [.. chats.Select(c => c.Id).Order(StringComparer.Ordinal)];
    private static ChatSummary Call(string thread, string? kind, int unread = 0)
    {
        var id = GoogleVoiceIds.Qualify("0123456789abcdef", thread);
        var preview = new ChatMessage("message-" + thread, id, "someone", "Synthetic", At, thread, "Synthetic", kind is null ? "text" : "system", false, false, false,
            null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>())) { CallKind = kind };
        return new(id, GoogleVoiceIds.Account("0123456789abcdef"), "Synthetic " + thread, GoogleVoiceIds.Network, "single", At, unread, false, false, false, false,
            null, preview, [], null, null, GoogleVoiceIds.Capabilities, [new("person", "Synthetic")], 1, IsCallHistory: kind is not null);
    }
    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!condition) throw new Exception($"Quiet call assertion failed at line {line}");
    }

    private sealed class Reader : IChatReader
    {
        public ChatSummary[] Chats = [];
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.Single(c => c.Id == chatId));
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }
}
