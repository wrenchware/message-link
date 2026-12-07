using MessageLink.Core.Messaging;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.App.Services.GoogleVoice;

internal static partial class MergedConversationChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);
    public static async Task RunAsync()
    {
        await AccountRowsAsync();
        var f = new Fixture();
        var a = Chat("google-direct:a", "Google Messages");
        var b = Chat("messenger:b", "Messenger");
        f.Backend.Chats = [a, b];
        f.Backend.Rows[a.Id] = [Message(a.Id, "same", 5), Message(a.Id, "quote", 6) with { ReplyToId = "same" }];
        f.Backend.Rows[b.Id] = [Message(b.Id, "same", 7) with { IsOutgoing = true }, Message(b.Id, "reply", 8)];
        var id = await f.Merges.MergeAsync("Combined", [a, b]);
        Check(f.Merges.DisplayId(a.Id) == id && f.Merges.DisplayId(b.Id) == id);
        var reopened = new MergedConversations(f.State);
        await reopened.EnsureLoadedAsync();
        Check(reopened.Find(id)?.Title == "Combined");
        Check(f.Store.Values.Keys.All(key => !key.Contains(a.Id) && !key.Contains(b.Id)));
        Console.WriteLine("PASS Merge membership survives protected-state reload with hashed storage keys");

        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
        await history.OpenAsync(a);
        Check(history.ActiveChatId == id && history.Messages.Count == 4 && history.SendChatId == b.Id);
        Check(history.Messages[1].Reply == "Synthetic google-direct:a same");
        Check(history.Messages[0].HeaderName == "" && history.Messages[2].HeaderName == "");
        Check(history.Messages[0].FullTime.Contains("Google Messages") && history.Messages[2].FullTime.Contains("Messenger"));
        Check(history.Subtitle == "2 linked conversations" && history.SubtitleDetail == "2 linked conversations · Google Messages · Messenger");
        Check(history.Messages.Select(row => MessageIdentity.Key(row.Message)).Distinct().Count() == 4);
        Check(!ConversationReading.ContinuesGroup(Message(a.Id, "x", 1) with { IsOutgoing = true }, Message(b.Id, "x", 0) with { IsOutgoing = true }));
        Console.WriteLine("PASS A merged timeline preserves duplicate provider IDs, source quotes, service tooltips and group boundaries");

        await history.OpenMemberAsync(history.Members.Single(m => m.Id == a.Id));
        await history.OpenAsync(a);
        Check(history.SendChatId == a.Id);
        var savedChoice = new MergedConversations(f.State);
        await savedChoice.EnsureLoadedAsync();
        Check(savedChoice.Find(id)?.SendingRoute?.ChatId == a.Id);
        Console.WriteLine("PASS A manual sending choice survives navigation and protected-state reload");
        f.Backend.Rows[b.Id].Add(Message(b.Id, "later", 20));
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, b.Id, ["later"], true)], false, default);
        Check(history.SendChatId == b.Id && history.Messages.Count == 5 && f.Merges.Find(id)?.SendingRoute is null);
        Check(!history.SelectSendRoute("unrelated"));
        await history.OpenAsync(a);
        Check(history.SendChatId == b.Id);
        history.CanChangeAutomaticRoute = () => false;
        f.Backend.Rows[a.Id].Add(Message(a.Id, "newest", 30));
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["newest"], true)], false, default);
        Check(history.SendChatId == b.Id);
        Console.WriteLine("PASS The next incoming message resets the manual route while an active draft keeps its current service");

        f.Clock.Now = At.AddMinutes(31);
        await history.OpenMemberAsync(history.Members.Single(m => m.Id == b.Id));
        await f.Merges.ObserveIncomingMessagesAsync(id, [Message(a.Id, "old-backfill", 2), Message(a.Id, "outgoing", 40) with { IsOutgoing = true },
            Message(a.Id, "edited", 40) with { EditedAt = At.AddMinutes(45) }, Message(a.Id, "call-note", 40) with { CallKind = "missed", Type = "system" }]);
        Check(f.Merges.Find(id)?.SendingRoute?.ChatId == b.Id);
        history.SelectSendRoute(a.Id); // A reply temporarily uses its source without rewriting the manual preference.
        Check(f.Merges.Find(id)?.SendingRoute?.ChatId == b.Id);
        history.CanChangeAutomaticRoute = () => true;
        f.Backend.Rows[a.Id].Add(Message(a.Id, "arrived-while-closed", 42));
        using (var restartedHistory = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges))
        {
            await restartedHistory.OpenAsync(a);
            Check(restartedHistory.SendChatId == a.Id && f.Merges.Find(id)?.SendingRoute is null);
        }
        Console.WriteLine("PASS Outgoing echoes, edits, backfill and replies preserve the manual preference; a later arrival resets it on reopen");

        f.Backend.Rows[a.Id].RemoveAll(m => m.Id == "same");
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageDeleted, a.Id, ["same"])], false, default);
        Check(history.Messages.Any(m => m.Message.ChatId == b.Id && m.Message.Id == "same") &&
            !history.Messages.Any(m => m.Message.ChatId == a.Id && m.Message.Id == "same"));
        Console.WriteLine("PASS Realtime deletion affects only the owning source when provider message IDs collide");

        // A service that does not answer keeps the rows its thread copy holds, and they are not read targets.
        var held = new HeldCopies();
        held.Hold(a.Id, f.Backend.Rows[a.Id]);
        held.Hold(b.Id, f.Backend.Rows[b.Id]);
        using (var copied = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held))
        {
            await copied.OpenAsync(a);
            Check(copied.DisplayedReadTargets().Select(m => m.ChatId).ToHashSet().SetEquals([a.Id, b.Id]));
            f.Backend.Fail.Add(a.Id);
            await copied.ApplyEventsAsync(f.Backend, [], true, default);
            Check(copied.Messages.Any(m => m.Message.ChatId == a.Id) && copied.DisplayedReadTargets().All(m => m.ChatId != a.Id));
            f.Backend.Fail.Clear();
            await copied.LoadOlderCommand.ExecuteAsync(null);
            Check(copied.DisplayedReadTargets().All(m => m.ChatId != a.Id));
            await copied.ApplyEventsAsync(f.Backend, [], true, default);
            Check(copied.DisplayedReadTargets().Count == 2);
        }
        Console.WriteLine("PASS Per-source read targets exclude an unavailable service's rows kept in its thread copy");
        await UnseenMemberIsReadAsync();
        await SavedCopyIsNeverUnreadAsync();

        using (var outbox = new Outbox(f.Backend, []))
        using (var composer = new ComposerViewModel(f.Backend, outbox, f.Backend, f.State))
        {
            await composer.SelectAsync(a.Id); composer.Text = "Draft for Google";
            await composer.SelectAsync(b.Id); composer.Text = "Draft for Messenger";
            composer.PrepareReplyRouteAsync = async target =>
            {
                if (!history.SelectSendRoute(target)) return false;
                await composer.SelectAsync(target); return true;
            };
            Check(await composer.SelectReplyAsync(a.Id, "quote", "Synthetic quote"));
            Check(composer.ChatId == a.Id && composer.Text == "Draft for Google" && composer.HasReply && !composer.CanChooseRoute);
            composer.IsLive = true;
            await composer.RefreshPermissionAsync();
            await composer.SendOrQueueAsync();
            Check(f.Backend.Sent.Single() == (a.Id, "quote", "Draft for Google"));
            await composer.SelectAsync(b.Id);
            Check(composer.Text == "Draft for Messenger");
            f.Backend.UncertainSend = true;
            composer.IsLive = true; await composer.RefreshPermissionAsync(); await composer.SendOrQueueAsync();
            Check(f.Backend.Sent.Count == 2 && f.Backend.Sent.Last().Chat == b.Id && outbox.ForChat(b.Id).Single().State == OutgoingState.Unknown);
        }
        Console.WriteLine("PASS Service drafts survive switching, replies send on their source, and uncertain sends never fall back to another service");

        var sending = new Fixture();
        sending.Backend.Chats = [a, b];
        sending.Backend.Rows[a.Id] = [];
        sending.Backend.Rows[b.Id] = [Message(b.Id, "confirmed-photo", 1) with { IsOutgoing = true }];
        await sending.Merges.MergeAsync("Synthetic photo sender", [a, b]);
        using (var photoOutbox = new Outbox(sending.Backend, []))
        using (var photoHistory = new ConversationViewModel(sending.Reader, new(), merges: sending.Merges))
        {
            photoHistory.AttachOutbox(photoOutbox);
            await photoHistory.OpenAsync(a);
            MessageItemViewModel? pendingRow = null;
            var removals = 0;
            photoHistory.Messages.CollectionChanged += (_, e) =>
            {
                if (e.Action is System.Collections.Specialized.NotifyCollectionChangedAction.Remove or System.Collections.Specialized.NotifyCollectionChangedAction.Reset) removals++;
            };
            var photo = new MessageAttachment("Synthetic portrait", "img", "image/png", 100, false, false, false,
                "draft-photo", "draft:synthetic", Width: 800, Height: 1600);
            await photoOutbox.SendOperationAsync(a.Id, "Photo", _ =>
            {
                pendingRow = photoHistory.Messages.Single(row => row.Message.Id.StartsWith("local:", StringComparison.Ordinal));
                sending.Backend.Rows[a.Id].Add(Message(a.Id, "confirmed-photo", 2) with
                {
                    Timestamp = DateTimeOffset.UtcNow, Text = null, IsOutgoing = true, Type = "media",
                    Attachments = [photo with { Id = "provider-photo", SourceUrl = "provider:synthetic" }]
                });
                return Task.FromResult(new SendReceipt(a.Id, "confirmed-photo"));
            }, attachments: [photo]);
            Check(pendingRow is not null && ReferenceEquals(pendingRow, photoHistory.Messages.Single(row => row.Message.ChatId == a.Id)));
            Check(pendingRow!.Message.Id == "confirmed-photo" && pendingRow.SourceNetwork == "Google Messages" && pendingRow.IsMergedSource);
            Check(photoHistory.Messages.Count == 2 && removals == 0);
            Check(ConversationReading.MediaSize(pendingRow.Message.Attachments[0].Width, pendingRow.Message.Attachments[0].Height) == (160, 320));
        }
        Console.WriteLine("PASS A confirmed photo preserves its merged timeline row and source even when another provider uses the same message ID");

        await f.Merges.SetAsync(id, g => g with { Archived = true });
        var unarchiver = new IncomingMessageUnarchiver(f.Backend, f.Backend, f.State, new Clock()) { MergeOf = (chat, _) => Task.FromResult(f.Merges.Find(f.Merges.DisplayId(chat.Id))), MergeArrived = async (chat, _, lift, _) =>
            {
                if (!lift || f.Merges.Find(f.Merges.DisplayId(chat.Id)) is not { Archived: true } held) return false;
                await f.Merges.SetAsync(held.Id, g => g with { Archived = false });
                return true;
            } };
        await unarchiver.ObserveAsync(new(RealtimeKind.Connected, Scope: "google-direct:", ReceivedAt: At.AddMinutes(-1)), default);
        Check(await unarchiver.ObserveAsync(new(RealtimeKind.MessageChanged, a.Id, ["newest"], true), default));
        Check(f.Merges.Find(id)?.Archived == false && f.Backend.SettingsWrites == 0);
        await f.Merges.SetAsync(id, g => g with { Archived = true });
        Check(!await unarchiver.ObserveAsync(new(RealtimeKind.MessageChanged, a.Id, ["newest"], true), default));
        Check(f.Merges.Find(id)?.Archived == true);
        var restarted = new IncomingMessageUnarchiver(f.Backend, f.Backend, f.State, new Clock()) { MergeOf = (chat, _) => Task.FromResult(f.Merges.Find(f.Merges.DisplayId(chat.Id))), MergeArrived = async (chat, _, lift, _) =>
            {
                if (!lift || f.Merges.Find(f.Merges.DisplayId(chat.Id)) is not { Archived: true } held) return false;
                await f.Merges.SetAsync(held.Id, g => g with { Archived = false });
                return true;
            } };
        await restarted.ObserveAsync(new(RealtimeKind.Connected, Scope: "google-direct:", ReceivedAt: At.AddMinutes(-1)), default);
        Check(!await restarted.ObserveAsync(new(RealtimeKind.MessageChanged, a.Id, ["newest"], true), default));
        Console.WriteLine("PASS New incoming unarchives only the local merged row and replay cannot undo a later archive");

        var busy = new Fixture();
        busy.Backend.Chats = [a, b];
        busy.Backend.Rows[a.Id] = Enumerable.Range(0, 220).Select(n => Message(a.Id, n.ToString(), n)).ToList();
        busy.Backend.Rows[b.Id] = [Message(b.Id, "quiet-old", -2), Message(b.Id, "quiet-mid", 130)];
        var busyId = await busy.Merges.MergeAsync("Busy and quiet", [a, b]);
        var pages = new List<ChatMessage>();
        string? cursor = null;
        do
        {
            var page = await busy.Reader.GetMessagesAsync(busyId, cursor);
            if (pages.Count > 0 && page.Items.Count > 0) Check(page.Items.Max(m => m.Timestamp) <= pages.Min(m => m.Timestamp));
            pages.AddRange(page.Items); cursor = page.OldestCursor;
            Check(pages.Count <= 222);
            if (!page.HasMore) break;
            // A new reader instance can resume a cursor saved in a protected history snapshot.
            busy.Reader = new MergedChatReader(busy.Backend, busy.Merges);
        } while (cursor is not null);
        Check(pages.Count == 222 && pages.Select(MessageIdentity.Key).Distinct().Count() == 222);
        Console.WriteLine("PASS Merged paging has no busy-service gaps or duplicates and resumes across reader restarts");

        var longOutgoing = new Fixture();
        longOutgoing.Backend.Chats = [a, b];
        longOutgoing.Backend.Rows[a.Id] = Enumerable.Range(1, 150).Select(n => Message(a.Id, n.ToString(), n) with { IsOutgoing = true }).ToList();
        longOutgoing.Backend.Rows[b.Id] = [Message(b.Id, "last-incoming", 0)];
        await longOutgoing.Merges.MergeAsync("Older incoming", [a, b]);
        using (var routeHistory = new ConversationViewModel(longOutgoing.Reader, new ConversationCache(), merges: longOutgoing.Merges))
        {
            await routeHistory.OpenAsync(a);
            Check(routeHistory.Messages.Count is >= 30 and < 80 && routeHistory.Messages.All(m => m.IsOutgoing) && routeHistory.SendChatId == b.Id);
            Check(routeHistory.DisplayedReadTargets().All(m => m.ChatId == a.Id));
        }
        Check(MergedConversations.CanMerge(a with { Participants = [new("first-identity", "Synthetic"), new("second-identity", "Synthetic")] }));
        Console.WriteLine("PASS The default finds an incoming message beyond the visible page without marking unshown history read");

        // Only a real incoming message counts (mlink's rule): with nothing incoming loaded and no older page, a member
        // whose list preview is a deletion, a hidden or a system line is passed over for the one the person last wrote
        // from.
        foreach (var notWriting in new[] { Message(a.Id, "gone", 9) with { IsDeleted = true }, Message(a.Id, "hidden", 9) with { IsHidden = true },
            Message(a.Id, "joined", 9) with { Type = "system" } })
        {
            var previews = new Fixture();
            var newer = a with { LastActivity = At.AddMinutes(9), Preview = notWriting };
            var older = b with { LastActivity = At.AddMinutes(4), Preview = Message(b.Id, "hello", 4) };
            previews.Backend.Chats = [newer, older];
            previews.Backend.Rows[a.Id] = [Message(a.Id, "mine", 2) with { IsOutgoing = true }];
            previews.Backend.Rows[b.Id] = [Message(b.Id, "mine-too", 3) with { IsOutgoing = true }];
            await previews.Merges.MergeAsync("Previews", [newer, older]);
            using var previewHistory = new ConversationViewModel(previews.Reader, new ConversationCache(), merges: previews.Merges);
            await previewHistory.OpenAsync(newer);
            Check(previewHistory.SendChatId == b.Id);
        }
        Console.WriteLine("PASS A merged route counts a member's list preview only when it is a real incoming message, as mlink does");

        var buriedArrival = new Fixture();
        buriedArrival.Backend.Chats = [a, b];
        buriedArrival.Backend.Rows[a.Id] = Enumerable.Range(20, 150).Select(n => Message(a.Id, n.ToString(), n) with { IsOutgoing = true }).ToList();
        buriedArrival.Backend.Rows[b.Id] = [Message(b.Id, "incoming-after-choice", 15)];
        var buriedId = await buriedArrival.Merges.MergeAsync("Incoming after manual choice", [a, b]);
        await buriedArrival.Merges.RememberSendingRouteAsync(buriedId, a.Id);
        using (var buriedHistory = new ConversationViewModel(buriedArrival.Reader, new ConversationCache(), merges: buriedArrival.Merges))
        {
            await buriedHistory.OpenAsync(a);
            Check(buriedHistory.SendChatId == b.Id && buriedArrival.Merges.Find(buriedId)?.SendingRoute is null);
            Check(buriedHistory.Messages.All(m => m.IsOutgoing) && buriedHistory.DisplayedReadTargets().All(m => m.ChatId == a.Id));
        }
        Console.WriteLine("PASS An incoming message beyond the newest page resets a saved manual route without marking unseen history read");

        await ClockAheadAsync(a, b);

        busy.Backend.Fail.Add(a.Id);
        var partial = await busy.Reader.GetMessagesAsync(busyId);
        Check(partial.Warning is not null && partial.IsRefreshing && partial.Items.All(m => m.ChatId == b.Id));
        busy.Backend.Fail.Clear();
        var recovered = await busy.Reader.GetMessagesAsync(busyId);
        Check(recovered.Warning is null && recovered.Items.Any(m => m.ChatId == a.Id));
        Console.WriteLine("PASS An unavailable service leaves usable partial history and refresh restores it");

        await CheckStartupRecoveryAsync(a, b);

        await f.Merges.SetAsync(id, g => g with { Archived = true, Muted = true, Pinned = true });
        var projected = f.Merges.Project([a, b]);
        Check(projected.Single(c => c.Id == id) is { IsArchived: true, IsMuted: true, IsPinned: true });
        Check(projected.Where(c => c.Id != id).All(c => !c.IsArchived && !c.IsMuted && !c.IsPinned));
        using var list = new ChatListViewModel(new InboxState(f.Reader, f.State, f.Merges), merges: f.Merges);
        await list.RefreshCommand.ExecuteAsync(null);
        Check(list.Chats.Count == 0);
        list.Scope = InboxScope.Archived;
        Check(list.Chats.Count == 1 && list.Chats[0].Chat.Id == id);
        list.SelectedFilter = new("Messenger", Network: "Messenger");
        Check(list.Chats.Count == 1 && list.Chats[0].Chat.Id == id);
        await f.Merges.UnmergeAsync(id); list.Inbox.Publish(); list.Scope = InboxScope.Inbox; list.SelectedFilter = null;
        Check(list.Chats.Count == 2 && list.Chats.All(c => !c.Chat.IsMuted && !c.Chat.IsArchived));
        Console.WriteLine("PASS Group preferences and service filters use one row; unmerge restores unchanged source settings");

        var voice = Chat("gvoice:account:t.person", "Google Voice") with { AccountId = "voice-account", Participants = [new("voice-person", "Synthetic")] };
        var call = voice with { Id = "gvoice:account:call", Preview = Message("gvoice:account:call", "call", 2) with { CallKind = "missed", Type = "system" } };
        var voicemail = voice with { Id = "gvoice:account:vm", Preview = Message("gvoice:account:vm", "vm", 3) with { CallKind = "voicemail", Attachments = [new("Voicemail", "audio", "audio/mpeg", null, true, false, false, Id: "synthetic-audio")] } };
        var wrongAccount = call with { Id = "gvoice:other:call", AccountId = "another-account" };
        var wrongPerson = call with { Id = "gvoice:account:other", Participants = [new("another-person", "Synthetic")] };
        var vf = new Fixture();
        vf.Backend.Chats = [voice, b, call, voicemail, wrongAccount, wrongPerson];
        vf.Backend.Rows[voice.Id] = [Message(voice.Id, "text", 1)]; vf.Backend.Rows[b.Id] = [];
        var vid = await vf.Merges.MergeAsync("Person", [voice, b]);
        await vf.Reader.GetChatsAsync();
        Check(vf.Merges.Members(vid).Count == 4 && vf.Merges.DisplayId(wrongAccount.Id) == wrongAccount.Id && vf.Merges.DisplayId(wrongPerson.Id) == wrongPerson.Id);
        var calls = await vf.Reader.GetMessagesAsync(vid);
        Check(calls.Items.Count == 3 && calls.Items.Count(m => m.CallKind is not null) == 2);
        Check(!vf.Backend.HistoryReads.Contains(call.Id) && !vf.Backend.HistoryReads.Contains(voicemail.Id));
        using var vh = new ConversationViewModel(vf.Reader, new ConversationCache(), merges: vf.Merges);
        await vh.OpenAsync(voice);
        Check(vh.Members.Count == 2 && vh.SendChatId == voice.Id);
        Check(vh.Messages.Single(m => m.Message.Id == "call").FullTime.Contains("Google Voice", StringComparison.Ordinal));
        Check(vh.Messages.Single(m => m.Message.Id == "vm") is { IsSystem: false, HasAttachments: true });
        var callOnly = new Fixture();
        callOnly.Backend.Chats = [a, call, voicemail]; callOnly.Backend.Rows[a.Id] = [Message(a.Id, "text", 1)];
        var callOnlyId = await callOnly.Merges.MergeAsync("Calls without a Voice text thread", [a, call]);
        await callOnly.Reader.GetChatsAsync();
        using (var callHistory = new ConversationViewModel(callOnly.Reader, new ConversationCache(), merges: callOnly.Merges))
        {
            await callHistory.OpenAsync(a);
            Check(callOnly.Merges.Members(callOnlyId).Count == 3 && callHistory.Messages.Count == 3);
            Check(callHistory.Members.Count == 1 && callHistory.SendChatId == a.Id);
        }
        Console.WriteLine("PASS Voice calls and voicemail follow exact account/person identity without becoming send targets or downloading audio");

        const string voiceKey = "0123456789abcdef";
        var realCallShape = GoogleVoiceModels.Map(voiceKey, new VoiceChat("call-one", "Synthetic", [new("+15550100100", "Synthetic", false)],
            false, At.ToUnixTimeMilliseconds(), null, false, false, false));
        var voiceRoute = GoogleVoiceModels.TextRouteForCall(realCallShape)!;
        Check(voiceRoute.Id == GoogleVoiceModels.Qualify(voiceKey, "t.+15550100100") && !MergedConversations.IsCall(voiceRoute));
        Check(GoogleVoiceModels.TextRouteForCall(realCallShape with { IsSpam = true }) is null);
        Check(GoogleVoiceModels.TextRouteForCall(realCallShape with { AccountId = GoogleVoiceModels.Account("fedcba9876543210") }) is null);
        Check(GoogleVoiceModels.TextRouteForCall(realCallShape with { Participants = [new("invalid-person", "Synthetic")] }) is null);
        var callsToTexts = new Fixture();
        callsToTexts.Backend.Chats = [a, realCallShape, voiceRoute];
        callsToTexts.Backend.Rows[a.Id] = [Message(a.Id, "incoming", 1)];
        callsToTexts.Backend.Rows[voiceRoute.Id] = [];
        var callsToTextsId = await callsToTexts.Merges.MergeAsync("Voice calling contact", [a, realCallShape]);
        using (var routeHistory = new ConversationViewModel(callsToTexts.Reader, new ConversationCache(), merges: callsToTexts.Merges))
        {
            await routeHistory.OpenAsync(a);
            Check(routeHistory.Members.Any(m => m.Id == voiceRoute.Id && m.Network == "Google Voice"));
            Check(!routeHistory.Members.Any(m => m.Id == realCallShape.Id));
            await routeHistory.OpenMemberAsync(routeHistory.Members.Single(m => m.Id == voiceRoute.Id));
            Check(routeHistory.SendChatId == voiceRoute.Id && routeHistory.ContainsChat(voiceRoute.Id));
            Check(callsToTexts.Merges.Source(voiceRoute.Id)?.AccountId == realCallShape.AccountId && callsToTexts.Backend.Sent.Count == 0);
        }
        callsToTexts.Merges.Observe([voiceRoute with { LastActivity = At, Preview = Message(voiceRoute.Id, "existing", 1) }]);
        Check(callsToTexts.Merges.Members(callsToTextsId).Count(m => m.Id == voiceRoute.Id) == 1);
        // The route a caller asks for (the console's) is the conversation this PC already knows by that id, else the
        // local destination.
        Check(callsToTexts.Merges.VoiceTextRoute(realCallShape) is { Preview.Id: "existing" } && callsToTexts.Merges.VoiceTextRoute(a) is null);
        Check(new Fixture().Merges.VoiceTextRoute(realCallShape) is { Preview: null } fresh && fresh.Id == voiceRoute.Id);
        Check(callsToTexts.Merges.DisplayId(voiceRoute.Id) == callsToTextsId);
        await Throws(() => callsToTexts.Merges.MergeAsync("Overlapping Voice contact", [voiceRoute, b]));
        Console.WriteLine("PASS A linked Voice call resolves its same-account text destination without sending, duplicating rows or crossing identities");

        await Throws(() => vf.Merges.MergeAsync("Invalid", [voice, b]));
        await Throws(() => vf.Merges.MergeAsync("Invalid", [a with { Type = "group" }, b]));
        vf.Tokens.Profile = "different-profile";
        await vf.Merges.EnsureLoadedAsync();
        Check(vf.Merges.Find(vid) is null && vf.Merges.DisplayId(voice.Id) == voice.Id);
        vf.Tokens.Profile = "synthetic-profile";
        await vf.Merges.EnsureLoadedAsync();
        Check(vf.Merges.Find(vid) is not null);
        Console.WriteLine("PASS Invalid and overlapping merges are rejected and membership never crosses profiles");
        await MessageIdsAreNotConversationsAsync();
        await ProjectCopiesLessAsync();
        await SeenCursorsStaySmallAsync();
        await UnavailableKeepsAnsweredAsync();
        await WindowJoinsOnlyWholeAsync();
        await NamedMembersOnlyAsync();
        await CallRecordJoinsWhilePagingAsync();
        CheckUnmergeTarget();
        await UnmergeReopensListRowAsync();
        await AddMemberAsync();
        await AddMemberRejectionsAsync();
        await AddedMemberColdOpenAsync();
        await RecoveryReadsWaitingMembersAsync();
        await UnsendLeavesAsync();
    }

    // Instagram tells of an unsend only that the conversation moved, so a message this PC has just sent and then unsent
    // would stay drawn until the conversation is opened again: in a merged one when Instagram's own copy has not been
    // read in yet, in a plain one always. The backend says the message was deleted, which every way of drawing it
    // obeys.
    private static async Task UnsendLeavesAsync()
    {
        foreach (var merged in new[] { true, false })
            foreach (var echoedFirst in new[] { true, false })
            {
                var f = new Fixture();
                var a = Chat("google-direct:us", "Google Messages"); var b = Chat("instagram:us", "Instagram"); var c = Chat("google-direct:other", "Google Messages");
                f.Backend.Chats = [a, b, c];
                f.Backend.Rows[a.Id] = Enumerable.Range(0, 5).Select(n => Message(a.Id, "g" + n, 2 * n)).ToList();
                f.Backend.Rows[b.Id] = Enumerable.Range(0, 5).Select(n => Message(b.Id, "i" + n, 2 * n + 1)).ToList();
                f.Backend.Rows[c.Id] = [Message(c.Id, "o", 1)];
                if (merged) await f.Merges.MergeAsync("Unsent", [a, b]);
                using var outbox = new Outbox(f.Backend, []);
                using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
                history.AttachOutbox(outbox);
                var lines = new List<string>();
                history.Timed += (_, line) => lines.Add(line);
                await history.OpenAsync(b);
                Check(history.IsMerged == merged);
                await outbox.SendOperationAsync(b.Id, "Synthetic unsent", ct => f.Backend.SendTextAsync(b.Id, "Synthetic unsent", ct));
                bool Shown() => history.Messages.Any(m => m.Message.Text == "Synthetic unsent");
                Check(Shown() && outbox.ForChat(b.Id).Count == 0);
                // As the log showed it, Instagram's copy read in before the unsend; and the unsend coming first.
                if (echoedFirst) { await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.ChatChanged, null, [b.Id])], false, default); Check(Shown()); }
                var sent = f.Backend.Rows[b.Id].Single(m => m.Text == "Synthetic unsent").Id;
                f.Backend.Rows[b.Id].RemoveAll(m => m.Id == sent);
                // What the backend says once the unsend worked, then the conversation moving at the next poll.
                await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageDeleted, b.Id, [sent], false)], false, default);
                Check(!Shown() && lines.Contains($"history deleted named=1 still_drawn=0 merged={(merged ? "yes" : "no")}"));
                await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.ChatChanged, null, [b.Id])], false, default);
                Check(!Shown());
                await history.OpenAsync(c); await history.OpenAsync(b);
                Check(!Shown() && history.Messages.Any(m => m.Message.Id == "i4"));
            }
        Console.WriteLine("PASS A message unsent from this PC leaves its conversation at once, plain or merged, read in by its service or not");
    }

    // While one linked service has not answered, the conversation waits on that service alone. Reading every service's
    // newest page again on every batch and each of the five rechecks made, with Instagram linked, 7-16 Instagram reads
    // of one conversation in under 30 s after a server restart, which the account rules forbid as a fast retry loop.
    private static async Task RecoveryReadsWaitingMembersAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:rw", "Google Messages"); var b = Chat("instagram:rw", "Instagram"); var c = Chat("messenger:rw", "Messenger");
        f.Backend.Chats = [a, b, c];
        for (var s = 0; s < 3; s++) f.Backend.Rows[f.Backend.Chats[s].Id] = Enumerable.Range(0, 10).Select(n => Message(f.Backend.Chats[s].Id, "m" + n, 3 * n + s)).ToList();
        await f.Merges.MergeAsync("Waiting", [a, b, c]);
        f.Backend.NotReady.Add(a.Id);
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), _ => TimeSpan.FromHours(1), f.Merges)
            { ProgressDelay = TimeSpan.Zero, StartupQuiet = TimeSpan.Zero, CachedRecoveryGrace = TimeSpan.FromMinutes(5) };
        var lines = new List<string>();
        history.Timed += (_, line) => lines.Add(line);
        await history.OpenAsync(b);
        Check(history.IsWaitingForInitialRecovery && history.Messages.Count == 20 && history.DisplayedReadTargets().All(m => m.ChatId != a.Id));
        int Details(ChatSummary chat) => f.Backend.DetailReads.GetValueOrDefault(chat.Id);
        var (instagram, messenger) = (Details(b), Details(c));
        // A batch naming the service still connecting asks that service alone.
        f.Backend.PageReads.Clear();
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.ChatChanged, a.Id)], false, default);
        Check(f.Backend.PageReads.SequenceEqual([(a.Id, (string?)null)]) && Details(b) == instagram && Details(c) == messenger);
        Check(history.IsWaitingForInitialRecovery && history.Messages.Count == 20);
        // An arrival in a service that answers is read from that service, as it is when nothing is waiting; the one
        // still connecting is asked again beside it, and the third is not read at all.
        f.Backend.Rows[b.Id].Add(Message(b.Id, "arrival", 90));
        f.Backend.PageReads.Clear();
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, b.Id, ["arrival"], true)], false, default);
        Check(f.Backend.PageReads.Select(r => r.Chat).Order().SequenceEqual(new[] { a.Id, b.Id }.Order()) && Details(c) == messenger);
        Check(history.Messages[^1].Message.Id == "arrival" && history.Messages.Count == 21 && history.IsWaitingForInitialRecovery);
        Check(lines.Any(l => l.StartsWith("history merged refresh members=1 of=3 path=splice", StringComparison.Ordinal)));
        // Back: the next batch finds it answering and reads every service once, as recovery settles.
        f.Backend.NotReady.Clear();
        f.Backend.Rows[a.Id].Add(Message(a.Id, "while-away", 95));
        f.Backend.PageReads.Clear(); lines.Clear();
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.ChatChanged, a.Id)], false, default);
        Check(!history.IsWaitingForInitialRecovery && history.Messages[^1].Message.Id == "while-away" && history.Messages.Count == 32);
        Check(history.DisplayedReadTargets().Select(m => m.ChatId).ToHashSet().SetEquals([a.Id, b.Id, c.Id]));
        Check(f.Backend.PageReads.Count(r => r.Chat == b.Id) == 1 && f.Backend.PageReads.Count(r => r.Chat == c.Id) == 1);
        Check(lines.Any(l => l.Contains("path=full why=recovered", StringComparison.Ordinal)));
        Console.WriteLine("PASS A merged batch while one service connects reads only that service and the ones it names; its return reads each once");

        // The rechecks ask only the service being waited on, then settle with one read of every service.
        f.Backend.NotReady.Add(a.Id);
        using var rechecked = new ConversationViewModel(f.Reader, new ConversationCache(), _ => TimeSpan.FromMilliseconds(60), f.Merges)
            { ProgressDelay = TimeSpan.Zero, StartupQuiet = TimeSpan.Zero, CachedRecoveryGrace = TimeSpan.FromMinutes(5) };
        await rechecked.OpenAsync(b);
        f.Backend.PageReads.Clear();
        // Two of the five rechecks, leaving three for the return.
        await Until(() => f.Backend.PageReads.Count >= 2);
        Check(rechecked.IsWaitingForInitialRecovery && f.Backend.PageReads.ToArray().All(r => r.Chat == a.Id));
        f.Backend.NotReady.Clear();
        await Until(() => !rechecked.IsWaitingForInitialRecovery);
        Check(f.Backend.PageReads.Count(r => r.Chat == b.Id) == 1 && f.Backend.PageReads.Count(r => r.Chat == c.Id) == 1 &&
            rechecked.DisplayedReadTargets().Count == 3);
        Console.WriteLine("PASS Merged recovery rechecks ask only the service still connecting, and settle with one read of each");

        // A service still refreshing beside the one being waited on (a Messenger restored page, whose completion event
        // may never come) is read again by a recheck: asking the waiting one alone leaves its rows stale.
        f.Backend.NotReady.Add(a.Id); f.Backend.Refreshing.Add(c.Id);
        using var refreshing = new ConversationViewModel(f.Reader, new ConversationCache(),
            attempt => attempt == 0 ? TimeSpan.FromMilliseconds(60) : TimeSpan.FromHours(1), f.Merges)
            { ProgressDelay = TimeSpan.Zero, StartupQuiet = TimeSpan.Zero, CachedRecoveryGrace = TimeSpan.FromMinutes(5) };
        var asked = new List<string>();
        refreshing.Timed += (_, line) => { lock (asked) asked.Add(line); };
        await refreshing.OpenAsync(b);
        Check(refreshing.IsWaitingForInitialRecovery && f.Merges.StillRefreshing(refreshing.ActiveChatId!).SequenceEqual([c.Id]));
        f.Backend.Rows[c.Id].Add(Message(c.Id, "refreshed", 99));
        f.Backend.PageReads.Clear();
        bool Shown() => refreshing.Messages.Any(m => m.Message.Id == "refreshed");
        bool AskedAlone() { lock (asked) return asked.Any(l => l.StartsWith("history merged waiting asked=", StringComparison.Ordinal)); }
        await Until(() => Shown() || AskedAlone());
        Check(Shown() && !AskedAlone() && f.Backend.PageReads.Any(r => r.Chat == c.Id) && refreshing.IsWaitingForInitialRecovery);
        f.Backend.NotReady.Clear(); f.Backend.Refreshing.Clear();
        Console.WriteLine("PASS A merged recheck while one service connects and another still refreshes reads every service again");
    }

    // A message event's ids are messages. Working out which merge each belongs to must not walk every merge's members
    // per id. Each merge here links a Voice call record, whose text route is resolved every time its members are worked
    // out, so the resolver's count is how many times that happened.
    private static async Task MessageIdsAreNotConversationsAsync()
    {
        var f = new Fixture();
        var resolved = 0;
        f.Merges = new(f.State, _ => { resolved++; return null; }, f.Clock);
        f.Reader = new(f.Backend, f.Merges);
        var people = Enumerable.Range(0, 6).Select(n => n % 2 == 0 ? Chat($"google-direct:p{n}", "Google Messages")
            : Chat($"gvoice:account:p{n}", "Google Voice") with { AccountId = "voice-account", Participants = [new($"voice-p{n}", "Synthetic")],
                Preview = Message($"gvoice:account:p{n}", "m", 1) with { CallKind = "missed", Type = "system" } }).ToArray();
        var other = Chat("messenger:other", "Messenger");
        var unrelated = Chat("google-direct:unrelated", "Google Messages");
        f.Backend.Chats = [.. people, other, unrelated];
        foreach (var chat in f.Backend.Chats) f.Backend.Rows[chat.Id] = [Message(chat.Id, "m", 1)];
        var first = await f.Merges.MergeAsync("One", [people[0], people[1]]);
        await f.Merges.MergeAsync("Two", [people[2], people[3]]);
        await f.Merges.MergeAsync("Three", [people[4], people[5]]);
        // A full inbox: half of it Voice conversations of another account, which each merge's Voice member is tested
        // against.
        f.Merges.Observe(Enumerable.Range(0, 2000).Select(n => n % 2 == 0 ? Chat($"messenger:many{n}", "Messenger")
            : Chat($"gvoice:elsewhere:t.m{n}", "Google Voice") with { AccountId = "another-account" }));
        var cache = new ConversationCache(f.Merges);
        var batch = new SyncBatch(cache);
        using var history = new ConversationViewModel(f.Reader, cache, merges: f.Merges);
        await history.OpenAsync(people[0]); await history.OpenAsync(unrelated);
        Check(cache.Peek(first) is not null);
        var ids = Enumerable.Range(0, 500).Select(n => "message-" + n).ToArray();
        var before = resolved;
        await batch.ApplyAsync(f.Backend, [new(RealtimeKind.MessageChanged, other.Id, ids)], false, history);
        var worked = resolved - before;
        Check(worked < 30 && cache.Peek(first) is not null);
        // A chat event naming a member drops what the window drew of its merged conversation, to be read again when it opens.
        await batch.ApplyAsync(f.Backend, [new(RealtimeKind.ChatChanged, null, [people[1].Id])], false, history);
        Check(cache.Peek(first) is null);
        Console.WriteLine($"PASS A batch of message ids is not resolved as conversations ({worked} member lookups for 500 ids); a member's event drops its merge's held history");
    }

    // A member with unread and nothing on the loaded page (Mom's missed call from weeks back) is read with the rest,
    // through its newest incoming message; one with nothing unread, or nothing incoming to mark through, is not.
    private static async Task UnseenMemberIsReadAsync()
    {
        var f = new Fixture();
        var text = Chat("google-direct:shown", "Google Messages");
        var call = Chat("messenger:unseen", "Messenger");
        f.Backend.Chats = [text, call];
        f.Backend.Rows[text.Id] = [Message(text.Id, "t1", 50)];
        f.Backend.Rows[call.Id] = [];
        var id = await f.Merges.MergeAsync("Unseen", [text, call]);
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
        await history.OpenAsync(text);
        Check(history.ActiveChatId == id && history.DisplayedReadTargets().All(m => m.ChatId == text.Id));
        var missed = call with { UnreadCount = 1, Preview = Message("elsewhere", "c1", 1) };
        var targets = history.MergedReadTargets([text, missed]);
        Check(targets.Count == 2 && targets.Any(m => m.ChatId == call.Id && m.Id == "c1"));
        Check(history.MergedReadTargets([text, missed with { UnreadCount = 0 }]).All(m => m.ChatId == text.Id));
        Check(history.MergedReadTargets([text, missed with { Preview = missed.Preview! with { IsOutgoing = true } }]).All(m => m.ChatId == text.Id));
        // Known to the merge (a call record from the calls stream) without being a list row: read all the same.
        f.Merges.Project([text, missed]);
        var unlisted = history.MergedReadTargets([text]);
        Check(unlisted.Any(m => m.ChatId == call.Id && m.Id == "c1") && history.MergedReadNote.Contains("members_unread=2 listed=1 on_page=1", StringComparison.Ordinal));
        Console.WriteLine("PASS Reading a merged conversation also reads a linked one whose unread is above the loaded page");
    }

    // A member shown only from its copy saved with the merge (one off its service's recent listing) never counts as
    // unread: the copy was taken when the merge was made, and an old Voice call record would hold its row bold and the
    // badge at 1 after Voice has it read. Read back into the list, as a merged read does, the service's own copy
    // counts.
    private static async Task SavedCopyIsNeverUnreadAsync()
    {
        var f = new Fixture();
        var text = Chat("google-direct:saved-text", "Google Messages") with { UnreadCount = 0 };
        var old = Chat("messenger:saved-old", "Messenger");
        f.Backend.Chats = [text, old];
        var id = await f.Merges.MergeAsync("Saved", [text, old]);
        f.Backend.Chats = [text];
        f.Backend.Unlisted = [old with { UnreadCount = 0 }];
        using var chats = new ChatListViewModel(new InboxState(f.Reader, f.State, f.Merges), merges: f.Merges);
        await chats.RefreshCommand.ExecuteAsync(null);
        Check(chats.Inbox.UnreadChatCount == 0 && chats.Chats.Single(c => c.Chat.Id == id).Chat.UnreadCount == 0);
        Check(f.Merges.Members(id).All(m => m.UnreadCount == 0) && f.Merges.SavedOnly(id) == 1);
        f.Backend.Unlisted = [old with { UnreadCount = 2 }];
        var (read, failed) = await chats.Inbox.ReadBackAsync([old.Id]);
        Check(read == 1 && failed == 0 && f.Merges.SavedOnly(id) == 0 && chats.Inbox.UnreadChatCount == 1 &&
            chats.Inbox.AllLoadedChats.Any(c => c.Id == old.Id) && chats.Chats.All(c => c.Chat.Id != old.Id));
        // One the list holds already (a change event brought it, maybe newer) is kept as it is.
        f.Backend.Unlisted = [old with { UnreadCount = 5 }];
        Check(await chats.Inbox.ReadBackAsync([old.Id]) == (1, 0) && chats.Inbox.AllLoadedChats.Single(c => c.Id == old.Id).UnreadCount == 2);
        f.Backend.DetailFail.Add("messenger:gone");
        Check(await chats.Inbox.ReadBackAsync(["messenger:gone"]) == (0, 1));
        // A saved copy says nothing about its being read either: a listed missed call older than it still counts.
        var g = new Fixture();
        var saved = Chat("google-direct:saved-later", "Google Messages") with { LastActivity = At.AddMinutes(5) };
        var missed = Chat("gvoice:synthetic:c.missed", "Google Voice") with { IsCallHistory = true };
        var both = await g.Merges.MergeAsync("Saved later", [saved, missed]);
        Check(g.Merges.Project([missed]).Single(c => c.Id == both).UnreadCount == 1);
        Console.WriteLine("PASS A merged member shown from its saved copy never counts as unread; read back, its service's copy does");
    }

    // A list rebuild must not observe every row by copying it or work out each merge's members twice, each time
    // copying every known conversation.
    private static async Task ProjectCopiesLessAsync()
    {
        var f = new Fixture();
        var people = Enumerable.Range(0, 6).Select(n => Chat($"google-direct:q{n}", "Google Messages")).ToArray();
        f.Backend.Chats = people;
        var ids = new[] { await f.Merges.MergeAsync("One", [people[0], people[1]]), await f.Merges.MergeAsync("Two", [people[2], people[3]]),
            await f.Merges.MergeAsync("Three", [people[4], people[5]]) };
        var rows = people.Select((p, n) => p with { UnreadCount = n, LastActivity = At.AddMinutes(n), Preview = Message(p.Id, "p", n) })
            .Concat(Enumerable.Range(0, 2000).Select(n => Chat($"messenger:row{n}", "Messenger"))).ToArray();
        f.Merges.Project(rows);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var projected = f.Merges.Project(rows);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated < 300_000 && projected.Count == rows.Length + 3);
        foreach (var (id, n) in ids.Select((id, n) => (id, n)))
        {
            var summary = projected.Single(c => c.Id == id);
            var expected = f.Merges.Summary(id, rows);
            Check(summary.MemberChatIds.SequenceEqual(expected.MemberChatIds) && summary.UnreadCount == expected.UnreadCount &&
                summary.Preview == expected.Preview && summary.LastActivity == expected.LastActivity && summary.UnreadCount == 4 * n + 1);
            Check(projected.Where(c => expected.MemberChatIds.Contains(c.Id)).All(c => c.MergedIntoChatId == id));
        }
        Check(projected.Where(c => c.Id.StartsWith("messenger:row", StringComparison.Ordinal)).All(c => c.MergedIntoChatId is null));
        Check(ReferenceEquals(f.Merges.Project(rows[6..]).First(), rows[6]) && f.Merges.Project([rows[0]]).Single(c => c.Id == rows[0].Id).MergedIntoChatId == ids[0]);
        Console.WriteLine($"PASS A list rebuild with merges projects the same rows without copying each one ({allocated / 1024} KB for 2,006 rows)");
        // A member filed as spam (an Instagram message request) is never marked read here, so it cannot hold its row
        // unread.
        var request = rows[0] with { UnreadCount = 0, Preview = Message(rows[0].Id, "sent", 9) with { IsOutgoing = true } };
        var spam = rows[1] with { UnreadCount = 3, IsSpam = true };
        Check(f.Merges.Project([request, spam]).Single(c => c.Id == ids[0]).UnreadCount == 0);
        Check(f.Merges.Project([request, spam with { IsSpam = false }]).Single(c => c.Id == ids[0]).UnreadCount == 3);
        Console.WriteLine("PASS A merged row does not count the unread of a member its service files as spam");
        // A member with no messages (Messenger dates an empty thread and gives it no snippet) is newer than the last
        // text and must not blank the row. With nothing to show anywhere, the newest member's time stands.
        var lastText = rows[0] with { LastActivity = At.AddMinutes(1), Preview = Message(rows[0].Id, "last", 1) };
        foreach (var empty in new[] { null, Message(rows[1].Id, "empty", 5) with { Text = "" } })
        {
            var emptyMember = rows[1] with { UnreadCount = 0, LastActivity = At.AddMinutes(5), Preview = empty };
            var shown = f.Merges.Project([lastText, emptyMember]).Single(c => c.Id == ids[0]);
            Check(shown.Preview == lastText.Preview && shown.LastActivity == lastText.LastActivity);
            var blank = f.Merges.Project([lastText with { Preview = empty }, emptyMember]).Single(c => c.Id == ids[0]);
            Check(blank.Preview == empty && blank.LastActivity == emptyMember.LastActivity);
            // Unread with no snippet is a newer message all the same: the row keeps its time, and a snooze reminder
            // reads the history for it.
            var unsaid = f.Merges.Project([lastText, emptyMember with { UnreadCount = 1 }]).Single(c => c.Id == ids[0]);
            Check(unsaid.Preview == empty && unsaid.LastActivity == emptyMember.LastActivity);
        }
        // Meta AI's reply Messenger can't show is blank but drawn as its notice, so it is something to show.
        var metaAi = Message("messenger:meta", "meta-ai", 5) with { SenderId = MetaAiMessages.SenderId, Text = "" };
        var metaAiRow = f.Merges.Project([lastText, rows[1] with { UnreadCount = 0, LastActivity = At.AddMinutes(5), Preview = metaAi }]).Single(c => c.Id == ids[0]);
        Check(metaAiRow.Preview == metaAi);
        Console.WriteLine("PASS A merged row shows the newest member with something to show, not a newer empty conversation");
        // A missed call from weeks back sits above the loaded page and is never read there; newer read text puts it
        // behind.
        var text = rows[2] with { UnreadCount = 0, LastActivity = At.AddDays(14) };
        var call = rows[3] with { UnreadCount = 1, IsCallHistory = true, LastActivity = At };
        var settled = new List<string>();
        f.Merges.CallRecordsSettled += (_, calls) => settled.AddRange(calls.Select(c => c.Id));
        var behind = f.Merges.Project([text, call]);
        Check(behind.Single(c => c.Id == ids[1]).UnreadCount == 0 && behind.Single(c => c.Id == call.Id).UnreadCount == 0);
        // Shown read here, so Voice is told once, and not again for the same call on the next rebuild.
        f.Merges.Project([text, call]);
        Check(settled.SequenceEqual([call.Id]));
        var after = f.Merges.Project([text, call with { LastActivity = At.AddDays(15) }]);
        Check(after.Single(c => c.Id == ids[1]).UnreadCount == 1 && after.Single(c => c.Id == call.Id).UnreadCount == 1);
        var unseen = f.Merges.Project([text with { UnreadCount = 2 }, call]);
        Check(unseen.Single(c => c.Id == ids[1]).UnreadCount == 3 && unseen.Single(c => c.Id == call.Id).UnreadCount == 1);
        // A text on another service is never judged by time: it may be unseen content.
        var oldText = f.Merges.Project([text, rows[3] with { UnreadCount = 1, LastActivity = At }]);
        Check(oldText.Single(c => c.Id == ids[1]).UnreadCount == 1);
        Check(settled.SequenceEqual([call.Id]));
        // The unread call at day 15 left the page while the text was read past it (a refresh, or a read-here mark on
        // another device): no row to tell Voice of.
        f.Merges.Project([text, call with { LastActivity = At.AddDays(15) }]);
        var gone = f.Merges.Project([text with { LastActivity = At.AddDays(16) }]);
        Check(gone.Single(c => c.Id == ids[1]).UnreadCount == 0 && settled.SequenceEqual([call.Id]));
        Console.WriteLine("PASS A merged row stops counting a call record older than what the conversation has been read through, and says so once for Voice to be told");
    }

    // A whole merged paging token is every service's unread page, so the stall check keeps each page's by digest.
    private static async Task SeenCursorsStaySmallAsync()
    {
        var f = new Fixture();
        var chats = new[] { Chat("google-direct:sa", "Google Messages"), Chat("messenger:sb", "Messenger"), Chat("instagram:sc", "Instagram") };
        f.Backend.Chats = chats;
        for (var s = 0; s < 3; s++) f.Backend.Rows[chats[s].Id] = Enumerable.Range(0, 400).Select(n => Message(chats[s].Id, "m" + n, 3 * n + s)).ToList();
        var id = await f.Merges.MergeAsync("Three services", [.. chats]);
        var cache = new ConversationCache();
        using var history = new ConversationViewModel(f.Reader, cache, merges: f.Merges);
        await history.OpenAsync(chats[0]);
        var pages = 1;
        while (history.HasMore && pages < 40) { await history.LoadOlderCommand.ExecuteAsync(null); pages++; }
        var snapshot = cache.Peek(id)!;
        var seen = snapshot.SeenCursors.Sum(s => s.Length);
        Check(snapshot.AtLimit && snapshot.Messages.Count == ConversationCache.MaxMessages && pages >= 12 && !snapshot.PaginationStalled);
        Check(snapshot.SeenCursors.Count >= 12 && snapshot.SeenCursors.All(s => s.Length <= 256) && seen < 2048);
        Console.WriteLine($"PASS Merged paging remembers each page's token by digest ({snapshot.SeenCursors.Count} pages in {seen} characters; one token is {snapshot.Cursor?.Length ?? 0})");
    }

    // A service not answering yet keeps the rows its thread copy holds, and the others keep theirs.
    private static async Task UnavailableKeepsAnsweredAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:ua", "Google Messages"); var b = Chat("messenger:ub", "Messenger");
        f.Backend.Chats = [a, b];
        f.Backend.Rows[a.Id] = Enumerable.Range(0, 150).Select(n => Message(a.Id, "a" + n, 2 * n)).ToList();
        f.Backend.Rows[b.Id] = Enumerable.Range(0, 150).Select(n => Message(b.Id, "b" + n, 2 * n + 1)).ToList();
        await f.Merges.MergeAsync("Startup", [a, b]);
        var held = new HeldCopies();
        held.Hold(a.Id, f.Backend.Rows[a.Id]);
        held.Hold(b.Id, f.Backend.Rows[b.Id]);
        f.Backend.NotReady.Add(a.Id);
        using var cold = new ConversationViewModel(f.Reader, new ConversationCache(), _ => TimeSpan.FromHours(1), f.Merges, copies: held)
            { ProgressDelay = TimeSpan.Zero, StartupQuiet = TimeSpan.Zero, CachedRecoveryGrace = TimeSpan.FromSeconds(5) };
        await cold.OpenAsync(a);
        // Drawn a page at a time from what is held, nothing read.
        Check(cold.Messages.Count == ConversationViewModel.DrawnRows && cold.HasMore);
        var reads = f.Backend.PageReads.Count;
        for (var load = 0; load < 10 && cold.Messages.Count < 300; load++) await cold.LoadOlderCommand.ExecuteAsync(null);
        Check(f.Backend.PageReads.Count == reads);
        Check(cold.Messages.Count == 300 && cold.Messages.Count(m => m.Message.ChatId == a.Id) == 150 && cold.Messages.Count(m => m.Message.ChatId == b.Id) == 150);
        f.Backend.NotReady.Clear();
        await cold.ApplyEventsAsync(f.Backend, [], true, default);
        Check(cold.Messages.Count == 300 && cold.Messages.Select(m => MessageIdentity.Key(m.Message)).Distinct().Count() == 300);
        Console.WriteLine("PASS A linked service still connecting keeps the other services' earlier rows as well as its own");
    }

    // A search result's window around a moment is read only from the members that keep their history here. Joined to
    // the history, Google's older rows would go in with nothing of Instagram's from then: a gap that paging fills only
    // until the history is full. Such a window is drawn as a window instead.
    private static async Task WindowJoinsOnlyWholeAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:win", "Google Messages"); var b = Chat("instagram:win", "Instagram");
        f.Backend.Chats = [a, b];
        f.Backend.Rows[a.Id] = Enumerable.Range(0, 100).Select(n => Message(a.Id, "a" + n, 2 * n)).ToList();
        f.Backend.Rows[b.Id] = Enumerable.Range(0, 100).Select(n => Message(b.Id, "b" + n, 2 * n + 1)).ToList();
        await f.Merges.MergeAsync("Window", [a, b]);
        var windows = new MergedHistoryWindows(new MemberWindows(f.Backend, a.Id), f.Merges);
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, windows: windows);
        var target = f.Backend.Rows[a.Id][60];
        Check(await history.OpenSearchResultAsync(new(a, target)));
        Check(history.IsInWindow && history.Messages.All(m => m.Message.ChatId == a.Id));
        history.LeaveWindow();
        var loaded = history.Messages.Select(m => MessageIdentity.Key(m.Message)).ToHashSet();
        var oldest = history.Messages.Min(m => m.Message.Timestamp);
        Check(!loaded.Contains(MessageIdentity.Key(target)) &&
            f.Backend.Rows.Values.SelectMany(rows => rows).Where(m => m.Timestamp > oldest).All(m => loaded.Contains(MessageIdentity.Key(m))));
        Console.WriteLine("PASS A merged search window missing a service's rows is drawn as a window, never joined to the history");
    }
    private sealed class MemberWindows(Backend backend, string member) : IHistoryWindowReader
    {
        public bool CanReadWindow(string chatId) => chatId == member;
        public Task<HistoryWindow> ReadWindowAsync(string chatId, DateTimeOffset at, int older, int newer, CancellationToken cancellationToken = default)
        {
            var cut = MergedHistoryWindows.Cut([.. backend.Rows[chatId].OrderBy(m => m.Timestamp)], at, older, newer);
            return Task.FromResult(new HistoryWindow(cut.Messages, cut.MoreOlder, cut.MoreNewer));
        }
    }

    // An event in one linked service asks only that service for the conversation's details again.
    private static async Task NamedMembersOnlyAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:na", "Google Messages"); var b = Chat("instagram:nb", "Instagram");
        f.Backend.Chats = [a, b];
        f.Backend.Rows[a.Id] = [Message(a.Id, "one", 1)]; f.Backend.Rows[b.Id] = [Message(b.Id, "two", 2)];
        await f.Merges.MergeAsync("Two services", [a, b]);
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
        await history.OpenAsync(a);
        var google = f.Backend.DetailReads[a.Id]; var instagram = f.Backend.DetailReads[b.Id];
        f.Backend.Rows[a.Id].Add(Message(a.Id, "three", 3));
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["three"], true)], false, default);
        Check(f.Backend.DetailReads[a.Id] == google + 1 && f.Backend.DetailReads[b.Id] == instagram && history.Messages.Count == 3);
        // A chat event names its conversation by id, and a full batch still asks every service.
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.ChatChanged, null, [b.Id])], false, default);
        Check(f.Backend.DetailReads[a.Id] == google + 1 && f.Backend.DetailReads[b.Id] == instagram + 1);
        await history.ApplyEventsAsync(f.Backend, [], true, default);
        Check(f.Backend.DetailReads[a.Id] == google + 2 && f.Backend.DetailReads[b.Id] == instagram + 2);
        Console.WriteLine("PASS An ordinary batch reads again only the linked services it names; a full batch reads them all");
    }

    // The list paging in an older Voice call record of the same person changes the merge with nobody editing it. Load
    // earlier still takes the token made before rather than stopping with a connection error.
    private static async Task CallRecordJoinsWhilePagingAsync()
    {
        var f = new Fixture();
        var voice = Chat("gvoice:account:t.caller", "Google Voice") with { AccountId = "voice-account", Participants = [new("voice-caller", "Synthetic")] };
        var b = Chat("messenger:cb", "Messenger");
        var call = voice with { Id = "gvoice:account:recent-call", Preview = Message("gvoice:account:recent-call", "recent-call", 90) with { CallKind = "missed", Type = "system" } };
        var older = voice with { Id = "gvoice:account:older-call", Preview = Message("gvoice:account:older-call", "older-call", 5) with { CallKind = "missed", Type = "system" } };
        f.Backend.Chats = [voice, b, call];
        f.Backend.Rows[voice.Id] = Enumerable.Range(100, 200).Select(n => Message(voice.Id, "v" + n, n)).ToList();
        f.Backend.Rows[b.Id] = [Message(b.Id, "early", 1)];
        var id = await f.Merges.MergeAsync("Caller", [voice, b]);
        await f.Reader.GetChatsAsync();
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
        await history.OpenAsync(voice);
        await history.LoadOlderCommand.ExecuteAsync(null);
        Check(history.HasMore && !history.OlderLoadFailed);
        f.Merges.Observe([older]);
        Check(f.Merges.Members(id).Any(m => m.Id == older.Id));
        while (history.HasMore && !history.OlderLoadFailed) await history.LoadOlderCommand.ExecuteAsync(null);
        Check(!history.OlderLoadFailed && history.Messages.Count(m => m.Message.Id == "older-call") == 1 && history.Messages.Count == 203);
        Console.WriteLine("PASS Load earlier follows a Voice call record joining the merge while it pages");
    }

    private static void CheckUnmergeTarget()
    {
        var google = Chat("google-direct:ta", "Google Messages");
        var route = Chat("gvoice:account:t.person", "Google Voice");
        var loaded = new HashSet<string>([google.Id], StringComparer.Ordinal);
        Check(MergedConversations.UnmergeTarget(route.Id, [route, google], loaded) == google.Id);
        Check(MergedConversations.UnmergeTarget(google.Id, [route, google], loaded) == google.Id);
        Check(MergedConversations.UnmergeTarget(route.Id, [route], loaded) is null);
        Console.WriteLine("PASS Unmerge reopens a conversation the list shows, never a Voice text route made up for a call");
    }

    // The window's unmerge, step by step: the loaded rows are read before the unmerge, while the list still shows the
    // merged row in place of its members, and the target opens from its own row afterwards. The target's details are
    // not read: that throws for a signed-out service, which would be reported as the unmerge failing.
    private static async Task UnmergeReopensListRowAsync()
    {
        var f = new Fixture();
        var g = Chat("google-direct:ua", "Google Messages"); var i = Chat("instagram:ub", "Instagram");
        f.Backend.Chats = [g, i];
        f.Backend.Rows[g.Id] = [Message(g.Id, "g1", 1)]; f.Backend.Rows[i.Id] = [Message(i.Id, "i1", 2)];
        var id = await f.Merges.MergeAsync("Unmerged", [g, i]);
        using var list = new ChatListViewModel(new InboxState(f.Backend, f.State, f.Merges), merges: f.Merges);
        await list.RefreshCommand.ExecuteAsync(null);
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
        await history.OpenAsync(list.Chats.Single(row => row.Chat.Id == id).Chat);
        Check(history.ActiveChatId == id && history.SendChatId == i.Id && !list.Chats.Any(row => row.Chat.Id == i.Id));
        var loaded = list.Inbox.AllLoadedChats.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var target = MergedConversations.UnmergeTarget(history.SendChatId, f.Merges.Members(id), loaded);
        Check(!loaded.Contains(id) && target == i.Id);
        history.Deselect();
        await f.Merges.UnmergeAsync(id);
        list.Inbox.Publish();
        f.Backend.DetailFail.Add(i.Id); f.Backend.Fail.Add(i.Id);
        var detailsFailed = false;
        try { await f.Reader.GetChatAsync(i.Id); } catch (BackendException) { detailsFailed = true; }
        Check(detailsFailed);
        var row = list.Inbox.AllLoadedChats.Single(c => c.Id == target);
        await history.OpenAsync(row);
        Check(row.MergedIntoChatId is null && history.ActiveChatId == i.Id);
        Check(list.Chats.Any(item => item.Chat.Id == i.Id) && list.Chats.Any(item => item.Chat.Id == g.Id) && !list.Chats.Any(item => item.Chat.Id == id));
        Console.WriteLine("PASS Unmerge opens its target from the list's own row, taken from the rows loaded before it, even with that service signed out");
    }

    // Adding a conversation to a merged one: local only, like merging. The history is read again with the added
    // service, and pages on across all three.
    private static async Task AddMemberAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:aa", "Google Messages"); var b = Chat("messenger:ab", "Messenger"); var c = Chat("instagram:ac", "Instagram");
        f.Backend.Chats = [a, b, c];
        f.Backend.Rows[a.Id] = Enumerable.Range(0, 150).Select(n => Message(a.Id, "a" + n, 3 * n)).ToList();
        f.Backend.Rows[b.Id] = Enumerable.Range(0, 150).Select(n => Message(b.Id, "b" + n, 3 * n + 1)).ToList();
        f.Backend.Rows[c.Id] = [.. Enumerable.Range(0, 150).Select(n => Message(c.Id, "c" + n, 3 * n + 2)), Message(c.Id, "c-late", 460)];
        var labels = new LabelStore(new PrivateState(new Store(), new Tokens()));
        await labels.EnsureLoadedAsync();
        var work = labels.Create("Work", "blue", applyTo: c.Id);
        var id = await f.Merges.MergeAsync("Alex", [a, b]);
        await f.Merges.SetAsync(id, g => g with { Pinned = true, Muted = true });
        f.Clock.Now = At.AddMinutes(455);
        await f.Merges.RememberSendingRouteAsync(id, b.Id);
        var cache = new ConversationCache();
        using var history = new ConversationViewModel(f.Reader, cache, merges: f.Merges);
        await history.OpenAsync(a);
        await history.LoadOlderCommand.ExecuteAsync(null);
        // More than a page loaded before the add: the newest page (which ends where a service runs out) and one older
        // one.
        var loaded = history.Messages.Count;
        Check(history.SendChatId == b.Id && loaded > 80 && history.HasMore && !history.Members.Any(m => m.Id == c.Id));

        f.Clock.Now = At.AddMinutes(470);
        await f.Merges.AddMembersAsync(id, [c]);
        Check(labels.Merge(id, f.Merges.Members(id).Select(m => m.Id)) && labels.For(id).SequenceEqual([work]) && labels.For(c.Id).Count == 0);
        cache.Remove(id);
        await history.ReloadMembershipAsync();
        Check(f.Merges.Members(id).Select(m => m.Id).SequenceEqual([a.Id, b.Id, c.Id]) && f.Merges.DisplayId(c.Id) == id);
        // The added service is a sending choice, and the choice already made stays: everything it brought was sent
        // before it was added.
        Check(history.Members.Any(m => m.Id == c.Id) && history.SendChatId == b.Id && f.Merges.Find(id)?.SendingRoute?.ChatId == b.Id);
        Check(history.Messages.Any(m => m.Message.Id == "c-late"));
        // Read back as the next start would: the merged row's own settings and the kept choice, moved to the time of
        // the add.
        var restarted = new MergedConversations(f.State);
        await restarted.EnsureLoadedAsync();
        Check(restarted.Find(id) is { Title: "Alex", Pinned: true, Muted: true } kept && kept.Members.Length == 3
            && kept.SendingRoute == new ManualSendingRoute(b.Id, At.AddMinutes(470)));
        while (history.HasMore) await history.LoadOlderCommand.ExecuteAsync(null);
        Check(history.Messages.Count == 451 && history.Messages.Select(m => MessageIdentity.Key(m.Message)).Distinct().Count() == 451);
        Console.WriteLine("PASS Adding a conversation reads the merge again with it, pages on to every row once and keeps the sending choice");

        f.Backend.Rows[c.Id].Add(Message(c.Id, "c-after", 480));
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, c.Id, ["c-after"], true)], false, default);
        Check(f.Merges.Find(id)?.SendingRoute is null && history.SendChatId == c.Id);
        var reloaded = new MergedConversations(f.State);
        await reloaded.EnsureLoadedAsync();
        Check(reloaded.Find(id) is { Title: "Alex", Pinned: true, Muted: true } group && group.Members.Select(m => m.Id).SequenceEqual([a.Id, b.Id, c.Id]));
        await f.Merges.UnmergeAsync(id);
        Check(labels.Unmerge(id, [a.Id, b.Id, c.Id]) && new[] { a.Id, b.Id, c.Id }.All(member => labels.For(member).SequenceEqual([work])));
        Check(f.Merges.Project([a, b, c]) is { Count: 3 } rows && rows.All(r => r.MergedIntoChatId is null));
        Console.WriteLine("PASS An added conversation survives reload, a later arrival on it ends the choice, and unmerge restores all three with labels");
    }

    private static async Task AddMemberRejectionsAsync()
    {
        var f = new Fixture();
        var chats = Enumerable.Range(0, 10).Select(n => Chat($"google-direct:r{n}", "Google Messages")).ToArray();
        var voice = Chat("gvoice:account:t.shared", "Google Voice") with { AccountId = "voice-account", Participants = [new("voice-shared", "Synthetic")] };
        var voiceCall = voice with { Id = "gvoice:account:shared-call", Preview = Message("gvoice:account:shared-call", "call", 1) with { CallKind = "missed", Type = "system" } };
        f.Backend.Chats = [.. chats, voice, voiceCall];
        var id = await f.Merges.MergeAsync("Target", [chats[0], chats[1]]);
        var other = await f.Merges.MergeAsync("Other", [chats[2], voice]);
        await Throws(() => f.Merges.AddMembersAsync(id, [chats[0]]));
        await Throws(() => f.Merges.AddMembersAsync(id, [chats[2]]));
        await Throws(() => f.Merges.AddMembersAsync(id, [chats[3] with { Type = "group" }]));
        await Throws(() => f.Merges.AddMembersAsync(id, [chats[3] with { IsSpam = true }]));
        await Throws(() => f.Merges.AddMembersAsync(id, [voiceCall]));
        await Throws(() => f.Merges.AddMembersAsync(id, [.. chats[3..10]]));
        await Throws(() => f.Merges.AddMembersAsync("merged:missing", [chats[3]]));
        await Throws(() => f.Merges.AddMembersAsync(id, []));
        f.Tokens.Profile = "different-profile";
        await Throws(() => f.Merges.AddMembersAsync(id, [chats[3]]));
        f.Tokens.Profile = "synthetic-profile";
        await f.Merges.EnsureLoadedAsync();
        Check(f.Merges.Find(id)?.Members.Length == 2 && f.Merges.Find(other)?.Members.Length == 2);
        await f.Merges.AddMembersAsync(id, [.. chats[3..9]]);
        Check(f.Merges.Find(id)?.Members.Length == MergedConversations.MaxMembers);
        await Throws(() => f.Merges.AddMembersAsync(id, [chats[9]]));
        Console.WriteLine("PASS Adding refuses members of any merge, groups, spam, a Voice person merged elsewhere, a ninth conversation and another profile");
    }

    // A merge whose added service has no thread copy yet is not drawn from the others' copies first: it would show
    // without the added service, then gain it.
    private static async Task AddedMemberColdOpenAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:ca", "Google Messages"); var b = Chat("messenger:cb2", "Messenger"); var c = Chat("instagram:cc", "Instagram");
        f.Backend.Chats = [a, b, c];
        foreach (var (chat, n) in new[] { a, b, c }.Select((chat, n) => (chat, n)))
            f.Backend.Rows[chat.Id] = Enumerable.Range(0, 5).Select(m => Message(chat.Id, "r" + m, 3 * m + n)).ToList();
        var id = await f.Merges.MergeAsync("Saved first", [a, b]);
        var held = new HeldCopies();
        held.Hold(a.Id, f.Backend.Rows[a.Id]);
        held.Hold(b.Id, f.Backend.Rows[b.Id]);
        async Task<(int Renders, int Rows)> ColdOpenAsync()
        {
            using var cold = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held);
            var renders = 0;
            cold.HistoryChanged += (_, _) => renders++;
            await cold.OpenAsync(a);
            return (renders, cold.Messages.Count);
        }
        // Every member held, the held copies draw first; the read after them changes nothing and draws nothing again.
        var firstOpen = await ColdOpenAsync();
        if (firstOpen != (1, 10)) throw new Exception("held open " + firstOpen);
        await f.Merges.AddMembersAsync(id, [c]);
        var added = await ColdOpenAsync();
        if (added != (1, 15)) throw new Exception("added open " + added);
        Console.WriteLine("PASS A merged conversation added to since its history was saved opens straight to the history with the added service");
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) { if (!condition) throw new Exception("Merged conversation assertion failed at MergedConversationChecks.cs:" + line); }
    private static async Task CheckStartupRecoveryAsync(ChatSummary a, ChatSummary b)
    {
        var f = new Fixture();
        f.Backend.Chats = [a, b];
        f.Backend.Rows[a.Id] = [Message(a.Id, "saved-a", 1)];
        f.Backend.Rows[b.Id] = [Message(b.Id, "saved-b", 2)];
        var id = await f.Merges.MergeAsync("Synthetic startup", [a, b]);
        // Both sources' thread copies held from an earlier run, as after a cold launch.
        var held = new HeldCopies();
        held.Hold(a.Id, f.Backend.Rows[a.Id]);
        held.Hold(b.Id, f.Backend.Rows[b.Id]);
        f.Backend.NotReady.Add(a.Id);
        var waiting = await f.Reader.GetMessagesAsync(id);
        Check(waiting.IsRefreshing && waiting.Warning is null && waiting.UnavailableScopes!.SequenceEqual([a.Id]));
        Check(waiting.Items.Single().ChatId == b.Id);
        Console.WriteLine("PASS A linked service still connecting retains its missing-source scope without becoming an error");

        using (var vm = new ConversationViewModel(f.Reader, new ConversationCache(), _ => TimeSpan.FromHours(1), f.Merges, copies: held)
            { ProgressDelay = TimeSpan.FromMilliseconds(30), StartupQuiet = TimeSpan.Zero, CachedRecoveryGrace = TimeSpan.FromSeconds(5) })
        {
            var notices = new List<string>();
            vm.PropertyChanged += (_, change) => { if (change.PropertyName == nameof(vm.Status) && !vm.StatusIsAdvisory) notices.Add(vm.Status); };
            await vm.OpenAsync(a);
            Check(vm.Messages.Count == 2 && vm.IsWaitingForInitialRecovery && vm.StatusIsAdvisory);
            Check(vm.DisplayedReadTargets().All(target => target.ChatId != a.Id));
            await Until(() => vm.ShowRecoveryLoading);
            // Repeated partial readiness and an ordinary provider failure share the existing bounded recovery.
            await vm.ApplyEventsAsync(f.Backend, [], true, default);
            f.Backend.NotReady.Clear(); f.Backend.Fail.Add(a.Id);
            await vm.ApplyEventsAsync(f.Backend, [], true, default);
            Check(vm.Messages.Count == 2 && vm.ShowRecoveryLoading && vm.StatusIsAdvisory && notices.Count == 0);
            f.Backend.Fail.Clear(); f.Backend.Refreshing.Add(a.Id);
            await vm.ApplyEventsAsync(f.Backend, [], true, default);
            Check(vm.IsWaitingForInitialRecovery && vm.StatusIsAdvisory);
            f.Backend.Refreshing.Clear();
            await vm.ApplyEventsAsync(f.Backend, [], true, default);
            Check(!vm.IsWaitingForInitialRecovery && !vm.ShowRecoveryLoading && vm.StatusIsAdvisory && notices.Count == 0);
            Check(vm.DisplayedReadTargets().Count == 2);
        }
        Console.WriteLine("PASS Merged cold-start restoration keeps cached rows and only a delayed floating progress state until every source is ready");

        f.Backend.Fail.Add(a.Id);
        using (var vm = new ConversationViewModel(f.Reader, new ConversationCache(), _ => TimeSpan.FromMilliseconds(20), f.Merges, copies: held)
            { ProgressDelay = TimeSpan.Zero, StartupQuiet = TimeSpan.Zero, CachedRecoveryGrace = TimeSpan.FromMilliseconds(180) })
        {
            await vm.OpenAsync(a);
            Check(vm.ShowRecoveryLoading && vm.StatusIsAdvisory);
            await Until(() => !vm.IsWaitingForInitialRecovery && !vm.StatusIsAdvisory);
            var terminal = vm.Status;
            var reads = f.Backend.HistoryReadCount;
            // Fixed: the view model gives no signal that it will read nothing more; a late read would show after a moment.
            await Task.Delay(100);
            Check(!vm.ShowRecoveryLoading && f.Backend.HistoryReadCount == reads && terminal.Contains("linked history is unavailable"));
            // A later partial event must not erase the notice, revive the spinner or start a fresh grace period.
            await vm.ApplyEventsAsync(f.Backend, [], true, default);
            f.Backend.Fail.Clear(); f.Backend.NotReady.Add(a.Id);
            await vm.ApplyEventsAsync(f.Backend, [], true, default);
            Check(vm.Status == terminal && !vm.StatusIsAdvisory && !vm.IsWaitingForInitialRecovery && !vm.ShowRecoveryLoading);
            f.Backend.NotReady.Clear();
            await vm.ApplyEventsAsync(f.Backend, [], true, default);
            Check(vm.StatusIsAdvisory && !vm.IsWaitingForInitialRecovery && vm.Messages.Count == 2);
        }
        Console.WriteLine("PASS Persistent linked-history failure becomes actionable once, survives further partial reads, and clears after actual recovery");

        // The same immediate pill, inside the launch quiet period: recovery is under way, but nothing announces it yet.
        f.Backend.NotReady.Add(a.Id);
        using (var vm = new ConversationViewModel(f.Reader, new ConversationCache(), _ => TimeSpan.FromHours(1), f.Merges, copies: held)
            { ProgressDelay = TimeSpan.Zero, StartupQuiet = TimeSpan.FromDays(1), CachedRecoveryGrace = TimeSpan.FromSeconds(5) })
        {
            await vm.OpenAsync(a);
            // Fixed: the grace period gives no signal; a spinner it turned on early would show after a moment.
            await Task.Delay(100);
            Check(vm.IsWaitingForInitialRecovery && !vm.ShowRecoveryLoading && vm.Messages.Count > 0);
        }
        f.Backend.NotReady.Clear();
        Console.WriteLine("PASS The updating pill stays hidden inside the launch quiet period while recovery continues");

        f.Backend.NotReady.Add(a.Id);
        using (var vm = new ConversationViewModel(f.Reader, new ConversationCache(), _ => TimeSpan.FromMilliseconds(20), f.Merges, copies: held)
            { ProgressDelay = TimeSpan.Zero, CachedRecoveryGrace = TimeSpan.FromSeconds(5) })
        {
            var readStart = f.Backend.HistoryReadCount;
            await vm.OpenAsync(a);
            await Until(() => f.Backend.HistoryReadCount >= readStart + 4);
            // A successful merged call with only one source answered is not a successful recovery recheck.
            Check(vm.IsWaitingForInitialRecovery && vm.StatusIsAdvisory && vm.Messages.Count == 2);
            f.Backend.NotReady.Clear();
            await Until(() => !vm.IsWaitingForInitialRecovery);
            Check(vm.StatusIsAdvisory && vm.DisplayedReadTargets().Count == 2);
        }
        Console.WriteLine("PASS Automatic merged recovery does not settle on a successful but incomplete provider page");
        await SingleReceiptAsync();
    }

    // A merged conversation is one conversation on screen: one receipt under its newest message, whichever service that
    // message went by, in that service's own terms — not one receipt (and one lock) per linked service.
    private static async Task SingleReceiptAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:ra", "Google Messages") with { IsEncrypted = true };
        var b = Chat("messenger:rb", "Messenger") with { IsEncrypted = true };
        f.Backend.Chats = [a, b];
        f.Backend.Rows[a.Id] = [Message(a.Id, "same", 1) with { IsOutgoing = true, Delivery = new("SUCCESS", 1, true, null, new Dictionary<string, bool?>()), Transport = "RCS", IsEncrypted = true }];
        f.Backend.Rows[b.Id] = [Message(b.Id, "same", 2) with { IsOutgoing = true, Delivery = new("SUCCESS", 1, null, null, new Dictionary<string, bool?>()) }];
        await f.Merges.MergeAsync("Combined", [a, b]);
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
        await history.OpenAsync(a);
        Check(history.Messages.Count == 2 && history.Messages.Count(row => row.ShowReceipt) == 1 && history.Messages.Count(row => row.ShowLock) == 1);
        var older = history.Messages.Single(row => row.Message.ChatId == a.Id);
        var newest = history.Messages.Single(row => row.Message.ChatId == b.Id);
        Check(newest.ShowReceipt && newest.ShowLock && newest.ReceiptStage == "delivered");
        // The older message keeps its own service's state for the tooltip and Message details.
        Check(!older.ShowReceipt && !older.ShowLock && older.ReceiptStage == "read" && older.Status == "Read");
        // A reply on either service retires it, as in a single conversation.
        f.Backend.Rows[a.Id].Add(Message(a.Id, "reply", 3) with { Transport = "RCS", IsEncrypted = true });
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["reply"], true)], false, default);
        Check(history.Messages.Count == 3 && !history.Messages.Any(row => row.ShowReceipt) && history.Messages.Count(row => row.ShowLock) == 1 &&
            history.Messages[^1].ShowLock);
        // A Google reply that fell back to SMS takes the newest place and gets no lock, and no older message inherits
        // it: the Messenger message, still encrypted, is no longer the newest.
        f.Backend.Rows[a.Id].Add(Message(a.Id, "fallback", 4) with { Transport = "SMS" });
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["fallback"], true)], false, default);
        Check(history.Messages.Count == 4 && !history.Messages.Any(row => row.ShowLock) && history.Messages[^1].SourceChat.IsEncrypted == true);
        Console.WriteLine("PASS A merged conversation shows one lock at most, under its newest message across services, and none under an SMS fallback");
        await ReceiptWithoutReloadAsync();
    }

    // A receipt in a merged conversation redraws the rows it names from what their service already has. Reading every
    // member's newest page again for it would be a request to each service — Instagram's among them — per receipt.
    private static async Task ReceiptWithoutReloadAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:qa", "Google Messages");
        var b = Chat("instagram:qb", "Instagram");
        f.Backend.Chats = [a, b];
        f.Backend.Rows[a.Id] = [Message(a.Id, "earlier", 1)];
        f.Backend.Rows[b.Id] = [Message(b.Id, "sent", 2) with { IsOutgoing = true, Delivery = new("SUCCESS", null, null, null, new Dictionary<string, bool?>()) }];
        await f.Merges.MergeAsync("Combined", [a, b]);
        var cache = new ConversationCache();
        var batch = new SyncBatch(cache);
        using var history = new ConversationViewModel(f.Reader, cache, merges: f.Merges);
        await history.OpenAsync(a);
        Check(history.Messages[^1].ReceiptStage == "sent");
        var reads = f.Backend.HistoryReadCount;
        var read = new Dictionary<string, bool?> { [b.Id + ":person"] = true };
        f.Backend.Rows[b.Id][0] = f.Backend.Rows[b.Id][0] with { Delivery = new("SUCCESS", null, null, null, read) };
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, b.Id, ["sent"], false, ReceiptOnly: true)], false, default);
        Check(f.Backend.HistoryReadCount == reads && history.Messages.Count == 2 && history.Messages[^1].ReceiptStage == "read");
        // Edits and named arrivals use the same lookup; none needs unrelated linked history.
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, b.Id, ["sent"], false)], false, default);
        Check(f.Backend.HistoryReadCount == reads && history.Messages[^1].ReceiptStage == "read");
        Console.WriteLine("PASS A receipt in a merged conversation redraws its row without reading any service's history again");
        await ArrivalBeforeDetailsAsync();
        await ConcurrentOpenAsync();
        await FirstPageEndsWhereServiceRunsOutAsync();
        await SpliceOneMemberAsync();
        await CurrentCopiesAsync();
        await DrawnFloorAsync();
        await SameReadAsync();
        await SlowRenderLineAsync();
        await ManyMemberLabelsAsync();
    }

    // A chat event in one linked service reads that service's newest page and puts it among the rows already loaded,
    // rather than reading every service's newest page again. Others' rows stay the very objects they were; a full
    // resync, and a page that could leave a gap, still read every service.
    private static async Task SpliceOneMemberAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:sp", "Google Messages"); var b = Chat("messenger:sp", "Messenger"); var c = Chat("instagram:sp", "Instagram");
        f.Backend.Chats = [a, b, c];
        for (var s = 0; s < 3; s++) f.Backend.Rows[f.Backend.Chats[s].Id] = Enumerable.Range(0, 40).Select(n => Message(f.Backend.Chats[s].Id, "m" + n, 3 * n + s)).ToList();
        var id = await f.Merges.MergeAsync("Three services", [a, b, c]);
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
        var lines = new List<string>();
        history.Timed += (_, line) => lines.Add(line);
        await history.OpenAsync(a);
        Check(history.HasMore && history.Messages.Count is >= 30 and < 80);
        ChatMessage[] Rows(string chat) => history.Messages.Select(m => m.Message).Where(m => m.ChatId == chat).ToArray();
        bool Ordered() => history.Messages.Zip(history.Messages.Skip(1)).All(p => p.First.Message.Timestamp <= p.Second.Message.Timestamp);
        bool Distinct() => history.Messages.Select(m => MessageIdentity.Key(m.Message)).Distinct().Count() == history.Messages.Count;
        var others = Rows(b.Id).Concat(Rows(c.Id)).ToArray();
        // Unannounced: an arrival, an edit and a deletion in the newest page of one service.
        f.Backend.Rows[a.Id].Add(Message(a.Id, "arrival", 200));
        var edited = f.Backend.Rows[a.Id].FindIndex(m => m.Id == "m38");
        f.Backend.Rows[a.Id][edited] = f.Backend.Rows[a.Id][edited] with { Text = "Synthetic edited" };
        f.Backend.Rows[a.Id].RemoveAll(m => m.Id == "m37");
        f.Backend.PageReads.Clear(); lines.Clear();
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.ChatChanged, a.Id)], false, default);
        Check(f.Backend.PageReads.SequenceEqual([(a.Id, (string?)null)]));
        var after = Rows(b.Id).Concat(Rows(c.Id)).ToArray();
        Check(after.Length == others.Length && after.Zip(others).All(p => ReferenceEquals(p.First, p.Second)));
        Check(history.Messages[^1].Message.Id == "arrival" && Rows(a.Id).Single(m => m.Id == "m38").Text == "Synthetic edited" && !Rows(a.Id).Any(m => m.Id == "m37"));
        Check(Ordered() && Distinct() && history.HasMore);
        Check(lines.Any(l => l.StartsWith("history merged refresh members=1 of=3 path=splice ", StringComparison.Ordinal)));
        // The same event again changes nothing and duplicates nothing; one naming two services reads those two only.
        var count = history.Messages.Count;
        f.Backend.PageReads.Clear();
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.ChatChanged, null, [a.Id, b.Id])], false, default);
        Check(history.Messages.Count == count && Distinct() && f.Backend.PageReads.Select(r => r.Chat).ToHashSet().SetEquals([a.Id, b.Id]));
        Console.WriteLine("PASS A chat event in one linked service reads only that service and splices it in; other services' rows stay as they were");

        // Load earlier carries on from the paging token across the splice: every row once, in order.
        while (history.HasMore) await history.LoadOlderCommand.ExecuteAsync(null);
        Check(history.Messages.Count == 120 && Ordered() && Distinct() && history.Messages[^1].Message.Id == "arrival");
        Console.WriteLine("PASS Load earlier after a splice brings every service's older rows once, in order");

        // A burst longer than a page leaves no overlap with what was loaded, so every service is read again.
        foreach (var n in Enumerable.Range(0, 20)) f.Backend.Rows[a.Id].Add(Message(a.Id, "burst" + n, 300 + n));
        f.Backend.PageReads.Clear(); lines.Clear();
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.ChatChanged, a.Id)], false, default);
        Check(lines.Any(l => l.Contains("path=full why=gap", StringComparison.Ordinal)) && history.Messages[^1].Message.Id == "burst19" && Ordered() && Distinct());
        Check(f.Backend.PageReads.Count(r => r.Cursor is null && r.Chat == b.Id) == 1 && f.Backend.PageReads.Count(r => r.Cursor is null && r.Chat == c.Id) == 1);
        // A full resync reads every service.
        f.Backend.PageReads.Clear(); lines.Clear();
        await history.ApplyEventsAsync(f.Backend, [], true, default);
        Check(f.Backend.PageReads.Where(r => r.Cursor is null).Select(r => r.Chat).ToHashSet().SetEquals([a.Id, b.Id, c.Id]));
        Check(lines.Any(l => l.StartsWith("history merged refresh members=3 of=3 path=full why=resync ", StringComparison.Ordinal)) && Ordered() && Distinct());
        // A service that cannot answer is not spliced around: the batch takes the full path. (What it keeps of that service
        // is its thread copy's, checked where the history is drawn from copies.)
        f.Backend.Fail.Add(a.Id); lines.Clear();
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.ChatChanged, a.Id)], false, default);
        Check(lines.Any(l => l.Contains("path=full why=failed", StringComparison.Ordinal)));
        Console.WriteLine("PASS A resync, a page that could leave a gap and a failed service read every linked service as before");
        Check(f.Merges.Find(id) is not null);
    }

    private static async Task ConcurrentOpenAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:slow", "Google Messages");
        var b = Chat("messenger:ready", "Messenger");
        f.Backend.Chats = [a, b];
        f.Backend.Rows[a.Id] = [Message(a.Id, "one", 1)];
        f.Backend.Rows[b.Id] = [Message(b.Id, "two", 2)];
        var id = await f.Merges.MergeAsync("Combined", [a, b]);
        f.Backend.DetailWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var details = f.Reader.GetChatAsync(id);
        try { Check(!details.IsCompleted && f.Backend.DetailReads.Keys.ToHashSet().SetEquals([a.Id, b.Id])); }
        finally { f.Backend.DetailWait.TrySetResult(); }
        await details;
        f.Backend.DetailWait = null;
        f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var messages = f.Reader.GetMessagesAsync(id);
        try { Check(!messages.IsCompleted && f.Backend.HistoryReads.SetEquals([a.Id, b.Id])); }
        finally { f.Backend.HistoryWait.TrySetResult(); }
        var page = await messages;
        Check(page.Items.Select(m => m.Id).SequenceEqual(["one", "two"]) && f.Backend.HistoryReadCount == 2);
        // Opening it does the same across the two reads: the newest pages are asked for while the details still wait,
        // instead of after them, which would put the slowest member's time in front of the newest rows twice.
        f.Backend.HistoryWait = null;
        f.Backend.HistoryReads.Clear();
        f.Backend.DetailWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges))
        {
            var opening = history.OpenAsync(f.Merges.Summary(id));
            await Until(() => f.Backend.HistoryReads.SetEquals([a.Id, b.Id]), "both members' history being read");
            try { Check(!opening.IsCompleted && f.Backend.HistoryReads.SetEquals([a.Id, b.Id])); }
            finally { f.Backend.DetailWait.TrySetResult(); }
            await opening;
            Check(history.Messages.Select(m => m.Message.Id).SequenceEqual(["one", "two"]));
        }
        f.Backend.DetailWait = null;
        Console.WriteLine("PASS A merged cold open starts independent detail and history reads together, keeps chronological order and reads each page once");
    }

    // Reading the busiest service's next page only after every first page is back, to fill 80 rows, cost about 450 ms
    // in series on every open. The newest page ends where a service runs out once it holds 30 rows, and paging on
    // brings the rest with no gap or repeat.
    private static async Task FirstPageEndsWhereServiceRunsOutAsync()
    {
        var f = new Fixture();
        var lines = new List<string>();
        f.Reader = new(f.Backend, f.Merges) { Timed = lines.Add };
        var busy = Chat("google-direct:busy", "Google Messages");
        var quiet = Chat("messenger:quiet", "Messenger");
        f.Backend.Chats = [busy, quiet];
        f.Backend.Rows[busy.Id] = [.. Enumerable.Range(0, 40).Select(n => Message(busy.Id, "busy-" + n, 100 + n))];
        f.Backend.Rows[quiet.Id] = [.. Enumerable.Range(0, 40).Select(n => Message(quiet.Id, "quiet-" + n, n))];
        var id = await f.Merges.MergeAsync("Combined", [busy, quiet]);
        var page = await f.Reader.GetMessagesAsync(id);
        // Two first pages of 17 together, one more of the busy service to reach 30 rows, then the end where it runs
        // out.
        Check(page.Items.Count == 34 && page.Items.All(m => m.ChatId == busy.Id) && page.HasMore && f.Backend.HistoryReadCount == 3 &&
            lines.Single().Contains("extra_pages=1 ", StringComparison.Ordinal) && lines.Single().Contains("ended_at=GoogleMessages", StringComparison.Ordinal));
        var all = page.Items.ToList();
        for (var cursor = page.OldestCursor; cursor is not null;)
        {
            var older = await f.Reader.GetMessagesAsync(id, cursor);
            all.InsertRange(0, older.Items);
            cursor = older.HasMore ? older.OldestCursor : null;
        }
        var expected = f.Backend.Rows[quiet.Id].Concat(f.Backend.Rows[busy.Id]).Select(m => m.ChatId + "/" + m.Id);
        Check(all.Select(m => m.ChatId + "/" + m.Id).SequenceEqual(expected));
        Console.WriteLine("PASS A merge's newest page ends where a service runs out once it has 30 rows, and paging on brings every row once, in order");
    }

    private static async Task ArrivalBeforeDetailsAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:arrival", "Google Messages");
        var b = Chat("instagram:unrelated", "Instagram");
        f.Backend.Chats = [a, b];
        f.Backend.Rows[a.Id] = [Message(a.Id, "old", 1)];
        f.Backend.Rows[b.Id] = [Message(b.Id, "old", 2)];
        await f.Merges.MergeAsync("Combined", [a, b]);
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges);
        await history.OpenAsync(a);
        var reads = f.Backend.HistoryReadCount;
        var otherDetails = f.Backend.DetailReads.GetValueOrDefault(b.Id);
        f.Backend.Rows[a.Id].Add(Message(a.Id, "arrival", 3));
        // A slow summary and an unavailable unrelated provider cannot delay the bubble.
        f.Backend.Fail.Add(b.Id);
        f.Backend.DetailWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var applying = history.ApplyEventsAsync(f.Backend,
            [new(RealtimeKind.ChatChanged, a.Id), new(RealtimeKind.MessageChanged, a.Id, ["arrival"], true)], false, default);
        try
        {
            Check(!applying.IsCompleted && history.Messages.Count == 3 && history.Messages[^1].Message.Id == "arrival");
            Check(f.Backend.HistoryReadCount == reads && f.Backend.DetailReads.GetValueOrDefault(b.Id) == otherDetails);
        }
        finally { f.Backend.DetailWait.TrySetResult(); }
        await applying;
        f.Backend.DetailWait = null;
        f.Backend.Rows[a.Id][1] = f.Backend.Rows[a.Id][1] with { Text = "Synthetic edited" };
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["arrival"], false)], false, default);
        Check(history.Messages[^1].Message.Text == "Synthetic edited" && f.Backend.HistoryReadCount == reads);
        f.Backend.Rows[a.Id].RemoveAt(1);
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageDeleted, a.Id, ["arrival"])], false, default);
        Check(history.Messages.Count == 2 && f.Backend.HistoryReadCount == reads);
        // A chat-only event can represent an unannounced message, so it must still reconcile authoritative history.
        f.Backend.Fail.Clear();
        f.Backend.Rows[a.Id].Add(Message(a.Id, "unannounced", 4));
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.ChatChanged, a.Id)], false, default);
        Check(history.Messages[^1].Message.Id == "unannounced" && f.Backend.HistoryReadCount > reads);
        Console.WriteLine("PASS Merged arrivals paint before a blocked summary, without unrelated history reads; edits, deletions and chat-only reconciliation stay correct");
    }

    private static async Task Throws(Func<Task> action)
    { try { await action(); } catch (InvalidOperationException) { return; } throw new Exception("Expected invalid merge rejection"); }
    private static ChatSummary Chat(string id, string network) => new(id, network, "Synthetic person", network, "single", At, 1, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [new(id + ":person", "Synthetic person")], 1);
    private static ChatMessage Message(string chat, string id, int minute) => new(id, chat, "sender", "Synthetic", At.AddMinutes(minute), id,
        "Synthetic " + chat + " " + id, "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
    // A service whose clock runs ahead of this PC's: its text already on screen is stamped later than a Send using
    // choice made after it. The send's own update observes that text again, which must not end the choice and flip the
    // route back. The PC's clock is at minute 10 (RouteClock).
    private static async Task ClockAheadAsync(ChatSummary a, ChatSummary b)
    {
        var f = new Fixture();
        var c = Chat("gvoice:c", "Google Voice");
        f.Backend.Chats = [a, b, c];
        f.Backend.Rows[a.Id] = [Message(a.Id, "ahead", 15)];
        f.Backend.Rows[b.Id] = [Message(b.Id, "older", 3)];
        f.Backend.Rows[c.Id] = [];
        var id = await f.Merges.MergeAsync("Clock ahead", [a, b]);
        var held = new HeldCopies();
        held.Hold(a.Id, f.Backend.Rows[a.Id]);
        held.Hold(b.Id, f.Backend.Rows[b.Id]);
        // Chosen while the held history shows and the fresh read is still on its way: the choice counts from what is
        // on screen.
        using var history = new ConversationViewModel(f.Reader, new ConversationCache(), merges: f.Merges, copies: held);
        f.Backend.HistoryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = history.OpenAsync(a);
        try
        {
            await Until(() => history.IsShowingSavedHistory && history.Members.Any(m => m.Id == b.Id), "the saved history showing with its members");
            Check(history.IsShowingSavedHistory && !opening.IsCompleted);
            await history.OpenMemberAsync(history.Members.Single(m => m.Id == b.Id));
        }
        finally { f.Backend.HistoryWait.TrySetResult(); }
        await opening;
        f.Backend.HistoryWait = null;
        Check(history.SendChatId == b.Id && f.Merges.Find(id)?.SendingRoute?.ChatId == b.Id);
        f.Backend.Rows[b.Id].Add(Message(b.Id, "sent", 16) with { IsOutgoing = true });
        // Each change reaches the member's thread copy, as the server's change does.
        held.Hold(b.Id, f.Backend.Rows[b.Id]);
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, b.Id, ["sent"], true)], false, default);
        Check(history.SendChatId == b.Id && f.Merges.Find(id)?.SendingRoute?.ChatId == b.Id);
        // Taking a pin off leaves its service the choice as if chosen now: past the same text.
        var member = history.Members.Single(m => m.Id == b.Id);
        await history.SetRoutePinnedAsync(member, true);
        await history.SetRoutePinnedAsync(member, false);
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, b.Id, ["sent"], true)], false, default);
        Check(f.Merges.PinnedRoute(id) is null && f.Merges.Find(id)?.SendingRoute?.ChatId == b.Id);
        // A conversation added later counts from past its own newest text, which its list row shows.
        var added = c with { Preview = Message(c.Id, "added-ahead", 25) };
        await f.Merges.AddMembersAsync(id, [added]);
        await f.Merges.ObserveIncomingMessagesAsync(id, [added.Preview!]);
        Check(f.Merges.Find(id)?.SendingRoute?.ChatId == b.Id);
        // A text the person writes after the choice still ends it.
        f.Backend.Rows[a.Id].Add(Message(a.Id, "after", 26));
        held.Hold(a.Id, f.Backend.Rows[a.Id]);
        await history.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, a.Id, ["after"], true)], false, default);
        Check(history.SendChatId == a.Id && f.Merges.Find(id)?.SendingRoute is null);
        // A conversation that left the merge sets no time for a choice made after: a text on those that stay still ends
        // it.
        await f.Merges.RemoveMemberAsync(id, a.Id);
        await f.Merges.RememberSendingRouteAsync(id, b.Id, f.Backend.Rows[a.Id]);
        // Past c's own newest (minute 25, its list row) and before the gone one's (26).
        await f.Merges.ObserveIncomingMessagesAsync(id, [Message(c.Id, "true-clock", 25) with { Timestamp = At.AddMinutes(25.5) }]);
        Check(f.Merges.Find(id)?.SendingRoute is null);
        Console.WriteLine("PASS Send using holds when a service's clock runs ahead of this PC's, until the person writes after the choice");
    }

    private static async Task AccountRowsAsync()
    {
        var f = new Fixture();
        var a = Chat("google-direct:identity", "Google Messages") with { Title = "Local title", Participants = [
            new("+15550100101", "Phone identity", Phone: "+15550100101"), new("self", "Own account", IsSelf: true),
            new("+15550100999", "+15550100999", IsSelf: false)] };
        var b = Chat("instagram:identity", "Instagram") with { Participants = [new("instagram:user:1234567890", "Social identity", Username: "social.person")] };
        var c = Chat("messenger:identity", "Messenger") with { Participants = [new("1234567890", "Facebook identity")] };
        f.Backend.Chats = [a, b, c];
        foreach (var chat in f.Backend.Chats) f.Backend.Rows[chat.Id] = [];
        using var history = new ConversationViewModel(f.Reader, new(), merges: f.Merges);
        var changes = 0;
        history.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(history.Accounts)) changes++; };
        await history.OpenAsync(a);
        Check(history.Accounts is [{ DisplayName: "Phone identity", Phone: "(555) 010-0101", Username: null }]);
        Check(ConversationAccounts.Phones(history.Accounts).Count == 1);
        Console.WriteLine("PASS Accounts omit Google's hidden RCS own-number row even when it is not marked self");
        await history.OpenAsync(b);
        Check(history.Accounts is [{ DisplayName: "Social identity", Phone: null, Username: "@social.person" }]);
        Check(ConversationAccounts.Names(history.Accounts).Select(value => value.Label)
            .SequenceEqual(["Instagram · Social identity", "Instagram · @social.person"]));
        var id = await f.Merges.MergeAsync("Shared title", [a, b]);
        await history.OpenAsync(a);
        Check(history.Accounts.Count == 2 && history.Accounts.All(row => row.DisplayName != "Shared title"));
        await f.Merges.AddMembersAsync(id, [c]);
        await history.ReloadMembershipAsync();
        Check(history.Accounts.Count == 3 && history.Accounts.Single(row => row.Network == "Messenger").Phone is null);
        b = b with { Participants = [new("instagram:user:1234567890", "Updated identity", Username: "updated.person")] };
        f.Backend.Chats = [a, b, c];
        await history.ReloadMembershipAsync();
        Check(history.Accounts.Single(row => row.Network == "Instagram") is { DisplayName: "Updated identity", Username: "@updated.person" });
        await f.Merges.UnmergeAsync(id);
        await history.OpenAsync(c);
        Check(history.Accounts is [{ Network: "Messenger", Phone: null }]);
        await history.OpenAsync(a);
        Check(history.Accounts is [{ Network: "Google Messages" }]);
        await history.OpenAsync(b);
        Check(history.Accounts is [{ Username: "@updated.person", DisplayName: "Updated identity" }]);
        history.Deselect();
        Check(history.Accounts.Count == 0 && changes >= 8);
        Console.WriteLine("PASS Accounts follow normal switching, merge, add, metadata-only refresh, unmerge and deselection with empty histories");

        var same = a with { Id = "google-direct:duplicate", Participants = [new("alternate-id", "Phone identity", Phone: "555-010-0101")] };
        var voice = a with { Id = "gvoice:call", Network = "Google Voice", Participants = [new("voice:person", "Voice identity", Phone: "+15550100101")], IsCallHistory = true };
        var rows = ConversationAccounts.Collect([a, same, voice, voice with { Id = "gvoice:text", IsCallHistory = false },
            voice with { Id = "gvoice:second-account", AccountId = "second" }]);
        Check(rows.Count == 3 && ConversationAccounts.Phones(rows).Count == 1);
        var different = voice with { Participants = [new("voice:other", "Other number", Phone: "+15550100202")] };
        Check(ConversationAccounts.Phones(ConversationAccounts.Collect([a, different])).Count == 2);
        var missing = c with { Title = "", Participants = [new("fb:123", " ", Username: " ", Phone: "()"), new("self", "Own account", IsSelf: true)] };
        rows = ConversationAccounts.Collect([missing]);
        Check(rows.Count == 1 && ConversationAccounts.Phones(rows).Count == 0 && ConversationAccounts.Names(rows).Count == 0);
        Check(ConversationAccounts.Collect([c with { Participants = [] }]) is [{ Network: "Messenger" }]);
        Console.WriteLine("PASS Accounts deduplicate Voice call/text and equivalent phones, retain separate service accounts and omit missing copy values and opaque ids");
    }

    private sealed class Fixture
    {
        public Tokens Tokens = new(); public Store Store = new(); public Backend Backend = new();
        public PrivateState State; public MergedConversations Merges; public MergedChatReader Reader;
        public RouteClock Clock = new();
        public Fixture() { State = new(Store, Tokens); Merges = new(State, GoogleVoiceModels.TextRouteForCall, Clock); Reader = new(Backend, Merges); }
    }
    private sealed class Tokens : IAccessTokenStore
    { public string? Profile = "synthetic-profile"; public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Profile); }
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => At.AddHours(1); }
    private sealed class RouteClock : TimeProvider { public DateTimeOffset Now = At.AddMinutes(10); public override DateTimeOffset GetUtcNow() => Now; }
    private sealed class Store : IPrivateStateStore
    {
        public Dictionary<string, byte[]> Values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { Values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { Values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>(Values.Keys.Where(k => k.StartsWith(prefix)).ToArray());
    }
    private sealed class Backend : IChatReader, IMessageSender, IMessageActions, IChatSettingsBackend
    {
        public readonly List<(string Chat, string? Reply, string Text)> Sent = [];
        public bool UncertainSend;
        public int SettingsWrites;
        public Task<ChatSettings> GetSettingsAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new ChatSettings(Chats.Single(c => c.Id == chatId), false));
        public Task<ChatSummary> SetAsync(string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default)
        { SettingsWrites++; throw new Exception("Merged preferences must never mutate provider settings"); }
        public ChatSummary[] Chats = []; public Dictionary<string, List<ChatMessage>> Rows = []; public HashSet<string> Fail = []; public HashSet<string> HistoryReads = [];
        public HashSet<string> NotReady = [], Refreshing = [];
        // Conversations the service answers for by id without listing them (off its recent listing).
        public ChatSummary[] Unlisted = [];
        public int HistoryReadCount;
        public Dictionary<string, int> DetailReads = [];
        public HashSet<string> DetailFail = [];
        public TaskCompletionSource? DetailWait;
        public TaskCompletionSource? HistoryWait;
        public List<(string Chat, string? Cursor)> PageReads = [];
        public async Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            DetailReads[chatId] = DetailReads.GetValueOrDefault(chatId) + 1;
            if (DetailFail.Contains(chatId)) throw new BackendException(BackendFailure.AuthenticationRequired, $"Synthetic service signed out.");
            if (DetailWait is not null) await DetailWait.Task.WaitAsync(cancellationToken);
            return Chats.Concat(Unlisted).Single(c => c.Id == chatId);
        }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public async Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested(); HistoryReads.Add(chatId); PageReads.Add((chatId, olderThan));
            HistoryReadCount++;
            if (NotReady.Contains(chatId)) throw new BackendException(BackendFailure.NotReady, $"Synthetic service connecting.");
            if (Fail.Contains(chatId)) throw new IOException("Synthetic offline source");
            if (HistoryWait is not null) await HistoryWait.Task.WaitAsync(cancellationToken);
            var offset = olderThan is null ? 0 : int.Parse(olderThan);
            var rows = Rows[chatId].OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.SortKey, StringComparer.Ordinal).ToArray();
            var page = rows.Skip(offset).Take(17).ToArray(); var more = rows.Length > offset + page.Length;
            return new Page<ChatMessage>(page, more, more ? (offset + page.Length).ToString() : null, null, Refreshing.Contains(chatId));
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.FromResult(Rows[chatId].Single(m => m.Id == messageId));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => Send(chatId, null, text);
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.FromResult(new MessageActionOptions(true, [], []));
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) => Send(chatId, messageId, text);
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        private Task<SendReceipt> Send(string chatId, string? reply, string text)
        {
            Sent.Add((chatId, reply, text));
            if (UncertainSend) throw new SendException(true, $"Synthetic uncertain outcome");
            var id = "sent-" + Sent.Count;
            Rows[chatId].Add(Message(chatId, id, 50) with { Text = text, IsOutgoing = true, ReplyToId = reply });
            return Task.FromResult(new SendReceipt(chatId, id));
        }
    }
}
