using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// Private reading through a real conversation view: the view reads an unread, generated Messenger conversation at the
// end of its history as it always does, through the registered IReadStateWriter, which is the gate. With Messenger read
// privately the counting writer behind the gate is never reached and the list still shows the conversation read; with
// it off, the next conversation opened is marked read through the writer. Generated conversations only; the writer sends
// nothing anywhere. Runs alone with MESSAGELINK_PROBE_FROM=private, and with every full run as an extra case.
internal sealed partial class HistoryLayoutProbe
{
    private async Task ExtraCasePrivateReadingAsync()
    {
        var root = ProbeRoot;
        var backend = new ReadingBackend();
        var privately = backend.Add("messenger:synthetic-private-a", "Messenger", 30);
        var openly = backend.Add("messenger:synthetic-private-b", "Messenger", 30);
        var tokens = new ColdTokens();
        var reads = new RestoreReads();
        var reading = new PrivateReading([ReadService.Messenger]);
        var gate = new PrivateReadingGate(reads, backend, reading);
        using var outbox = new Outbox(backend, []);
        using var composer = new ComposerViewModel(backend, outbox, backend) { IsLive = true };
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers).AddSingleton<IReadStateWriter>(gate)
            .AddSingleton<IMediaReader>(new PhotoSendMedia()).AddSingleton<ITypingService>(gate).BuildServiceProvider();
        syntheticProviders.Add(provider); SetSyntheticServices(provider);
        var connection = new ConnectionViewModel(backend);
        await connection.ConnectCommand.ExecuteAsync(null);
        Check(connection.IsConnected, "The synthetic connection did not connect, so no read could be told apart from none.");
        var marks = new ReadHereMarks(null, reading);
        using var history = new ConversationViewModel(backend, new ConversationCache(), readHere: marks) { LinkPreviewsEnabled = false };
        history.AttachOutbox(outbox);
        using var chats = new ChatListViewModel(new InboxState(new UnreadReader(backend, [privately.Id, openly.Id]), readHere: marks));
        await chats.RefreshCommand.ExecuteAsync(null);
        Check(chats.Inbox.UnreadChatCount == 2, $"The generated list started with {chats.Inbox.UnreadChatCount} unread conversations, not 2.");
        var view = new ConversationView(history, composer, transfers, connection, chats, tokens) { Width = 620, Height = 580 };
        root.Children.Clear(); root.Children.Add(view);
        try
        {
            view.IsWindowActive = true;
            await history.OpenAsync(privately);
            // The list shows a read pending the moment the view decides to read, half a second before the marker goes to
            // the writer (or is withheld), so wait for the marker's outcome, not the list.
            await WaitRestoreAsync(() => reads.Calls > 0 || reading.WithheldReads > 0, 4000);
            await WaitRestoreAsync(() => marks.Through(privately.Id) is not null, 1000);
            Check(reads.Calls == 0 && reading.WithheldReads >= 1,
                $"Reading a conversation read privately reached the writer {reads.Calls} times (withheld {reading.WithheldReads}).");
            Check(chats.Inbox.UnreadChatCount == 1 && marks.Through(privately.Id) is not null && chats.Inbox.ReadHereOnly(Row(chats, privately.Id)).Count == 1,
                $"A conversation read privately was not shown read here (unread={chats.Inbox.UnreadChatCount}, marked={marks.Through(privately.Id) is not null}).");
            report.AppendLine($"PASS reading a Messenger conversation with private reading on shows it read here and sends no read marker (withheld={reading.WithheldReads})");

            reading.Set(ReadService.Messenger, false);
            await history.OpenAsync(openly);
            await WaitRestoreAsync(() => reads.Calls > 0, 4000);
            Check(reads.Calls >= 1 && chats.Inbox.UnreadChatCount == 0 && marks.Through(openly.Id) is null,
                $"With private reading off, reading did not send its marker (reads={reads.Calls} unread={chats.Inbox.UnreadChatCount}).");
            report.AppendLine("PASS with private reading off, reading the next conversation sends its read marker as before");
        }
        finally { view.Close(); root.Children.Clear(); }
    }

    private static ChatSummary Row(ChatListViewModel chats, string id) => chats.Inbox.AllLoadedChats.Single(chat => chat.Id == id);

    // The generated conversations as a service reporting them unread, as it goes on doing after a private read.
    private sealed class UnreadReader(IChatReader inner, string[] unread) : IChatReader
    {
        public async Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        {
            var page = await inner.GetChatsAsync(olderThan, cancellationToken);
            return page with { Items = [.. page.Items.Select(Unread)] };
        }
        public async Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Unread(await inner.GetChatAsync(chatId, cancellationToken));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            inner.GetMessagesAsync(chatId, olderThan, cancellationToken);
        private ChatSummary Unread(ChatSummary chat) => unread.Contains(chat.Id) ? chat with { UnreadCount = 3 } : chat;
    }
}
