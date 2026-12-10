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
        var wrapped = new LocalPreferenceChatReader(source, new Preferences(), new FakeTokens(null));
        using (var list = new ChatListViewModel(new InboxState(wrapped)))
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
        await Within(source.CancellationObserved.Task);

        var many = new Reader { Rows = Enumerable.Range(0, 250).Select(index => Reader.Message($"m{index}", index, "https://example.test/item")).ToArray() };
        using var bounded = new ConversationViewModel(many, new());
        await bounded.OpenAsync(many.Chat);
        // Only the rows drawn ask: the newest of what is held.
        var drawn = ConversationViewModel.DrawnRows;
        Check(many.Requests.Single().Length == drawn && many.Requests[0][0] == $"m{250 - drawn}" && many.Requests[0][^1] == "m249");
        await bounded.ApplyEventsAsync(many, [], false, default);
        Check(many.Requests.Count == 1);
        // Held rows drawn by Load earlier ask for their own previews, and only theirs.
        await bounded.LoadOlderCommand.ExecuteAsync(null);
        Check(many.Requests.Count == 2 && many.Requests[1].Length == drawn && many.Requests[1][0] == $"m{250 - 2 * drawn}" && many.Requests[1][^1] == $"m{250 - drawn - 1}");

        var savedSource = new Reader { HistoryPending = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var savedCopies = new HeldCopies();
        savedCopies.Hold(savedSource.Chat.Id, savedSource.Rows, moreOlder: true);
        using var restored = new ConversationViewModel(savedSource, new ConversationCache(), copies: savedCopies);
        var opening = restored.OpenAsync(savedSource.Chat);
        // The held thread copy is recalled off the interface thread: its drawing follows a moment after the opening begins.
        await Until(() => restored.IsShowingSavedHistory && restored.Messages.Count == savedSource.Rows.Count(row => !row.IsHidden), "the saved history being shown");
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
        GoogleContacts();
        Wiring();
    }

    // Opening a conversation fetches a link's page only for someone the user knows (a saved contact, or a
    // conversation they have written in); a stranger's link fetches nothing until the user writes there.
    private static async Task StrangersAsync()
    {
        var stranger = new Reader(contact: false);
        using (var view = new ConversationViewModel(stranger, new()))
        {
            await view.OpenAsync(stranger.Chat);
            Check(stranger.Requests.Count == 0, "a stranger's link was fetched as the conversation opened");
            await view.ApplyEventsAsync(stranger, [], false, default);
            Check(stranger.Requests.Count == 0, "a later render fetched the stranger's link");
            // Once the user has written there, the next render asks for it.
            stranger.Changed = Reader.Message("mine", 5, "on my way") with { IsOutgoing = true };
            await view.ApplyEventsAsync(stranger, [new(RealtimeKind.MessageChanged, "google-direct:c", ["mine"])], false, default);
            Check(stranger.Requests.Count == 1 && stranger.Requests[0].SequenceEqual(["link"]), "writing in the conversation left the stranger's link held");
        }

        var contact = new Reader();
        using (var view = new ConversationViewModel(contact, new()))
        {
            await view.OpenAsync(contact.Chat);
            Check(contact.Requests.Count == 1 && contact.Requests[0].SequenceEqual(["link"]), "a saved contact's link was held");
        }

        // Anyone in a conversation this account has written in is known; a send still waiting on this PC is not writing
        // yet.
        var waiting = new Reader(contact: false);
        waiting.Rows = [.. waiting.Rows, Reader.Message("local:outbox", 5, "on my way") with { IsOutgoing = true }];
        using (var view = new ConversationViewModel(waiting, new()))
        {
            await view.OpenAsync(waiting.Chat);
            Check(waiting.Requests.Count == 0, "an unsent message made the sender known");
        }
        var written = new Reader(contact: false);
        written.Rows = [.. written.Rows, Reader.Message("mine", 5, "on my way") with { IsOutgoing = true }];
        using (var view = new ConversationViewModel(written, new()))
        {
            await view.OpenAsync(written.Chat);
            Check(written.Requests.Count == 1 && written.Requests[0].SequenceEqual(["link"]), "a conversation written in held its links");
        }
        Console.WriteLine("PASS A stranger's link is not fetched, and is once the user writes there; a saved contact's and a conversation written in are fetched");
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
            reading.Set(ReadService.GoogleMessages, false);
            view.ReconsiderLinkPreviews();
            Check(source.Requests.Count == 2 && source.Requests[1].SequenceEqual(["link"]), "turning private reading off left the link held");
        }
        var elsewhere = new Reader();
        using (var view = new ConversationViewModel(elsewhere, new(), readHere: new ReadHereMarks(reading: new PrivateReading([ReadService.Messenger]))))
        {
            await view.OpenAsync(elsewhere.Chat);
            Check(elsewhere.Requests.Count == 1, "another service's private reading held this conversation's links");
        }
        Console.WriteLine("PASS Private reading on for the conversation's service holds a contact's link (never the user's own), and turning it off fetches it");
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

    // What only the window shows: a held link has no Load preview under its bubble, and the open conversation hears
    // private reading change.
    private static void Wiring()
    {
        var root = RepositoryRoot();
        var xaml = File.ReadAllText(Path.Combine(root, "src", "MessageLink.App", "Views", "MessageBubble.xaml"));
        var view = File.ReadAllText(Path.Combine(root, "src", "MessageLink.App", "ConversationView.xaml.cs"));
        Check(!xaml.Contains("Load preview", StringComparison.OrdinalIgnoreCase) && !xaml.Contains("LoadPreview", StringComparison.Ordinal),
            "the bubble offers Load preview");
        Check(view.Contains("privateReading.Changed += PrivateReadingChanged;", StringComparison.Ordinal) && view.Contains("History.ReconsiderLinkPreviews()", StringComparison.Ordinal),
            "the open conversation does not hear private reading change");
        Console.WriteLine("PASS The bubble has no Load preview; private reading changes reach the open conversation");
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
}
