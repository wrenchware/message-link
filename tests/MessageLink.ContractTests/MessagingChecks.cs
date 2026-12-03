using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

internal static class MessagingChecks
{
    // An empty conversation's first failure waits this long for a recovery (a second in the app); each check waits
    // twice it.
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(300);

    public static async Task RunAsync()
    {
        var count = 0;
        async Task Test(string name, Func<Task> action) { await action(); count++; Console.WriteLine("PASS " + name); }
        await Test("Late history response cannot overwrite a newer selection", async () =>
        {
            var delayed = new TaskCompletionSource<Page<ChatMessage>>();
            var reader = new Reader { Messages = (id, _) => id == "old" ? delayed.Task : Task.FromResult(Page(Message("new", "new"))) };
            using var vm = new ConversationViewModel(reader, new());
            var old = vm.OpenAsync(Chat("old"));
            await vm.OpenAsync(Chat("new"));
            delayed.SetResult(Page(Message("old", "old")));
            await old;
            Check(vm.ActiveChatId == "new" && vm.Messages.Single().Message.ChatId == "new" && !vm.IsBusy);
        });
        await Test("A direct conversation switch never publishes an empty composer target", async () =>
        {
            var delayed = new TaskCompletionSource<Page<ChatMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reader = new Reader { Messages = (id, _) => id == "new" ? delayed.Task : Task.FromResult(Page(Message("old-message", id))) };
            using var vm = new ConversationViewModel(reader, new());
            await vm.OpenAsync(Chat("old"));
            var targets = new List<string?>();
            vm.ActiveChatChanged += (_, id) => targets.Add(id);
            var opening = vm.OpenAsync(Chat("new") with { ExpectedTransport = "RCS" });
            Check(targets.SequenceEqual(["new"]) && vm.ActiveChatId == "new" && vm.ExpectedTransport == "RCS");
            delayed.SetResult(Page(Message("new-message", "new")));
            await opening;
        });
        await Test("Deselect invalidates an in-flight history request", async () =>
        {
            var delayed = new TaskCompletionSource<Page<ChatMessage>>();
            using var vm = new ConversationViewModel(new Reader { Messages = (_, _) => delayed.Task }, new());
            var task = vm.OpenAsync(Chat("c")); vm.Deselect();
            delayed.SetResult(Page(Message("m", "c"))); await task;
            Check(!vm.HasConversation && vm.Messages.Count == 0);
        });
        await Test("Overlapping history pages deduplicate, sort and stop repeated cursors", async () =>
        {
            var calls = 0;
            var reader = new Reader { Messages = (id, _) => Task.FromResult(++calls == 1
                ? new Page<ChatMessage>([Message("2", id), Message("3", id)], true, "cursor", null)
                : new Page<ChatMessage>([Message("2", id) with { Text = "edited" }, Message("1", id)], true, "cursor", null)) };
            using var vm = new ConversationViewModel(reader, new());
            await vm.OpenAsync(Chat("c")); await vm.LoadOlderCommand.ExecuteAsync(null);
            Check(vm.Messages.Select(m => m.Message.Id).SequenceEqual(["1", "2", "3"]));
            Check(vm.Messages[1].Body == "edited" && !vm.HasMore && vm.Status.Contains("Couldn't load earlier messages"));
        });
        await Test("A second ask for earlier messages while one is on its way shares it rather than reading the same place again", async () =>
        {
            var asked = new List<string?>(); var older = new TaskCompletionSource<Page<ChatMessage>>();
            var reader = new Reader { Messages = (id, cursor) =>
            {
                asked.Add(cursor);
                return cursor is null ? Task.FromResult(new Page<ChatMessage>([Message("3", id)], true, "at-3", null)) : older.Task;
            } };
            using var vm = new ConversationViewModel(reader, new());
            await vm.OpenAsync(Chat("c"));
            // The media viewer and the gallery call the command without looking at IsBusy.
            var first = vm.LoadOlderCommand.ExecuteAsync(null); var second = vm.LoadOlderCommand.ExecuteAsync(null);
            older.SetResult(new Page<ChatMessage>([Message("2", "c")], true, "at-2", null));
            await Task.WhenAll(first, second);
            Check(asked.SequenceEqual([null, "at-3"]) && vm.HasMore && !vm.Status.Contains("Couldn't load earlier messages"));
            Check(vm.Messages.Select(m => m.Message.Id).SequenceEqual(["2", "3"]));
        });
        await Test("Earlier messages asked for in the conversation just opened are read for it, not joined to the last one's load still unwinding", async () =>
        {
            var asked = new List<(string, string?)>(); var unwinding = new TaskCompletionSource<Page<ChatMessage>>();
            var reader = new Reader { Messages = (id, cursor) =>
            {
                lock (asked) asked.Add((id, cursor));
                if (cursor is null) return Task.FromResult(new Page<ChatMessage>([Message("3", id)], true, "at-3", null));
                // The conversation left behind: its read does not end with the selection's cancellation.
                return id == "a" ? unwinding.Task : Task.FromResult(new Page<ChatMessage>([Message("2", id)], true, "at-2", null));
            } };
            using var vm = new ConversationViewModel(reader, new());
            await vm.OpenAsync(Chat("a"));
            var left = vm.LoadOlderCommand.ExecuteAsync(null);
            await vm.OpenAsync(Chat("b"));
            await vm.LoadOlderCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(2));
            lock (asked) Check(asked.Contains(("b", "at-3")));
            Check(vm.Messages.Select(m => m.Message.Id).SequenceEqual(["2", "3"]) && vm.Messages.All(m => m.Message.ChatId == "b"));
            unwinding.SetResult(new Page<ChatMessage>([Message("2", "a")], true, "at-2", null));
            await left;
            Check(vm.Messages.All(m => m.Message.ChatId == "b"));
        });
        await Test("Earlier messages asked for during an event batch wait for it, and the batch keeps the page they bring", async () =>
        {
            var resolving = new TaskCompletionSource<ChatMessage>(); var resolveAsked = new TaskCompletionSource();
            var reader = new Reader
            {
                Messages = (id, cursor) => Task.FromResult(cursor is null
                    ? new Page<ChatMessage>([Message("3", id)], true, "at-3", null)
                    : new Page<ChatMessage>([Message("2", id) with { Timestamp = DateTimeOffset.Parse("2026-09-08T12:00:00Z") }], true, "at-2", null)),
                Resolve = (_, _) => { resolveAsked.TrySetResult(); return resolving.Task; },
            };
            using var vm = new ConversationViewModel(reader, new());
            await vm.OpenAsync(Chat("c"));
            var batch = vm.ApplyEventsAsync(reader, [new(RealtimeKind.MessageChanged, "c", ["3"])], false, default);
            await resolveAsked.Task;
            var load = vm.LoadOlderCommand.ExecuteAsync(null);
            resolving.SetResult(Message("3", "c") with { Text = "edited" });
            await batch; await load;
            Check(vm.Messages.Select(m => m.Message.Id).SequenceEqual(["2", "3"]) && vm.Messages[1].Body == "edited" && vm.HasMore);
        });
        await Test("A page that says there is more and brings nothing keeps the place, and trying again goes on from it", async () =>
        {
            var asked = new List<string?>();
            var reader = new Reader { Messages = (id, cursor) =>
            {
                asked.Add(cursor);
                return Task.FromResult(asked.Count switch
                {
                    1 => new Page<ChatMessage>([Message("3", id)], true, "at-3", null),
                    2 => new Page<ChatMessage>([], true, null, null),
                    _ => new Page<ChatMessage>([Message("2", id)], false, null, null),
                });
            } };
            using var vm = new ConversationViewModel(reader, new());
            await vm.OpenAsync(Chat("c")); await vm.LoadOlderCommand.ExecuteAsync(null);
            Check(vm.HasMore && vm.OlderLoadFailed && !vm.Status.Contains("Couldn't load earlier messages"));
            await vm.LoadOlderCommand.ExecuteAsync(null);
            Check(asked.SequenceEqual([null, "at-3", "at-3"]) && vm.Messages.Select(m => m.Message.Id).SequenceEqual(["2", "3"]) && !vm.HasMore && !vm.OlderLoadFailed);
        });
        await Test("A fresh read starts paging again from a history whose paging had stopped, keeping the rows it held", () =>
        {
            var older = Message("1", "c") with { Timestamp = DateTimeOffset.Parse("2026-09-08T12:00:00Z") };
            var stopped = new HistorySnapshot(Chat("c"), [older, Message("3", "c")], null, false, new HashSet<string>(), false, true);
            var fresh = new HistorySnapshot(Chat("c"), [Message("3", "c")], "fresh", true, new HashSet<string>());
            var kept = HistoryMerge.KeepOlder(stopped, fresh, true);
            Check(!kept.PaginationStalled && kept.HasMore && kept.Cursor == "fresh" && kept.Messages.Count == 2);
            return Task.CompletedTask;
        });
        await Test("Conversation switches reuse cached history; explicit refresh refetches", async () =>
        {
            var calls = 0;
            using var vm = new ConversationViewModel(new Reader { Messages = (id, _) => { calls++; return Task.FromResult(Page(Message("1", id))); } }, new());
            await vm.OpenAsync(Chat("a")); await vm.OpenAsync(Chat("b")); await vm.OpenAsync(Chat("a"));
            Check(calls == 2);
            await vm.RefreshCommand.ExecuteAsync(null); Check(calls == 3);
        });
        await Test("Deleted content is redacted and hidden messages are omitted", async () =>
        {
            using var vm = new ConversationViewModel(new Reader { Messages = (id, _) => Task.FromResult(Page(
                Message("1", id) with { Text = "private deleted content", IsDeleted = true, Attachments = [new("secret", "img", null, null, false, false, false)] },
                Message("2", id) with { IsHidden = true })) }, new());
            await vm.OpenAsync(Chat("c"));
            Check(vm.Messages.Count == 1 && vm.Messages[0].Body == "Message deleted" && !vm.Messages[0].HasAttachments);
        });
        await Test("History window remains bounded", async () =>
        {
            using var vm = new ConversationViewModel(new Reader { Messages = (id, _) => Task.FromResult(new Page<ChatMessage>(Enumerable.Range(0, 1100).Select(i => Message(i.ToString(), id)).ToArray(), true, "cursor", null)) }, new());
            await vm.OpenAsync(Chat("c")); Check(vm.Messages.Count == 1000 && !vm.HasMore);
        });
        await Test("Chat pages deduplicate, filter loaded scope and restart a cursor cycle from the newest page", async () =>
        {
            var asked = new List<string?>();
            using var vm = new ChatListViewModel(new Reader { Chats = cursor => { asked.Add(cursor); return Task.FromResult(new Page<ChatSummary>([Chat("a"), Chat("b") with { IsArchived = true }], true, "same", null)); } });
            await vm.RefreshCommand.ExecuteAsync(null); await vm.LoadMoreCommand.ExecuteAsync(null);
            Check(vm.Chats.Count == 1 && vm.HasMore && vm.Status.Contains("try again"));
            // Paging stood still, so the next Load more starts from the newest page rather than asking for "same"
            // again.
            await vm.LoadMoreCommand.ExecuteAsync(null);
            Check(asked.SequenceEqual(new string?[] { null, "same", null }));
            vm.Scope = InboxScope.Archived; Check(vm.Chats.Single().Chat.Id == "b");
        });
        await Test("Spam stays out of every view but Spam, out of the unread count and out of pinned chats", async () =>
        {
            using var vm = new ChatListViewModel(new Reader { Chats = _ => Task.FromResult(new Page<ChatSummary>(
                [Chat("a") with { UnreadCount = 1 }, Chat("s") with { IsSpam = true, UnreadCount = 1, IsPinned = true }, Chat("sa") with { IsSpam = true, IsArchived = true }, Chat("b") with { IsArchived = true }], false, null, null)) });
            await vm.RefreshCommand.ExecuteAsync(null);
            Check(vm.Chats.Select(c => c.Chat.Id).SequenceEqual(["a"]) && vm.UnreadChatCount == 1 && vm.PinnedChats.Count == 0);
            vm.Scope = InboxScope.Unread; Check(vm.Chats.Select(c => c.Chat.Id).SequenceEqual(["a"]));
            vm.Scope = InboxScope.Archived; Check(vm.Chats.Select(c => c.Chat.Id).SequenceEqual(["b"]));
            vm.Scope = InboxScope.Spam; Check(vm.Chats.Select(c => c.Chat.Id).Order().SequenceEqual(["s", "sa"]));
        });
        await Test("Pinned chats ignore the current view and signal only when the pinned set changes", async () =>
        {
            var early = DateTimeOffset.Parse("2026-09-09T12:00:00Z");
            using var vm = new ChatListViewModel(new Reader { Chats = _ => Task.FromResult(new Page<ChatSummary>(
                [Chat("a") with { IsPinned = true, LastActivity = early }, Chat("b") with { IsPinned = true, LastActivity = early.AddHours(1) }, Chat("c"), Chat("d") with { IsPinned = true, IsArchived = true }], false, null, null)) });
            var changes = 0; vm.PinnedChatsChanged += (_, _) => changes++;
            await vm.RefreshCommand.ExecuteAsync(null);
            Check(vm.PinnedChats.Select(c => c.Id).SequenceEqual(["b", "a"]) && changes == 1);
            vm.Scope = InboxScope.Unread; Check(vm.PinnedChats.Count == 2 && changes == 1);
            vm.ApplyLocalSetting("a", ChatSetting.Pinned, false); Check(vm.PinnedChats.Single().Id == "b" && changes == 2);
            vm.Clear(); Check(vm.PinnedChats.Count == 0 && changes == 3);
        });
        await Test("A chat opened from New chat sits below pinned chats, survives a refresh, and returns to its place when another chat opens", async () =>
        {
            var early = DateTimeOffset.Parse("2026-09-09T12:00:00Z");
            using var vm = new ChatListViewModel(new Reader { Chats = _ => Task.FromResult(new Page<ChatSummary>(
                [Chat("new") with { LastActivity = early.AddDays(1) }, Chat("old") with { LastActivity = early, IsPinned = true }, Chat("archived") with { LastActivity = early.AddDays(-30), IsArchived = true }], false, null, null)) });
            await vm.RefreshCommand.ExecuteAsync(null);
            vm.PromoteChat(Chat("archived") with { LastActivity = early.AddDays(-30), IsArchived = true });
            Check(vm.Chats.Select(c => c.Chat.Id).SequenceEqual(["old", "archived", "new"]));
            vm.ReleasePromotion("archived"); vm.ReleasePromotion(null);
            Check(vm.Chats.Select(c => c.Chat.Id).SequenceEqual(["old", "archived", "new"]));
            vm.ReleasePromotion("new");
            Check(vm.Chats.Select(c => c.Chat.Id).SequenceEqual(["old", "new"]));
            vm.PromoteChat(Chat("empty-group") with { LastActivity = early.AddDays(-400) });
            await vm.RefreshCommand.ExecuteAsync(null);
            Check(vm.Chats.Select(c => c.Chat.Id).SequenceEqual(["old", "empty-group", "new"]));
            vm.IncludeCreatedChat(Chat("old") with { LastActivity = early });
            Check(vm.Chats.Single(c => c.Chat.Id == "old").Chat.IsPinned);
        });
        await Test("Unread badge counts muted and archived conversations, never spam, in every view", async () =>
        {
            using var vm = new ChatListViewModel(new Reader { Chats = _ => Task.FromResult(new Page<ChatSummary>(
                [Chat("a") with { UnreadCount = 1 }, Chat("b") with { UnreadCount = 1, IsMuted = true }, Chat("c") with { UnreadCount = 2, IsArchived = true }, Chat("d"), Chat("e") with { UnreadCount = 1, IsSpam = true }], false, null, null)) });
            var changes = 0; vm.UnreadChatsChanged += (_, _) => changes++;
            await vm.RefreshCommand.ExecuteAsync(null);
            vm.Scope = InboxScope.Archived;
            Check(vm.UnreadChatCount == 3 && changes == 1);
            vm.ApplyLocalSetting("a", ChatSetting.Muted, true);
            Check(vm.UnreadChatCount == 3 && changes == 1);
        });
        await Test("Mark as unread counts everywhere until the conversation is read here", async () =>
        {
            var read = Message("m", "a") with { IsOutgoing = true };
            using var vm = new ChatListViewModel(new Reader { Chats = _ => Task.FromResult(new Page<ChatSummary>(
                [Chat("a") with { LastActivity = DateTimeOffset.UtcNow, Preview = read }, Chat("b")], false, null, null)) });
            string? cleared = null; vm.MarkedUnreadCleared += (_, id) => cleared = id;
            await vm.RefreshCommand.ExecuteAsync(null);
            Check(vm.UnreadChatCount == 0);
            // Even a conversation whose latest message is the person's own shows as unread once marked.
            vm.ApplyLocalSetting("a", ChatSetting.MarkedUnread, true);
            Check(vm.UnreadChatCount == 1 && vm.Chats.Single(c => c.Chat.Id == "a") is { HasUnread: true, Chat.IsMarkedUnread: true });
            vm.Scope = InboxScope.Unread;
            Check(vm.Chats.Select(c => c.Chat.Id).SequenceEqual(["a"]));
            vm.ApplyPendingRead("a", vm.Chats.Single().Chat.LastActivity);
            Check(cleared == "a" && vm.UnreadChatCount == 0 && vm.Chats.Count == 0);
        });
        await Test("Seeing a conversation whose read is not shown yet undoes Mark unread and a snooze, and leaves it unread", async () =>
        {
            var at = DateTimeOffset.UtcNow;
            using var vm = new ChatListViewModel(new Reader { Chats = _ => Task.FromResult(new Page<ChatSummary>(
                [Chat("a") with { LastActivity = at, UnreadCount = 1, IsMarkedUnread = true, SnoozedUntil = at.AddHours(1) }, Chat("b")], false, null, null)) });
            string? cleared = null, unsnoozed = null; vm.MarkedUnreadCleared += (_, id) => cleared = id; vm.SnoozeCleared += (_, id) => unsnoozed = id;
            await vm.RefreshCommand.ExecuteAsync(null);
            vm.ApplySeen("a");
            Check(cleared == "a" && unsnoozed == "a" && vm.Chats.Single(c => c.Chat.Id == "a") is { HasUnread: true, Chat: { IsMarkedUnread: false, SnoozedUntil: null, UnreadCount: 1 } }
                && vm.UnreadChatCount == 1);
            // Once the service took it, it shows read.
            vm.ApplyAcknowledgedRead("a", at);
            Check(!vm.Chats.Single(c => c.Chat.Id == "a").HasUnread && vm.UnreadChatCount == 0);
        });
        await Test("History failures preserve existing content and allow retry", async () =>
        {
            // An ordinary failure (Google Messages' only kind) is reported at once and never retried automatically.
            var fail = false; var calls = 0;
            var reader = new Reader { Messages = (id, _) => { Interlocked.Increment(ref calls); return fail ? throw new BackendException(BackendFailure.Unavailable, "Offline") : Task.FromResult(Page(Message("1", id))); } };
            using var vm = new ConversationViewModel(reader, new(), _ => TimeSpan.FromMilliseconds(50));
            await vm.OpenAsync(Chat("c")); fail = true; await vm.RefreshCommand.ExecuteAsync(null);
            Check(vm.Messages.Count == 1 && vm.Status == "Offline Previously loaded history may be out of date." && !vm.ShowRecoveryLoading && vm.RefreshCommand.CanExecute(null));
            await Task.Delay(200);
            Check(calls == 2);
            var failure = await Record(() => vm.ApplyEventsAsync(reader, [], true, default));
            Check(failure is BackendException { Failure: BackendFailure.Unavailable } && vm.Messages.Count == 1);
        });
        await Test("A provider that is still connecting keeps cached history and repairs it when ready", async () =>
        {
            var ready = true; var calls = 0;
            var reader = new Reader { Messages = (id, _) => { Interlocked.Increment(ref calls); return ready ? Task.FromResult(Page(Message("1", id))) : throw new BackendException(BackendFailure.NotReady, "Messenger is reconnecting."); } };
            using var vm = new ConversationViewModel(reader, new(), _ => TimeSpan.FromHours(1));
            await vm.OpenAsync(Chat("c")); ready = false; await vm.RefreshCommand.ExecuteAsync(null);
            Check(vm.Messages.Count == 1 && vm.IsWaitingForInitialRecovery && vm.StatusIsAdvisory);
            var failedVersion = vm.Messages[0].MediaReloadVersion;
            // Neither a change naming the conversation nor a full resync fails the batch while the provider connects.
            Check(await Record(() => vm.ApplyEventsAsync(reader, [new(RealtimeKind.ChatChanged, null, ["c"])], false, default)) is null);
            Check(await Record(() => vm.ApplyEventsAsync(reader, [], true, default)) is null);
            Check(vm.Messages.Count == 1 && vm.IsWaitingForInitialRecovery && vm.StatusIsAdvisory);
            ready = true;
            await vm.ApplyEventsAsync(reader, [new(RealtimeKind.ChatChanged, null, ["c"])], false, default);
            Check(calls == 5 && vm.Messages.Count == 1 && !vm.ShowRecoveryLoading && vm.StatusIsAdvisory && vm.Messages[0].MediaReloadVersion == failedVersion + 1);
        });
        await Test("A sign-in being renewed is waited out rather than announced, while a refused one is still shown", async () =>
        {
            // Google Messages renewing its sign-in at launch: the notice does not appear at once only to go a few
            // seconds later.
            var renewing = false;
            BackendException Renewing() => new(BackendFailure.AuthenticationRequired, "Google Messages is renewing its sign-in.") { Transient = true };
            var reader = new Reader { Messages = (id, _) => renewing ? throw Renewing() : Task.FromResult(Page(Message("1", id))) };
            using var vm = new ConversationViewModel(reader, new(), _ => TimeSpan.FromHours(1));
            await vm.OpenAsync(Chat("c")); renewing = true; await vm.RefreshCommand.ExecuteAsync(null);
            Check(vm.Messages.Count == 1 && vm.IsWaitingForInitialRecovery && vm.StatusIsAdvisory);
            Check(await Record(() => vm.ApplyEventsAsync(reader, [], true, default)) is null && vm.StatusIsAdvisory);
            renewing = false;
            await vm.ApplyEventsAsync(reader, [new(RealtimeKind.ChatChanged, null, ["c"])], false, default);
            Check(vm.Messages.Count == 1 && !vm.IsWaitingForInitialRecovery && vm.StatusIsAdvisory);
            // With nothing on screen it waits past the grace an empty conversation otherwise gets.
            renewing = true;
            using var empty = new ConversationViewModel(reader, new(), _ => TimeSpan.FromHours(1)) { InitialFailureGrace = Grace };
            await empty.OpenAsync(Chat("d"));
            await Task.Delay(Grace * 2);
            Check(empty.IsWaitingForInitialRecovery && empty.StatusIsAdvisory);
            // A sign-in Google refused, with nothing renewing it, is reported at once.
            var refused = new Reader { Messages = (id, _) => renewing ? throw new BackendException(BackendFailure.AuthenticationRequired, "Renew sign-in.") : Task.FromResult(Page(Message("1", id))) };
            using var shown = new ConversationViewModel(refused, new(), _ => TimeSpan.FromHours(1));
            renewing = false; await shown.OpenAsync(Chat("e")); renewing = true; await shown.RefreshCommand.ExecuteAsync(null);
            Check(!shown.StatusIsAdvisory && shown.Status.StartsWith("Renew sign-in."));
        });
        await Test("A conversation lookup that is still connecting neither reports an error nor fails the batch", async () =>
        {
            var ready = true;
            var reader = new Reader
            {
                Messages = (id, _) => Task.FromResult(Page(Message("1", id))),
                Chat = id => ready ? Task.FromResult(Chat(id)) : throw new BackendException(BackendFailure.NotReady, "Messenger is reconnecting."),
            };
            using var vm = new ConversationViewModel(reader, new(), _ => TimeSpan.FromHours(1));
            await vm.OpenAsync(Chat("c")); ready = false;
            Check(await Record(() => vm.ApplyEventsAsync(reader, [new(RealtimeKind.ChatChanged, null, ["c"])], false, default)) is null);
            Check(vm.Messages.Count == 1 && vm.StatusIsAdvisory);
            await vm.RefreshCommand.ExecuteAsync(null);
            Check(vm.Messages.Count == 1 && vm.IsWaitingForInitialRecovery && vm.StatusIsAdvisory);
        });
        await Test("Automatic rechecks of a conversation stop after a bounded number of attempts", async () =>
        {
            var calls = 0;
            var reader = new Reader { Messages = (_, _) => { Interlocked.Increment(ref calls); throw new BackendException(BackendFailure.NotReady, "Messenger is reconnecting."); } };
            using var vm = new ConversationViewModel(reader, new(), _ => TimeSpan.FromMilliseconds(50));
            await vm.OpenAsync(Chat("c"));
            Check(await Eventually(() => calls == 6));
            await Task.Delay(300);
            Check(calls == 6);
        });
        await Test("Loading earlier messages does not mark a settled conversation as refreshing", async () =>
        {
            var reader = new Reader { Messages = (id, older) => Task.FromResult(older is null
                ? new Page<ChatMessage>([Message("2", id)], true, "cursor", null)
                : new Page<ChatMessage>([Message("1", id)], false, null, null, true)) };
            using var vm = new ConversationViewModel(reader, new(), _ => TimeSpan.FromHours(1));
            await vm.OpenAsync(Chat("c"));
            await vm.LoadOlderCommand.ExecuteAsync(null);
            Check(vm.Messages.Count == 2 && !vm.ShowRecoveryLoading);
            await vm.OpenAsync(Chat("c"));
            Check(vm.Messages.Count == 2 && !vm.ShowRecoveryLoading && !vm.IsWaitingForInitialRecovery);
        });
        await Test("A provider page being refreshed keeps recovery visible until its current page arrives", async () =>
        {
            var refreshing = true;
            var reader = new Reader { Messages = (id, _) => Task.FromResult(new Page<ChatMessage>(
                [Message("1", id)], false, null, null, refreshing)) };
            using var vm = new ConversationViewModel(reader, new(), _ => TimeSpan.FromHours(1));
            await vm.OpenAsync(Chat("c"));
            Check(vm.Messages.Count == 1 && vm.IsWaitingForInitialRecovery && vm.StatusIsAdvisory);
            var staleVersion = vm.Messages[0].MediaReloadVersion;
            refreshing = false;
            await vm.ApplyEventsAsync(reader, [new(RealtimeKind.ChatChanged, null, ["c"])], false, default);
            Check(vm.Messages.Count == 1 && !vm.ShowRecoveryLoading && !vm.IsWaitingForInitialRecovery &&
                vm.StatusIsAdvisory && vm.Messages[0].MediaReloadVersion == staleVersion + 1);
        });
        await Test("A selected stale conversation rechecks itself without requiring a conversation switch", async () =>
        {
            var calls = 0;
            var reader = new Reader { Messages = (id, _) => Task.FromResult(new Page<ChatMessage>(
                [Message("1", id)], false, null, null, calls++ == 0)) };
            using var vm = new ConversationViewModel(reader, new(), _ => TimeSpan.FromMilliseconds(50));
            await vm.OpenAsync(Chat("c"));
            Check(vm.IsWaitingForInitialRecovery);
            Check(await Eventually(() => !vm.IsWaitingForInitialRecovery));
            Check(calls >= 2 && !vm.IsWaitingForInitialRecovery && vm.StatusIsAdvisory);
        });
        await Test("A successful unchanged recheck settles recovery instead of polling and retrying media forever", async () =>
        {
            var calls = 0;
            var reader = new Reader { Messages = (id, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(new Page<ChatMessage>([Message("1", id)], false, null, null, true));
            } };
            using var vm = new ConversationViewModel(reader, new(), _ => TimeSpan.FromMilliseconds(50));
            await vm.OpenAsync(Chat("c"));
            Check(vm.IsWaitingForInitialRecovery);
            Check(await Eventually(() => !vm.IsWaitingForInitialRecovery));
            await Task.Delay(300);
            // One recovery signal; the bubble retries only controls whose load failed.
            Check(calls == 2 && !vm.IsWaitingForInitialRecovery && vm.Messages[0].MediaReloadVersion == 1);
            await vm.OpenAsync(Chat("c"));
            Check(calls == 2 && !vm.ShowRecoveryLoading && vm.Messages[0].MediaReloadVersion == 1);
        });
        await Test("A transient initial history failure keeps the loading animation and never flashes its error", async () =>
        {
            var calls = 0;
            var recovered = new TaskCompletionSource<Page<ChatMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reader = new Reader { Messages = (id, _) => calls++ == 0 ? throw new BackendException(BackendFailure.Unavailable, "Offline") : recovered.Task };
            using var vm = new ConversationViewModel(reader, new()) { InitialFailureGrace = Grace };
            await vm.OpenAsync(Chat("c"));
            Check(vm.ShowInitialLoading && vm.IsWaitingForInitialRecovery && vm.StatusIsAdvisory);
            var recovery = vm.ApplyEventsAsync(reader, [], true, default);
            await Task.Delay(Grace * 2);
            Check(vm.ShowInitialLoading && vm.IsBusy && vm.StatusIsAdvisory);
            recovered.SetResult(Page(Message("1", "c"))); await recovery;
            Check(vm.Messages.Count == 1 && !vm.ShowInitialLoading && !vm.IsWaitingForInitialRecovery && vm.StatusIsAdvisory);
        });
        await Test("A refresh that finishes quickly never says it was refreshing", async () =>
        {
            // Opening a Messenger conversation whose page the helper is still refreshing puts the pill up. It is
            // right about the state and wrong about being worth showing: on a warm app that refresh lands in well
            // under a second, so all anybody sees is something appearing and leaving over history they were already
            // reading. Nothing is gated on it — no composer waits for it — so waiting costs a person nothing.
            var refreshing = true;
            var reader = new Reader { Messages = (id, _) => Task.FromResult(new Page<ChatMessage>(
                [Message("1", id)], false, null, null, refreshing)) };
            using var quick = new ConversationViewModel(reader, new(), _ => TimeSpan.FromMilliseconds(20))
            { ProgressDelay = TimeSpan.FromMilliseconds(400), StartupQuiet = TimeSpan.Zero };
            await quick.OpenAsync(Chat("c"));
            // Recovering, and saying nothing about it.
            Check(quick.IsWaitingForInitialRecovery && !quick.ShowRecoveryLoading);
            refreshing = false;
            await quick.ApplyEventsAsync(reader, [new(RealtimeKind.ChatChanged, null, ["c"])], false, default);
            Check(!quick.IsWaitingForInitialRecovery && !quick.ShowRecoveryLoading);
            await Task.Delay(TimeSpan.FromMilliseconds(600));
            // And the wait that was running when it settled does not arrive afterwards to announce it.
            Check(!quick.ShowRecoveryLoading);

            // A provider that stays away long enough for the wait to matter still says so.
            using var slow = new ConversationViewModel(new Reader { Messages = (id, _) => Task.FromResult(
                new Page<ChatMessage>([Message("1", id)], false, null, null, true)) }, new(), _ => TimeSpan.FromHours(1))
            { ProgressDelay = TimeSpan.FromMilliseconds(100), StartupQuiet = TimeSpan.Zero };
            await slow.OpenAsync(Chat("c"));
            Check(!slow.ShowRecoveryLoading);
            Check(await Eventually(() => slow.ShowRecoveryLoading));
            // Leaving the conversation takes it down with it.
            slow.Deselect();
            Check(!slow.ShowRecoveryLoading && !slow.IsWaitingForInitialRecovery);
        });
        await Test("An initial history failure becomes actionable when recovery does not arrive", async () =>
        {
            using var vm = new ConversationViewModel(new Reader { Messages = (id, _) => throw new BackendException(BackendFailure.Unavailable, "Offline") }, new()) { InitialFailureGrace = Grace };
            await vm.OpenAsync(Chat("c"));
            Check(vm.ShowInitialLoading && vm.StatusIsAdvisory);
            await Task.Delay(Grace * 2);
            Check(!vm.ShowInitialLoading && !vm.StatusIsAdvisory && vm.Status == "Offline");
        });
        await Test("Clearing chats discards a late response after a credential change", async () =>
        {
            var delayed = new TaskCompletionSource<Page<ChatSummary>>();
            using var vm = new ChatListViewModel(new Reader { Chats = _ => delayed.Task });
            var loading = vm.RefreshCommand.ExecuteAsync(null);
            vm.Clear();
            delayed.SetResult(new([Chat("old-account")], false, null, null));
            await loading;
            Check(vm.Chats.Count == 0 && !vm.IsBusy);
        });
        Console.WriteLine($"{count} messaging checks passed.");
    }
    private static void Check(bool condition) { if (!condition) throw new Exception("Messaging assertion failed"); }
    private static async Task<Exception?> Record(Func<Task> action)
    {
        try { await action(); return null; }
        catch (Exception ex) { return ex; }
    }
    // Background recovery runs on its own schedule; wait for its outcome instead of sleeping a fixed time.
    private static async Task<bool> Eventually(Func<bool> condition)
    {
        for (var deadline = DateTimeOffset.UtcNow.AddSeconds(5); DateTimeOffset.UtcNow < deadline; await Task.Delay(20))
            if (condition()) return true;
        return condition();
    }
    private static Page<ChatMessage> Page(params ChatMessage[] messages) => new(messages, false, null, null);
    private static ChatSummary Chat(string id) => new(id, "account", id, "Network", "single", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
    private static ChatMessage Message(string id, string chatId) => new(id, chatId, "sender", "Sender", DateTimeOffset.Parse("2026-09-09T12:00:00Z"), id, "Text", "TEXT", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
    private sealed class Reader : IChatReader, IMessageSender
    {
        public Func<string?, Task<Page<ChatSummary>>> Chats { get; init; } = _ => Task.FromResult(new Page<ChatSummary>([], false, null, null));
        public Func<string, string?, Task<Page<ChatMessage>>> Messages { get; init; } = (_, _) => Task.FromResult(Page());
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Chats(olderThan);
        public Func<string, Task<ChatSummary>> Chat { get; init; } = id => Task.FromResult(MessagingChecks.Chat(id));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Chat(chatId);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Messages(chatId, olderThan);
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(false, "Synthetic reader"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Func<string, string, Task<ChatMessage>> Resolve { get; init; } = (chatId, messageId) => Task.FromResult(Message(messageId, chatId));
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Resolve(chatId, messageId);
    }
}
