using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
internal static class ChatFilterChecks
{
    public static async Task RunAsync()
    {
        using var model = new ChatListViewModel(new InboxState(Inbox()));
        model.SetAccounts([new("a", "Google Messages", "One", "connected", "b", "cloud"), new("b", "Google Messages", "Two", "connected", "b", "cloud"), new("c", "Voice", "Three", "connected", "v", "local")]);
        Check(model.Filters.Count == 5 && model.Filters[0].Label == "All services" &&
            model.Filters.All(filter => !filter.Label.StartsWith("Network: ", StringComparison.Ordinal)) &&
            model.Filters.All(filter => filter.AccountId != "c"));
        using (var hermes = new ChatListViewModel(new InboxState(Inbox())))
        {
            hermes.SetAccounts([new("h1", "Hermes", "Morpheus", "connected", "h", "cloud"), new("h2", "Hermes", "Research", "connected", "h", "cloud")]);
            Check(hermes.Filters.Count == 2 && hermes.Filters[1].Network == "Hermes" && hermes.Filters.All(filter => filter.AccountId is null));
            Console.WriteLine("PASS Filters: Hermes profiles share one row");
        }
        await model.RefreshCommand.ExecuteAsync(null);
        model.SelectedFilter = model.Filters.Single(f => f.Network == "Google Messages");
        Check(model.Chats.Count == 2); Console.WriteLine("PASS Filters: network includes multiple accounts");
        model.SelectedFilter = model.Filters.Single(f => f.AccountId == "b");
        Check(model.Chats.Single().Chat.Id == "two"); Console.WriteLine("PASS Filters: account uses canonical identity");
        model.SelectedFilter = model.Filters.Single(f => f.Network == "Google Messages"); model.Scope = InboxScope.Unread;
        Check(model.Chats.Single().Chat.Id == "one");
        model.Scope = InboxScope.Archived; Check(model.Chats.Single().Chat.Id == "archived");
        Console.WriteLine("PASS Filters: unread and archive compose with network filter");
        model.Scope = InboxScope.Inbox; model.SelectedFilter = model.Filters[0]; Check(model.Chats.Count == 3);
        var google = model.Filters.Single(f => f.Network == "Google Messages");
        var voice = model.Filters.Single(f => f.Network == "Voice");
        var secondAccount = model.Filters.Single(f => f.AccountId == "b");
        model.SetServiceFilters([secondAccount, voice, secondAccount]);
        Check(model.SelectedFilters.Count == 2 && model.HasAccountFilter &&
            model.Chats.Select(row => row.Chat.Id).Order().SequenceEqual(["three", "two"]));
        model.Scope = InboxScope.Unread;
        Check(model.Chats.Count == 0); // The unread Google conversation belongs to account a, outside this union.
        model.ToggleServiceFilter(google);
        Check(model.Chats.Single().Chat.Id == "one" && model.SelectedFilters.Count == 3);
        model.Scope = InboxScope.Inbox;
        model.ToggleServiceFilter(google);
        Check(model.Chats.Count == 2 && model.SelectedFilters.Count == 2);
        model.SetAccounts([new("a", "Google Messages", "One", "connected", "b", "cloud"),
            new("c", "Voice", "Three", "connected", "v", "local")]);
        Check(model.SelectedFilters.Count == 1 && model.SelectedFilters[0].Network == "Voice" && model.Chats.Single().Chat.Id == "three");
        Check(model.ClearFilters(InboxScope.Inbox) == ChatListFilters.Service && model.SelectedFilters.Count == 0 && model.Chats.Count == 3);
        Console.WriteLine("PASS Filters: checked services/accounts combine, toggle independently, compose with unread, and prune removed accounts");
        model.Inbox.ApplyLocalSetting("one", ChatSetting.Pinned, true);
        model.Inbox.ApplyLocalSetting("two", ChatSetting.Pinned, true);
        Check(model.Chats.Take(2).Select(c => c.Chat.Id).SequenceEqual(["two", "one"]));
        Check(model.Inbox.MovePinnedChat("one", "two", after: false));
        Check(model.Chats.Take(2).Select(c => c.Chat.Id).SequenceEqual(["one", "two"]));
        Check(model.Inbox.PinnedChats.Select(c => c.Id).SequenceEqual(["one", "two"]));
        Console.WriteLine("PASS Filters: pinned conversations keep a user-defined order");
        model.Inbox.ApplyLocalSetting("three", ChatSetting.Pinned, true);
        var pinRows = model.Chats.Take(3).Select((item, index) =>
            new MessageLink.Presentation.Services.PinnedDropRow(item.Chat.Id, index * 60, (index + 1) * 60)).ToArray();
        var drop = MessageLink.Presentation.Services.PinnedSlide.Find(pinRows, "three", 179, 400)!.Value;
        Check(drop.TargetId is { } dropTarget && model.Inbox.MovePinnedChat("three", dropTarget, drop.After));
        Check(model.Inbox.PinnedChats.Select(c => c.Id).SequenceEqual(["one", "two", "three"]));
        Check(!model.Inbox.MovePinnedChat("one", "archived", true) && !model.Inbox.MovePinnedChat("unknown", "two", false));
        model.Inbox.ApplyLocalSetting("three", ChatSetting.Pinned, false);
        Console.WriteLine("PASS Pins: visual drop locations apply the same order and cannot target an unpinned conversation");
        // Frozen pins (Settings): the pinned rows held above the scrolling list, in the main inbox only.
        // The full list keeps every row in its place, so selection and keyboard order are the same frozen or not.
        Check(!model.FreezePinned && model.FrozenChats.Count == 0 && model.Chats.All(row => !row.IsFrozen));
        model.FreezePinned = true;
        Check(model.FrozenChats.Select(row => row.Chat.Id).SequenceEqual(["one", "two"]) &&
            model.Chats.Take(2).All(row => row.IsFrozen) && model.Chats.Skip(2).All(row => !row.IsFrozen) &&
            model.FrozenChats.All(row => model.Chats.Contains(row)));
        model.Scope = InboxScope.Unread;
        Check(model.FrozenChats.Count == 0 && model.Chats.All(row => !row.IsFrozen));
        model.Scope = InboxScope.Inbox;
        model.SelectedFilter = model.Filters.Single(f => f.Network == "Google Messages");
        Check(model.FrozenChats.Count == 0 && model.Chats.All(row => !row.IsFrozen));
        model.SelectedFilter = model.Filters[0];
        Check(model.FrozenChats.Count == 2);
        model.Inbox.ApplyLocalSetting("two", ChatSetting.Pinned, false);
        Check(model.FrozenChats.Select(row => row.Chat.Id).SequenceEqual(["one"]) && !model.Chats.Single(row => row.Chat.Id == "two").IsFrozen);
        model.Inbox.ApplyLocalSetting("two", ChatSetting.Pinned, true);
        Check(model.Inbox.MovePinnedChat("two", "one", after: false) && model.FrozenChats.Select(row => row.Chat.Id).SequenceEqual(["two", "one"]));
        model.FreezePinned = false;
        Check(model.FrozenChats.Count == 0 && model.Chats.All(row => !row.IsFrozen));
        Check(model.Inbox.MovePinnedChat("one", "two", after: false));
        Console.WriteLine("PASS Pins: frozen pins are the inbox's pinned rows in order, and none in other views or with freezing off");
        // What a conversation is, beside which service it came from. Voice threads every call and voicemail the way it
        // threads a conversation, so an inbox mixes them; these say which sort to show and compose with the service.
        Check(ChatListViewModel.Matches(ChatKind.All, null) && ChatListViewModel.Matches(ChatKind.All, "voicemail"));
        Check(ChatListViewModel.Matches(ChatKind.Messages, null) && !ChatListViewModel.Matches(ChatKind.Messages, "missed"));
        Check(!ChatListViewModel.Matches(ChatKind.Messages, "voicemail"));
        // Every sort of call is a call; a voicemail is not, because it is something to listen to rather than a record.
        foreach (var call in new[] { "missed", "incoming", "outgoing", "unanswered" })
            Check(ChatListViewModel.Matches(ChatKind.Calls, call) && !ChatListViewModel.Matches(ChatKind.Voicemails, call));
        Check(!ChatListViewModel.Matches(ChatKind.Calls, "voicemail") && ChatListViewModel.Matches(ChatKind.Voicemails, "voicemail"));
        Check(!ChatListViewModel.Matches(ChatKind.Calls, null) && !ChatListViewModel.Matches(ChatKind.Voicemails, null));
        Console.WriteLine("PASS Filters: message, call and voicemail kinds separate and compose with the service");
        model.SetAccounts([]); Check(model.SelectedFilter?.AccountId is null && model.SelectedFilter?.Network is null);
        Console.WriteLine("PASS Filters: all accounts restored and removed filters reset");
        model.Inbox.ApplyLocalSetting("one", ChatSetting.Archived, true);
        Check(model.Chats.All(c => c.Chat.Id != "one"));
        model.Scope = InboxScope.Archived; Check(model.Chats.Select(c => c.Chat.Id).Order().SequenceEqual(["archived", "one"]));
        model.Inbox.ApplyLocalSetting("one", ChatSetting.Archived, false); Check(model.Chats.Single().Chat.Id == "archived");
        model.Inbox.RemoveChat("archived"); Check(model.Chats.Count == 0);
        model.Scope = InboxScope.Inbox; Check(model.Chats.Any(c => c.Chat.Id == "one"));
        Check(model.Chats.All(c => c.ShowNetwork) && !model.HasMultipleSources);
        Console.WriteLine("PASS Filters: archiving moves a chat between views and deletion removes it");
        model.Inbox.ApplyLocalSetting("three", ChatSetting.Spam, true);
        model.Scope = InboxScope.Spam; Check(model.Chats.Single().Chat.Id == "three");
        model.Inbox.ApplyLocalSetting("three", ChatSetting.Spam, false); Check(model.Chats.Count == 0);
        Console.WriteLine("PASS Filters: Not spam removes a conversation from the spam view");
        // Linked conversations wear a service mark too, so the one switch that hides service icons hides theirs.
        var linked = new ChatItemViewModel(new MessageLink.Core.Messaging.ChatSummary("merged:synthetic", "merged", "Alex Morgan", "Merged", "single",
            null, 0, false, false, false, false, null, null, ["a:1", "c:1"], null, null, MessageLink.Core.Messaging.ChatCapabilities.Unknown, [], 1));
        linked.ShowNetwork = false; Check(!linked.ShowNetworkBadge);
        linked.ShowNetwork = true; Check(linked.ShowNetworkBadge && linked.Network == "Merged");
        Console.WriteLine("PASS Badges: the linked-conversations mark hides with the other service icons");
        await UnreadHoldAsync();
        await RevealAsync();
        Console.WriteLine("11 chat-filter checks passed.");
    }
    // A conversation opened from a notification, a pinned-chat key or the jump list has to be listed and selected
    // whatever the list was showing. The kind is cleared with the scope and the service: with Calls or Voicemails left
    // on, a message conversation is never found and nothing is selected.
    private static async Task RevealAsync()
    {
        using var model = new ChatListViewModel(new InboxState(Inbox()));
        model.SetAccounts([new("a", "Google Messages", "One", "connected", "b", "cloud"), new("b", "Google Messages", "Two", "connected", "b", "cloud"), new("c", "Voice", "Three", "connected", "v", "local")]);
        await model.RefreshCommand.ExecuteAsync(null);
        var two = model.Inbox.AllLoadedChats.Single(c => c.Id == "two");
        var archived = model.Inbox.AllLoadedChats.Single(c => c.Id == "archived");

        // The kind alone hides a message conversation.
        model.Kind = ChatKind.Calls;
        Check(model.Chats.All(c => c.Chat.Id != "two"));
        var (row, cleared) = model.RevealChat(two);
        Check(row?.Chat.Id == "two" && model.Chats.Contains(row) && cleared == ChatListFilters.Kind);
        Check(model.Kind == ChatKind.All && model.Scope == InboxScope.Inbox && model.SelectedFilter == model.Filters[0]);

        // Every filter on at once, each one hiding it: all three are cleared and reported.
        model.Scope = InboxScope.Unread; model.SelectedFilter = model.Filters.Single(f => f.Network == "Voice"); model.Kind = ChatKind.Voicemails;
        Check(model.Chats.Count == 0);
        (row, cleared) = model.RevealChat(two);
        Check(row?.Chat.Id == "two" && cleared == (ChatListFilters.Scope | ChatListFilters.Service | ChatListFilters.Kind));

        // An archived conversation opens in the Archived view rather than being cleared into the inbox.
        model.Kind = ChatKind.Messages;
        (row, cleared) = model.RevealChat(archived);
        Check(row?.Chat.Id == "archived" && model.Scope == InboxScope.Archived && cleared == (ChatListFilters.Scope | ChatListFilters.Kind));

        // Nothing hiding it: nothing is reported cleared, and the row is still returned.
        (row, cleared) = model.RevealChat(archived);
        Check(row?.Chat.Id == "archived" && cleared == ChatListFilters.None);

        // The empty list's Clear filters goes through the same clearing, back to the whole inbox.
        model.SelectedFilter = model.Filters.Single(f => f.AccountId == "b"); model.Kind = ChatKind.Calls;
        Check(model.ClearFilters(InboxScope.Inbox) == (ChatListFilters.Scope | ChatListFilters.Service | ChatListFilters.Kind));
        Check(model.Chats.Select(c => c.Chat.Id).Order().SequenceEqual(["one", "three", "two"]));
        Check(model.ClearFilters(InboxScope.Inbox) == ChatListFilters.None);
        Console.WriteLine("PASS Filters: opening a conversation from outside the list clears every filter that hid it, the kind included");
    }
    // Reading a conversation empties it out of the Unread view. Doing that the instant the user opens one pulls the
    // row out from under the pointer, so the opened row holds its place until the user moves on.
    private static async Task UnreadHoldAsync()
    {
        using var model = new ChatListViewModel(new InboxState(new Reader(
            Row("newer", "a", "Google Messages") with { UnreadCount = 1, LastActivity = NewerActivity },
            Row("older", "a", "Google Messages") with { UnreadCount = 2, LastActivity = OlderActivity })));
        await model.RefreshCommand.ExecuteAsync(null);
        model.Scope = InboxScope.Unread;
        Check(model.Chats.Select(c => c.Chat.Id).SequenceEqual(["newer", "older"]));

        // Opening the older row and reading it keeps it listed, in its own place rather than promoted to the top.
        model.HoldUnreadChat("older");
        Check(model.Inbox.ApplyPendingRead("older", OlderActivity) != 0);
        Check(model.Chats.Select(c => c.Chat.Id).SequenceEqual(["newer", "older"]));
        // The badge counts unread conversations, not held rows.
        Check(model.Inbox.UnreadChatCount == 1);

        // Opening another conversation releases the first one, and the new one takes its turn being held.
        model.HoldUnreadChat("newer");
        Check(model.Chats.Select(c => c.Chat.Id).SequenceEqual(["newer"]));
        Check(model.Inbox.ApplyPendingRead("newer", NewerActivity) != 0);
        Check(model.Chats.Select(c => c.Chat.Id).SequenceEqual(["newer"]) && model.Inbox.UnreadChatCount == 0);

        // Closing the conversation, or leaving the view, lets the read row go.
        model.HoldUnreadChat(null);
        Check(model.Chats.Count == 0);
        model.Scope = InboxScope.Inbox;
        Check(model.Chats.Select(c => c.Chat.Id).SequenceEqual(["newer", "older"]));

        // A conversation already open elsewhere must not add a read row to a list of unread ones.
        model.HoldUnreadChat("older");
        model.Scope = InboxScope.Unread;
        Check(model.Chats.Count == 0);
        Console.WriteLine("PASS Filters: the Unread view holds the conversation being read until the user moves on");
    }

    private static void Check(bool value) { if (!value) throw new Exception("Filter assertion failed"); }
    private static readonly DateTimeOffset NewerActivity = new(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset OlderActivity = new(2026, 9, 17, 11, 0, 0, TimeSpan.Zero);
    private static Reader Inbox() => new(
        Row("one", "a", "Google Messages") with { UnreadCount = 1 }, Row("two", "b", "Google Messages"), Row("three", "c", "Voice"),
        Row("archived", "a", "Google Messages") with { IsArchived = true });
    private static ChatSummary Row(string id, string account, string network) =>
        new(id, account, "Untitled conversation", network, "unknown", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
    private sealed class Reader(params ChatSummary[] chats) : IChatReader
    {
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(chats, false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chats.Single(chat => chat.Id == chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
