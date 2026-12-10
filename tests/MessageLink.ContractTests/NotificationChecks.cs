using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

internal static class NotificationChecks
{
    public static async Task RunAsync()
    {
        var passed = 0;
        async Task Test(string name, Func<Task> test) { await test(); passed++; Console.WriteLine("PASS " + name); }
        await Test("A conversation that left the list takes its notifications with it, from before a restart too; another's, and a reminder, stay", async () =>
        {
            var fixture = await Fixture.CreateAsync();
            var shown = new NotificationRecord("shown", "profile", "gone", "message", DateTimeOffset.UtcNow, true, true);
            fixture.Store.Record = shown;
            var observer = new NotificationObserver(fixture.Backend, fixture.Backend, fixture.Backend, fixture.Tokens, fixture.Store, fixture.Presenter, new())
            { LiveIds = () => Task.FromResult<IReadOnlyCollection<string>?>(["shown"]) };
            await observer.ObserveAsync(new(RealtimeKind.ChatDeleted, "another"), default);
            if (fixture.Presenter.Removed.Count != 0) throw new Exception("another conversation's notification went");
            fixture.Store.Record = shown with { IsReminder = true };
            await observer.ObserveAsync(new(RealtimeKind.ChatDeleted, "gone"), default);
            if (fixture.Presenter.Removed.Count != 0) throw new Exception("a reminder went with its conversation");
            fixture.Store.Record = shown;
            await observer.ObserveAsync(new(RealtimeKind.ChatDeleted, "gone"), default);
            if (fixture.Presenter.Removed.SequenceEqual(["shown"]) is false) throw new Exception("the notification stayed");
            await observer.ObserveAsync(new(RealtimeKind.ChatDeleted, null, Ids: ["gone"]), default);
            if (fixture.Presenter.Removed.Count != 2) throw new Exception("a change naming several conversations took nothing");
        });
        await Test("Finding 6: a delayed arrival already covered by another device's read watermark never notifies or marks read", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = null;
            var observer = new NotificationObserver(fixture.Backend, fixture.Backend, fixture.Backend, fixture.Tokens, fixture.Store, fixture.Presenter,
                new() { RequireUnreadSnapshot = false });
            await observer.ObserveAsync(new(RealtimeKind.Connected), default);
            var arrival = DateTimeOffset.UtcNow.AddSeconds(1);
            fixture.Backend.Message = fixture.Backend.Message with { Timestamp = arrival };
            // The arrival was queued on B; A read it before B resolved the event. Use the app's direct-notification
            // setting, which intentionally accepts message-before-unread ordering, so zero unread alone must not be the
            // gate.
            fixture.Backend.Chat = fixture.Backend.Chat with { ReadUpTo = arrival, UnreadCount = 0 };
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"], IsNewMessage: true), default);
            Check(fixture.Presenter.Shown == 0 && fixture.Store.Record is null && fixture.Backend.Reads == 0 && fixture.Backend.Sends == 0);
            // A newer unread message does not make the covered arrival new again, and itself still notifies.
            fixture.Backend.Chat = fixture.Backend.Chat with { UnreadCount = 1 };
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"], IsNewMessage: true), default);
            Check(fixture.Presenter.Shown == 0);
            fixture.Backend.Message = fixture.Backend.Message with { Id = "newer", Timestamp = arrival.AddSeconds(1) };
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["newer"], IsNewMessage: true), default);
            Check(fixture.Presenter.Shown == 1 && fixture.Backend.Reads == 0 && fixture.Backend.Sends == 0);
        });
        // The summary read before resolution says unread, the message is read on the phone while it resolves, and the
        // stale summary must not let the notification through.
        await Test("A message read on another device while it resolves never notifies, sends or marks read", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = null;
            var observer = new NotificationObserver(fixture.Backend, fixture.Backend, fixture.Backend, fixture.Tokens, fixture.Store, fixture.Presenter, new());
            await observer.ObserveAsync(new(RealtimeKind.Connected), default);
            var arrival = DateTimeOffset.UtcNow.AddSeconds(1);
            fixture.Backend.Message = fixture.Backend.Message with { Timestamp = arrival };
            fixture.Backend.BeforeResolve = () => fixture.Backend.Chat = fixture.Backend.Chat with { ReadUpTo = arrival };
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"], IsNewMessage: true), default);
            Check(fixture.Presenter.Shown == 0 && fixture.Backend.Reads == 0 && fixture.Backend.Sends == 0);
            // The same arrival with the watermark left behind it is shown: the recheck is what held the first back.
            fixture.Backend.BeforeResolve = null;
            fixture.Backend.Chat = fixture.Backend.Chat with { ReadUpTo = null };
            // This store holds one record whatever its id, and the read arrival's identity was claimed before the
            // recheck.
            fixture.Store.Record = null;
            fixture.Backend.Message = fixture.Backend.Message with { Id = "unread", Timestamp = arrival.AddSeconds(1) };
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["unread"], IsNewMessage: true), default);
            Check(fixture.Presenter.Shown == 1 && fixture.Backend.Reads == 0 && fixture.Backend.Sends == 0);
        });
        await Test("Windows builder semicolon arguments dispatch a synthetic reply", async () =>
        {
            var fixture = await Fixture.CreateAsync();
            var parsed = MessageLink.App.Services.NotificationActivationArguments.Parse($"action=reply;id={fixture.Id}");
            Check(parsed.Action == "reply" && parsed.Id == fixture.Id);
            await fixture.Router.HandleAsync(parsed.Id!, parsed.Action!, "parser regression");
            Check(fixture.Backend.Sends == 1);
            foreach (var action in new[] { "open", "read" })
                Check(MessageLink.App.Services.NotificationActivationArguments.Parse($"id={fixture.Id};action={action}").Action == action);
            foreach (var invalid in new[] { $"action=reply&id={fixture.Id}", "action=reply;action=read", $"action=reply;id={fixture.Id};extra=true", "action=reply;id=invalid" })
                Check(MessageLink.App.Services.NotificationActivationArguments.Parse(invalid).Action is null);
        });
        await Test("Notification reply persists a claim without text and submits only once", async () =>
        {
            var fixture = await Fixture.CreateAsync();
            fixture.Backend.BeforeSend = () => Check(fixture.Store.Record?.ReplyState == NotificationActionState.Working && fixture.Store.Record.ReplyText is null);
            await fixture.Router.HandleAsync(fixture.Id, "reply", "reply\nline 2");
            await fixture.Router.HandleAsync(fixture.Id, "reply", "duplicate");
            Check(fixture.Backend.Sends == 1 && fixture.Store.Record?.ReplyState == NotificationActionState.Accepted && fixture.Store.Record.PendingId == "pending");
        });
        await Test("Concurrent notification activations claim once", async () =>
        {
            var fixture = await Fixture.CreateAsync();
            await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => fixture.Router.HandleAsync(fixture.Id, "reply", "reply")));
            Check(fixture.Backend.Sends == 1);
        });
        foreach (var unknown in new[] { true, false })
            await Test(unknown ? "Uncertain inline reply does not retain text or retry" : "Rejected inline reply does not retain text or retry", async () =>
            {
                var fixture = await Fixture.CreateAsync();
                fixture.Backend.BeforeSend = () => throw new SendException(unknown, $"Fixture");
                await fixture.Router.HandleAsync(fixture.Id, "reply", "saved reply");
                await fixture.Router.HandleAsync(fixture.Id, "reply", "duplicate");
                Check(fixture.Backend.Sends == 1 && fixture.Store.Record is { ReplyText: null } record &&
                    record.ReplyState == (unknown ? NotificationActionState.Unknown : NotificationActionState.Failed));
            });
        await Test("An inline reply that went with no receipt to read is accepted, never not sent", async () =>
        {
            var fixture = await Fixture.CreateAsync();
            fixture.Backend.BeforeSend = () => throw new SendException(false, $"Fixture") { Done = true };
            var asked = 0;
            fixture.Router.KeepNotSentWords = (_, _) => { asked++; return Task.FromResult(true); };
            await fixture.Router.HandleAsync(fixture.Id, "reply", "saved reply");
            await fixture.Router.HandleAsync(fixture.Id, "reply", "duplicate");
            Check(fixture.Backend.Sends == 1 && asked == 0 && fixture.Store.Record is { ReplyState: NotificationActionState.Accepted, ReplyText: null });
        });
        await Test("Reply words go to the draft only when certainly not sent, and the toast says so", async () =>
        {
            foreach (var (unknown, kept) in new[] { (false, true), (false, false), (true, true) })
            {
                var fixture = await Fixture.CreateAsync();
                fixture.Backend.BeforeSend = () => throw new SendException(unknown, $"Fixture");
                var asked = new List<(string, string)>();
                var router = fixture.Router;
                router.KeepNotSentWords = (chatId, words) => { asked.Add((chatId, words)); return Task.FromResult(kept); };
                await router.HandleAsync(fixture.Id, "reply", "saved reply");
                if (!(unknown ? asked.Count == 0 : asked.SequenceEqual([(fixture.Store.Record!.ChatId, "saved reply")]))) throw new Exception($"asked {asked.Count} unknown {unknown} state {fixture.Store.Record!.ReplyState} result {fixture.Presenter.LastResult}");
                if (fixture.Presenter.LastResult?.Contains("Your words are in its draft", StringComparison.Ordinal) != (!unknown && kept)) throw new Exception($"said {fixture.Presenter.LastResult} unknown {unknown} kept {kept}");
            }
        });
        await Test("Interrupted Working claim prevents a cold-launch duplicate", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = fixture.Store.Record! with { ReplyState = NotificationActionState.Working, ReplyText = "saved" };
            await fixture.Router.HandleAsync(fixture.Id, "reply", "retry");
            Check(fixture.Backend.Sends == 0 && fixture.Store.Record.ReplyText is null);
        });
        await Test("Replaced credential rejects stale notification actions", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Tokens.Value = "changed";
            await fixture.Router.HandleAsync(fixture.Id, "reply", "reply");
            Check(fixture.Backend.Sends == 0 && await fixture.Router.OpenAsync(fixture.Id) is null);
        });
        await Test("Expired notification cannot mutate but saved text can still be reviewed", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = fixture.Store.Record! with { CreatedAt = DateTimeOffset.UtcNow.AddDays(-8) };
            await fixture.Router.HandleAsync(fixture.Id, "reply", "reply");
            Check(fixture.Backend.Sends == 0 && await fixture.Router.OpenAsync(fixture.Id) is not null);
        });
        await Test("OpenAsync checks account scope once when nothing resolves, and rechecks after resolving a pending reply", async () =>
        {
            var f = await Fixture.CreateAsync();
            var opened = await f.Router.OpenAsync(f.Id);
            Check(opened is not null && f.Scopes.ChatLookups == 1);

            f.Scopes.ChatLookups = 0;
            f.Store.Record = f.Store.Record! with { ReplyState = NotificationActionState.Accepted, PendingId = "pending" };
            f.Scopes.ChatScopes.Enqueue("synthetic-owner");
            f.Scopes.ChatScopes.Enqueue("switched-owner");
            Check(await f.Router.OpenAsync(f.Id) is null && f.Scopes.ChatLookups == 2);
        });
        await Test("NotificationAccountScope resolves a locally known chat without GetChatAsync and falls back on account mismatch", async () =>
        {
            var backend = new Backend();
            var chatReads = 0;
            var chat = backend.Chat with { Id = "messenger:42", AccountId = "messenger", Participants = [new("self-a", "Me", IsSelf: true)] };
            var switched = chat with { Participants = [new("self-b", "Other", IsSelf: true)] };
            backend.Chats[chat.Id] = chat;
            var currentSelf = "self-a";
            Task<string?> Resolve(ChatSummary source)
            {
                var self = source.Participants.FirstOrDefault(p => p.IsSelf == true)?.Id;
                return Task.FromResult<string?>(self == currentSelf ? "messenger:" + currentSelf : null);
            }
            var counting = new CountingChatReader(backend, () => chatReads++);
            ChatSummary? local = chat;
            var scope = new MessageLink.App.Services.NotificationAccountScope(counting, Resolve, id => id == local?.Id ? local : null);

            // Local hit matching current account: zero GetChatAsync calls.
            Check(await scope.ForChatAsync(chat.Id) == "messenger:self-a" && chatReads == 0);

            // Account switched while local cache still holds old row: local resolves to null, falls back to GetChatAsync and returns new owner (rejecting old record).
            currentSelf = "self-b";
            backend.Chats[chat.Id] = switched;
            Check(await scope.ForChatAsync(chat.Id) == "messenger:self-b" && chatReads == 1);

            // Missing locally: falls back to GetChatAsync.
            local = null;
            Check(await scope.ForChatAsync(chat.Id) == "messenger:self-b" && chatReads == 2);
        });
        foreach (var text in new[] { "", "  \n", new string('x', 65537) })
            await Test("Invalid inline reply never submits", async () =>
            {
                var fixture = await Fixture.CreateAsync(); await fixture.Router.HandleAsync(fixture.Id, "reply", text);
                Check(fixture.Backend.Sends == 0);
            });
        await Test("Mark read uses original message and remains distinct from reply", async () =>
        {
            var fixture = await Fixture.CreateAsync();
            await fixture.Router.HandleAsync(fixture.Id, "read", null);
            await fixture.Router.HandleAsync(fixture.Id, "read", null);
            await fixture.Router.HandleAsync(fixture.Id, "reply", "reply");
            Check(fixture.Backend.Reads == 1 && fixture.Backend.ReadMessage == "m" && fixture.Backend.Sends == 1);
        });
        await Test("Mark read rechecks its current capability before changing the owning source", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Backend.CanRead = false;
            await fixture.Router.HandleAsync(fixture.Id, "read", null);
            Check(fixture.Backend.Reads == 0 && fixture.Presenter.LastResult?.Contains("Mark read") == true);
        });
        await Test("Notification mute is local, refreshes the list and rejects stale account actions", async () =>
        {
            var fixture = await Fixture.CreateAsync();
            var router = fixture.Router; var muted = "";
            router.Muted += (_, id) => muted = id;
            var parsed = MessageLink.App.Services.NotificationActivationArguments.Parse($"action=mute;id={fixture.Id}");
            Check(parsed.Action == "mute");
            await router.HandleAsync(fixture.Id, "mute", null);
            Check(fixture.Local.Muted && fixture.Local.Writes == 1 && muted == "c" && fixture.Backend.Sends == 0 && fixture.Backend.Reads == 0);
            fixture.Tokens.Value = "another-profile";
            await router.HandleAsync(fixture.Id, "mute", null);
            Check(fixture.Local.Writes == 1);
        });
        foreach (var action in new[] { "read", "reply", "mute", "snooze" })
            await Test($"Replacing a secondary account blocks stale notification {action} with the Google profile unchanged", async () =>
            {
                var f = await Fixture.CreateAsync();
                f.Scopes.Scope = "different-secondary-owner";
                await f.Router.HandleAsync(f.Id, action, "Synthetic reply");
                Check(f.Backend.Reads == 0 && f.Backend.Sends == 0 && f.Local.Writes == 0 && f.Snoozes.Writes == 0);
                Check(await f.Router.OpenAsync(f.Id) is null);
            });
        await Test("Old unscoped notifications cannot act on a current verified account", async () =>
        {
            var f = await Fixture.CreateAsync(); f.Store.Record = f.Store.Record! with { SourceScope = null };
            await f.Router.HandleAsync(f.Id, "read", null);
            Check(f.Backend.Reads == 0 && await f.Router.OpenAsync(f.Id) is null);
        });
        await Test("An account changed during notification lookup cannot stamp old content with the new owner", async () =>
        {
            var f = await Fixture.CreateAsync(); f.Store.Record = null;
            f.Backend.Message = f.Backend.Message with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
            var observer = new NotificationObserver(f.Backend, f.Backend, f.Backend, f.Tokens, f.Store, f.Presenter, new(), accountScopes: f.Scopes);
            await observer.ObserveAsync(new(RealtimeKind.Connected), default);
            f.Backend.BeforeResolve = () => f.Scopes.Scope = "replacement-owner";
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"]), default);
            Check(f.Presenter.Shown == 0 && f.Store.Record is null);
        });
        await Test("Synthetic notification mute changes no stored conversation preference", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = fixture.Store.Record! with { IsTest = true };
            await fixture.Router.HandleAsync(fixture.Id, "mute", null);
            Check(fixture.Local.Writes == 0 && fixture.Backend.Sends == 0 && fixture.Backend.Reads == 0);
        });
        await Test("Manually linked sources share a notification group while their actions retain the original service", async () =>
        {
            var f = await Fixture.CreateAsync(); f.Store.Record = null;
            var a = f.Backend.Chat with { Id = "google-direct:a", Network = "Google Messages", Participants = [new("synthetic-a", "Synthetic")] };
            var b = a with { Id = "instagram:b", Network = "Instagram", AccountId = "second" };
            var merges = new MergedConversations(new PrivateState(new MemoryState(), f.Tokens));
            var mergedId = await merges.MergeAsync("Synthetic linked person", [a, b]);
            var observer = new NotificationObserver(f.Backend, f.Backend, f.Backend, f.Tokens, f.Store, f.Presenter, new(), merges);
            await observer.ObserveAsync(new(RealtimeKind.Connected), default);
            f.Backend.Chat = a; f.Backend.Message = f.Backend.Message with { ChatId = a.Id, Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, a.Id, ["m"]), default);
            var first = f.Presenter.Last!; f.Store.Record = null;
            f.Backend.Chat = b; f.Backend.Message = f.Backend.Message with { ChatId = b.Id };
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, b.Id, ["m"]), default);
            var second = f.Presenter.Last!;
            Check(first.Record.GroupId == second.Record.GroupId && first.Record.Id != second.Record.Id);
            Check(first.Title == "Synthetic linked person" && second.Title == first.Title && first.Network == a.Network && second.Network == b.Network);
            Check(first.Record.ChatId == a.Id && second.Record.ChatId == b.Id);
            var router = new NotificationActionRouter(f.Store, f.Tokens, f.Backend, f.Backend, f.Presenter, f.Snoozes, merges, f.Local);
            // Muted for an hour first: the notification's Mute is until turned off, as for one conversation, so the end
            // goes.
            await merges.SetMutedAsync(mergedId, true, DateTimeOffset.UtcNow.AddHours(1));
            await router.HandleAsync(second.Record.Id, "mute", null);
            Check(merges.Find(mergedId) is { Muted: true, MutedUntil: null } && f.Local.Writes == 0 && f.Backend.Reads == 0 && f.Backend.Sends == 0);
        });
        await Test("A conversation added to a merge later joins the merged notification group", async () =>
        {
            var f = await Fixture.CreateAsync(); f.Store.Record = null;
            var a = f.Backend.Chat with { Id = "google-direct:a", Network = "Google Messages", Participants = [new("synthetic-a", "Synthetic")] };
            var b = a with { Id = "messenger:b", Network = "Messenger", AccountId = "second" };
            var c = a with { Id = "instagram:c", Network = "Instagram", AccountId = "third" };
            var merges = new MergedConversations(new PrivateState(new MemoryState(), f.Tokens));
            var mergedId = await merges.MergeAsync("Synthetic linked person", [a, b]);
            var observer = new NotificationObserver(f.Backend, f.Backend, f.Backend, f.Tokens, f.Store, f.Presenter, new(), merges);
            await observer.ObserveAsync(new(RealtimeKind.Connected), default);
            f.Backend.Chat = c; f.Backend.Message = f.Backend.Message with { ChatId = c.Id, Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, c.Id, ["m"]), default);
            var before = f.Presenter.Last!; f.Store.Record = null;
            await merges.AddMembersAsync(mergedId, [c]);
            f.Backend.Chat = a; f.Backend.Message = f.Backend.Message with { Id = "m2", ChatId = a.Id, Timestamp = DateTimeOffset.UtcNow.AddSeconds(2) };
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, a.Id, ["m2"]), default);
            var merged = f.Presenter.Last!; f.Store.Record = null;
            f.Backend.Chat = c; f.Backend.Message = f.Backend.Message with { Id = "m3", ChatId = c.Id, Timestamp = DateTimeOffset.UtcNow.AddSeconds(3) };
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, c.Id, ["m3"]), default);
            var added = f.Presenter.Last!;
            // Before the add it was a conversation of its own; after it, the same group and title as the merged row's.
            Check(before.Record.GroupId != merged.Record.GroupId && added.Record.GroupId == merged.Record.GroupId);
            Check(added.Title == "Synthetic linked person" && added.Network == c.Network && added.Record.ChatId == c.Id);
        });
        await Test("Synthetic Windows test actions never call the messaging backend", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = fixture.Store.Record! with { IsTest = true };
            await fixture.Router.HandleAsync(fixture.Id, "reply", "local test"); await fixture.Router.HandleAsync(fixture.Id, "read", null);
            Check(fixture.Backend.Sends == 0 && fixture.Backend.Reads == 0 && fixture.Store.Record.ReplyState == NotificationActionState.Complete);
        });
        await Test("Opaque identity validation rejects path traversal", async () =>
        {
            var fixture = await Fixture.CreateAsync(); await fixture.Router.HandleAsync("../credentials", "reply", "reply");
            Check(fixture.Backend.Sends == 0);
        });
        foreach (var suppression in new[] { "outgoing", "muted", "read", "active", "focused on another chat", "backfill", "edited", "deleted", "disabled", "snoozed" })
            await Test($"Notification policy suppresses {suppression}", async () =>
            {
                var fixture = await Fixture.CreateAsync(); fixture.Store.Record = null;
                var prefs = new NotificationPreferences { Enabled = suppression != "disabled", WindowFocused = suppression is "active" or "focused on another chat",
                    ActiveChatId = suppression == "focused on another chat" ? "other" : "c" };
                fixture.Backend.Chat = fixture.Backend.Chat with { IsMuted = suppression == "muted", IsArchived = suppression == "archived", UnreadCount = suppression == "read" ? 0 : 1,
                    SnoozedUntil = suppression == "snoozed" ? DateTimeOffset.UtcNow.AddHours(1) : null };
                fixture.Backend.Message = fixture.Backend.Message with { IsOutgoing = suppression == "outgoing", IsDeleted = suppression == "deleted",
                    EditedAt = suppression == "edited" ? DateTimeOffset.UtcNow : null, Timestamp = suppression == "backfill" ? DateTimeOffset.UtcNow.AddDays(-1) : DateTimeOffset.UtcNow.AddSeconds(1) };
                var observer = new NotificationObserver(fixture.Backend, fixture.Backend, fixture.Backend, fixture.Tokens, fixture.Store, fixture.Presenter, prefs);
                await observer.ObserveAsync(new(RealtimeKind.Connected), default);
                await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"]), default);
                Check(fixture.Presenter.Shown == 0);
            });
        await Test("Incoming message creates one native presentation request, duplicate upserts do not alert twice", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = null;
            fixture.Backend.Message = fixture.Backend.Message with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
            var observer = new NotificationObserver(fixture.Backend, fixture.Backend, fixture.Backend, fixture.Tokens, fixture.Store, fixture.Presenter, new());
            await observer.ObserveAsync(new(RealtimeKind.Connected), default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"]), default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"]), default);
            Check(fixture.Presenter.Shown == 1);
        });
        await Test("A provider reconnect suppresses only its own backfill, including individual Voice accounts", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = null;
            fixture.Backend.Chat = fixture.Backend.Chat with { Id = "gvoice:one:c" };
            var observer = new NotificationObserver(fixture.Backend, fixture.Backend, fixture.Backend, fixture.Tokens, fixture.Store, fixture.Presenter, new());
            await observer.ObserveAsync(new(RealtimeKind.Connected, Scope: "gvoice:one:"), default);
            fixture.Backend.Message = fixture.Backend.Message with { ChatId = "gvoice:one:c", Timestamp = DateTimeOffset.UtcNow };
            // Fixed: the next connect must fall after the message's stamp on the real clock, so time has to pass.
            await Task.Delay(10);
            await observer.ObserveAsync(new(RealtimeKind.Connected, Scope: "gvoice:two:"), default);
            await observer.ObserveAsync(new(RealtimeKind.AuthenticationRequired, Scope: "google-direct:"), default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "gvoice:one:c", ["m"], Scope: "gvoice:"), default);
            Check(fixture.Presenter.Shown == 1);
            fixture.Store.Record = null;
            await observer.ObserveAsync(new(RealtimeKind.Connected, Scope: "gvoice:one:"), default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "gvoice:one:c", ["m"], Scope: "gvoice:"), default);
            Check(fixture.Presenter.Shown == 1);
        });
        await Test("Away from the PC, a notification goes to Notification Center without a banner", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = null;
            fixture.Backend.Message = fixture.Backend.Message with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
            var observer = new NotificationObserver(fixture.Backend, fixture.Backend, fixture.Backend, fixture.Tokens, fixture.Store, fixture.Presenter, new() { AwayReason = () => "PC locked" });
            await observer.ObserveAsync(new(RealtimeKind.Connected), default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"]), default);
            Check(fixture.Presenter.Shown == 1 && fixture.Presenter.Last?.Silent == true && observer.DeliverySummary.Contains("silent (PC locked)"));
        });
        await Test("Notification hints show the preview without querying phone send permissions", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = null;
            var backend = new HintBackend();
            backend.Message = backend.Message with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
            var observer = new NotificationObserver(backend, backend, backend, fixture.Tokens, fixture.Store, fixture.Presenter, new());
            await observer.ObserveAsync(new(RealtimeKind.Connected), default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"], true), default);
            Check(fixture.Presenter.Shown == 1 && backend.PermissionChecks == 0);
        });
        await Test("Direct notifications handle message-before-unread ordering and ignore reaction updates", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = null;
            fixture.Backend.Chat = fixture.Backend.Chat with { UnreadCount = 0 };
            fixture.Backend.Message = fixture.Backend.Message with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
            var observer = new NotificationObserver(fixture.Backend, fixture.Backend, fixture.Backend, fixture.Tokens, fixture.Store, fixture.Presenter,
                new NotificationPreferences { RequireUnreadSnapshot = false });
            await observer.ObserveAsync(new(RealtimeKind.Connected), default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged,"c",["m"],false),default);
            Check(fixture.Presenter.Shown == 0);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged,"c",["m"],true),default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged,"c",["m"],true),default);
            Check(fixture.Presenter.Shown == 1);
        });
        await Test("Notification previews decode HTML and preserve complete Unicode text elements", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = null;
            var emoji = "👨‍👩‍👧‍👦";
            fixture.Backend.Message = fixture.Backend.Message with
            {
                Timestamp = DateTimeOffset.UtcNow.AddSeconds(1),
                Text = "<p>" + new string('a', 238) + "&amp;" + emoji + "e\u0301tail</p>"
            };
            var observer = new NotificationObserver(fixture.Backend, fixture.Backend, fixture.Backend, fixture.Tokens, fixture.Store, fixture.Presenter, new());
            await observer.ObserveAsync(new(RealtimeKind.Connected), default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"]), default);
            Check(fixture.Presenter.Last?.Preview == new string('a', 238) + "&" + emoji + "…");
        });
        await Test("Snoozing from a notification holds the conversation and touches no account", async () =>
        {
            var fixture = await Fixture.CreateAsync();
            var parsed = MessageLink.App.Services.NotificationActivationArguments.Parse($"action=snooze;id={fixture.Id}");
            Check(parsed.Action == "snooze" && parsed.Id == fixture.Id);
            await fixture.Router.HandleAsync(parsed.Id!, parsed.Action!, null);
            var until = await fixture.Snoozes.GetAsync(fixture.Store.Record!.Profile, "c");
            Check(until is not null && until - DateTimeOffset.UtcNow > TimeSpan.FromMinutes(55) && until - DateTimeOffset.UtcNow <= NotificationActionRouter.SnoozeDuration);
            Check(fixture.Backend.Sends == 0 && fixture.Backend.Reads == 0);
            Check(fixture.Store.Record.ReplyState == NotificationActionState.None && fixture.Store.Record.ReadState == NotificationActionState.None);
        });
        await Test("Snoozing the Windows test notification changes nothing", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = fixture.Store.Record! with { IsTest = true };
            await fixture.Router.HandleAsync(fixture.Id, "snooze", null);
            Check(fixture.Snoozes.Writes == 0 && fixture.Backend.Sends == 0 && fixture.Backend.Reads == 0);
        });
        await Test("A snooze reminder covers what is unread when it fires, not what was snoozed", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = null;
            var newer = fixture.Backend.Message with { Id = "newer", Text = "Arrived while snoozed" };
            fixture.Backend.Chat = fixture.Backend.Chat with { UnreadCount = 3, Preview = newer };
            var observer = new NotificationObserver(fixture.Backend, fixture.Backend, fixture.Backend, fixture.Tokens, fixture.Store, fixture.Presenter, new());
            Check(await observer.RemindAsync(fixture.Backend.Chat, DateTimeOffset.UtcNow));
            Check(fixture.Presenter.Shown == 1 && fixture.Presenter.Last?.Preview == "Arrived while snoozed");
            // Its own identity, so the reminder is not swallowed as a repeat of the notification already shown.
            Check(fixture.Store.Record!.MessageId == "newer" && fixture.Store.Record.Id != fixture.Id);
            Check(fixture.Presenter.Last?.Attribution == "Snoozed reminder · 3 unread" && observer.DeliverySummary.Contains("reminder banner"));
        });
        await Test("A snooze reminder already shown is not shown again after a restart because a newer message arrived", async () =>
        {
            // The app closed after showing it and before ending the snooze: on the next start the same snooze is due again,
            // and the newest message (an Instagram row's preview, whose id names its message) is another one by then.
            var fixture = await Fixture.CreateAsync();
            var store = new MappedStore();
            var until = DateTimeOffset.UtcNow.AddMinutes(-1);
            NotificationObserver Started() => new(fixture.Backend, fixture.Backend, fixture.Backend, fixture.Tokens, store, fixture.Presenter, new(), null, fixture.Scopes);
            fixture.Backend.Chat = fixture.Backend.Chat with { UnreadCount = 1, Preview = fixture.Backend.Message with { Id = "c:preview:first" } };
            Check(await Started().RemindAsync(fixture.Backend.Chat, until));
            fixture.Backend.Chat = fixture.Backend.Chat with { UnreadCount = 2, Preview = fixture.Backend.Message with { Id = "c:preview:second" } };
            Check(!await Started().RemindAsync(fixture.Backend.Chat, until) && fixture.Presenter.Shown == 1);
            // Nor when the newest message is another account's (a merged conversation's other member).
            fixture.Scopes.Scope = "synthetic-other-owner";
            Check(!await Started().RemindAsync(fixture.Backend.Chat, until) && fixture.Presenter.Shown == 1);
            // A second snooze of the conversation is reminded a second time.
            Check(await Started().RemindAsync(fixture.Backend.Chat, until.AddHours(1)) && fixture.Presenter.Shown == 2);
        });
        await Test("A conversation read before its moment is never reminded", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = null;
            fixture.Backend.Chat = fixture.Backend.Chat with { UnreadCount = 0, Preview = fixture.Backend.Message };
            var observer = new NotificationObserver(fixture.Backend, fixture.Backend, fixture.Backend, fixture.Tokens, fixture.Store, fixture.Presenter, new());
            Check(!await observer.RemindAsync(fixture.Backend.Chat, DateTimeOffset.UtcNow) && fixture.Presenter.Shown == 0);
        });
        await Test("A reminder owed while the app was closed is delivered late, then spent", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = null;
            fixture.Backend.Chat = fixture.Backend.Chat with { UnreadCount = 1, Preview = fixture.Backend.Message };
            var profile = (await NotificationIdentity.ProfileAsync(fixture.Tokens))!;
            await fixture.Snoozes.SetAsync(profile, "c", DateTimeOffset.UtcNow.AddHours(-2));
            var observer = new NotificationObserver(fixture.Backend, fixture.Backend, fixture.Backend, fixture.Tokens, fixture.Store, fixture.Presenter, new());
            var service = new NotificationSnoozeService(fixture.Snoozes, fixture.Backend, observer, fixture.Tokens);
            var cleared = "";
            service.Cleared += (_, id) => cleared = id;
            Check(await service.DeliverDueAsync() == 1 && fixture.Presenter.Shown == 1 && cleared == "c");
            // Spent: the conversation goes back to notifying normally rather than waiting on the same moment again.
            Check(await fixture.Snoozes.GetAsync(profile, "c") is null && service.Summary.Contains("No conversations are snoozed"));
            Check(await service.DeliverDueAsync() == 0 && fixture.Presenter.Shown == 1);
        });
        await Test("A reminder whose account is not known yet keeps the snooze and is raised once it is", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = null;
            fixture.Backend.Chat = fixture.Backend.Chat with { UnreadCount = 1, Preview = fixture.Backend.Message };
            var profile = (await NotificationIdentity.ProfileAsync(fixture.Tokens))!;
            await fixture.Snoozes.SetAsync(profile, "c", DateTimeOffset.UtcNow.AddMinutes(-1));
            var observer = new NotificationObserver(fixture.Backend, fixture.Backend, fixture.Backend, fixture.Tokens, fixture.Store, fixture.Presenter, new(), accountScopes: fixture.Scopes);
            var service = new NotificationSnoozeService(fixture.Snoozes, fixture.Backend, observer, fixture.Tokens);
            // As in the seconds after a start, before the server lists the account's saved scope.
            fixture.Scopes.Scope = null;
            Check(await service.DeliverDueAsync() == 0 && fixture.Presenter.Shown == 0 && await fixture.Snoozes.GetAsync(profile, "c") is not null);
            fixture.Scopes.Scope = "synthetic-owner";
            // Known when the reminder starts, then not after the action lookups: tried again, not ended.
            fixture.Scopes.ChatScopes.Enqueue("synthetic-owner"); fixture.Scopes.ChatScopes.Enqueue(null);
            Check(await service.DeliverDueAsync() == 0 && fixture.Presenter.Shown == 0 && await fixture.Snoozes.GetAsync(profile, "c") is not null);
            Check(await service.DeliverDueAsync() == 1 && fixture.Presenter.Shown == 1 && await fixture.Snoozes.GetAsync(profile, "c") is null);
        });
        await Test("Unread repeats are opt-in and reuse the original notification action identity", async () =>
        {
            var f = await Fixture.CreateAsync(); f.Store.Record = null;
            var clock = new ManualClock(DateTimeOffset.UtcNow);
            var preferences = new NotificationPreferences();
            var observer = new NotificationObserver(f.Backend, f.Backend, f.Backend, f.Tokens, f.Store, f.Presenter, preferences);
            using var repeats = new NotificationRepeatService(observer, f.Backend, f.Backend, f.Tokens, f.Store, f.Presenter, preferences, clock: clock);
            await observer.ObserveAsync(new(RealtimeKind.Connected), default);
            f.Backend.Message = f.Backend.Message with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"]), default);
            clock.Advance(TimeSpan.FromMinutes(15)); Check(await repeats.DeliverDueAsync() == 0 && f.Presenter.Shown == 1);
            preferences.RepeatInterval = TimeSpan.FromMinutes(15); f.Store.Record = null;
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"]), default);
            var original = f.Presenter.Last!.Record;
            Check(await repeats.DeliverDueAsync() == 0);
            clock.Advance(TimeSpan.FromMinutes(15)); Check(await repeats.DeliverDueAsync() == 1);
            Check(f.Presenter.Last is { IsRepeat: true, Attribution: "Still unread" } && f.Presenter.Last.Record == original);
            Check(f.Backend.Reads == 0 && f.Backend.Sends == 0);
        });
        foreach (var reason in new[] { "read", "muted", "archived", "spam", "snoozed", "focused", "away", "quiet", "profile", "source-account", "disabled", "reply", "read-action", "deleted" })
            await Test($"Unread repeats respect {reason} and never change account state", async () =>
            {
                var f = await Fixture.CreateAsync(); f.Store.Record = null;
                var clock = new ManualClock(DateTimeOffset.UtcNow);
                var preferences = new NotificationPreferences { RepeatInterval = TimeSpan.FromMinutes(15) };
                var observer = new NotificationObserver(f.Backend, f.Backend, f.Backend, f.Tokens, f.Store, f.Presenter, preferences, accountScopes: f.Scopes);
                using var repeats = new NotificationRepeatService(observer, f.Backend, f.Backend, f.Tokens, f.Store, f.Presenter, preferences, clock: clock, accountScopes: f.Scopes);
                await observer.ObserveAsync(new(RealtimeKind.Connected), default);
                f.Backend.Message = f.Backend.Message with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
                await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"]), default);
                Check(f.Presenter.Shown == 1);
                f.Backend.Chat = f.Backend.Chat with
                {
                    UnreadCount = reason == "read" ? 0 : 1, IsMuted = reason == "muted", IsArchived = reason == "archived", IsSpam = reason == "spam",
                    SnoozedUntil = reason == "snoozed" ? clock.GetUtcNow().AddHours(1) : null
                };
                preferences.WindowFocused = reason == "focused";
                if (reason == "away") preferences.AwayReason = () => "locked";
                if (reason == "quiet") preferences.WindowsBannerState = () => "presentation";
                if (reason == "profile") f.Tokens.Value = "changed";
                if (reason == "source-account") f.Scopes.Scope = "changed-secondary-owner";
                if (reason == "disabled") preferences.RepeatInterval = null;
                if (reason == "reply") f.Store.Record = f.Store.Record! with { ReplyState = NotificationActionState.Accepted };
                if (reason == "read-action") f.Store.Record = f.Store.Record! with { ReadState = NotificationActionState.Complete };
                if (reason == "deleted") f.Backend.Message = f.Backend.Message with { IsDeleted = true };
                clock.Advance(TimeSpan.FromMinutes(15)); Check(await repeats.DeliverDueAsync() == 0 && f.Presenter.Shown == 1 && f.Backend.Reads == 0 && f.Backend.Sends == 0);
            });
        await Test("Reading the newest linked source still repeats an older unread source once per person", async () =>
        {
            var f = await Fixture.CreateAsync();
            var store = new MappedStore(); var clock = new ManualClock(DateTimeOffset.UtcNow);
            var preferences = new NotificationPreferences { RepeatInterval = TimeSpan.FromMinutes(15) };
            var a = f.Backend.Chat with { Id = "messenger:a", Network = "Messenger", Participants = [new("synthetic-a", "Synthetic")] };
            var b = a with { Id = "instagram:b", Network = "Instagram", AccountId = "second" };
            var merges = new MergedConversations(new PrivateState(new MemoryState(), f.Tokens));
            await merges.MergeAsync("Synthetic linked person", [a, b]);
            f.Backend.Chats[a.Id] = a; f.Backend.Chats[b.Id] = b;
            f.Backend.Messages[(a.Id, "m")] = f.Backend.Message with { ChatId = a.Id, Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
            f.Backend.Messages[(b.Id, "m")] = f.Backend.Message with { ChatId = b.Id, Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
            var observer = new NotificationObserver(f.Backend, f.Backend, f.Backend, f.Tokens, store, f.Presenter, preferences, merges, f.Scopes);
            using var repeats = new NotificationRepeatService(observer, f.Backend, f.Backend, f.Tokens, store, f.Presenter, preferences, merges, clock, f.Scopes);
            await observer.ObserveAsync(new(RealtimeKind.Connected), default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, a.Id, ["m"]), default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, b.Id, ["m"]), default);
            clock.Advance(TimeSpan.FromMinutes(15)); Check(await repeats.DeliverDueAsync() == 1);
            f.Backend.Chats[b.Id] = b with { UnreadCount = 0 };
            clock.Advance(TimeSpan.FromMinutes(15)); Check(await repeats.DeliverDueAsync() == 1 && f.Presenter.Last!.Record.ChatId == a.Id);
            f.Backend.Chats[a.Id] = a with { UnreadCount = 0 };
            clock.Advance(TimeSpan.FromMinutes(15)); Check(await repeats.DeliverDueAsync() == 0);
            Check(f.Backend.Reads == 0 && f.Backend.Sends == 0);
        });
        foreach (var lapsed in new[] { true, false })
            await Test($"A merged conversation's timed mute {(lapsed ? "that has ended lets repeats resume" : "still to end holds them")}", async () =>
            {
                var f = await Fixture.CreateAsync();
                var store = new MappedStore(); var clock = new ManualClock(DateTimeOffset.UtcNow);
                var preferences = new NotificationPreferences { RepeatInterval = TimeSpan.FromMinutes(15) };
                var a = f.Backend.Chat with { Id = "messenger:a", Network = "Messenger", Participants = [new("synthetic-a", "Synthetic")] };
                var b = a with { Id = "instagram:b", Network = "Instagram", AccountId = "second" };
                var merges = new MergedConversations(new PrivateState(new MemoryState(), f.Tokens));
                var mergedId = await merges.MergeAsync("Synthetic linked person", [a, b]);
                f.Backend.Chats[a.Id] = a; f.Backend.Chats[b.Id] = b;
                f.Backend.Messages[(a.Id, "m")] = f.Backend.Message with { ChatId = a.Id, Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
                var observer = new NotificationObserver(f.Backend, f.Backend, f.Backend, f.Tokens, store, f.Presenter, preferences, merges, f.Scopes);
                using var repeats = new NotificationRepeatService(observer, f.Backend, f.Backend, f.Tokens, store, f.Presenter, preferences, merges, clock, f.Scopes);
                await observer.ObserveAsync(new(RealtimeKind.Connected), default);
                await observer.ObserveAsync(new(RealtimeKind.MessageChanged, a.Id, ["m"]), default);
                Check(f.Presenter.Shown == 1);
                // Muted for five minutes or an hour; the repeat comes due fifteen minutes on. The group still says
                // Muted once its five minutes are up, since nothing has changed it since.
                await merges.SetMutedAsync(mergedId, true, DateTimeOffset.UtcNow + (lapsed ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(1)));
                clock.Advance(TimeSpan.FromMinutes(15));
                Check(merges.Find(mergedId) is { Muted: true } && await repeats.DeliverDueAsync() == (lapsed ? 1 : 0) && f.Presenter.Shown == (lapsed ? 2 : 1));
                Check(f.Backend.Reads == 0 && f.Backend.Sends == 0);
            });
        await Test("A snooze that has not come due is left alone", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = null;
            fixture.Backend.Chat = fixture.Backend.Chat with { UnreadCount = 1, Preview = fixture.Backend.Message };
            var profile = (await NotificationIdentity.ProfileAsync(fixture.Tokens))!;
            await fixture.Snoozes.SetAsync(profile, "c", DateTimeOffset.UtcNow.AddHours(1));
            var observer = new NotificationObserver(fixture.Backend, fixture.Backend, fixture.Backend, fixture.Tokens, fixture.Store, fixture.Presenter, new());
            var service = new NotificationSnoozeService(fixture.Snoozes, fixture.Backend, observer, fixture.Tokens);
            Check(await service.DeliverDueAsync() == 0 && fixture.Presenter.Shown == 0);
            Check(await fixture.Snoozes.GetAsync(profile, "c") is not null && service.Summary.Contains("1 conversation snoozed until"));
        });
        await Test("A snooze belonging to another connection is neither delivered nor deleted", async () =>
        {
            var fixture = await Fixture.CreateAsync(); fixture.Store.Record = null;
            fixture.Backend.Chat = fixture.Backend.Chat with { UnreadCount = 1, Preview = fixture.Backend.Message };
            await fixture.Snoozes.SetAsync("another profile", "c", DateTimeOffset.UtcNow.AddHours(-1));
            var observer = new NotificationObserver(fixture.Backend, fixture.Backend, fixture.Backend, fixture.Tokens, fixture.Store, fixture.Presenter, new());
            var service = new NotificationSnoozeService(fixture.Snoozes, fixture.Backend, observer, fixture.Tokens);
            Check(await service.DeliverDueAsync() == 0 && fixture.Presenter.Shown == 0);
            Check(await fixture.Snoozes.GetAsync("another profile", "c") is not null);
        });
        await Test("Menu snooze choices are ordered, in the future, and name the moment they land on", () =>
        {
            foreach (var now in new[] { new DateTimeOffset(2026, 9, 20, 9, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 9, 20, 23, 30, 0, TimeSpan.Zero) })
            {
                var choices = SnoozeOptions.For(now).ToArray();
                Check(choices.Length == 4 && choices.All(choice => choice.Until > now && choice.Text.Length > 0));
                Check(choices.Zip(choices.Skip(1)).All(pair => pair.Second.Until > pair.First.Until));
                // Remind me's wording says when it comes back, not how long it is quiet (Mute's "For" and "Until").
                Check(choices[0].Text == "In 30 minutes" && choices[1].Text == "In 1 hour" && choices[2].Text == "In 3 hours" &&
                    choices[3].Text.StartsWith("At ", StringComparison.Ordinal) && choices.All(choice => !choice.Text.StartsWith("For ") && !choice.Text.StartsWith("Until ")));
                Check(choices[0].Until == now.AddMinutes(30) && choices[1].Until == now.AddHours(1) && choices[2].Until == now.AddHours(3));
            }
            return Task.CompletedTask;
        });
        // The client's link to its host drops while the host keeps running (RealtimeFeedProxy says so with ClientLink).
        // A message that arrived at the host meanwhile is replayed on reconnecting and is news; the cutoff only moves
        // when the feed could not resume, or the outage was long.
        await Test("A lost link to the host does not move the notification cutoff, so what its replay brings is shown once", async () =>
        {
            var f = await Fixture.CreateAsync(); f.Store.Record = null;
            var observer = new NotificationObserver(f.Backend, f.Backend, f.Backend, f.Tokens, f.Store, f.Presenter, new());
            await observer.ObserveAsync(new(RealtimeKind.Connected), default);
            // Fixed: the message must be stamped later than the connect on the real clock, so time has to pass.
            await Task.Delay(20);
            f.Backend.Message = f.Backend.Message with { Timestamp = DateTimeOffset.UtcNow };
            // Fixed: the replay window is real time, so the message has to age in it.
            await Task.Delay(20);
            await observer.ObserveAsync(new(RealtimeKind.Disconnected, ClientLink: true), default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"], true), default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"], true), default);
            Check(f.Presenter.Shown == 1);
        });
        // A laptop that slept notices its lost link only on waking and reconnects seconds later, so the outage it can measure is
        // short however long it slept. What the replay brings is judged by when the server received it instead.
        await Test("A replayed message the server had long ago is not shown, one from minutes ago is shown without a banner, and a live one with one", async () =>
        {
            foreach (var (minutesAgo, shown, silent) in new[] { (11, false, false), (5, true, true), (0, true, false) })
            {
                var f = await Fixture.CreateAsync(); f.Store.Record = null;
                var observer = new NotificationObserver(f.Backend, f.Backend, f.Backend, f.Tokens, f.Store, f.Presenter, new());
                await observer.ObserveAsync(new(RealtimeKind.Connected), default);
                // Fixed: the message must be stamped later than the connect on the real clock, so time has to pass.
                await Task.Delay(20);
                f.Backend.Message = f.Backend.Message with { Timestamp = DateTimeOffset.UtcNow };
                await observer.ObserveAsync(new(RealtimeKind.Disconnected, ClientLink: true), default);
                await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"], true, DateTimeOffset.UtcNow.AddMinutes(-minutesAgo)), default);
                Check(f.Presenter.Shown == (shown ? 1 : 0) && (!shown || f.Presenter.Last?.Silent == silent));
                Check(minutesAgo switch
                {
                    11 => observer.DeliverySummary.Contains("not shown (arrived 11 min ago)"),
                    5 => observer.DeliverySummary.Contains("silent (caught up 5 min late)"),
                    _ => observer.DeliverySummary.Contains("banner"),
                });
            }
        });
        await Test("A provider's own disconnect and a resync after the gap still keep a backlog from toasting", async () =>
        {
            foreach (var how in new[] { "provider", "resync" })
            {
                var f = await Fixture.CreateAsync(); f.Store.Record = null;
                var observer = new NotificationObserver(f.Backend, f.Backend, f.Backend, f.Tokens, f.Store, f.Presenter, new());
                await observer.ObserveAsync(new(RealtimeKind.Connected), default);
                // Fixed: the message must be stamped later than the connect on the real clock, so time has to pass.
                await Task.Delay(20);
                f.Backend.Message = f.Backend.Message with { Timestamp = DateTimeOffset.UtcNow };
                // Fixed: the replay window is real time, so the message has to age in it.
                await Task.Delay(20);
                switch (how)
                {
                    case "provider": await observer.ObserveAsync(new(RealtimeKind.Disconnected), default); break;
                    default:
                        await observer.ObserveAsync(new(RealtimeKind.Disconnected, ClientLink: true), default);
                        await observer.ObserveAsync(new(RealtimeKind.ResyncRequired), default);
                        break;
                }
                await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"], true), default);
                Check(f.Presenter.Shown == 0);
            }
        });
        // The cursor of a resumed feed moves past an event once the client has handled it, but its notification is
        // looked up apart from that: a lookup the lost connection failed has to be done again, or it is a notification
        // that never comes.
        await Test("A notification lookup the lost connection failed is retried when it is back, shown once, and given up on when it stays down or is stale", async () =>
        {
            foreach (var how in new[] { "back", "down", "stale" })
            {
                var f = await Fixture.CreateAsync(); f.Store.Record = null;
                f.Backend.Message = f.Backend.Message with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
                var chats = new FlakyChats(f.Backend) { Down = true };
                var observer = new NotificationObserver(chats, f.Backend, f.Backend, f.Tokens, f.Store, f.Presenter, new());
                var inner = new IdleFeed();
                var feed = new NotificationRealtimeFeed(inner, observer) { RetryDelays = [TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(40)], RetryWindow = TimeSpan.FromSeconds(30) };
                using var stop = new CancellationTokenSource(Waits.Patience);
                var running = feed.RunAsync((_, _) => Task.CompletedTask, stop.Token);
                await inner.Started.Task.WaitAsync(stop.Token);
                var arrived = new RealtimeEvent(RealtimeKind.MessageChanged, "c", ["m"], true, ReceivedAt: how == "stale" ? DateTimeOffset.UtcNow.AddMinutes(-5) : null);
                await inner.Receive!(arrived, stop.Token);
                await Until(() => chats.Failures >= 1);
                if (how == "back")
                {
                    chats.Down = false;
                    await Until(() => f.Presenter.Shown == 1);
                    // The same arrival again (a replay of it) is the same notification.
                    await inner.Receive!(arrived, stop.Token);
                    // Fixed: a replayed notification that should not show has no event to wait for, only time for it to appear.
                    await Task.Delay(150);
                    Check(f.Presenter.Shown == 1);
                }
                else
                {
                    // Fixed: a notification that should not show while lookups fail has no event to wait for, only time for it to appear.
                    await Task.Delay(400);
                    Check(f.Presenter.Shown == 0 && chats.Failures == (how == "down" ? 4 : 1));
                    chats.Down = false;
                    // Fixed: a notification that should not show once lookups recover has no event to wait for, only time for it to appear.
                    await Task.Delay(150);
                    Check(f.Presenter.Shown == 0);
                }
                stop.Cancel();
                try { await running; } catch (OperationCanceledException) { }
            }
        });
        Console.WriteLine($"{passed} notification checks passed.");
    }
    private sealed class IdleFeed : IRealtimeFeed
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<RealtimeEvent, CancellationToken, Task>? Receive;
        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            Receive = receive;
            await receive(new(RealtimeKind.Connected), cancellationToken);
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
    // The conversation lookup of a client whose connection to its server is down: unavailable until it is back.
    private sealed class FlakyChats(IChatReader inner) : IChatReader
    {
        public volatile bool Down;
        private int failures;
        public int Failures => Volatile.Read(ref failures);
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            if (!Down) return inner.GetChatAsync(chatId, cancellationToken);
            Interlocked.Increment(ref failures);
            return Task.FromException<ChatSummary>(new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.Unavailable, $"The connection to the server was lost."));
        }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => inner.GetChatsAsync(olderThan, cancellationToken);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => inner.GetMessagesAsync(chatId, olderThan, cancellationToken);
    }
    private static void Check(bool value) { if (!value) throw new Exception("Notification assertion failed"); }
    private sealed class Fixture
    {
        public string Id { get; } = new('A', 64);
        public Store Store { get; } = new(); public FakeTokens Tokens { get; } = new("credential"); public Backend Backend { get; } = new(); public Presenter Presenter { get; } = new();
        public Snoozes Snoozes { get; } = new();
        public LocalPreferences Local { get; } = new();
        public AccountScopes Scopes { get; } = new();
        public NotificationActionRouter Router => new(Store, Tokens, Backend, Backend, Presenter, Snoozes, localPreferences: Local, accountScopes: Scopes);
        public static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture();
            fixture.Store.Record = new(fixture.Id, (await NotificationIdentity.ProfileAsync(fixture.Tokens))!, "c", "m", DateTimeOffset.UtcNow, true, true, SourceScope: fixture.Scopes.Scope);
            return fixture;
        }
    }
    // The snooze store as the app writes it, without the protected files: one moment per conversation.
    private sealed class Snoozes : IChatSnoozes
    {
        private readonly Dictionary<(string Profile, string ChatId), DateTimeOffset> held = [];
        public int Writes;
        public Task<DateTimeOffset?> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default)
            => Task.FromResult(held.TryGetValue((profile, chatId), out var until) ? until : (DateTimeOffset?)null);
        public Task SetAsync(string profile, string chatId, DateTimeOffset? until, CancellationToken cancellationToken = default)
        {
            Writes++;
            if (until is null) held.Remove((profile, chatId)); else held[(profile, chatId)] = until.Value;
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<ChatSnooze>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ChatSnooze>>([.. held.Select(entry => new ChatSnooze(entry.Key.Profile, entry.Key.ChatId, entry.Value))]);
    }
    private sealed class Store : INotificationStore
    {
        public NotificationRecord? Record;
        public Task<T> UpdateAsync<T>(string id, Func<NotificationRecord?, (NotificationRecord? Record, T Result)> mutation, CancellationToken cancellationToken = default)
        { lock (this) { var (record, result) = mutation(Record); Record = record; return Task.FromResult(result); } }
    }
    private sealed class Presenter : INotificationPresenter
    {
        public int Shown;
        public NotificationContent? Last;
        public string? LastResult;
        public Task ShowMessageAsync(NotificationContent content) { Shown++; Last = content; return Task.CompletedTask; }
        public Task ShowResultAsync(NotificationRecord record, string status) { LastResult = status; return Task.CompletedTask; }
        public readonly List<string> Removed = [];
        public Task RemoveAsync(string id) { Removed.Add(id); return Task.CompletedTask; }
    }
    private sealed class HintBackend : Backend, INotificationActionHints
    {
        public (bool Reply, bool Read) GetNotificationActions(string chatId) => (true, true);
    }
    private class Backend : IMessageSender, IReadStateWriter, IChatReader
    {
        public int Sends, Reads; public string? ReadMessage; public Action? BeforeSend, BeforeResolve;
        public int PermissionChecks;
        public bool CanRead = true;
        public Dictionary<string, ChatSummary> Chats = [];
        public Dictionary<(string Chat, string Message), ChatMessage> Messages = [];
        public ChatSummary Chat = new("c", "a", "Chat", "Network", "single", null, 1, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
        public ChatMessage Message = new("m", "c", "s", "Sender", DateTimeOffset.UtcNow, "1", "Text", "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) { PermissionChecks++; return Task.FromResult(new SendPermission(true, $"")); }
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) { Sends++; BeforeSend?.Invoke(); return Task.FromResult(new SendReceipt(chatId, "pending")); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        { BeforeResolve?.Invoke(); return Task.FromResult(Messages.GetValueOrDefault((chatId, messageId)) ?? Message); }
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(CanRead);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) { Reads++; ReadMessage = messageId; return Task.CompletedTask; }
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.GetValueOrDefault(chatId) ?? Chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    private sealed class AccountScopes : INotificationAccountScope
    {
        public string? Scope = "synthetic-owner";
        public int ChatLookups;
        // Answers for the next conversation lookups, in order, before Scope again.
        public readonly Queue<string?> ChatScopes = new();
        public Task<string?> ForChatAsync(string chatId, CancellationToken cancellationToken = default) { ChatLookups++; return Task.FromResult(ChatScopes.TryDequeue(out var next) ? next : Scope); }
        public Task<string?> ForSourceAsync(ChatSummary source, CancellationToken cancellationToken = default) => Task.FromResult(Scope);
    }
    private sealed class CountingChatReader(IChatReader inner, Action onGetChat) : IChatReader
    {
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) { onGetChat(); return inner.GetChatAsync(chatId, cancellationToken); }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => inner.GetChatsAsync(olderThan, cancellationToken);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => inner.GetMessagesAsync(chatId, olderThan, cancellationToken);
    }
    private sealed class MappedStore : INotificationStore
    {
        private readonly Dictionary<string, NotificationRecord> records = [];
        public Task<T> UpdateAsync<T>(string id, Func<NotificationRecord?, (NotificationRecord? Record, T Result)> mutation, CancellationToken cancellationToken = default)
        {
            lock (records)
            {
                var (record, result) = mutation(records.GetValueOrDefault(id));
                if (record is not null) records[id] = record;
                return Task.FromResult(result);
            }
        }
    }
    private sealed class LocalPreferences : ILocalChatPreferences
    {
        public bool Muted; public int Writes;
        public Task<LocalChatPreferences> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new LocalChatPreferences(Muted: Muted));
        public Task SetAsync(string profile, string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default)
        { Check(setting == ChatSetting.Muted); Muted = value; Writes++; return Task.CompletedTask; }
    }
}
