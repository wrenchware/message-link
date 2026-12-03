using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Composer conveniences that never send by themselves: which message Up in an empty composer would edit (only the
// newest outgoing one on the send route, only on Messenger and Instagram, never one known only from a send receipt),
// quick replies kept in the protected store, and forwarded text landing in a composer without anything reaching the
// sender.
internal static class ComposerExtrasChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        EditTargets();
        MergedEditTarget();
        await ProviderPageAsync();
        await StoppedPagingNotSavedAsync();
        await EditCancelAsync();
        await ComposerEditAsync();
        await ComposerEditOutcomesAsync();
        await QuickReplyBookAsync();
        await QuickReplyLimitsAsync();
        await ForwardAsync();
        await DisposedSwitchAsync();
        await RenewingPermissionAsync();
        await SendLengthInBytesAsync();
        await UnloadedReleaseAsync();
        await RestoredReplyStandInAsync();
        await UndoWaitLeavesADraftAsync();
    }

    // A restored reply whose words weren't kept shows a stand-in after the strip's "Reply": "Earlier message", never
    // "Reply · Reply to an earlier message", including for a draft saved with that earlier wording (the Android client
    // still writes it). A preview that was kept stays as it is.
    private static async Task RestoredReplyStandInAsync()
    {
        var store = new Store();
        var state = new PrivateState(store, new ProfileTokens());
        var profile = (await state.ProfileAsync())!;
        await state.WriteAsync(profile, "draft", "messenger:none", new { Text = "", ReplyId = "m1", ReplyPreview = (string?)null });
        await state.WriteAsync(profile, "draft", "messenger:old", new { Text = "", ReplyId = "m2", ReplyPreview = "Reply to an earlier message" });
        await state.WriteAsync(profile, "draft", "messenger:kept", new { Text = "", ReplyId = "m3", ReplyPreview = "What was said" });
        var sender = new CountingSender();
        using var outbox = new Outbox(sender, []);
        using var composer = new ComposerViewModel(sender, outbox, null, state) { IsLive = true };
        await composer.SelectAsync("messenger:none");
        Check(composer.HasReply && composer.ReplyPreview == "Earlier message");
        await composer.SelectAsync("messenger:old");
        Check(composer.HasReply && composer.ReplyPreview == "Earlier message");
        await composer.SelectAsync("messenger:kept");
        Check(composer.HasReply && composer.ReplyPreview == "What was said");
        Console.WriteLine("PASS A restored reply with no kept words says Earlier message, the earlier stand-in included, and kept words stay");
        // Shown only: a draft another device wrote keeps its own words after the composer has opened and left it.
        composer.Text = "Words";
        await composer.SelectAsync("messenger:none");
        composer.Text = "Words";
        await composer.SelectAsync("messenger:old");
        composer.Text = "Words";
        await composer.SelectAsync("messenger:kept");
        Check(await state.ReadAsync<SavedWords>(profile, "draft", "messenger:none") is { Text: "Words", ReplyId: "m1", ReplyPreview: null });
        Check(await state.ReadAsync<SavedWords>(profile, "draft", "messenger:old") is { Text: "Words", ReplyId: "m2", ReplyPreview: "Reply to an earlier message" });
        Console.WriteLine("PASS The stand-in is never saved into a draft: one with no kept words or another device's wording keeps it");
    }

    // Send with Undo send on, then a crash or a power cut in the wait: the words stay in the saved draft until the send
    // goes, rather than only in memory, so the crash leaves an ordinary draft. Each "next launch" below reads only what
    // the store holds, as a process that died runs nothing more.
    private static async Task UndoWaitLeavesADraftAsync()
    {
        const string Chat = "messenger:held", Other = "messenger:elsewhere";
        var store = new SlowStore();
        var state = new PrivateState(store, new ProfileTokens());
        var profile = (await state.ProfileAsync())!;
        async Task<string?> Saved() => (await state.ReadAsync<SavedWords>(profile, "draft", Chat))?.Text;
        async Task<string> NextLaunch()
        {
            var sender = new TakingSender();
            using var outbox = new Outbox(sender, []);
            using var next = new ComposerViewModel(sender, outbox, null, state);
            await next.SelectAsync(Chat);
            Check(sender.Sent == 0, "the next launch sent something");
            return next.Text;
        }

        {
            var sender = new TakingSender();
            var outbox = new Outbox(sender, []) { Hold = TimeSpan.FromHours(1) };
            var composer = new ComposerViewModel(sender, outbox, null, state) { IsLive = true };
            await composer.SelectAsync(Chat);
            composer.Text = "First words";
            _ = composer.SendCommand.ExecuteAsync(null);
            Check(composer.Text == "", "the box kept the words being sent");
            await Until(() => Saved().Result == "First words", "the words left the saved draft in the wait");
            // Past the pause that would have saved the empty box over them.
            await Task.Delay(500);
            Check(await Saved() == "First words", "the empty box's save took the words");
            Check(await NextLaunch() == "First words", "a crash in the wait lost the words");

            // What is typed in the wait is kept with them, and going elsewhere and back doesn't bring them into the
            // box.
            composer.Text = "Typed meanwhile";
            await Until(() => Saved().Result == "First words" + Environment.NewLine + "Typed meanwhile", "what was typed in the wait wasn't kept beside them");
            await composer.SelectAsync(Other);
            await composer.SelectAsync(Chat);
            Check(composer.Text == "Typed meanwhile", "the waiting words came into the box");
            Check(sender.Sent == 0, "a held send reached the provider");

            // Undo: the words are safe at every moment, and back in the box.
            var local = outbox.ForChat(Chat).Single().LocalId;
            Check(outbox.TryUndo(local));
            Check(await Saved() is { } right && right.Contains("First words", StringComparison.Ordinal), "Undo left the words nowhere until the box was next saved");
            Check(composer.Text == "Typed meanwhile" + Environment.NewLine + "First words", "Undo did not put the words back");
            await Until(() => Saved().Result == composer.Text, "the box was not saved after Undo");
            composer.Text = "";
            await Until(() => Saved().Result is null, "the emptied box left a draft");
        }

        Console.WriteLine("PASS Words in Undo send's wait stay in the saved draft, so a crash leaves a draft and what is typed in the wait is kept beside them, and Undo keeps them");

        // A send that goes: out of the draft before the provider is asked, and what was typed stays.
        {
            string? atSend = "unread";
            var sender = new TakingSender { OnSend = () => atSend = Saved().Result };
            using var outbox = new Outbox(sender, []) { Hold = TimeSpan.FromMilliseconds(100) };
            using var composer = new ComposerViewModel(sender, outbox, null, state) { IsLive = true };
            await composer.SelectAsync(Chat);
            composer.Text = "Going";
            _ = composer.SendCommand.ExecuteAsync(null);
            await Until(() => sender.Sent == 1, "the send never went");
            Check(atSend is null, "a sent message could have come back as a draft after a crash");
            Check(await NextLaunch() == "", "a sent message came back as a draft");
        }

        // A draft that can't be cleared as the wait ends: refused as any send is, with its banner wherever the person
        // has gone, and Restore. Sent, it would come back as a draft to send again.
        {
            var sender = new TakingSender();
            using var outbox = new Outbox(sender, []) { Hold = TimeSpan.FromMilliseconds(300) };
            using var composer = new ComposerViewModel(sender, outbox, null, state) { IsLive = true };
            await composer.SelectAsync(Chat);
            composer.Text = "Stuck";
            _ = composer.SendCommand.ExecuteAsync(null);
            await Until(() => Saved().Result == "Stuck", "the words weren't kept");
            await composer.SelectAsync(Other);
            store.Failing = true;
            await Until(() => outbox.ForChat(Chat).Single().State == OutgoingState.Rejected, "the send was not refused");
            store.Failing = false;
            Check(sender.Sent == 0 && outbox.ForChat(Chat).Single().Explanation is { Length: > 0 }, $"sent {sender.Sent}");
            Check(await Saved() == "Stuck", "words of a send that didn't go left the draft");
            await composer.SelectAsync(Chat);
            composer.RestoreRejectedCommand.Execute(null);
            Check(composer.Text == "Stuck" && outbox.ForChat(Chat).Count == 0, "Restore did not bring the words back");
            composer.Text = "";
            await Until(() => Saved().Result is null, "the emptied box left a draft");
        }

        Console.WriteLine("PASS A send leaves the draft before the provider is asked; one whose draft can't be cleared is refused, not sent, with its banner and Restore wherever the person has gone");

        // Two sends of the same words, and the same words typed again: each is its own, Undo takes back the one asked
        // for. Clearing saved drafts leaves the words that are waiting.
        {
            var sender = new TakingSender();
            using var outbox = new Outbox(sender, []) { Hold = TimeSpan.FromHours(1) };
            using var composer = new ComposerViewModel(sender, outbox, null, state) { IsLive = true };
            await composer.SelectAsync(Chat);
            composer.Text = "Same";
            _ = composer.SendCommand.ExecuteAsync(null);
            await Until(() => Saved().Result == "Same", "the words weren't kept");
            composer.Text = "Same";
            var twice = "Same" + Environment.NewLine + "Same";
            await Until(() => Saved().Result == twice, "words typed the same as those waiting were dropped");
            Check(await composer.ClearSavedDraftsAsync());
            await Until(() => Saved().Result == twice, "clearing saved drafts took the only copy of a send still waiting");
            composer.Text = "";
            Check(await composer.FlushDraftAsync(Chat));
            var send = outbox.ForChat(Chat).Single();
            Check(outbox.TryUndo(send.LocalId));
            await Until(() => composer.Text == "Same" && Saved().Result == "Same", "Undo did not leave the words once");
            composer.Text = "";
            await Until(() => Saved().Result is null, "the emptied box left a draft");
        }

        // A reply: still a reply after a crash when its words are all there is. With other words beside it, plain
        // words: a draft has one reply, and they don't answer it.
        {
            var sender = new ActionBackend();
            using var outbox = new Outbox(sender, []) { Hold = TimeSpan.FromHours(1) };
            using var composer = new ComposerViewModel(sender, outbox, sender, state) { IsLive = true };
            await composer.SelectAsync(Chat);
            Check(await composer.SelectReplyAsync(Chat, "quoted", "What was said"));
            composer.Text = "Answer";
            _ = composer.SendCommand.ExecuteAsync(null);
            await Until(() => state.ReadAsync<SavedWords>(profile, "draft", Chat).Result is { Text: "Answer", ReplyId: "quoted", ReplyPreview: "What was said" }, "the reply wasn't kept with the words");
            composer.Text = "Something else";
            await Until(() => state.ReadAsync<SavedWords>(profile, "draft", Chat).Result is { ReplyId: null } words && words.Text.Contains("Answer", StringComparison.Ordinal) && words.Text.Contains("Something else", StringComparison.Ordinal),
                "other words took the waiting reply's target");
            Check(outbox.TryUndo(outbox.ForChat(Chat).Single().LocalId));
            composer.CancelReplyCommand.Execute(null);
            composer.Text = "";
            await Until(() => Saved().Result is null, "the emptied box left a draft");
        }

        Console.WriteLine("PASS Sends and typed words alike in the wait are each their own, clearing saved drafts leaves those waiting, and a reply stays one only where its words are all there is");

        // Quitting in the wait, from the composer that sent it and from one that has closed: once in the draft, not
        // twice, and nothing sent.
        {
            var sender = new TakingSender();
            using var outbox = new Outbox(sender, []) { Hold = TimeSpan.FromHours(1) };
            using var composer = new ComposerViewModel(sender, outbox, null, state) { IsLive = true };
            await composer.SelectAsync(Chat);
            composer.Text = "At quit";
            _ = composer.SendCommand.ExecuteAsync(null);
            await Until(() => Saved().Result == "At quit", "the words weren't kept");
            Check(await HeldSends.ReturnToDraftsAsync(outbox, [composer]) == new HeldSends.Outcome(1, 1));
            Check(composer.Text == "At quit" && await Saved() == "At quit" && await NextLaunch() == "At quit", "quitting in the wait lost the words or doubled them");
            composer.Text = "";
            await Until(() => Saved().Result is null, "the emptied box left a draft");

            await composer.SelectAsync(Chat);
            composer.Text = "From a closed window";
            _ = composer.SendCommand.ExecuteAsync(null);
            await Until(() => Saved().Result == "From a closed window", "the words weren't kept");
            composer.Dispose();
            using var main = new ComposerViewModel(sender, outbox, null, state) { IsLive = true };
            await main.SelectAsync(Other);
            Check(await HeldSends.ReturnToDraftsAsync(outbox, [main]) == new HeldSends.Outcome(1, 1));
            Check(await Saved() == "From a closed window" && await NextLaunch() == "From a closed window" && sender.Sent == 0, "a closed window's words were lost or doubled");
        }
        Console.WriteLine("PASS Quitting in Undo send's wait leaves the words in their draft once, from the composer that sent them and from one that has closed, and sends nothing");
    }

    private sealed record SavedWords(string Text, string? ReplyId = null, string? ReplyPreview = null);

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 300; i++)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        throw new Exception("Timed out: " + what);
    }

    private static void Check(bool value, string what, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ComposerExtrasChecks.cs:{line} {what}");
    }

    private sealed class SlowStore : IPrivateStateStore
    {
        private readonly Store inner = new();
        public bool Failing;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => inner.ReadAsync(key, cancellationToken);
        public async Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            await Task.Delay(20, cancellationToken);
            if (Failing) throw new IOException("Synthetic store unavailable.");
            await inner.WriteAsync(key, value, cancellationToken);
        }
        public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            await Task.Delay(20, cancellationToken);
            if (Failing) throw new IOException("Synthetic store unavailable.");
            await inner.DeleteAsync(key, cancellationToken);
        }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) => inner.KeysAsync(prefix, cancellationToken);
    }

    private sealed class TakingSender : IMessageSender
    {
        public int Sent;
        public Action? OnSend;
        public SendPermission Permission = new(true, "");
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Permission);
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) { OnSend?.Invoke(); Sent++; return Task.FromResult(new SendReceipt(chatId, "pending:" + Sent)); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    // Popping a conversation out from the list menu releases it from the main composer, which may never have loaded it.
    // The release leaves alone a draft it never held, rather than writing the composer's empty copy over the draft
    // saved on disk.
    private static async Task UnloadedReleaseAsync()
    {
        var store = new Store();
        var state = new PrivateState(store, new ProfileTokens());
        var profile = (await state.ProfileAsync())!;
        await state.WriteAsync(profile, "draft", "messenger:elsewhere", new { Text = "Saved words", ReplyId = (string?)null, ReplyPreview = (string?)null });
        var sender = new CountingSender();
        using var outbox = new Outbox(sender, []);
        using var composer = new ComposerViewModel(sender, outbox, null, state) { IsLive = true };
        await composer.SelectAsync("messenger:open");
        Check(await composer.ReleaseAsync("messenger:elsewhere"));
        Check(await state.ReadAsync<object>(profile, "draft", "messenger:elsewhere") is not null);
        // One it did load and the user emptied is still cleared.
        await composer.SelectAsync("messenger:elsewhere");
        Check(composer.Text == "Saved words");
        composer.Text = "";
        await composer.SelectAsync("messenger:open");
        Check(await state.ReadAsync<object>(profile, "draft", "messenger:elsewhere") is null);
        Console.WriteLine("PASS Releasing a conversation the composer never loaded keeps its saved draft; an emptied one it loaded is cleared");
    }

    // A send check that fails because the provider is renewing its sign-in is not a refusal: it is said quietly, as a
    // pending answer is, rather than as a notice that goes again seconds later when the provider connects.
    private static async Task RenewingPermissionAsync()
    {
        var renewing = new ThrowingSender(new BackendException(BackendFailure.AuthenticationRequired, "Renewing its sign-in.") { Transient = true });
        using var quietOutbox = new Outbox(renewing, []);
        using var quiet = new ComposerViewModel(renewing, quietOutbox);
        await quiet.SelectAsync("google-direct:renewing");
        Check(quiet.StatusIsAdvisory && quiet.Status == "Renewing its sign-in." && !quiet.IsChecking);
        var connecting = new ThrowingSender(new BackendException(BackendFailure.NotReady, "Still connecting."));
        using var connectingOutbox = new Outbox(connecting, []);
        using var waiting = new ComposerViewModel(connecting, connectingOutbox);
        await waiting.SelectAsync("messenger:connecting");
        Check(waiting.StatusIsAdvisory);
        // A refused sign-in with nothing renewing it is still shown.
        var refused = new ThrowingSender(new BackendException(BackendFailure.AuthenticationRequired, "Renew sign-in."));
        using var refusedOutbox = new Outbox(refused, []);
        using var shown = new ComposerViewModel(refused, refusedOutbox);
        await shown.SelectAsync("google-direct:refused");
        Check(!shown.StatusIsAdvisory && shown.Status == "Renew sign-in.");
        Console.WriteLine("PASS A send check that fails while the provider renews its sign-in or connects stays quiet; a refusal is still shown");
    }

    // A send is held to the offer in UTF-8 bytes, as the helpers count: three emoji are 6 UTF-16 units and 12 bytes.
    private static async Task SendLengthInBytesAsync()
    {
        var sender = new TakingSender { Permission = new(true, "", MaxTextLength: 11) };
        using var outbox = new Outbox(sender, []);
        using var composer = new ComposerViewModel(sender, outbox) { IsLive = true };
        await composer.SelectAsync("instagram:bytes");
        composer.Text = "😀😀😀";
        Check(!composer.CanSendOrQueue && !composer.SendCommand.CanExecute(null), "a send over the offer's bytes could be sent");
        Check(composer.LengthHint == "This message is longer than Instagram allows.", "the length notice is not the service's");
        sender.Permission = new(true, "", MaxTextLength: 12);
        await composer.SelectAsync("instagram:other");
        await composer.SelectAsync("instagram:bytes");
        composer.Text = "😀😀😀";
        Check(composer.CanSendOrQueue && composer.SendCommand.CanExecute(null) && composer.LengthHint == "");
        Check(sender.Sent == 0);
        Console.WriteLine("PASS Composer send length: held to the offer in UTF-8 bytes, and too long says which service");
    }

    private sealed class ThrowingSender(Exception failure) : IMessageSender
    {
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromException<SendPermission>(failure);
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    // Session end disposes a composer while a conversation switch can still arrive. The switch writes the draft it is
    // leaving and asks no provider, rather than cancelling the disposed permission check and throwing before the write.
    private static async Task DisposedSwitchAsync()
    {
        var store = new Store();
        var state = new PrivateState(store, new ProfileTokens());
        var sender = new CountingSender();
        using var outbox = new Outbox(sender, []);
        var composer = new ComposerViewModel(sender, outbox, null, state) { IsLive = true };
        await composer.SelectAsync("messenger:left");
        composer.Text = "Unsaved words";
        var writes = store.Writes;
        composer.Dispose();
        Check(await Record(() => composer.SelectAsync(null)) is null);
        Check(store.Writes > writes && !composer.IsChecking);
        Console.WriteLine("PASS A composer disposed at session end still writes the draft it is leaving when a switch arrives, and does not throw");
    }

    private static async Task<Exception?> Record(Func<Task> action)
    {
        try { await action(); return null; }
        catch (Exception ex) { return ex; }
    }

    private static void EditTargets()
    {
        var messenger = Chat("messenger:1", "Messenger");
        var rows = Rows(messenger, Message("a", messenger.Id, 0, "Older", true), Message("b", messenger.Id, 1, "Incoming", false),
            Message("c", messenger.Id, 2, "Newest of mine", true), Message("d", messenger.Id, 3, "Their reply", false));
        Check(EditTarget.Newest(rows, messenger.Id, _ => true)?.Id == "c");
        // A system line after it is not a message of yours, and does not hide it.
        rows = Rows(messenger, Message("c", messenger.Id, 2, "Newest of mine", true), Message("s", messenger.Id, 3, "Joined", true) with { Type = "system" });
        Check(EditTarget.Newest(rows, messenger.Id, _ => true)?.Id == "c");
        Console.WriteLine("PASS Up-to-edit: the newest outgoing Messenger text is the target, past incoming and system lines");

        // The newest of yours decides. A photo, a deleted message or an empty one means nothing, never the text above
        // it.
        foreach (var newest in new[]
        {
            Message("p", messenger.Id, 5, null, true) with { Attachments = [new("Photo", "img", "image/png", 10, false, false, false, "m1", "synthetic:1")] },
            Message("x", messenger.Id, 5, "Gone", true) with { IsDeleted = true },
            Message("e", messenger.Id, 5, "   ", true),
        })
        {
            var older = Rows(messenger, Message("t", messenger.Id, 4, "Older text", true), newest);
            Check(EditTarget.Newest(older, messenger.Id, _ => true) is null);
        }
        Check(EditTarget.Choose(Rows(messenger, Message("t", messenger.Id, 4, "Older text", true),
            Message("p", messenger.Id, 5, null, true) with { Attachments = [new("Photo", "img", "image/png", 10, false, false, false, "m1", "synthetic:1")] }),
            messenger.Id, _ => true).Reason == EditTarget.NotEditable);
        Console.WriteLine("PASS Up-to-edit: a photo, deleted or empty newest message gives nothing rather than the older text above it");

        foreach (var network in new[] { "Google Messages", "Google Voice" })
        {
            var chat = Chat("other:" + network, network);
            Check(EditTarget.Newest(Rows(chat, Message("g", chat.Id, 1, "Text", true)), chat.Id, _ => true) is null);
        }
        Console.WriteLine("PASS Up-to-edit: Google Messages and Google Voice messages are never targets");

        var instagram = Chat("instagram:2", "Instagram");
        Check(EditTarget.Newest(Rows(instagram, Message("i", instagram.Id, 1, "Hi", true)), instagram.Id, _ => true)?.Id == "i");
        // Known only from its send confirmation: Instagram would read the thread to answer its options, so it is not a
        // target.
        var choice = EditTarget.Choose(Rows(instagram, Message("i", instagram.Id, 1, "Hi", true)), instagram.Id, _ => false);
        Check(choice.Message is null && choice.Reason == EditTarget.NotConfirmed);
        Check(EditTarget.Newest(Rows(instagram, Message("local:9", instagram.Id, 1, "Sending", true)), instagram.Id, _ => true) is null);
        var sending = Message("q", instagram.Id, 1, "Queued", true) with { Delivery = new("LOCAL_SENDING", null, null, null, new Dictionary<string, bool?>()) };
        Check(EditTarget.Newest(Rows(instagram, Message("i", instagram.Id, 0, "Hi", true), sending), instagram.Id, _ => true) is null);
        Check(EditTarget.Newest(Rows(instagram, Message("i", instagram.Id, 0, "Hi", true) with { Delivery = new("SUCCESS", null, null, null, new Dictionary<string, bool?>()) }),
            instagram.Id, _ => true)?.Id == "i");
        Check(EditTarget.Newest(Rows(instagram, Message("i", instagram.Id, 0, "Hi", true)), null, _ => true) is null);
        Console.WriteLine("PASS Up-to-edit: local, still-sending and confirmation-only Instagram messages are never targets");
    }

    private static void MergedEditTarget()
    {
        var messenger = Chat("messenger:5", "Messenger");
        var instagram = Chat("instagram:6", "Instagram");
        var loaded = new Dictionary<string, ChatMessage>();
        var rows = new List<MessageItemViewModel>
        {
            new(Message("m", messenger.Id, 1, "On Messenger", true), null, messenger, loaded),
            new(Message("i", instagram.Id, 2, "On Instagram", true), null, instagram, loaded),
            new(Message("g", "google:7", 3, "On Google", true), null, Chat("google:7", "Google Messages"), loaded),
        };
        Check(EditTarget.Newest(rows, messenger.Id, _ => true)?.Id == "m");
        Check(EditTarget.Newest(rows, instagram.Id, _ => true)?.Id == "i");
        Check(EditTarget.Newest(rows, "google:7", _ => true) is null);
        Console.WriteLine("PASS Up-to-edit: a combined conversation targets only the chosen route's own newest message");
    }

    private static async Task ProviderPageAsync()
    {
        var chat = Chat("instagram:page", "Instagram");
        var page = new[] { Message("seen", chat.Id, 1, "Shown on a page", true) };
        var reader = new PageReader(chat, page);
        using var history = new ConversationViewModel(reader, new());
        Check(!history.IsFromProviderPage(page[0]));
        await history.OpenAsync(chat);
        Check(history.IsFromProviderPage(page[0]));
        Check(!history.IsFromProviderPage(Message("receipt-only", chat.Id, 2, "Known from its receipt", true)));
        Check(!history.IsFromProviderPage(page[0] with { ChatId = "instagram:other" }));
        Console.WriteLine("PASS Up-to-edit: only a message the service showed on a history page counts as from the provider");

        // A message sent here through the real outbox is drawn from its send confirmation, before any page has shown
        // it: Instagram would read the thread to answer its options, so it is not a target.
        var sending = new RecordingBackend(chat, [Message("theirs", chat.Id, 1, "Hello", false)], hasMore: false)
        { Sent = Message("sent1", chat.Id, 2, "Mine, just sent", true) with { Delivery = new("SUCCESS", null, null, null, new Dictionary<string, bool?>()) } };
        using var sendOutbox = new Outbox(sending, []);
        using var sent = new ConversationViewModel(sending, new());
        sent.AttachOutbox(sendOutbox);
        await sent.OpenAsync(chat);
        await sendOutbox.SendAsync(chat.Id, "Mine, just sent");
        await Task.Delay(50);
        Check(sending.Submits == 1 && sent.Messages.Any(row => row.Message.Id == "sent1"));
        var onSent = EditTarget.ProviderHolds(sent.IsFromProviderPage, sending.Holds);
        Check(!sent.IsFromProviderPage(sending.Sent) && !onSent(sending.Sent));
        var sentChoice = EditTarget.Choose(sent.Messages, sent.SendChatId, onSent);
        Check(sentChoice.Message is null && sentChoice.Reason == EditTarget.NotConfirmed);
        Console.WriteLine("PASS Up-to-edit: a message known only from its send confirmation through the outbox is not a target");

        // A cold open keeps rows the previous run saved that are older than the fresh page. They are on the snapshot,
        // but Instagram has not read them this session, so its options lookup would read the thread: not a target. The
        // fake's memory is what the backend's is — the messages its pages returned.
        var store = new Store();
        var cache = new ConversationCache(new PrivateState(store, new ProfileTokens()));
        var mineOld = Message("mine-old", chat.Id, 1, "Mine, saved yesterday", true);
        await cache.SaveAsync(new(chat, [mineOld, Message("t1", chat.Id, 2, "Theirs", false)], "older", true, new HashSet<string>()));
        var cold = new RecordingBackend(chat, [Message("t1", chat.Id, 2, "Theirs", false), Message("t2", chat.Id, 3, "Theirs again", false)], hasMore: true);
        using (var reopened = new ConversationViewModel(cold, cache))
        {
            await reopened.OpenAsync(chat);
            Check(!reopened.IsShowingSavedHistory && reopened.Messages.Any(row => row.Message.Id == "mine-old"));
            // The snapshot rule alone would take it; the service's own memory does not hold it.
            Check(reopened.IsFromProviderPage(mineOld) && !cold.Holds(mineOld));
            var coldChoice = EditTarget.Choose(reopened.Messages, reopened.SendChatId, EditTarget.ProviderHolds(reopened.IsFromProviderPage, cold.Holds));
            Check(coldChoice.Message is null && coldChoice.Reason == EditTarget.NotConfirmed);
        }
        // Once a page has shown it, it is.
        var shown = new RecordingBackend(chat, [mineOld, Message("t1", chat.Id, 2, "Theirs", false)], hasMore: true);
        using (var paged = new ConversationViewModel(shown, new ConversationCache(new PrivateState(new Store(), new ProfileTokens()))))
        {
            await paged.OpenAsync(chat);
            Check(EditTarget.Choose(paged.Messages, paged.SendChatId, EditTarget.ProviderHolds(paged.IsFromProviderPage, shown.Holds)).Message?.Id == "mine-old");
        }
        // Messenger answers options from its own store, so a saved row there stays a target.
        var messengerChat = Chat("messenger:cold", "Messenger");
        var messengerCache = new ConversationCache(new PrivateState(new Store(), new ProfileTokens()));
        var messengerOld = Message("m-old", messengerChat.Id, 1, "Mine on Messenger", true);
        await messengerCache.SaveAsync(new(messengerChat, [messengerOld, Message("mt1", messengerChat.Id, 2, "Theirs", false)], "older", true, new HashSet<string>()));
        var messengerCold = new RecordingBackend(messengerChat,
            [Message("mt1", messengerChat.Id, 2, "Theirs", false), Message("mt2", messengerChat.Id, 3, "Theirs again", false)], hasMore: true);
        using (var messengerReopened = new ConversationViewModel(messengerCold, messengerCache))
        {
            await messengerReopened.OpenAsync(messengerChat);
            Check(EditTarget.Choose(messengerReopened.Messages, messengerReopened.SendChatId,
                EditTarget.ProviderHolds(messengerReopened.IsFromProviderPage, _ => false)).Message?.Id == "m-old");
        }
        Console.WriteLine("PASS Up-to-edit: an Instagram row kept from the previous run's saved copy is not a target until a page shows it; Messenger's is");
    }

    // A conversation saved with its paging stopped opens afresh (otherwise every open of it says earlier messages could
    // not load, with nothing tried).
    private static async Task StoppedPagingNotSavedAsync()
    {
        var chat = Chat("messenger:stopped", "Messenger");
        var state = new PrivateState(new Store(), new ProfileTokens());
        var profile = (await state.ProfileAsync())!;
        var cache = new ConversationCache(state);
        var rows = new[] { Message("t1", chat.Id, 1, "Theirs", false) };
        object Written(bool stalled) => new { Chat = chat, Messages = rows, Cursor = (string?)null, HasMore = false, Seen = Array.Empty<string>(), AtLimit = false, Stalled = stalled };
        await state.WriteAsync(profile, "cache", "history:" + chat.Id, Written(false));
        Check(await cache.ReadSavedAsync(chat.Id) is not null);
        await state.WriteAsync(profile, "cache", "history:" + chat.Id, Written(true));
        Check(await cache.ReadSavedAsync(chat.Id) is null);
        await cache.SaveAsync(new(chat, rows, "older", true, new HashSet<string>()));
        await cache.SaveAsync(new(chat, rows, null, false, new HashSet<string>(), false, true));
        Check(await cache.ReadSavedAsync(chat.Id) is { HasMore: true, Cursor: "older", PaginationStalled: false });
        Console.WriteLine("PASS A conversation saved with its paging stopped opens afresh, and stopping does not replace what was saved");
    }

    private static async Task EditCancelAsync()
    {
        var chat = Chat("messenger:edit", "Messenger");
        var message = Message("mine", chat.Id, 1, "Editable", true);
        var backend = new ActionBackend();
        var mutations = new CountingMutations();
        using var outbox = new Outbox(backend, []);
        using var composer = new ComposerViewModel(backend, outbox, backend);
        var actions = new MessageActionsViewModel(backend, new ProfileTokens(), composer, mutations);
        actions.SetLive(true);
        // The existing message-actions behaviour the Up path is built on, not Up itself (UpToEditChecks, and the native
        // probe's --history-layout-probe case ExtraCaseUpEditAsync): the lookup Up makes, the dialog flag that keeps Up
        // from starting an edit under another dialog, and releasing it making no change.
        var (options, profile) = await actions.GetMenuAsync(message, reuseRecent: true);
        Check(options.CanEdit && backend.MenuReads == 1);
        var dialog = actions.BeginDialog();
        Check(dialog is not null && actions.IsDialogOpen && actions.BeginDialog() is null);
        Check(actions.SavedEdit(message, profile) is null);
        dialog!.Dispose();
        await Task.Delay(50);
        Check(!actions.IsDialogOpen && mutations.Edits == 0 && mutations.Deletes == 0 && backend.Sends == 0);
        // Asking again at once reuses the answer rather than asking the service twice for one key press.
        await actions.GetMenuAsync(message, reuseRecent: true);
        Check(backend.MenuReads == 1);
        Console.WriteLine("PASS Up-to-edit (existing message actions it uses): one options lookup per press, and holding then releasing the dialog flag makes no edit, delete or send call");
    }

    // Editing in the composer (ComposerViewModel.Editing), the state machine the view's Up, Edit message, Enter, Esc
    // and the bar's X drive: the draft and reply set aside and given back, the box's edit never saved as the draft or
    // sent.
    private static async Task ComposerEditAsync()
    {
        var store = new Store();
        var state = new PrivateState(store, new ProfileTokens());
        var draftProfile = (await state.ProfileAsync())!;
        var chat = Chat("messenger:edit", "Messenger");
        var message = Message("mine", chat.Id, 1, "Editable", true);
        var backend = new ActionBackend();
        var mutations = new ScriptedMutations();
        using var outbox = new Outbox(backend, []);
        using var composer = new ComposerViewModel(backend, outbox, backend, state) { IsLive = true };
        var actions = new MessageActionsViewModel(backend, new ProfileTokens(), composer, mutations);
        actions.SetLive(true);
        await composer.SelectAsync(chat.Id);
        Check(composer.IsReady && !composer.IsEditing);
        composer.Text = "My draft";
        Check(composer.SelectReply(chat.Id, "earlier", "Earlier words") && composer.HasReply);
        await composer.FlushDraftAsync(chat.Id);
        var (_, profile) = await actions.GetMenuAsync(message, reuseRecent: true);

        // Beginning: the message's words in the box, the draft and reply set aside, nothing but the edit offered.
        Check(composer.BeginEdit(message, profile, 2000) && composer.IsEditing && composer.EditingMessage == message);
        Check(composer.Text == "Editable" && !composer.HasReply && !composer.CanChooseRoute && composer.CanSaveEdit);
        Check(!composer.SendCommand.CanExecute(null) && !composer.CanSendOrQueue && !composer.CanSchedule && !composer.HasRejectedMessage);
        // Typing the edit never becomes the saved draft, after the save delay or a flush of every draft.
        composer.Text = "Editable, changed";
        await Task.Delay(600);
        await composer.FlushDraftsAsync();
        Check((await state.ReadAsync<DraftRow>(draftProfile, "draft", chat.Id))?.Text == "My draft");
        // Nothing reaches the sender while editing, even through the queued-send path.
        await composer.SendOrQueueAsync();
        Check(backend.Sends == 0 && outbox.ForChat(chat.Id).Count == 0 && mutations.Calls.Count == 0);
        // Cancelling gives back the draft and the reply and calls nothing.
        composer.CancelEdit();
        Check(!composer.IsEditing && composer.Text == "My draft" && composer.HasReply && composer.ReplyPreview == "Earlier words" && mutations.Calls.Count == 0);
        Console.WriteLine("PASS Composer edit: beginning sets the draft and reply aside, offers only the edit, never saves or sends the edit text; cancelling gives both back and calls nothing");

        // Switching conversation ends the edit; the conversation left keeps its draft, not the edit.
        Check(composer.BeginEdit(message, profile, 2000));
        composer.Text = "Half an edit";
        await composer.SelectAsync("messenger:elsewhere");
        Check(!composer.IsEditing && composer.Text == "");
        Check((await state.ReadAsync<DraftRow>(draftProfile, "draft", chat.Id))?.Text == "My draft");
        await composer.SelectAsync(chat.Id);
        Check(!composer.IsEditing && composer.Text == "My draft" && composer.HasReply && mutations.Calls.Count == 0);
        Console.WriteLine("PASS Composer edit: switching conversation cancels the edit and keeps that conversation's draft, with no edit call");

        // Forwarded words and choosing Reply are for a new message: either ends the edit first.
        Check(composer.BeginEdit(message, profile, 2000));
        Check(ComposerInsertion.Stage(composer, "Forwarded", 65536) == ComposerInsertion.Staged.Inserted);
        Check(!composer.IsEditing && composer.Text == "My draft\rForwarded");
        composer.Text = "My draft";
        Check(composer.BeginEdit(message, profile, 2000) && composer.SelectReply(chat.Id, "other", "Other words"));
        Check(!composer.IsEditing && composer.Text == "My draft" && composer.ReplyPreview == "Other words" && mutations.Calls.Count == 0);
        Console.WriteLine("PASS Composer edit: forwarding into the composer or choosing Reply ends the edit and keeps the draft");

        // Enter: one edit call, to the service that owns the message (a combined conversation's other member here,
        // while the composer sends through Messenger), however often it is pressed while the call runs; then the draft
        // is back.
        var owned = Message("theirs-route", "instagram:merged", 2, "Sent on Instagram", true);
        var (_, ownedProfile) = await actions.GetMenuAsync(owned, reuseRecent: true);
        Check(composer.BeginEdit(owned, ownedProfile, 2000) && composer.Text == "Sent on Instagram");
        composer.Text = "Sent on Instagram, fixed";
        var gate = mutations.Gate = new();
        var first = composer.SaveEditAsync(actions);
        Check(composer.IsSavingEdit && composer.IsReadOnly && !composer.CanSaveEdit);
        Check(await composer.SaveEditAsync(actions) is null);
        composer.CancelEdit();
        Check(composer.IsEditing);
        gate.SetResult();
        Check(await first == MessageMutationOutcome.Accepted);
        Check(mutations.Calls.Count == 1 && mutations.Calls[0] == ("instagram:merged", "theirs-route", "Sent on Instagram, fixed"));
        Check(!composer.IsEditing && !composer.IsSavingEdit && composer.Text == "My draft" && composer.HasReply && backend.Sends == 0);
        Console.WriteLine("PASS Composer edit: Enter makes exactly one edit call, to the service that owns the message, and gives the draft back");

        // Empty or whitespace never reaches the service and keeps the edit; unchanged text ends it with no call.
        Check(composer.BeginEdit(message, profile, 2000));
        composer.Text = "  \r ";
        Check(await composer.SaveEditAsync(actions) is null && composer.IsEditing && composer.Status == ComposerViewModel.EditEmpty);
        composer.Text = new string('x', 2001);
        Check(await composer.SaveEditAsync(actions) is null && composer.IsEditing && !composer.CanSaveEdit);
        Check(composer.Status == "This edit is longer than Messenger allows.");
        // Counted in UTF-8 bytes, as the Meta helpers count: 501 emoji are 2,004 bytes in 1,002 UTF-16 units.
        composer.Text = string.Concat(Enumerable.Repeat("😀", 501));
        Check(await composer.SaveEditAsync(actions) is null && composer.IsEditing && !composer.CanSaveEdit, "an edit over the offer's bytes was saved");
        composer.Text = string.Concat(Enumerable.Repeat("😀", 500));
        Check(composer.CanSaveEdit);
        composer.Text = "Editable";
        Check(await composer.SaveEditAsync(actions) is null && !composer.IsEditing && composer.Text == "My draft");
        Check(mutations.Calls.Count == 1 && mutations.Deletes == 0);
        Console.WriteLine("PASS Composer edit: an empty or too-long edit is not sent and stays open; an unchanged one ends with no call");
    }

    private static async Task ComposerEditOutcomesAsync()
    {
        var chat = Chat("messenger:outcomes", "Messenger");
        var message = Message("mine", chat.Id, 1, "Editable", true);
        var backend = new ActionBackend();
        var mutations = new ScriptedMutations();
        using var outbox = new Outbox(backend, []);
        using var composer = new ComposerViewModel(backend, outbox, backend) { IsLive = true };
        var actions = new MessageActionsViewModel(backend, new ProfileTokens(), composer, mutations);
        actions.SetLive(true);
        await composer.SelectAsync(chat.Id);
        composer.Text = "Draft";
        var (_, profile) = await actions.GetMenuAsync(message, reuseRecent: true);

        // A definite refusal keeps the edit and its words, to be fixed or cancelled; the actions say why.
        Check(composer.BeginEdit(message, profile, 2000));
        composer.Text = "Editable, take one";
        mutations.Next = new SendException(false, "Refused.");
        Check(await composer.SaveEditAsync(actions) == MessageMutationOutcome.Rejected);
        Check(composer.IsEditing && composer.Text == "Editable, take one" && actions.Status == "Refused." && mutations.Calls.Count == 1);
        // An unknown outcome ends the edit, and nothing is ever sent again for it: the next attempt is refused before
        // the service is asked, with the words kept for this session coming back into the box.
        mutations.Next = new SendException(true, "Unknown.");
        Check(await composer.SaveEditAsync(actions) == MessageMutationOutcome.Unknown);
        Check(!composer.IsEditing && composer.Text == "Draft" && mutations.Calls.Count == 2);
        Check(composer.BeginEdit(message, profile, 2000, actions.SavedEdit(message, profile)) && composer.Text == "Editable, take one");
        Check(await composer.SaveEditAsync(actions) == MessageMutationOutcome.Unknown && mutations.Calls.Count == 2 && !composer.IsEditing);
        Console.WriteLine("PASS Composer edit: a refused edit stays open with its words; an unknown outcome ends it and is never sent again");

        // A switch while the call runs gives the box to the other conversation at once; the call is not repeated.
        var other = Message("mine-2", chat.Id, 2, "Second", true);
        var (_, otherProfile) = await actions.GetMenuAsync(other, reuseRecent: true);
        Check(composer.BeginEdit(other, otherProfile, 2000));
        composer.Text = "Second, edited";
        var held = mutations.Gate = new();
        var saving = composer.SaveEditAsync(actions);
        await composer.SelectAsync("messenger:next");
        Check(!composer.IsEditing && composer.Text == "" && composer.ChatId == "messenger:next");
        held.SetResult();
        Check(await saving == MessageMutationOutcome.Accepted && mutations.Calls.Count == 3 && composer.Text == "");
        await composer.SelectAsync(chat.Id);
        Check(composer.Text == "Draft" && backend.Sends == 0);
        Console.WriteLine("PASS Composer edit: switching conversation while an edit is saving ends it there and repeats nothing");
    }

    private sealed record DraftRow(string Text, string? ReplyId, string? ReplyPreview);

    // Edit calls recorded and answered as scripted: the next exception once, or held at a gate until released.
    private sealed class ScriptedMutations : IMessageMutations
    {
        public readonly List<(string Chat, string Message, string Text)> Calls = [];
        public int Deletes;
        public Exception? Next;
        public TaskCompletionSource? Gate;
        public async Task EditAsync(string chatId, string messageId, string? originalText, string text, CancellationToken cancellationToken = default)
        {
            Calls.Add((chatId, messageId, text));
            if (Gate is { } gate) { Gate = null; await gate.Task; }
            if (Next is { } failure) { Next = null; throw failure; }
        }
        public Task DeleteAsync(string chatId, string messageId, bool forEveryone, CancellationToken cancellationToken = default) { Deletes++; return Task.CompletedTask; }
    }

    private static async Task QuickReplyBookAsync()
    {
        var store = new Store();
        var book = new QuickReplyBook(new PrivateState(store, new ProfileTokens()));
        var profile = await book.ProfileAsync();
        Check(profile is not null);
        Check((await book.LoadAsync(profile!)).Count == 0);
        var changed = 0;
        book.Changed += (_, _) => changed++;
        var saved = await book.SaveAsync(profile!,
        [
            new("one", "  Running late  ", "  On my way, ten minutes.  "),
            new("two", "Call\nlater", "Can I call you later?\rThanks"),
            new("three", "", "Named from its text\rsecond line"),
            new("four", "Empty", "   "),
            new("one", "Duplicate id", "Kept with a new id"),
        ]);
        Check(changed == 1 && store.Writes == 1);
        var loaded = await book.LoadAsync(profile!);
        Check(loaded.Count == 4 && loaded.Select(r => r.Text).SequenceEqual(saved.Select(r => r.Text)));
        Check(loaded[0] == new QuickReply("one", "Running late", "On my way, ten minutes."));
        Check(loaded[1].Name == "Call later" && loaded[1].Text == "Can I call you later?\rThanks" && loaded[1].Preview == "Can I call you later? Thanks");
        Check(loaded[2].Name == "Named from its text" && loaded[3].Name == "Duplicate id" && loaded[3].Id != "one" && loaded[3].Id.Length > 0);
        Console.WriteLine("PASS Quick replies: saved in order, trimmed, empty ones dropped, unnamed ones named from their first line");

        // Saved as one protected row in preferences, holding no preview.
        var key = PrivateState.KeyOf(profile!, QuickReplyBook.Category, QuickReplyBook.RowId);
        Check(store.Values.Keys.Single() == key && !System.Text.Encoding.UTF8.GetString(store.Values[key]).Contains("Preview", StringComparison.Ordinal));
        // An empty book leaves no row behind.
        await book.SaveAsync(profile!, []);
        Check(store.Values.Count == 0 && (await book.LoadAsync(profile!)).Count == 0 && changed == 2);
        Console.WriteLine("PASS Quick replies: one protected row in preferences, removed when the book is emptied");

        // A row that cannot be read is an empty book, not an error.
        store.Values[key] = [0x01, 0x02, 0x7B];
        Check((await book.LoadAsync(profile!)).Count == 0);
        store.Values[key] = System.Text.Encoding.UTF8.GetBytes("{\"not\":\"a list\"}");
        Check((await book.LoadAsync(profile!)).Count == 0);
        store.Failing = true;
        Check((await book.LoadAsync(profile!)).Count == 0);
        Console.WriteLine("PASS Quick replies: an unreadable or unavailable row gives an empty book without throwing");

        // The editor is told the difference, and never saves over what it could not read or what changed meanwhile.
        Check(!(await book.ReadAsync(profile!)).Readable);
        var writes = store.Writes;
        Check(await book.SaveOverAsync(profile!, [], [new("n", "New", "New text")]) is null && store.Writes == writes);
        store.Failing = false;
        store.Values[key] = [0x01, 0x02, 0x7B];
        Check(!(await book.ReadAsync(profile!)).Readable && await book.SaveOverAsync(profile!, [], [new("n", "New", "New text")]) is null);
        Check(store.Values[key].SequenceEqual(new byte[] { 0x01, 0x02, 0x7B }));
        store.Values.Clear();
        Check(await book.ReadAsync(profile!) is { Readable: true, Replies.Count: 0 });
        var opened = (await book.SaveAsync(profile!, [new("a", "First", "First text")])).ToArray();
        // Another window saves while this editor is open: this editor's Save is refused and the other's reply is kept.
        await book.SaveAsync(profile!, [.. opened, new("b", "Second", "From the other window")]);
        writes = store.Writes;
        Check(await book.SaveOverAsync(profile!, opened, [new("c", "Mine", "Would drop the other")]) is null && store.Writes == writes);
        Check((await book.LoadAsync(profile!)).Count == 2);
        var current = (await book.ReadAsync(profile!)).Replies;
        Check(await book.SaveOverAsync(profile!, current, [.. current, new("c", "Third", "Added")]) is { Count: 3 });
        Console.WriteLine("PASS Quick replies: the editor's Save refuses an unreadable book or one changed since it opened, and writes nothing");
    }

    private static async Task QuickReplyLimitsAsync()
    {
        var store = new Store();
        var book = new QuickReplyBook(new PrivateState(store, new ProfileTokens()));
        var profile = (await book.ProfileAsync())!;
        var many = Enumerable.Range(0, 60).Select(i => new QuickReply($"id{i}", $"Reply {i}", $"Text {i}")).ToArray();
        var saved = await book.SaveAsync(profile, many);
        Check(saved.Count == QuickReplyBook.MaxEntries && saved.Count == 50 && saved[^1].Name == "Reply 49");
        Check((await book.LoadAsync(profile)).Count == 50);
        var longName = new string('n', 60);
        var longText = new string('t', 2500);
        saved = await book.SaveAsync(profile, [new("a", longName, longText)]);
        Check(saved[0].Name.Length == 40 && saved[0].Text.Length == 2000);
        // A character made of two halves is never cut in two at either limit.
        var straddling = new string('x', 39) + "\U0001F600";
        saved = await book.SaveAsync(profile, [new("b", straddling, new string('y', 1999) + "\U0001F600")]);
        Check(saved[0].Name == new string('x', 39) && saved[0].Text == new string('y', 1999));
        Console.WriteLine("PASS Quick replies: at most 50, names cut to 40 characters and text to 2,000 without splitting a character");
    }

    private static async Task ForwardAsync()
    {
        Check(ComposerInsertion.Append("", "Forwarded", 100) == "Forwarded");
        Check(ComposerInsertion.Append("Draft", "Forwarded", 100) == "Draft\rForwarded");
        Check(ComposerInsertion.Append("Draft\r", "Forwarded", 100) == "Draft\rForwarded");
        Check(ComposerInsertion.Append("Draft", "Forwarded", 15) == "Draft\rForwarded");
        Check(ComposerInsertion.Append("Draft", "Forwarded", 14) is null);
        Check(ComposerInsertion.Insert("Hello world", 6, 5, "there", 100) is ("Hello there", 11));
        Check(ComposerInsertion.Insert("abc", 1, 0, "XYZ", 5) is null && ComposerInsertion.Insert("abc", 1, 1, "XYZ", 5) is ("aXYZc", 4));
        Console.WriteLine("PASS Forward: text goes after a draft on a line of its own, and nothing is added past the composer's limit");

        // A combined conversation can be without a send route for longer than the first wait (a newest page of only the
        // user's own messages, a service still to be picked): the text waits while that conversation is still shown,
        // and is given up only once it is not.
        var first = ComposerInsertion.ForwardFirstWait;
        Check(ComposerInsertion.KeepWaiting(TimeSpan.Zero, stillShown: false) && ComposerInsertion.KeepWaiting(first, stillShown: false));
        Check(ComposerInsertion.KeepWaiting(first + TimeSpan.FromMinutes(10), stillShown: true));
        Check(!ComposerInsertion.KeepWaiting(first + TimeSpan.FromMilliseconds(1), stillShown: false));
        Console.WriteLine("PASS Forward: the text waits for a route while the chosen conversation is still shown, not only for the first five seconds");

        // ComposerInsertion.Stage is what the view's AppendText runs. The composer here is selected, live and allowed
        // to send, so anything that pressed Send would reach the fake sender.
        var sender = new CountingSender();
        using var outbox = new Outbox(sender, []);
        using var composer = new ComposerViewModel(sender, outbox) { IsLive = true };
        Check(ComposerInsertion.Stage(composer, "Forwarded words", 65536) == ComposerInsertion.Staged.NotReady && composer.Text == "");
        await composer.SelectAsync("messenger:forward");
        Check(composer.IsReady);
        composer.Text = "A draft";
        Check(ComposerInsertion.Stage(composer, "Forwarded words", 65536) == ComposerInsertion.Staged.Inserted);
        Check(composer.Text == "A draft\rForwarded words" && composer.SendCommand.CanExecute(null));
        // Too long for the composer: nothing is added, and the composer says so.
        Check(ComposerInsertion.Stage(composer, "More", composer.Text.Length + 2) == ComposerInsertion.Staged.TooLong);
        Check(composer.Text == "A draft\rForwarded words" && composer.Status == ComposerInsertion.TooLongToAdd);
        Check(ComposerInsertion.Stage(composer, "", 65536) == ComposerInsertion.Staged.NotReady);
        await Task.Delay(100);
        Check(sender.Sends == 0 && !outbox.HasUnsettled && outbox.ForChat("messenger:forward").Count == 0);
        Console.WriteLine("PASS Forward: staging into a ready composer appends the text, refuses what does not fit, and makes no send call");
    }

    private static List<MessageItemViewModel> Rows(ChatSummary chat, params ChatMessage[] messages)
    {
        var loaded = messages.ToDictionary(m => m.Id);
        return [.. messages.Select((m, i) => new MessageItemViewModel(m, i > 0 ? messages[i - 1] : null, chat, loaded))];
    }

    private static ChatSummary Chat(string id, string network) => new(id, "account", "Generated", network, "single", At, 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);

    private static ChatMessage Message(string id, string chatId, int minute, string? text, bool outgoing) =>
        new(id, chatId, outgoing ? "self" : "person", outgoing ? "You" : "Person", At.AddMinutes(minute), minute.ToString("D6"), text, "text",
            outgoing, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Composer extras assertion failed at ComposerExtrasChecks.cs:{line}"); }

    private sealed class ProfileTokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-profile");
    }

    private sealed class PageReader(ChatSummary chat, ChatMessage[] page) : IChatReader
    {
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([chat], false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(page, false, null, null));
    }

    // A reader whose memory is what InstagramBackend's is: the messages its pages have returned. A send is accepted
    // once and resolves to Sent, which no page carries.
    private sealed class RecordingBackend(ChatSummary chat, ChatMessage[] page, bool hasMore) : IChatReader, IMessageSender
    {
        private readonly HashSet<string> returned = [];
        public ChatMessage Sent { get; init; } = Message("never", chat.Id, 0, null, true);
        public int Submits;
        public bool Holds(ChatMessage message) => returned.Contains(message.ChatId + "\n" + message.Id);
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([chat], false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            foreach (var message in page) returned.Add(message.ChatId + "\n" + message.Id);
            return Task.FromResult(new Page<ChatMessage>(page, hasMore, hasMore ? "older" : null, null));
        }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        { Submits++; return Task.FromResult(new SendReceipt(chatId, Sent.Id)); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            messageId == Sent.Id ? Task.FromResult(Sent) : throw new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.Unavailable, "Not loaded.");
    }

    // Answers that a message can be edited; refuses every send, reply and reaction.
    private sealed class ActionBackend : IMessageSender, IMessageActions
    {
        public int MenuReads, Sends;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) { Sends++; throw new NotSupportedException(); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        { MenuReads++; return Task.FromResult(new MessageActionOptions(false, [], [], CanEdit: true, MaxEditLength: 2000)); }
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) { Sends++; throw new NotSupportedException(); }
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) { Sends++; throw new NotSupportedException(); }
    }

    private sealed class CountingMutations : IMessageMutations
    {
        public int Edits, Deletes;
        public Task EditAsync(string chatId, string messageId, string? originalText, string text, CancellationToken cancellationToken = default) { Edits++; return Task.CompletedTask; }
        public Task DeleteAsync(string chatId, string messageId, bool forEveryone, CancellationToken cancellationToken = default) { Deletes++; return Task.CompletedTask; }
    }

    private sealed class CountingSender : IMessageSender
    {
        public int Sends;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) { Sends++; throw new NotSupportedException(); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Store : IPrivateStateStore
    {
        public readonly Dictionary<string, byte[]> Values = [];
        public int Writes;
        public bool Failing;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) =>
            Failing ? throw new IOException("Synthetic store unavailable.") : Task.FromResult(Values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { Values[key] = value; Writes++; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { Values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(Values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray());
    }
}
