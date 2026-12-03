using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

internal static class LinkPreviewChecks
{
    public static async Task RunAsync()
    {
        var privateSource = new Reader();
        using (var privateView = new ConversationViewModel(privateSource, new()))
        {
            privateView.LinkPreviewsEnabled = false;
            await privateView.OpenAsync(privateSource.Chat);
            Check(privateSource.Requests.Count == 0);
            privateView.LinkPreviewsEnabled = true;
            Check(privateSource.Requests.Count == 1 && privateSource.Requests[0].SequenceEqual(["link"]));
        }
        var outgoingSource = new Reader { Rows = [Reader.Message("local:pending", 1, "https://example.test/new-send")] };
        using (var outgoingView = new ConversationViewModel(outgoingSource, new()))
        {
            await outgoingView.OpenAsync(outgoingSource.Chat);
            Check(outgoingSource.Requests.Count == 0);
            outgoingSource.Changed = Reader.Message("canonical", 2, "https://example.test/new-send");
            await outgoingView.ApplyEventsAsync(outgoingSource, [new(RealtimeKind.MessageChanged, "google-direct:c", ["canonical"])], false, default);
            Check(outgoingSource.Requests.Count == 1 && outgoingSource.Requests[0].SequenceEqual(["canonical"]));
        }
        var source = new Reader();
        var wrapped = new LocalPreferenceChatReader(source, new Preferences(), new Tokens());
        using (var list = new ChatListViewModel(wrapped))
        {
            await list.RefreshCommand.ExecuteAsync(null);
            Check(source.HistoryReads == 1 && source.Requests.Count == 0);
        }
        using var selected = new ConversationViewModel(wrapped, new());
        source.AtRequest = () => Check(selected.Messages.Any(row => row.Message.Id == "link"));
        await selected.OpenAsync(source.Chat);
        Check(source.Requests.Count == 1 && source.Requests[0].SequenceEqual(["link"]));
        await selected.ApplyEventsAsync(source, [], false, default);
        Check(source.Requests.Count == 1);
        source.Changed = source.Rows[0] with { Text = "https://example.test/edited" };
        await selected.ApplyEventsAsync(source, [new(RealtimeKind.MessageChanged, "google-direct:c", ["link"])], false, default);
        Check(source.Requests.Count == 2 && source.Requests[1].SequenceEqual(["link"]));
        source.Changed = source.Changed with { Reactions = [new("ok", "other")] };
        await selected.ApplyEventsAsync(source, [new(RealtimeKind.MessageChanged, "google-direct:c", ["link"])], false, default);
        Check(source.Requests.Count == 2);
        await selected.LoadOlderCommand.ExecuteAsync(null);
        Check(source.Requests.Count == 3 && source.Requests[2].SequenceEqual(["older"]));

        source.Hold = true;
        source.Changed = Reader.Message("new-link", 20, "https://example.test/new");
        await selected.ApplyEventsAsync(source, [new(RealtimeKind.MessageChanged, "google-direct:c", ["new-link"])], false, default);
        Check(source.Requests.Count == 4 && selected.Messages.Any(row => row.Message.Id == "new-link"));
        Check(!source.LastToken.IsCancellationRequested);
        selected.Deselect();
        Check(source.LastToken.IsCancellationRequested);
        await source.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var many = new Reader { Rows = Enumerable.Range(0, 250).Select(index => Reader.Message($"m{index}", index, "https://example.test/item")).ToArray() };
        using var bounded = new ConversationViewModel(many, new());
        await bounded.OpenAsync(many.Chat);
        Check(many.Requests.Single().Length == 200 && many.Requests[0][0] == "m50" && many.Requests[0][^1] == "m249");
        await bounded.ApplyEventsAsync(many, [], false, default);
        Check(many.Requests.Count == 1);

        var savedSource = new Reader { HistoryPending = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var savedState = new PrivateState(new SavedState(), new Tokens("synthetic-profile"));
        var savedCache = new ConversationCache(savedState);
        await savedCache.SaveAsync(new(savedSource.Chat, savedSource.Rows, "older", true, new HashSet<string>()));
        using var restored = new ConversationViewModel(savedSource, savedCache);
        var opening = restored.OpenAsync(savedSource.Chat);
        // The saved copy is read off the interface thread: its drawing follows a moment after the opening begins.
        for (var waits = 0; waits < 500 && !(restored.IsShowingSavedHistory && restored.Messages.Count == savedSource.Rows.Count(row => !row.IsHidden)); waits++) await Task.Delay(10);
        Check(restored.IsShowingSavedHistory && restored.Messages.Count > 0 && savedSource.Requests.Count == 0 && !opening.IsCompleted);
        savedSource.HistoryPending.SetResult(new(savedSource.Rows, true, "older", null));
        await opening;
        Check(!restored.IsShowingSavedHistory && savedSource.Requests.Single().SequenceEqual(["link"]));

        var reconnectingSource = new Reader { FailPreview = true };
        using var reconnecting = new ConversationViewModel(reconnectingSource, new());
        await reconnecting.OpenAsync(reconnectingSource.Chat);
        Check(reconnectingSource.Requests.Count == 1);
        reconnectingSource.FailPreview = false;
        await reconnecting.ApplyEventsAsync(reconnectingSource, [], false, default);
        Check(reconnectingSource.Requests.Count == 2 && reconnectingSource.Requests[1].SequenceEqual(["link"]));
        Console.WriteLine("PASS Link previews request only selected history after rendering, deduplicate content updates, include older pages, bound batches and cancel on deselection");
        Console.WriteLine("PASS Link preview privacy preference suppresses requests and resumes the selected conversation when enabled");
        Console.WriteLine("PASS Pending local links wait for a provider message ID before requesting their preview");
        Console.WriteLine("PASS Saved history defers preview requests until the authoritative page; failed submissions retry after the helper reconnects");
        await StrangersAsync();
        await PrivateReadingAsync();
        await PreviewsOffAsync();
        GoogleContacts();
        Wiring();
    }

    // Opening a conversation fetches a link's page only for someone the user knows (a saved contact, or a
    // conversation they have written in); a stranger's link offers Load preview, which fetches that one message.
    private static async Task StrangersAsync()
    {
        var stranger = new Reader(contact: false);
        using (var view = new ConversationViewModel(stranger, new()))
        {
            await view.OpenAsync(stranger.Chat);
            var link = view.Messages.Single(row => row.Message.Id == "link");
            Check(stranger.Requests.Count == 0, "a stranger's link was fetched as the conversation opened");
            Check(link.PreviewHeld && view.Messages.Where(row => row != link).All(row => !row.PreviewHeld), "Load preview is not offered on the stranger's link alone");
            await view.ApplyEventsAsync(stranger, [], false, default);
            Check(stranger.Requests.Count == 0 && link.PreviewHeld, "a later render fetched the stranger's link");
            view.LoadLinkPreview(link.Message);
            Check(stranger.Requests.Count == 1 && stranger.Requests[0].SequenceEqual(["link"]) && !link.PreviewHeld, "Load preview did not fetch exactly that message");
            await view.ApplyEventsAsync(stranger, [], false, default);
            view.LoadLinkPreview(link.Message);
            Check(stranger.Requests.Count == 1 && !link.PreviewHeld, "a link asked for once was held or fetched again");
            // Opened again, it is asked for as a known sender's link is, not held back again.
            await view.OpenAsync(stranger.Chat);
            Check(stranger.Requests.Count == 2 && stranger.Requests[1].SequenceEqual(["link"]) && view.Messages.All(row => !row.PreviewHeld), "a link asked for was held again on reopening");
        }

        var contact = new Reader();
        using (var view = new ConversationViewModel(contact, new()))
        {
            await view.OpenAsync(contact.Chat);
            Check(contact.Requests.Count == 1 && contact.Requests[0].SequenceEqual(["link"]) && view.Messages.All(row => !row.PreviewHeld), "a saved contact's link was held");
        }

        // Anyone in a conversation this account has written in is known; a send still waiting on this PC is not writing
        // yet.
        var waiting = new Reader(contact: false);
        waiting.Rows = [.. waiting.Rows, Reader.Message("local:outbox", 5, "on my way") with { IsOutgoing = true }];
        using (var view = new ConversationViewModel(waiting, new()))
        {
            await view.OpenAsync(waiting.Chat);
            Check(waiting.Requests.Count == 0 && view.Messages.Single(row => row.Message.Id == "link").PreviewHeld, "an unsent message made the sender known");
        }
        var written = new Reader(contact: false);
        written.Rows = [.. written.Rows, Reader.Message("mine", 5, "on my way") with { IsOutgoing = true }];
        using (var view = new ConversationViewModel(written, new()))
        {
            await view.OpenAsync(written.Chat);
            Check(written.Requests.Count == 1 && written.Requests[0].SequenceEqual(["link"]) && view.Messages.All(row => !row.PreviewHeld), "a conversation written in held its links");
        }

        // A stranger's link that already has its card (the service drew it) is not fetched and offers nothing to load.
        var carded = new Reader(contact: false);
        carded.Rows = [Reader.Message("carded", 2, "https://example.test/carded") with { Attachments = [new("Example", "img", "image/jpeg", null, false, false, false, "card", Link: "https://example.test/carded")] }];
        using (var view = new ConversationViewModel(carded, new()))
        {
            await view.OpenAsync(carded.Chat);
            Check(carded.Requests.Count == 0 && view.Messages.All(row => !row.PreviewHeld), "a stranger's carded link was fetched, or offered Load preview");
        }

        // Instagram and Google Voice make no card by fetching a page, so a stranger's link there offers nothing to
        // load.
        var instagram = new Reader("instagram:thread", contact: false);
        using (var view = new ConversationViewModel(instagram, new()))
        {
            await view.OpenAsync(instagram.Chat);
            Check(instagram.Requests.Count == 0 && view.Messages.All(row => !row.PreviewHeld), "Load preview offered where nothing would load");
        }
        Console.WriteLine("PASS A stranger's link is not fetched as the conversation opens and offers Load preview, which fetches that one message once; a saved contact's and a conversation written in are fetched; a card already drawn, or a service that fetches no page, offers nothing");
    }

    // Private reading on for the conversation's service holds every link but the user's own, a contact's included, and
    // its going off lets them load at once. On another service it holds nothing here.
    private static async Task PrivateReadingAsync()
    {
        var reading = new PrivateReading([ReadService.GoogleMessages]);
        var source = new Reader();
        source.Rows = [.. source.Rows, Reader.Message("own", 6, "https://example.test/own") with { IsOutgoing = true }];
        using (var view = new ConversationViewModel(source, new(), readHere: new ReadHereMarks(reading: reading)))
        {
            await view.OpenAsync(source.Chat);
            Check(source.Requests.Count == 1 && source.Requests[0].SequenceEqual(["own"]), "private reading let a contact's link be fetched, or held the user's own");
            var link = view.Messages.Single(row => row.Message.Id == "link");
            Check(link.PreviewHeld, "private reading offered no Load preview");
            reading.Set(ReadService.GoogleMessages, false);
            view.ReconsiderLinkPreviews();
            Check(source.Requests.Count == 2 && source.Requests[1].SequenceEqual(["link"]) && !link.PreviewHeld, "turning private reading off left the link held");
        }
        var elsewhere = new Reader();
        using (var view = new ConversationViewModel(elsewhere, new(), readHere: new ReadHereMarks(reading: new PrivateReading([ReadService.Messenger]))))
        {
            await view.OpenAsync(elsewhere.Chat);
            Check(elsewhere.Requests.Count == 1 && view.Messages.All(row => !row.PreviewHeld), "another service's private reading held this conversation's links");
        }
        Console.WriteLine("PASS Private reading on for the conversation's service holds a contact's link behind Load preview (never the user's own), and turning it off fetches it");
    }

    // Link previews off: nothing is fetched and nothing is offered, a stranger's link included; turned on, the offer
    // comes back.
    private static async Task PreviewsOffAsync()
    {
        var source = new Reader(contact: false);
        using var view = new ConversationViewModel(source, new()) { LinkPreviewsEnabled = false };
        await view.OpenAsync(source.Chat);
        var link = view.Messages.Single(row => row.Message.Id == "link");
        Check(source.Requests.Count == 0 && view.Messages.All(row => !row.PreviewHeld), "previews off still offered Load preview");
        view.LoadLinkPreview(link.Message);
        Check(source.Requests.Count == 0, "previews off fetched a link");
        view.LinkPreviewsEnabled = true;
        Check(source.Requests.Count == 0 && link.PreviewHeld, "turning previews on fetched a stranger's link or offered nothing");
        view.LinkPreviewsEnabled = false;
        Check(!link.PreviewHeld, "turning previews off left Load preview");
        Console.WriteLine("PASS With link previews off nothing is fetched and no Load preview is offered");
    }

    // Google Messages says who is a saved contact: the phone gives a first name only for those. A short code or a named
    // sender never counts as one, whatever the phone calls it.
    private static void GoogleContacts()
    {
        var chat = new GoogleChat("g", "Synthetic", [new("+15550100100", "Synthetic Self", true, "p0", First: "Self"),
            new("+15550100200", "Ann Lee", false, "p1", First: "Ann"), new("+15550100300", "(555) 010-0300", false, "p2"),
            new("72975", "Bank", false, "p3", First: "Bank")], "", DateTimeOffset.UtcNow, false, true);
        var people = GoogleModels.Map(chat).Participants;
        Check(people[1].IsContact == true && people[2].IsContact == false && people[3].IsContact == false && people[0].IsContact == false,
            "Google's saved contacts were misread");
        Console.WriteLine("PASS Google Messages marks a saved contact by its first name, never a short code or this account");
    }

    // What only the window shows: the offer sits where the card goes, asks the conversation for that message, and the
    // open conversation hears private reading change.
    private static void Wiring()
    {
        var root = RepositoryRoot();
        var xaml = File.ReadAllText(Path.Combine(root, "src", "MessageLink.App", "Views", "MessageBubble.xaml"));
        var bubble = File.ReadAllText(Path.Combine(root, "src", "MessageLink.App", "Views", "MessageBubble.xaml.cs"));
        var view = File.ReadAllText(Path.Combine(root, "src", "MessageLink.App", "ConversationView.xaml.cs"));
        var images = xaml.IndexOf("x:Name=\"Images\"", StringComparison.Ordinal);
        var offer = xaml.IndexOf("x:Name=\"LoadPreview\"", StringComparison.Ordinal);
        Check(images > 0 && offer > images && offer < xaml.IndexOf("x:Name=\"MediaCaption\"", StringComparison.Ordinal) &&
            xaml.Contains("Content=\"Load preview\"", StringComparison.Ordinal) && xaml.Contains("Visibility=\"{x:Bind Row.PreviewHeld}\"", StringComparison.Ordinal),
            "Load preview is not under the bubble where the card goes, or not bound to the row");
        Check(bubble.Contains("DataContext is MessageItemViewModel { PreviewHeld: true } row && OwningView() is { } view) view.History.LoadLinkPreview(row.Message);", StringComparison.Ordinal),
            "Load preview does not ask the conversation for that message");
        Check(view.Contains("privateReading.Changed += PrivateReadingChanged;", StringComparison.Ordinal) && view.Contains("History.ReconsiderLinkPreviews()", StringComparison.Ordinal),
            "the open conversation does not hear private reading change");
        Console.WriteLine("PASS Load preview sits where the card goes and asks for that message; private reading changes reach the open conversation");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value) { if (!value) throw new Exception("Link preview selection check failed"); }
    private static void Check(bool value, string what) { if (!value) throw new Exception("Link preview check failed: " + what); }

    // The sender is a saved contact unless the check says otherwise, as every other check here assumes.
    private sealed class Reader(string id = "google-direct:c", bool contact = true) : IChatReader, ILinkPreviewLoader, IMessageSender
    {
        public ChatSummary Chat { get; } = new(id, "a", "Chat", "Network", "single", DateTimeOffset.UtcNow, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown,
            [new("sender", "Sender", IsContact: contact ? true : null)], 1);
        public ChatMessage[] Rows = [Message("link", 1, "https://example.test/link", id), Message("plain", 2, "ordinary text", id),
            Message("deleted", 3, "https://example.test/deleted", id) with { IsDeleted = true }, Message("hidden", 4, "https://example.test/hidden", id) with { IsHidden = true }];
        public ChatMessage? Changed;
        public readonly List<string[]> Requests = [];
        public int HistoryReads;
        public Action? AtRequest;
        public bool Hold;
        public bool FailPreview;
        public TaskCompletionSource<Page<ChatMessage>>? HistoryPending;
        public CancellationToken LastToken;
        public readonly TaskCompletionSource CancellationObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public static ChatMessage Message(string id, int minute, string text, string chat = "google-direct:c") => new(id, chat, "sender", "Sender",
            new DateTimeOffset(2026, 9, 9, 12, 0, 0, TimeSpan.Zero).AddMinutes(minute), id, text, "text", false, false, false, null, null, [], [],
            new(null, null, null, null, new Dictionary<string, bool?>()));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new Page<ChatSummary>([Chat], false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            HistoryReads++;
            if (HistoryPending is not null) return HistoryPending.Task;
            return Task.FromResult(olderThan is null ? new Page<ChatMessage>(Rows, true, "older", null)
                : new Page<ChatMessage>([Message("older", 0, "https://example.test/older", id)], false, null, null));
        }
        public async Task LoadLinkPreviewsAsync(string chatId, IReadOnlyList<string> messageIds, CancellationToken cancellationToken = default)
        {
            Check(chatId == id);
            AtRequest?.Invoke();
            Requests.Add(messageIds.ToArray());
            LastToken = cancellationToken;
            if (FailPreview) throw new InvalidOperationException("Synthetic disconnected helper");
            if (!Hold) return;
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            catch (OperationCanceledException) { CancellationObserved.TrySetResult(); throw; }
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.FromResult(Changed!);
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new Exception("Read-only test must not send");
    }

    private sealed class Preferences : ILocalChatPreferences
    {
        public Task<LocalChatPreferences> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new LocalChatPreferences());
        public Task SetAsync(string profile, string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    private sealed class Tokens(string? value = null) : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(value);
    }

    private sealed class SavedState : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray());
    }
}
