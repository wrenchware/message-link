using System.Text.Json;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

internal static class MessengerIdentityChecks
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static async Task RunAsync()
    {
        // The helper's recovered summary and message use the ordinary thread key; participants/senders share FB ids.
        const string summary = """
        {"id":"7","title":"Recovered group","group":true,"encrypted":true,"readOnly":false,
         "preview":"new message","previewOutgoing":true,"at":"2026-09-14T20:00:00Z","unread":true,"archived":false,
         "avatarUrl":"thread:7","participants":[{"id":"1","name":"You","self":true},
         {"id":"555","name":"Test peer","avatarUrl":"avatar:555"}]}
        """;
        var chat = MessengerModels.Map(JsonSerializer.Deserialize<MessengerChat>(summary, Json)!);
        var message = MessengerModels.Map(JsonSerializer.Deserialize<MessengerMessage>("""
        {"id":"new","chatId":"7","sender":"555","name":"Test peer","text":"new message",
         "at":"2026-09-14T20:00:00Z","outgoing":false,"deleted":false}
        """, Json)!);
        Check(message.ChatId == chat.Id && message.SenderId == chat.Participants.Single(p => p.IsSelf != true).Id);
        // Facebook's own lines ("… started this chat." in a Marketplace chat) are lines across the
        // conversation, not the sender's bubble; everything else stays a message.
        var notice = MessengerModels.Map(JsonSerializer.Deserialize<MessengerMessage>("""
        {"id":"admin","chatId":"7","sender":"555","name":"Test peer","text":"Test peer started this chat.",
         "at":"2026-09-14T20:00:00Z","outgoing":false,"deleted":false,"notice":true}
        """, Json)!);
        Check(notice.Type == "system" && notice.Text == "Test peer started this chat." && message.Type == "text");
        // The buyer's profile the helper builds for a Marketplace chat's first line is its "View buyer profile"; only a
        // Facebook https address, only on a line, and the PC's line draws it as a button that opens nothing else.
        var started = MessengerModels.Map(JsonSerializer.Deserialize<MessengerMessage>("""
        {"id":"admin2","chatId":"7","sender":"555","name":"Test peer","text":"Test peer started this chat.",
         "at":"2026-09-14T20:00:00Z","outgoing":false,"deleted":false,"notice":true,"profile":"https://www.facebook.com/marketplace/profile/555/"}
        """, Json)!);
        var stray = MessengerModels.Map(JsonSerializer.Deserialize<MessengerMessage>("""
        {"id":"admin3","chatId":"7","sender":"555","name":"Test peer","text":"words",
         "at":"2026-09-14T20:00:00Z","outgoing":false,"deleted":false,"profile":"https://www.facebook.com/marketplace/profile/555/"}
        """, Json)!);
        var line = new MessageLink.Presentation.ViewModels.MessageItemViewModel(started, null, chat, new Dictionary<string, ChatMessage>());
        Check(started.Action is { Title: "View buyer profile", Url: "https://www.facebook.com/marketplace/profile/555/" } && stray.Action is null && notice.Action is null
            && line.HasSystemAction && line.SystemActionTitle == "View buyer profile" && !new MessageLink.Presentation.ViewModels.MessageItemViewModel(notice, null, chat, new Dictionary<string, ChatMessage>()).HasSystemAction);
        // A laid-out card that asks something (Marketplace Assistant's "Have you sold this item?") carries "Answer in
        // Messenger", the conversation's Facebook page, which the bubble draws as a link under its words; never its
        // answers' words. Blank answers, a deleted card and a conversation id that is not a number carry none, and a
        // message without one writes none.
        MessengerMessage Asking(string chatId, string choices, bool deleted = false) => JsonSerializer.Deserialize<MessengerMessage>($$"""
        {"id":"card1","chatId":"{{chatId}}","sender":"555","name":"Test peer","text":"Synthetic question?",
         "at":"2026-09-14T20:00:00Z","outgoing":false,"deleted":{{(deleted ? "true" : "false")}},"choices":{{choices}}}
        """, Json)!;
        var question = MessengerModels.Map(Asking("7", """["Synthetic yes"," ","Synthetic no"]"""));
        var asked = new MessageLink.Presentation.ViewModels.MessageItemViewModel(question, null, chat, new Dictionary<string, ChatMessage>());
        var asJson = JsonSerializer.Serialize(question, MessageLink.Protocol.ProtocolJson.Options);
        Check(question.Action is { Title: "Answer in Messenger", Url: "https://www.facebook.com/messages/t/7/" }
            && asked.AnswerUri?.AbsoluteUri == "https://www.facebook.com/messages/t/7/" && asked.AnswerTitle == "Answer in Messenger" && asked.ShowsBody
            && asked.AnswerInBubble && !asked.AnswerUnderCard
            && !asked.HasSystemAction && !asJson.Contains("Synthetic yes", StringComparison.Ordinal)
            && MessengerModels.Map(Asking("7", """[" ",""]""")).Action is null && MessengerModels.Map(Asking("7", "[]")).Action is null
            && MessengerModels.Map(Asking("7", """["Synthetic yes"]""", deleted: true)).Action is null
            && MessengerModels.Map(Asking("x7", """["Synthetic yes"]""")).Action is null
            && new MessageLink.Presentation.ViewModels.MessageItemViewModel(stray, null, chat, new Dictionary<string, ChatMessage>()).AnswerUri is null
            && !JsonSerializer.Serialize(stray, MessageLink.Protocol.ProtocolJson.Options).Contains("\"action\"", StringComparison.Ordinal)
            // A pictured card that asks something, its words the card's: the link goes under the card, not into a
            // bubble above it.
            && new MessageLink.Presentation.ViewModels.MessageItemViewModel(question with { Text = "", Attachments = [new MessageAttachment("Synthetic listing", "img", "image/jpeg", null, false, false, false, "messenger-media:1")] },
                null, chat, new Dictionary<string, ChatMessage>()) is { AnswerUnderCard: true, AnswerInBubble: false, ShowsBody: false }
            // A system line's button stays the line's own, never an answer link; an address that is not https opens
            // nothing.
            && line.AnswerUri is null
            && new MessageLink.Presentation.ViewModels.MessageItemViewModel(question with { Action = new("Answer in Messenger", "http://www.facebook.com/messages/t/7/") },
                null, chat, new Dictionary<string, ChatMessage>()).AnswerUri is null);
        // Marketplace's "Message sent" card, which the helper names, is hidden; any other blank row still shows, so a
        // poll or location this build cannot read still notifies.
        var card = MessengerModels.Map(JsonSerializer.Deserialize<MessengerMessage>("""
        {"id":"card","chatId":"7","sender":"555","name":"Test peer","text":"",
         "at":"2026-09-14T20:00:00Z","outgoing":false,"deleted":false,"hidden":true}
        """, Json)!);
        var blank = MessengerModels.Map(JsonSerializer.Deserialize<MessengerMessage>("""
        {"id":"poll","chatId":"7","sender":"555","name":"Test peer","text":"",
         "at":"2026-09-14T20:00:00Z","outgoing":false,"deleted":false}
        """, Json)!);
        Check(card.IsHidden && !blank.IsHidden && !notice.IsHidden && !message.IsHidden);
        // Open in Messenger: Facebook's page for one Messenger conversation, by the number at the end of its id (a
        // second account's slot before it).
        Check(MessageLink.Presentation.Services.MessengerWebLink.For(chat)?.AbsoluteUri == "https://www.facebook.com/messages/t/7/"
            && MessageLink.Presentation.Services.MessengerWebLink.For(chat with { Id = "messenger:a2:123" })?.AbsoluteUri == "https://www.facebook.com/messages/t/123/"
            && MessageLink.Presentation.Services.MessengerWebLink.For(chat with { Id = "google-direct:7" }) is null
            && MessageLink.Presentation.Services.MessengerWebLink.For(chat with { Id = "merged:7" }) is null
            && MessageLink.Presentation.Services.MessengerWebLink.For(chat with { Id = "messenger:abc" }) is null);
        // Facebook's Marketplace kind reaches the summary, which the chat list labels by; anything else is not one.
        var sale = MessengerModels.Map(JsonSerializer.Deserialize<MessengerChat>(summary, Json)! with { Marketplace = true });
        Check(sale.IsMarketplace && !chat.IsMarketplace);
        Check(chat.IsEncrypted == true && chat.Type == "group" && chat.AvatarUrl == "messenger-media:thread:7" &&
            chat.Preview?.IsOutgoing == true && chat.UnreadCount == 0);
        var reader = new Reader(chat, message);
        using var list = new ChatListViewModel(new InboxState(reader, follower: new NamedRows()));
        await list.RefreshCommand.ExecuteAsync(null);
        using var history = new ConversationViewModel(reader, new ConversationCache());
        await history.OpenAsync(chat);
        Check(list.Chats.Single().Title == "Recovered group" && history.Title == "Recovered group");
        Check(history.Messages.Single().Message.ChatId == "messenger:7");

        // The temporary encrypted-address row must leave the list when its message moves to the ordinary key.
        reader.Chats = [chat with { Id = "messenger:555", Title = "Temporary" }];
        await list.RefreshCommand.ExecuteAsync(null);
        reader.Chats = [chat];
        await list.Inbox.ApplyEventsAsync([
            new(RealtimeKind.ChatChanged, null, [chat.Id]),
            new(RealtimeKind.ChatDeleted, "messenger:555")], false, default);
        Check(list.Chats.Count == 1 && list.Chats[0].Chat.Id == chat.Id && list.Chats[0].Title == chat.Title);

        // Deletion clears both displayed list and open history, then a fresh message restores the recovered identity.
        reader.Chats = [];
        var deletion = new RealtimeEvent(RealtimeKind.ChatDeleted, chat.Id);
        await list.Inbox.ApplyEventsAsync([deletion], false, default);
        await history.ApplyEventsAsync(reader, [deletion], false, default);
        Check(list.Chats.Count == 0 && !history.HasConversation);
        reader.Chats = [chat];
        await list.Inbox.ApplyEventsAsync([new(RealtimeKind.MessageChanged, chat.Id, [message.Id], true)], false, default);
        await history.OpenAsync(chat);
        Check(list.Chats.Single().Title == chat.Title && history.Title == chat.Title && history.Messages.Count == 1);
        Console.WriteLine("PASS Recovered Messenger identity reaches native list/history; pairing removes temporary rows and deletion starts fresh");
    }

    private static void Check(bool value) { if (!value) throw new Exception("Messenger identity assertion failed"); }
    private sealed class Reader(ChatSummary chat, ChatMessage message) : IChatReader, IMessageSender
    {
        public ChatSummary[] Chats = [chat];
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.Single(c => c.Id == chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([message], false, null, null));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(false, $"Offline identity test"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new Exception("Identity checks must never send");
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.FromResult(message);
    }
}
