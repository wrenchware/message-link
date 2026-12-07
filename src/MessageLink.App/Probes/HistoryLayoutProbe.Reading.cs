using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Views;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// What the conversation view reads from a render once the render has applied its rows (the new-message count on the
// jump button and the call card), and the composer across a conversation switch. Generated conversations only.
internal sealed partial class HistoryLayoutProbe
{
    private async Task CheckReadingChangesAsync(Grid root, System.Text.StringBuilder report)
    {
        var backend = new ReadingBackend();
        var reading = backend.Add("synthetic:reading-a", "Messenger", 40);
        var other = backend.Add("synthetic:reading-b", "Messenger", 12);
        // Google Voice shows a call-only conversation as one card for its newest call rather than as a history.
        var calls = backend.Add("gvoice:0123456789abcdef:c.synthetic-calls", GoogleVoiceModels.Network, 3, calls: true);
        var tokens = new ColdTokens();
        using var outbox = new Outbox(backend, []);
        using var composer = new ComposerViewModel(backend, outbox, backend) { IsLive = true };
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers)
            .AddSingleton<IMediaReader>(new PhotoSendMedia()).AddSingleton<ITypingService>(backend).BuildServiceProvider();
        syntheticProviders.Add(provider); SetSyntheticServices(provider);
        using var history = new ConversationViewModel(backend, new ConversationCache()) { LinkPreviewsEnabled = false };
        history.AttachOutbox(outbox);
        using var chats = new ChatListViewModel(new InboxState(backend));
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens)
            { Width = 620, Height = 580 };
        root.Children.Clear(); root.Children.Add(view);
        try
        {
            async Task OpenAsync(ChatSummary chat, bool composing = true)
            {
                await history.OpenAsync(chat);
                if (composing) await WaitPhotoSendAsync(() => composer.IsReady && composer.ChatId == chat.Id);
                await Task.Delay(500); view.UpdateLayout();
            }

            // An arrival while the reader is above the end is counted by the render that brought it.
            await OpenAsync(reading);
            var list = (ListView)view.FindName("MessageList");
            var viewer = ConversationView.FindScrollViewer(list) ?? throw new InvalidOperationException("Missing reading-probe scroller.");
            view.ProbeStopFollowing();
            viewer.ChangeView(null, 0, null, true);
            await Task.Delay(300); view.UpdateLayout();
            Check(view.ProbeJumpLabel == "Latest" && viewer.ScrollableHeight - viewer.VerticalOffset >= 64,
                "The reading probe could not leave the end of a 40-row history.");
            var arrival = backend.Arrive(reading.Id);
            await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, reading.Id, [arrival])], false, default);
            await Task.Delay(300); view.UpdateLayout();
            Check(view.ProbeJumpLabel == "1 new", $"An arrival while reading above the end showed '{view.ProbeJumpLabel}' on the jump button, not '1 new'.");
            report.AppendLine("PASS an incoming message while reading above the end reads '1 new' after the render that brought it");

            // Two three-line drafts: switching between them keeps the composer at their height throughout.
            if (!Motion.Enabled) report.AppendLine("SKIP composer ease across a conversation switch: animation effects are off, so no ease can run");
            else
            {
                const string draft = "Generated draft line one\rGenerated draft line two\rGenerated draft line three";
                await OpenAsync(other); composer.Text = draft; await Task.Delay(250);
                await OpenAsync(reading); composer.Text = draft; await Task.Delay(250); view.UpdateLayout();
                var surface = (FrameworkElement)view.FindName("ComposeSurface");
                var threeLines = surface.ActualHeight;
                var heights = new List<double>();
                void Sample(object? sender, object args) => heights.Add(surface.ActualHeight);
                view.LayoutUpdated += Sample;
                try { await OpenAsync(other); await Task.Delay(300); }
                finally { view.LayoutUpdated -= Sample; }
                Check(threeLines > 60 && composer.Text.Length > 0 && heights.Count > 0 && heights.All(height => height >= threeLines - 1),
                    $"Switching between two three-line drafts took the composer down to {heights.DefaultIfEmpty(threeLines).Min():0} px; three lines are {threeLines:0} px.");
                report.AppendLine($"PASS switching between two three-line drafts keeps the composer at {threeLines:0} px across {heights.Count} layouts");
            }

            // The call card draws the newest call once the render has applied it, not the one before.
            await OpenAsync(calls, composing: false);
            var call = backend.Arrive(calls.Id, call: true);
            await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, calls.Id, [call])], false, default);
            await Task.Delay(300);
            Check(view.ProbeCallCardShown?.Id == call, "The call card still showed the call before the one that just arrived.");
            report.AppendLine("PASS a call-only conversation's card shows the call that just arrived");
        }
        finally { view.Close(); root.Children.Clear(); }
    }

    private sealed class ReadingBackend : IChatReader, IMessageSender, IMessageActions, IAttachmentBackend, ITypingService, IChatBackend
    {
        private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
        private readonly Dictionary<string, ChatSummary> chats = [];
        private readonly Dictionary<string, List<ChatMessage>> rows = [];
        public ChatSummary Add(string id, string network, int count, bool calls = false)
        {
            var chat = new ChatSummary(id, "synthetic", "Generated reading " + chats.Count, network, "single", now, 0, false, false, false,
                false, null, null, [], null, null, ChatCapabilities.Unknown, [new("synthetic:reading-person-" + chats.Count, "Generated person")], 1);
            chats[id] = chat; rows[id] = [];
            for (var i = 0; i < count; i++) Arrive(id, calls);
            return chat;
        }
        // A new incoming row (or call) at the end of the conversation; its id for the realtime event.
        public string Arrive(string chatId, bool call = false)
        {
            var list = rows[chatId];
            var id = $"{chatId}:row-{list.Count}";
            list.Add(new(id, chatId, "synthetic:reading-person", "Generated person", now.AddMinutes(list.Count - 60), list.Count.ToString("D4"),
                call ? "Missed call" : "Generated incoming row " + list.Count, call ? "call" : "text", false, false, false, null, null, [], [],
                new(null, null, null, null, new Dictionary<string, bool?>()), CallKind: call ? "missed" : null));
            return id;
        }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(chats.Values.ToArray(), false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chats[chatId]);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(rows[chatId].ToArray(), false, null, null));
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            rows.TryGetValue(chatId, out var list) && list.FirstOrDefault(message => message.Id == messageId) is { } found ? Task.FromResult(found)
                : throw new BackendException(BackendFailure.NotReady, $"Synthetic row is not known.");
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $"Synthetic reading only"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.FromResult(new MessageActionOptions(false, [], []));
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken cancellationToken = default) => GetSendPermissionAsync(chatId, cancellationToken);
        public Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => GetSendPermissionAsync(chatId, cancellationToken);
        public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => Task.FromResult(new AttachmentCaptionSupport(false, null));
        public Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default, string? caption = null) => throw new NotSupportedException();
        public bool CanSave(MessageAttachment attachment) => false;
        public Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public bool CanReceive => false;
        public bool CanSend => false;
        public async IAsyncEnumerable<TypingUpdate> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        { await Task.CompletedTask; yield break; }
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<BackendInfo> DiscoverAsync(CancellationToken cancellationToken = default) => Task.FromResult(new BackendInfo("Synthetic", "1", false));
        public Task<IReadOnlyList<ChatAccount>> GetAccountsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ChatAccount>>([]);
    }
}
