using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// The composer's sending: what Enter does while an attachment uploads (the words queue behind it and never overtake
// it), Forward with photos (staged, never sent), and the send line's time since the last typing ping. Every send here
// goes to a scripted fake; nothing reaches a service.
internal static class ComposerSendingChecks
{
    private const string Chat = "messenger:composer-sending";

    public static async Task RunAsync()
    {
        UploadEnterDecision();
        await QueuedWordsWaitAndKeepOrderAsync();
        await QueuedWordsNeverOvertakeAsync();
        ForwardPhotosChosen();
        await ForwardPhotosStagedAsync();
        TypingPingsMeasured();
    }

    private static void UploadEnterDecision()
    {
        Check(AttachmentBatchRules.WhileUploading(true, false, false, false, false, "words") == AttachmentBatchRules.UploadEnter.NotUploading);
        Check(AttachmentBatchRules.WhileUploading(true, true, false, false, false, "words") == AttachmentBatchRules.UploadEnter.Queue);
        // Another conversation's upload, photos staged here, an edit, or nothing written: Enter waits.
        Check(AttachmentBatchRules.WhileUploading(false, true, false, false, false, "words") == AttachmentBatchRules.UploadEnter.Ignore);
        Check(AttachmentBatchRules.WhileUploading(true, true, true, false, false, "words") == AttachmentBatchRules.UploadEnter.Ignore);
        Check(AttachmentBatchRules.WhileUploading(true, true, false, true, false, "words") == AttachmentBatchRules.UploadEnter.Ignore);
        Check(AttachmentBatchRules.WhileUploading(true, true, false, false, false, "  ") == AttachmentBatchRules.UploadEnter.Ignore);
        // A reply is said, not queued: a queued send carries no reply.
        Check(AttachmentBatchRules.WhileUploading(true, true, false, false, true, "words") == AttachmentBatchRules.UploadEnter.ReplyWaits);
        Console.WriteLine("PASS Composer sending: Enter during an upload queues plain words in that conversation only, and says a reply must wait");
    }

    // Words queued behind an upload are drawn at once and submitted only once it was accepted, then in the order
    // written.
    private static async Task QueuedWordsWaitAndKeepOrderAsync()
    {
        var sender = new ScriptedSender();
        using var outbox = new Outbox(sender, [], TimeSpan.FromMilliseconds(20));
        var upload = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = outbox.SendAfter(Chat, "first words", upload.Task);
        var second = outbox.SendAfter(Chat, "second words", first.Accepted);
        Check(outbox.ForChat(Chat).Select(item => item.Text).SequenceEqual(["first words", "second words"]) &&
            outbox.ForChat(Chat).All(item => item.State == OutgoingState.Sending && item.CanRestoreText));
        // Fixed: nothing is sent while the upload waits, and nothing signals that a send did not start.
        await Task.Delay(100);
        Check(sender.Texts.Count == 0);
        upload.SetResult(true);
        Check(await Within(first.Accepted) && await Within(second.Accepted));
        Check(sender.Texts.SequenceEqual(["first words", "second words"]));
        Check(!await outbox.AcceptedAsync("local:never-made"));
        Console.WriteLine("PASS Composer sending: words queued during an upload are drawn at once, sent only after it is accepted, and in the order written");
    }

    // An upload not accepted, or queued words refused or uncertain, holds back everything queued after it: never sent,
    // taken out of the outbox for the composer to give back; nothing is retried.
    private static async Task QueuedWordsNeverOvertakeAsync()
    {
        {
            var sender = new ScriptedSender();
            using var outbox = new Outbox(sender, [], TimeSpan.FromMilliseconds(20));
            var upload = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = outbox.SendAfter(Chat, "first words", upload.Task);
            var second = outbox.SendAfter(Chat, "second words", first.Accepted);
            upload.SetResult(false);
            Check(!await Within(first.Accepted) && !await Within(second.Accepted));
            // Fixed: nothing signals that a refused upload sent nothing afterwards.
            await Task.Delay(50);
            Check(sender.Texts.Count == 0 && outbox.ForChat(Chat).Count == 0);
        }
        foreach (var uncertain in new[] { false, true })
        {
            var sender = new ScriptedSender { Fail = text => text == "first words" ? new SendException(uncertain, $"Synthetic refusal") : null };
            using var outbox = new Outbox(sender, [], TimeSpan.FromMilliseconds(20));
            var upload = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = outbox.SendAfter(Chat, "first words", upload.Task);
            var second = outbox.SendAfter(Chat, "second words", first.Accepted);
            upload.SetResult(true);
            Check(!await Within(first.Accepted) && !await Within(second.Accepted));
            // Fixed: nothing signals that the second send did not go after the first was settled.
            await Task.Delay(50);
            // The first was submitted once and stays as refused (restorable) or uncertain; the second never went.
            Check(sender.Texts.SequenceEqual(["first words"]) && outbox.ForChat(Chat).Single().State == (uncertain ? OutgoingState.Unknown : OutgoingState.Rejected));
        }
        foreach (var refused in new[] { false, true })
        {
            // Everything before them already accepted, and a service that answers at once: the outcome is still seen.
            var sender = new ScriptedSender { Fail = _ => refused ? new SendException(false, $"Synthetic refusal") : null };
            using var outbox = new Outbox(sender, [], TimeSpan.FromMilliseconds(20));
            var words = outbox.SendAfter(Chat, "at once", Task.FromResult(true));
            Check(await Within(words.Accepted) == !refused && sender.Texts.Count == 1);
        }
        Console.WriteLine("PASS Composer sending: queued words never overtake an upload or words that were not accepted, and nothing is resent");
    }

    private static void ForwardPhotosChosen()
    {
        var photo = Photo("p1");
        var sticker = Photo("s1") with { IsSticker = true };
        var preview = Photo("l1") with { Link = "https://example.com/" };
        var single = Message("one", "At the lake", [photo, sticker, preview]);
        Check(ForwardContent.Photos(single, []).SequenceEqual([photo]) && ForwardContent.Text(single) == "At the lake");
        // A set drawn as one picture forwards every photo in it, from its first message; a member on its own only its
        // own.
        var set = new[] { Message("a", null, [Photo("a1")]), Message("b", null, [Photo("b1")]), Message("c", null, [Photo("c1")]) };
        Check(ForwardContent.Photos(set[0], set).Select(item => item.Id).SequenceEqual(["a1", "b1", "c1"]));
        Check(ForwardContent.Photos(set[1], set).Select(item => item.Id).SequenceEqual(["b1"]));
        Check(ForwardContent.Photos(Message("many", null, [.. Enumerable.Range(0, 14).Select(index => Photo("m" + index))]), []).Count == AttachmentBatchRules.ItemLimit);
        Check(ForwardContent.Photos(single with { IsDeleted = true }, []).Count == 0 && ForwardContent.Text(single with { IsHidden = true }) is null);
        Check(ForwardContent.Text(Message("plain", "  ", [photo])) is null);
        // The picture's own bytes say what it is; an unknown kind is left out rather than sent as something else.
        Check(ForwardContent.MimeType([0xFF, 0xD8, 0xFF, 0xE0], "image/png") == "image/jpeg");
        Check(ForwardContent.MimeType([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], null) == "image/png");
        Check(ForwardContent.MimeType("GIF89a"u8.ToArray(), null) == "image/gif");
        Check(ForwardContent.MimeType("RIFF\0\0\0\0WEBPVP8 "u8.ToArray(), null) == "image/webp");
        Check(ForwardContent.MimeType([1, 2, 3, 4], "image/HEIC") == "image/heic" && ForwardContent.MimeType([1, 2, 3, 4], "application/pdf") is null &&
            ForwardContent.MimeType([], null) is null);
        Check(ForwardContent.FileName("IMG_0042.png", "image/jpeg") == "IMG_0042.jpg" && ForwardContent.FileName(null, "image/gif") == "Photo.gif" &&
            ForwardContent.FileName("  ", "image/webp") == "Photo.webp" && ForwardContent.FileName("photo", "image/png") == "photo.png");
        Console.WriteLine("PASS Forward: a message forwards its own photos, or the whole set it stands for, with its words; stickers and previews stay");
    }

    // Forward's photos are staged with the text in the chosen conversation's composer, as a share is, and refused the
    // same ways; staging is the end of it, and nothing reaches the outbox.
    private static async Task ForwardPhotosStagedAsync()
    {
        var staged = 0;
        var chosen = new FakeComposer(Chat) { ReadyAfter = 2 };
        Check(await ShareHandOff.StageAsync(chosen, Chat, () => { staged++; return Task.FromResult(true); }, "At the lake", new SteppingClock()) == ShareOutcome.Staged);
        Check(staged == 1 && chosen.Appended.SequenceEqual(["At the lake"]));
        // Photos alone: no text appended.
        var alone = new FakeComposer(Chat);
        Check(await ShareHandOff.StageAsync(alone, Chat, () => Task.FromResult(true), null, new SteppingClock()) == ShareOutcome.Staged && alone.Appended.Count == 0);
        // Attachments unavailable there (unknown is unavailable), a reply chosen, or the photos turned down: nothing
        // staged, said there.
        staged = 0;
        var refused = new FakeComposer(Chat) { CanAttach = false };
        Check(await ShareHandOff.StageAsync(refused, Chat, () => { staged++; return Task.FromResult(true); }, "words", new SteppingClock()) == ShareOutcome.NoAttachments);
        Check(staged == 0 && refused.Appended.Count == 0 && refused.StatusText == ShareHandOff.NoAttachments);
        var replying = new FakeComposer(Chat) { HasReply = true };
        Check(await ShareHandOff.StageAsync(replying, Chat, () => { staged++; return Task.FromResult(true); }, "words", new SteppingClock()) == ShareOutcome.Reply);
        Check(staged == 0 && replying.Appended.Count == 0 && replying.StatusText == ShareHandOff.ReplyBlocks);
        var turnedDown = new FakeComposer(Chat);
        Check(await ShareHandOff.StageAsync(turnedDown, Chat, () => Task.FromResult(false), "words", new SteppingClock()) == ShareOutcome.FilesRefused);
        Check(turnedDown.Appended.Count == 0);
        // The composer never became the chosen conversation's: nothing at all.
        var elsewhere = new FakeComposer("messenger:other") { Shown = false };
        Check(await ShareHandOff.StageAsync(elsewhere, Chat, () => { staged++; return Task.FromResult(true); }, "words", new SteppingClock()) == ShareOutcome.NotReady);
        Check(staged == 0 && elsewhere.Appended.Count == 0);
        Console.WriteLine("PASS Forward: photos are staged with their words in the chosen composer only, refused there as a share is, and never sent");
    }

    private static void TypingPingsMeasured()
    {
        var clock = new SteppingClock();
        var pings = new TypingPings(clock);
        Check(pings.SinceMilliseconds(Chat) is null && pings.Field(Chat) == "since_typing_ms=none");
        pings.Sent(Chat);
        clock.Advance(TimeSpan.FromMilliseconds(1234.6));
        Check(pings.SinceMilliseconds(Chat) == 1234 && pings.Field(Chat) == "since_typing_ms=1234");
        // Each conversation by its own last ping; a newer one restarts the count.
        Check(pings.Field("messenger:other") == "since_typing_ms=none");
        pings.Sent(Chat);
        clock.Advance(TimeSpan.FromMilliseconds(40));
        Check(pings.Field(Chat) == "since_typing_ms=40");
        Console.WriteLine("PASS Typing: the send line's since_typing_ms counts from the conversation's last typing ping, or says none");
    }

    private static MessageAttachment Photo(string id) => new("Photo", "img", "image/jpeg", 100, false, false, false, id, "synthetic:" + id, 400, 300);
    private static ChatMessage Message(string id, string? text, IReadOnlyList<MessageAttachment> attachments) =>
        new(id, Chat, "someone", "Someone", DateTimeOffset.UtcNow, id, text, "media", false, false, false, null, null, attachments, [],
            new(null, null, null, null, new Dictionary<string, bool?>()));

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Composer sending assertion failed at ComposerSendingChecks.cs:{line}"); }

    // Records each submission in order; Fail refuses a text before it goes, as the service would.
    private sealed class ScriptedSender : IMessageSender
    {
        public readonly List<string> Texts = [];
        public Func<string, SendException?>? Fail;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        {
            lock (Texts) Texts.Add(text);
            return Fail?.Invoke(text) is { } refusal ? Task.FromException<SendReceipt>(refusal) : Task.FromResult(new SendReceipt(chatId, "pending-" + text.Replace(' ', '-')));
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            throw new BackendException(BackendFailure.NotReady, $"Synthetic send is not known yet.");
    }

    private sealed class FakeComposer(string chatId) : IShareComposer
    {
        public int ReadyAfter;
        public bool Shown = true;
        public bool CanAttach { get; set; } = true;
        public bool HasReply { get; set; }
        public string? StatusText;
        public readonly List<string> Appended = [];
        private int polls;
        public bool IsReadyFor(string target) => target == chatId && ++polls > ReadyAfter;
        public bool IsShown(string target) => Shown && target == chatId;
        public string Status { set => StatusText = value; }
        public ComposerInsertion.Staged AppendText(string text) { Appended.Add(text); return ComposerInsertion.Staged.Inserted; }
        public Task<bool> StageFilesAsync(IReadOnlyList<string> paths) => throw new InvalidOperationException("Forward stages no files from disk.");
    }

    // Each wait moves time on by what it asked for and returns at once; Advance moves it by hand.
    private sealed class SteppingClock : TimeProvider
    {
        private long ticks;
        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 10, 4, 12, 0, 0, TimeSpan.Zero) + TimeSpan.FromTicks(Interlocked.Read(ref ticks));
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan) Interlocked.Add(ref ticks, dueTime.Ticks);
            return System.CreateTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }
}
