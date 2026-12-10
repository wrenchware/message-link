using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Conversation-view fixes that can be shown without a window: the pending captioned photo, the caption's way back to
// the composer, and Facebook reels drawn as Instagram's are. What happens on screen is the history probe's to show.
internal static class ViewFixChecks
{
    public static async Task RunAsync()
    {
        await PendingCaptionAsync();
        await RestoredCaptionAsync();
        FacebookReels();
        VoiceCaption();
    }

    // Messenger and Google Voice return a caption as the message's text, so the confirmed row draws it in a bubble
    // above the photo. The pending row must already look like that, or confirming it moves the photo and grows the row.
    private static async Task PendingCaptionAsync()
    {
        var backend = new Backend();
        using var outbox = new Outbox(backend, []);
        using var history = new ConversationViewModel(backend, new());
        history.AttachOutbox(outbox); await history.OpenAsync(backend.Chat);
        var receipt = new TaskCompletionSource<SendReceipt>();
        var sending = outbox.SendOperationAsync(backend.Chat.Id, "Photo\nAt the lake", _ => receipt.Task, waitForConfirmation: false,
            attachments: [Photo("draft-captioned") with { Caption = "At the lake" }]);
        var pending = history.Messages.Single(); var localId = pending.Message.Id;
        Check(pending.Body == "At the lake" && PhotoPresentation.Captions(pending.Message) == "" && pending.Message.Attachments.Count == 1);
        backend.Rows = [Message("sent", "At the lake")];
        receipt.SetResult(new(backend.Chat.Id, "sent")); await sending;
        await outbox.ReconcileAsync(backend.Chat.Id);
        var confirmed = history.Messages.Single();
        Check(!outbox.HasUnsettled && ReferenceEquals(confirmed, pending) && confirmed.ConfirmedLocalId == localId && confirmed.Message.Id == "sent");
        Check(confirmed.Body == "At the lake" && PhotoPresentation.Captions(confirmed.Message) == "");
        Console.WriteLine("PASS View fixes: a pending captioned photo draws its caption as the confirmed message will, in the same row object");

        // No caption, or a service that sends the text separately: the photo row has no words of its own.
        var plain = new Backend();
        using var plainOutbox = new Outbox(plain, []);
        using var plainHistory = new ConversationViewModel(plain, new());
        plainHistory.AttachOutbox(plainOutbox); await plainHistory.OpenAsync(plain.Chat);
        var held = new TaskCompletionSource<SendReceipt>();
        _ = plainOutbox.SendOperationAsync(plain.Chat.Id, "Photo", _ => held.Task, waitForConfirmation: false, attachments: [Photo("draft-plain")]);
        Check(plainHistory.Messages.Single().Body == "" && plainHistory.Messages.Single().Message.Text is null);
        held.SetException(new SendException(false, $"Synthetic rejection"));
        Console.WriteLine("PASS View fixes: an uncaptioned pending photo still draws no bubble");

        await PendingFileShapeAsync("clip.mp4", "video/mp4", "video", "Video · clip.mp4");
        await PendingFileShapeAsync("lease.pdf", "application/pdf", "file", "File · lease.pdf");
        Check(AttachmentBatchRules.PendingKind("audio/mpeg") == "audio" && AttachmentBatchRules.PendingKind("VIDEO/quicktime") == "video" &&
            AttachmentBatchRules.PendingKind("application/zip") == "file");
        Check(AttachmentBatchRules.PendingFile("p", null, "application/zip", 1, null, "").Name == "Attachment" &&
            AttachmentBatchRules.PendingFile("p", "a.zip", "application/zip", 1, null, "").Caption is null);
        Console.WriteLine("PASS View fixes: a pending captioned file or video draws its card or play button with the caption above, as confirmed, in the same row");
    }

    // A captioned file or video: drawn pending as the confirmed message will be (the caption as its words, the card or
    // play button for the file), so confirming it changes no part of the row's shape, rather than a text bubble of
    // "Video" or "Attachment" and the caption until the echo comes. Uncaptioned, the row has no words at all.
    private static async Task PendingFileShapeAsync(string name, string mime, string kind, string label)
    {
        var backend = new Backend();
        using var outbox = new Outbox(backend, []);
        using var history = new ConversationViewModel(backend, new());
        history.AttachOutbox(outbox); await history.OpenAsync(backend.Chat);
        var receipt = new TaskCompletionSource<SendReceipt>();
        var pendingFile = AttachmentBatchRules.PendingFile("draft-" + kind, name, mime, 2048, "draft-media:draft-" + kind, "Read this first");
        var sending = outbox.SendOperationAsync(backend.Chat.Id, (kind == "video" ? "Video" : "Attachment") + "\nRead this first", _ => receipt.Task,
            waitForConfirmation: false, attachments: [pendingFile]);
        var pending = history.Messages.Single(); var localId = pending.Message.Id;
        Check(pending.Body == "Read this first" && pending.ShowsBody && pending.Attachments == label + " · 2 KB" && pending.Message.Attachments is [{ Type: var type }] && type == kind);
        var shape = (pending.Body, pending.Attachments, pending.Message.Type, pending.Message.Attachments.Count);
        // The echo as Messenger and Google Voice give it: the caption as the message's text, the file as its
        // attachment.
        backend.Rows = [Message("sent-" + kind, "Read this first") with { Attachments = [new(name, kind, mime, 2048, false, false, false, "server-" + kind, "synthetic:" + kind)] }];
        receipt.SetResult(new(backend.Chat.Id, "sent-" + kind)); await sending;
        await outbox.ReconcileAsync(backend.Chat.Id);
        var confirmed = history.Messages.Single();
        Check(!outbox.HasUnsettled && ReferenceEquals(confirmed, pending) && confirmed.ConfirmedLocalId == localId && confirmed.Message.Id == "sent-" + kind);
        Check((confirmed.Body, confirmed.Attachments, confirmed.Message.Type, confirmed.Message.Attachments.Count) == shape);

        // Uncaptioned: no words, only the card, as its confirmed copy.
        var plain = new Backend();
        using var plainOutbox = new Outbox(plain, []);
        using var plainHistory = new ConversationViewModel(plain, new());
        plainHistory.AttachOutbox(plainOutbox); await plainHistory.OpenAsync(plain.Chat);
        var held = new TaskCompletionSource<SendReceipt>();
        _ = plainOutbox.SendOperationAsync(plain.Chat.Id, kind == "video" ? "Video" : "Attachment", _ => held.Task, waitForConfirmation: false,
            attachments: [AttachmentBatchRules.PendingFile("plain-" + kind, name, mime, 2048, null)]);
        var row = plainHistory.Messages.Single();
        Check(row.Body == "" && !row.ShowsBody && row.Message.Text is null && row.Attachments == label + " · 2 KB");
        held.SetException(new SendException(false, $"Synthetic rejection"));
    }

    // A captioned photo that was definitely rejected puts its caption back: into the box, after anything typed since,
    // or into the draft of the conversation it came from when another is open.
    private static async Task RestoredCaptionAsync()
    {
        var backend = new Backend();
        using var outbox = new Outbox(backend, []);
        using var composer = new ComposerViewModel(backend, outbox) { IsLive = true };
        await composer.SelectAsync(backend.Chat.Id);
        // Text edited after it was submitted is not the submitted text: nothing is taken, so nothing is put back later.
        composer.Text = "At the beach";
        Check(!composer.ClearSubmittedText(backend.Chat.Id, "At the lake") && composer.Text == "At the beach");
        // Typed after Send while the photo got going: the sent words leave, what was typed stays.
        composer.Text = "At the lake" + Environment.NewLine + "and the dog";
        Check(composer.ClearSubmittedText(backend.Chat.Id, "At the lake") && composer.Text == "and the dog");
        composer.Text = "At the lake";
        Check(composer.ClearSubmittedText(backend.Chat.Id, "At the lake"));
        Check(composer.Text == "");
        composer.RestoreSubmittedText(backend.Chat.Id, "At the lake");
        Check(composer.Text == "At the lake");
        composer.Text = "Typed meanwhile";
        composer.RestoreSubmittedText(backend.Chat.Id, "At the lake");
        Check(composer.Text == "Typed meanwhile" + Environment.NewLine + "At the lake");
        composer.RestoreSubmittedText(backend.Chat.Id, "");
        Check(composer.Text == "Typed meanwhile" + Environment.NewLine + "At the lake");
        composer.Text = "";
        await composer.SelectAsync("messenger:other");
        composer.RestoreSubmittedText(backend.Chat.Id, "At the lake");
        Check(composer.Text == "");
        await composer.SelectAsync(backend.Chat.Id);
        Check(composer.Text == "At the lake");
        Console.WriteLine("PASS View fixes: a rejected caption returns to the composer, after typed text, or to its own conversation's draft");
    }

    private static void FacebookReels()
    {
        foreach (var link in new[] { "https://www.facebook.com/reel/1", "https://m.facebook.com/reels/1", "https://www.facebook.com/share/r/abc/", "https://facebook.com/REEL/1" })
        {
            var destination = SharedLinkPresentation.Destination(link);
            Check(SharedLinkPresentation.FacebookKind(destination) == "Reel" && SharedLinkPresentation.IsReel(destination));
            Check(SharedLinkPresentation.ShareLabel(destination) == "Facebook · Reel" && SharedLinkPresentation.OpenLabel(destination) == "Open in Facebook");
            // Only the provider's word puts a play badge on the card: Facebook draws its own icon into some stills.
            var card = new MessageAttachment("Reel", "img", "image/jpeg", 1, false, false, false, "reel", Link: link);
            Check(!SharedLinkPresentation.ShowsPlayBadge(card) && SharedLinkPresentation.ShowsPlayBadge(card with { Play = true }));
        }
        foreach (var link in new[] { "https://www.facebook.com/share/v/abc/", "https://www.facebook.com/watch?v=1", "https://fb.watch/x" })
        {
            var destination = SharedLinkPresentation.Destination(link);
            Check(SharedLinkPresentation.FacebookKind(destination) == "Video" && !SharedLinkPresentation.IsReel(destination));
            Check(SharedLinkPresentation.ShareLabel(destination) is null && SharedLinkPresentation.OpenLabel(destination) == "Open link");
            Check(SharedLinkPresentation.PreviewHeight(destination, 1080, 1920) == 220);
        }
        var page = SharedLinkPresentation.Destination("https://www.facebook.com/somepage");
        Check(SharedLinkPresentation.FacebookKind(page) is null && SharedLinkPresentation.OpenLabel(page) == "Open link" && SharedLinkPresentation.ShareLabel(page) is null);
        Check(SharedLinkPresentation.PreviewHeight(page, 1080, 1920) == 220 && SharedLinkPresentation.PreviewHeight(page, null, null) == 180);
        foreach (var link in new[] { "https://facebook.com.attacker.test/reel/1", "https://notfacebook.com/reel/1", "http://www.facebook.com/reel/1", "https://www.facebook.com:444/reel/1" })
        {
            var destination = SharedLinkPresentation.Destination(link);
            Check(SharedLinkPresentation.FacebookKind(destination) is null && SharedLinkPresentation.OpenLabel(destination) == "Open link");
            Check(SharedLinkPresentation.PreviewHeight(destination, 1080, 1920) == 220);
        }
        Check(SharedLinkPresentation.Destination("https://user@facebook.com/reel/1") is null);
        var reel = SharedLinkPresentation.Destination("https://www.facebook.com/reel/synthetic/");
        Check(Math.Abs(SharedLinkPresentation.PreviewHeight(reel, 1080, 1920) - 300d * 16 / 9) < .001);
        Check(Math.Abs(SharedLinkPresentation.PreviewHeight(reel, null, null) - 300d * 16 / 9) < .001);
        Check(SharedLinkPresentation.PreviewHeight(reel, 1080, 1080) == 300 && SharedLinkPresentation.PreviewHeight(reel, 1920, 1080) == 168.75);
        // Instagram keeps its own kinds, label and action.
        var instagram = SharedLinkPresentation.Destination("https://www.instagram.com/reel/synthetic/");
        Check(SharedLinkPresentation.ShareLabel(instagram) == "Instagram · Reel" && SharedLinkPresentation.OpenLabel(instagram) == "Open in Instagram");
        Check(SharedLinkPresentation.FacebookKind(instagram) is null && SharedLinkPresentation.IsReel(instagram));
        Check(SharedLinkPresentation.ShareLabel(SharedLinkPresentation.Destination("https://www.instagram.com/p/synthetic/")) == "Instagram · Post");
        // A profile or anything else with no kind of its own does not say Instagram twice.
        Check(SharedLinkPresentation.ShareLabel(SharedLinkPresentation.Destination("https://www.instagram.com/synthetic?xtok=abc")) == "Instagram");
        Console.WriteLine("PASS View fixes: Facebook reels take the reel card by address alone; videos, pages and look-alike hosts stay ordinary links");
    }

    // The pending captioned photo assumes Google Voice, like Messenger, hands the caption back as the message's text.
    // This pins the app's half of that; the service's half is the live send to the user's own cell.
    private static void VoiceCaption()
    {
        const string key = "0123456789abcdef0123456789abcdef";
        var sent = MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key, new MessageLink.App.Services.GoogleVoice.VoiceMessage(
            "m1", "t1", null, 2_000, true, "text", "At the lake", [new("a1", "image/jpeg", 640, 480, false)]));
        Check(sent.Text == "At the lake" && sent.IsOutgoing && sent.Attachments is [{ Type: "img", Caption: null }]);
        Check(PhotoPresentation.Captions(sent) == "");
        Console.WriteLine("PASS View fixes: a Google Voice photo with text maps its caption to the message text, as the pending row draws it");
    }

    private static MessageAttachment Photo(string id) => new(id, "image", "image/png", 100, false, false, false, id, "draft:" + id, 400, 700);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow;
    private static ChatMessage Message(string id, string? text) => new(id, "messenger:view-fixes", "self", "You", At, id,
        text, "media", true, false, false, null, null, [Photo("server-" + id) with { SourceUrl = "synthetic:" + id }], [],
        new("SUCCESS", null, null, null, new Dictionary<string, bool?>()));
    private static void Check(bool condition) { if (!condition) throw new InvalidOperationException("View fix assertion failed."); }

    private sealed class Backend : IChatReader, IMessageSender
    {
        public ChatSummary Chat { get; } = new("messenger:view-fixes", "messenger-account", "Synthetic", "Messenger", "single", null, 0, false, false, false,
            false, null, null, [], null, null, ChatCapabilities.Unknown, [], 1);
        public ChatMessage[] Rows = [];
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat with { Id = chatId });
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([Chat], false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Rows.FirstOrDefault(message => message.ChatId == chatId && message.Id == messageId) is { } message ? Task.FromResult(message)
                : throw new BackendException(BackendFailure.Unavailable, $"Synthetic message not yet known");
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $"Synthetic"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Never send from a test.");
    }
}
