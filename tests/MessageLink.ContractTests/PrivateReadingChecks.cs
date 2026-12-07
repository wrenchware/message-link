using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Private reading: per service, whether reading here tells the service. Everything goes through PrivateReadingGate; the
// stand-in router below does what MessagingRouter and TypingRouter do in front of the providers (refuse a call that did
// not come through the gate) and records what would have reached a service. Nothing here reaches one.
internal static class PrivateReadingChecks
{
    private static readonly string Voice = "gvoice:" + new string('a', 64) + ":thread";
    private static readonly (ReadService Service, string ChatId)[] Services =
        [(ReadService.GoogleMessages, "google-direct:1"), (ReadService.Messenger, "messenger:1"), (ReadService.Instagram, "instagram:acct:chat:1"), (ReadService.GoogleVoice, Voice)];

    public static async Task RunAsync()
    {
        Choice();
        await ReadsPerServiceAsync();
        await TypingPerServiceAsync();
        await ExplicitStillSendsAsync();
        await UngatedCallsRefusedAsync();
        await LocalReadStateAsync();
        await MergedMembersFollowOwnSettingAsync();
        Wiring();
    }

    private static void Choice()
    {
        foreach (var (service, id) in Services) Check(PrivateReading.Of(id) == service);
        // An id no service owns, and Hermes, belong to no service's choice: Google's switch holds back none of their
        // reads.
        Check(PrivateReading.Of("madeup:!room") is null && PrivateReading.Of("hermes:default") is null);
        var google = new PrivateReading([ReadService.GoogleMessages]);
        Check(google.IsOn("google-direct:9") && !google.IsOn("madeup:!room") && !google.IsOn("hermes:default"));
        var lines = new List<string>();
        IReadOnlyCollection<ReadService>? saved = null;
        var reading = new PrivateReading(null, lines.Add, now => saved = now);
        Check(PrivateReading.All.All(service => !reading.IsOn(service)) && !reading.AnyOn && reading.Summary() == "");
        reading.Set(ReadService.Messenger, true);
        reading.Set(ReadService.Messenger, true);
        Check(reading.IsOn("messenger:9") && !reading.IsOn("google-direct:9") && saved!.SequenceEqual([ReadService.Messenger]));
        Check(lines.SequenceEqual(["private-reading service=messenger on"]));
        reading.Set(ReadService.Messenger, false);
        Check(lines[^1] == "private-reading service=messenger off" && saved!.Count == 0);
        foreach (var service in PrivateReading.All) Check(PrivateReading.Parse(PrivateReading.Word(service)) == service);
        Check(PrivateReading.Parse("smoke-signal") is null);
        // Kept in the preferences file, and a word this build does not know is dropped.
        var before = MessageLink.App.Services.AppPreferences.PrivateReading;
        Check(before.Count == 0);
        MessageLink.App.Services.AppPreferences.PrivateReading = [ReadService.Instagram, ReadService.GoogleVoice, ReadService.Instagram];
        Check(MessageLink.App.Services.AppPreferences.PrivateReading.SequenceEqual([ReadService.Instagram, ReadService.GoogleVoice]));
        MessageLink.App.Services.AppPreferences.PrivateReading = [];
        Check(MessageLink.App.Services.AppPreferences.PrivateReading.Count == 0);
        var restarted = new PrivateReading([ReadService.GoogleVoice], lines.Add);
        restarted.LogState("launch");
        Check(lines[^1] == "private-reading service=google-voice on at=launch" && restarted.IsOn(Voice));
        Console.WriteLine("PASS Private reading is off for every service until chosen, is chosen per service, logs and keeps each choice");
    }

    private static async Task ReadsPerServiceAsync()
    {
        foreach (var (service, id) in Services)
        {
            var reading = new PrivateReading();
            var router = new StandInRouter(reading) { CanRead = false };
            var gate = new PrivateReadingGate(router, router, reading);
            // Off: an ordinary read — the service's own answer, and the marker sent.
            Check(!await gate.CanMarkReadAsync(id));
            await gate.MarkReadAsync(id, "m1");
            Check(router.Reads.SequenceEqual([id]) && router.Refused == 0 && reading.WithheldReads == 0);
            // On: never sent; the call completes, so the caller shows the conversation read here.
            reading.Set(service, true);
            var withheld = new List<string>();
            gate.Withheld += (_, chat) => withheld.Add(chat);
            Check(await gate.CanMarkReadAsync(id));
            await gate.MarkReadAsync(id, "m2");
            await gate.MarkReadAsync(id, "m3");
            Check(router.Reads.Count == 1 && reading.WithheldReads == 2 && withheld.SequenceEqual([id, id]) && reading.RefusedCalls == 0);
            // Only that service: another's reads still go.
            var other = Services.First(s => s.Service != service).ChatId;
            await gate.MarkReadAsync(other, "m4");
            Check(router.Reads.SequenceEqual([id, other]));
            Check(reading.Summary().Contains($"private_reading={PrivateReading.Word(service)} reads_withheld=2 typing_withheld=0", StringComparison.Ordinal));
        }
        Console.WriteLine("PASS Each service's read markers are withheld while its private reading is on and sent while it is off");
    }

    private static async Task TypingPerServiceAsync()
    {
        foreach (var (service, id) in Services)
        {
            var reading = new PrivateReading();
            var router = new StandInRouter(reading);
            var gate = new PrivateReadingGate(router, router, reading);
            await gate.SetTypingAsync(id, true);
            Check(router.Typing.SequenceEqual([(id, true)]));
            reading.Set(service, true);
            await gate.SetTypingAsync(id, true);
            Check(router.Typing.Count == 1 && reading.WithheldTypingCount == 1);
            // A stop always goes: it only ever ends a start that was sent, perhaps just before the switch was turned
            // on.
            await gate.SetTypingAsync(id, false);
            Check(router.Typing.SequenceEqual([(id, true), (id, false)]) && router.Refused == 0);
            // Watching others type is not telling anyone anything.
            Check(gate.CanReceive && gate.CanSend);
        }
        Console.WriteLine("PASS Each service's typing is withheld while its private reading is on and sent while it is off; a stop always goes");
    }

    private static async Task ExplicitStillSendsAsync()
    {
        var reading = new PrivateReading([ReadService.Messenger, ReadService.Instagram]);
        var router = new StandInRouter(reading) { CanRead = false };
        var gate = new PrivateReadingGate(router, router, reading);
        // Asked for by name: the service's own answer about whether it can, and the marker sent.
        Check(!await gate.Explicit.CanMarkReadAsync("messenger:1"));
        await gate.Explicit.MarkReadAsync("messenger:1", "m1");
        Check(router.Reads.SequenceEqual(["messenger:1"]) && router.Refused == 0 && reading.ExplicitReads == 1 && reading.WithheldReads == 0);
        // The console's /read (ExplicitRead) over the explicit writer: every unread member marked through its newest.
        router.CanRead = true;
        var store = new Store();
        var state = new PrivateState(store, new Tokens());
        var merges = new MergedConversations(state);
        var reader = new Reader([Chat("messenger:2", "Messenger", 2, 1), Chat("instagram:acct:chat:2", "Instagram", 3, 2)]);
        using var chats = new ChatListViewModel(new InboxState(reader, state, merges), merges: merges);
        await chats.RefreshCommand.ExecuteAsync(null);
        var read = new ExplicitRead(gate.Explicit, chats.Inbox, merges);
        foreach (var chat in reader.Chats)
        {
            var target = new ChatTarget(chat.Id, chat.Title, chat.Title, false, [chat], [chat.Network], chat.LastActivity, true);
            Check(await read.MarkAsync(target, _ => null) == ReadOutcome.Complete);
        }
        Check(router.Reads.SequenceEqual(["messenger:1", "messenger:2", "instagram:acct:chat:2"]) && reading.ExplicitReads == 3);
        // The same through the plain writer is withheld: /read built on it would have said "Marked read" and told
        // nobody.
        var implicitRead = new ExplicitRead(gate, chats.Inbox, merges);
        reader.Chats = [Chat("messenger:3", "Messenger", 4, 1)];
        await chats.RefreshCommand.ExecuteAsync(null);
        var three = reader.Chats[0];
        await implicitRead.MarkAsync(new ChatTarget(three.Id, three.Title, three.Title, false, [three], [three.Network], three.LastActivity, true), _ => null);
        Check(router.Reads.Count == 3 && reading.WithheldReads == 1);
        Console.WriteLine("PASS Mark read asked for by name (a notification, Send read receipt, /read) still tells the service with private reading on");
    }

    private static async Task UngatedCallsRefusedAsync()
    {
        var lines = new List<string>();
        var reading = new PrivateReading([ReadService.Instagram], lines.Add);
        var router = new StandInRouter(reading);
        var gate = new PrivateReadingGate(router, router, reading);
        // A path that reaches the router without the gate — the kind a later change could add — is stopped there.
        await router.MarkReadAsync("instagram:acct:chat:1", "m1");
        await router.SetTypingAsync("instagram:acct:chat:1", true);
        Check(router.Reads.Count == 0 && router.Typing.Count == 0 && router.Refused == 2 && reading.RefusedCalls == 2);
        Check(lines.SequenceEqual(["private-reading refused kind=read service=instagram path=ungated",
            "private-reading refused kind=typing service=instagram path=ungated"]));
        // Services not read privately are not the gate's business, and a stop is never refused.
        await router.MarkReadAsync("messenger:1", "m1");
        await router.SetTypingAsync("instagram:acct:chat:1", false);
        Check(router.Reads.SequenceEqual(["messenger:1"]) && router.Typing.SequenceEqual([("instagram:acct:chat:1", false)]));
        // Through the gate's explicit writer it is admitted, for that call only.
        await gate.Explicit.MarkReadAsync("instagram:acct:chat:1", "m2");
        Check(router.Reads.Count == 2 && router.Refused == 2 && !PrivateReadingGate.Admitted);
        await router.MarkReadAsync("instagram:acct:chat:1", "m3");
        Check(router.Reads.Count == 2 && router.Refused == 3);
        Check(reading.Summary() == " private_reading=instagram reads_withheld=0 typing_withheld=0 reads_explicit=1 refused=3");
        Console.WriteLine("PASS A read or typing start that reaches a service's router without passing the gate is refused and logged");
    }

    // The caller's side as ConversationView does it for an open conversation: pending read, the marker, acknowledged.
    private static async Task ReadAsViewDoesAsync(ChatListViewModel chats, IReadStateWriter reads, ChatSummary chat)
    {
        var attempt = chats.Inbox.ApplyPendingRead(chat.Id, chat.LastActivity);
        var confirmed = false;
        try { await reads.MarkReadAsync(chat.Id, chat.Preview!.Id); chats.Inbox.ApplyAcknowledgedRead(chat.Id, chat.LastActivity, attempt); confirmed = true; }
        finally { if (!confirmed) chats.Inbox.CancelPendingRead(chat.Id, chat.LastActivity, attempt); }
    }

    private static async Task LocalReadStateAsync()
    {
        var reading = new PrivateReading([ReadService.Messenger]);
        var router = new StandInRouter(reading);
        var gate = new PrivateReadingGate(router, router, reading);
        var store = new Store();
        var state = new PrivateState(store, new Tokens());
        var watermark = Base.AddMinutes(-5);
        var chat = Chat("messenger:7", "Messenger", 10, 3) with { ReadUpTo = watermark };
        var reader = new Reader([chat]);
        var marks = new ReadHereMarks(state, reading, TimeSpan.FromMilliseconds(10));
        using (var chats = new ChatListViewModel(new InboxState(reader, state, readHere: marks)))
        {
            await chats.RefreshCommand.ExecuteAsync(null);
            Check(chats.Inbox.UnreadChatCount == 1 && chats.Chats.Single().HasUnread && chats.Inbox.ReadHereOnly(chats.Chats.Single().Chat).Count == 0);
            await ReadAsViewDoesAsync(chats, gate, chat);
            await Within(marks.Settled);
            // Read here: the row, the badge count and the tray's list; the service was told nothing.
            Check(router.Reads.Count == 0 && reading.WithheldReads == 1);
            Check(!chats.Chats.Single().HasUnread && chats.Inbox.UnreadChatCount == 0 && chats.Inbox.UnreadChats.Count == 0);
            var profile = await state.ProfileAsync();
            Check(marks.Through(chat.Id) == chat.LastActivity &&
                (await state.ReadAsync<Dictionary<string, DateTimeOffset>>(profile!, "preferences", "read-here"))?[chat.Id] == chat.LastActivity);
            // The service still says three unread, on every refresh: the row stays read, and Send read receipt is
            // offered.
            await chats.RefreshCommand.ExecuteAsync(null);
            Check(!chats.Chats.Single().HasUnread && chats.Inbox.UnreadChatCount == 0);
            Check(chats.Inbox.ReadHereOnly(chats.Chats.Single().Chat).SequenceEqual([chat.Id]));
            // "Still unread" repeats and "New messages" read the conversation the same way.
            Check(marks.Apply(chat).UnreadCount == 0 && UnreadDivider.AtOpen([marks.Apply(chat)]).Count == 0);
        }
        // After a restart, from what was saved.
        var restartedMarks = new ReadHereMarks(state, reading, TimeSpan.FromMilliseconds(10));
        using (var chats = new ChatListViewModel(new InboxState(reader, state, readHere: restartedMarks)))
        {
            await chats.RefreshCommand.ExecuteAsync(null);
            Check(!chats.Chats.Single().HasUnread && chats.Inbox.UnreadChatCount == 0 && restartedMarks.Through(chat.Id) == chat.LastActivity);
            // A new message is unread as usual, and "New messages" goes after what was read here, not the service's
            // watermark.
            var newer = chat with { LastActivity = Base.AddMinutes(11), UnreadCount = 4, Preview = Message("m-new", chat.Id, Base.AddMinutes(11)) };
            reader.Chats = [newer];
            await chats.RefreshCommand.ExecuteAsync(null);
            Check(chats.Chats.Single().HasUnread && chats.Inbox.UnreadChatCount == 1);
            var opened = UnreadDivider.AtOpen([restartedMarks.Apply(newer)]);
            Check(opened[chat.Id].ReadUpTo == chat.LastActivity && restartedMarks.Apply(newer).ReadUpTo == chat.LastActivity);
            // The service catches up (read on the phone): the mark has nothing left to cover and goes.
            reader.Chats = [newer with { UnreadCount = 0, ReadUpTo = newer.LastActivity }];
            await chats.RefreshCommand.ExecuteAsync(null);
            await Within(restartedMarks.Settled);
            Check(restartedMarks.Through(chat.Id) is null && restartedMarks.Count == 0 && chats.Inbox.ReadHereOnly(chats.Chats.Single().Chat).Count == 0);
        }
        Check((await state.ProfileAsync()) is { } saved && (await state.ReadAsync<Dictionary<string, DateTimeOffset>>(saved, "preferences", "read-here"))?.Count == 0);

        // Off: the marker is sent and nothing is kept here past the run; the service's own unread state takes over.
        var open = new PrivateReading();
        var openRouter = new StandInRouter(open);
        var openGate = new PrivateReadingGate(openRouter, openRouter, open);
        var openMarks = new ReadHereMarks(new PrivateState(new Store(), new Tokens()), open);
        var plain = Chat("messenger:8", "Messenger", 10, 2);
        using (var chats = new ChatListViewModel(new InboxState(new Reader([plain]), readHere: openMarks)))
        {
            await chats.RefreshCommand.ExecuteAsync(null);
            await ReadAsViewDoesAsync(chats, openGate, plain);
            Check(openRouter.Reads.SequenceEqual([plain.Id]) && !chats.Chats.Single().HasUnread && openMarks.Count == 0);
        }
        Console.WriteLine("PASS A conversation read privately is read on this PC (row, count, tray, repeats, New messages), across a restart, until the service catches up");
    }

    private static async Task MergedMembersFollowOwnSettingAsync()
    {
        var reading = new PrivateReading([ReadService.Messenger]);
        var router = new StandInRouter(reading);
        var gate = new PrivateReadingGate(router, router, reading);
        var store = new Store();
        var state = new PrivateState(store, new Tokens());
        var merges = new MergedConversations(state);
        var google = Chat("google-direct:p", "Google Messages", 5, 1);
        var messenger = Chat("messenger:p", "Messenger", 6, 2);
        var marks = new ReadHereMarks(state, reading);
        var reader = new Reader([google, messenger]);
        using var chats = new ChatListViewModel(new InboxState(reader, state, merges, readHere: marks), merges: merges);
        await chats.RefreshCommand.ExecuteAsync(null);
        var id = await merges.MergeAsync("Pat", [google, messenger]);
        chats.Inbox.Publish();
        Check(chats.Chats.Single(c => c.Chat.Id == id).HasUnread);
        // An open merged conversation reads member by member, each through the gate (ConversationView.ReadMergedAsync).
        foreach (var member in new[] { google, messenger })
        {
            Check(await gate.CanMarkReadAsync(member.Id));
            await ReadAsViewDoesAsync(chats, gate, member);
            await gate.SetTypingAsync(member.Id, true);
        }
        Check(router.Reads.SequenceEqual([google.Id]) && router.Typing.SequenceEqual([(google.Id, true)]));
        Check(reading.WithheldReads == 1 && reading.WithheldTypingCount == 1);
        Check(marks.Through(google.Id) is null && marks.Through(messenger.Id) == messenger.LastActivity);
        Check(!chats.Chats.Single(c => c.Chat.Id == id).HasUnread);
        // Send read receipt on the merged row tells only the member kept private.
        var row = chats.Chats.Single(c => c.Chat.Id == id).Chat;
        Check(chats.Inbox.ReadHereOnly(row).SequenceEqual([messenger.Id]));
        Console.WriteLine("PASS Each member of a merged conversation follows its own service's private reading");
    }

    // Every place in the app that sends a read marker or typing, and how the app is put together, checked from the
    // source: a new call site has to be looked at and added here, and the gate cannot be taken out of the registration
    // unnoticed.
    private static void Wiring()
    {
        var root = RepositoryRoot();
        var app = Path.Combine(root, "src", "MessageLink.App");
        var sources = new[] { app, Path.Combine(root, "src", "MessageLink.Client"), Path.Combine(root, "src", "MessageLink.Backends"), Path.Combine(root, "src", "MessageLink.Presentation") }
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                !Path.GetFileName(file).Contains("Probe", StringComparison.Ordinal));
        // Who may ask for a read or typing, and why each is safe: through the IReadStateWriter / ITypingService the app
        // registers (the gate), the gate itself, the routers in front of the providers (which check the gate), or a
        // provider behind a router.
        var allowed = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["VisibleRead.cs"] = "given App.ReadStateWriter, the registered gate, by ConversationView.ReadState.cs (checked below)",
            ["ConversationView.DirectTyping.cs"] = "App.Typing, the registered gate",
            ["MainWindow.ChatMenu.cs"] = "App.ReadStateWriter, the registered gate (a Voice call record a merged row was read past)",
            ["ExplicitRead.cs"] = "given the explicit writer",
            ["NotificationActionRouter.cs"] = "given the explicit writer",
            ["PrivateReadingGate.cs"] = "the gate",
            ["PrivateReadingServer.cs"] = "the host's end of the gate's admission over the protocol: runs a request admitted only when the client's gate said so, in front of the routers",
            ["MessagingRouter.cs"] = "refuses an ungated read",
            ["TypingRouter.cs"] = "refuses an ungated typing start",
        };
        var calls = new List<string>();
        foreach (var file in sources)
            foreach (var line in File.ReadLines(file))
            {
                // A backend's own answer to the routers' interface is a declaration too, behind the router that checks
                // the gate.
                var code = line.TrimStart().Replace("IConversationService.MarkReadAsync(", "", StringComparison.Ordinal)
                    .Replace("IConversationService.SetTypingAsync(", "", StringComparison.Ordinal);
                if (code.StartsWith("//", StringComparison.Ordinal) || code.StartsWith("///", StringComparison.Ordinal)) continue;
                // A method being declared is not a call to one.
                if (code.StartsWith("public ", StringComparison.Ordinal) && (code.Contains(" MarkReadAsync(", StringComparison.Ordinal) || code.Contains(" SetTypingAsync(", StringComparison.Ordinal))) continue;
                if (code.Contains(".MarkReadAsync(", StringComparison.Ordinal) || code.Contains(".SetTypingAsync(", StringComparison.Ordinal))
                    calls.Add(Path.GetFileName(file));
            }
        var unknown = calls.Where(file => !allowed.ContainsKey(file)).Distinct().ToArray();
        if (unknown.Length > 0) Console.WriteLine("  unreviewed read or typing call in: " + string.Join(", ", unknown));
        Check(unknown.Length == 0 && calls.Contains("VisibleRead.cs") && calls.Contains("ConversationView.DirectTyping.cs"));
        // The open conversation's read is automatic, so it is given the gate, never the explicit writer that passes a
        // private read.
        var visibleRead = File.ReadAllText(Path.Combine(app, "ConversationView.ReadState.cs"));
        Check(visibleRead.Contains("Reads: () => App.Ports.ReadStateWriter,", StringComparison.Ordinal) && !visibleRead.Contains("ExplicitReadStateWriter", StringComparison.Ordinal));
        // What each of those is given.
        var registration = File.ReadAllText(Path.Combine(app, "App.xaml.cs"));
        Check(registration.Contains("AddSingleton<IReadStateWriter>(sp => sp.GetRequiredService<PrivateReadingGate>())", StringComparison.Ordinal));
        Check(registration.Contains("AddSingleton<ITypingService>(sp => sp.GetRequiredService<PrivateReadingGate>())", StringComparison.Ordinal));
        Check(!registration.Contains("AddSingleton<IReadStateWriter>(sp => sp.GetRequiredService<MessageLink.App.Services.Messenger.MessagingRouter>())", StringComparison.Ordinal));
        Check(!registration.Contains("AddSingleton<ITypingService>(sp => sp.GetRequiredService<MessageLink.App.Services.Messenger.TypingRouter>())", StringComparison.Ordinal));
        Check(registration.Contains("CreateInstance<NotificationActionRouter>(sp, sp.GetRequiredService<PrivateReadingGate>().Explicit)", StringComparison.Ordinal));
        Check(registration.Contains("CreateInstance<NotificationObserver>(sp, sp.GetRequiredService<PrivateReadingGate>().Explicit)", StringComparison.Ordinal));
        // The chat console (mlink) reads only when asked, through the gate's explicit writer.
        Check(File.ReadAllText(Path.Combine(app, "..", "MessageLink.Terminal", "Session", "MlinkSession.cs")).Contains("new ExplicitRead(gate.Explicit,", StringComparison.Ordinal));
        // The open conversation's read is VisibleRead's (Presentation), given its writer by the view (checked above);
        // what it does is VisibleReadChecks'. The order rules below stay checked from its source as well.
        var view = File.ReadAllText(Path.Combine(app, "ConversationView.ReadState.cs"));
        var read = File.ReadAllText(Path.Combine(root, "src", "MessageLink.Presentation", "Services", "VisibleRead.cs"));
        Check(read.Contains("ports.Reads().MarkReadAsync(", StringComparison.Ordinal) && !read.Contains("Router", StringComparison.Ordinal) && !view.Contains("Router", StringComparison.Ordinal));
        // A plain conversation of another service than Google is shown read only once its service said it can be: shown
        // first, a refused read would flicker. Nor between the service's yes and its read being taken: seeing it only
        // undoes Mark unread and a snooze there (ApplySeen), and a read the service then fails would be drawn read and
        // unread again.
        Check(read.Contains("var localAttempt = chat is null || !shownFirst ? 0 : chats.ApplyPendingRead(chatId, activityAtRead);", StringComparison.Ordinal)
            && read.IndexOf("allowed = await ports.Reads().CanMarkReadAsync(chatId, request.Token);", StringComparison.Ordinal) is var asked and > 0
            && read.IndexOf("if (chat is not null) chats.ApplySeen(chatId);", asked, StringComparison.Ordinal) is var seen and > 0
            && read.IndexOf("if (!allowed) return;", seen, StringComparison.Ordinal) > seen
            && read.IndexOf("ports.Reads().MarkReadAsync(chatId, message.Id, request.Token);", asked, StringComparison.Ordinal) is var told && told > seen
            && !read[asked..told].Contains("ApplyPendingRead", StringComparison.Ordinal));
        // Every conversation, Google's included, is read against its own service's live connection, not only the
        // launch's connect: a launch that met the server renewing Google's sign-in would otherwise read no plain Google
        // chat for the whole session.
        Check(view.Contains("private static bool OwnServiceConnected(string id) => App.Ports.ProviderConnectionsIfAny?.IsConnected(id) == true;", StringComparison.Ordinal)
            && view.Contains("ServiceConnected: ReadConnected,", StringComparison.Ordinal));
        // A plain conversation whose service has just connected is not read from what it showed before the connection:
        // the read waits for the reload the connection starts (or ReloadWait), before the message is chosen and again
        // after the delay.
        var shell = File.ReadAllText(Path.Combine(app, "ConversationView.xaml.cs"));
        var motion = File.ReadAllText(Path.Combine(app, "ConversationView.Motion.cs"));
        Check(read.IndexOf("if (ReloadAwaited(chatId)) return;", StringComparison.Ordinal) is var held and > 0
            && held < read.IndexOf("var message = history.Messages.LastOrDefault(", StringComparison.Ordinal)
            && read.Contains("history.ActiveChatId != chatId || ReloadAwaited(chatId)) return;", StringComparison.Ordinal)
            && shell.Contains("if (visibleRead.ServiceConnected(scope))", StringComparison.Ordinal)
            && motion.Contains("{ visibleRead.HistorySettled(); ScheduleVisibleRead(); }", StringComparison.Ordinal));
        // A merged conversation tells its unread members first: the rest stop when another conversation is opened, and
        // a Voice missed call listed last would stay bold.
        Check(read.IndexOf("pending = [.. pending.OrderByDescending(entry => unreadNow.Contains(entry.Message.ChatId))];", StringComparison.Ordinal) is var ordered and > 0
            && ordered < read.IndexOf("for (var i = 0; i < pending.Count; i++)", StringComparison.Ordinal));
        Check(File.ReadAllText(Path.Combine(root, "src", "MessageLink.Backends", "Services", "Messenger", "MessagingRouter.cs")).Contains("PrivateReadingGate.Refuses(reading, chatId, \"read\")", StringComparison.Ordinal));
        Check(File.ReadAllText(Path.Combine(root, "src", "MessageLink.Backends", "Services", "Messenger", "TypingRouter.cs")).Contains("PrivateReadingGate.Refuses(reading, chatId, \"typing\")", StringComparison.Ordinal));
        Console.WriteLine("PASS Every read and typing call in the app goes through the private reading gate, and the routers refuse one that did not");
    }

    private static readonly DateTimeOffset Base = new(2026, 9, 1, 12, 0, 0, TimeSpan.Zero);

    private static ChatMessage Message(string id, string chatId, DateTimeOffset at) =>
        new(id, chatId, "them", "Them", at, id, "text", "TEXT", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private static ChatSummary Chat(string id, string network, int minutes, int unread) =>
        new(id, network == "Messenger" ? "messenger" : network, id, network, "single", Base.AddMinutes(minutes), unread, false, false, false, false, null,
            Message("m-" + id, id, Base.AddMinutes(minutes)), [], null, null, ChatCapabilities.Unknown, [new("them", "Them", null, false)], 2);

    // What MessagingRouter.MarkReadAsync and TypingRouter.SetTypingAsync do before any provider: refuse an ungated
    // call.
    private sealed class StandInRouter(PrivateReading reading) : IReadStateWriter, ITypingService
    {
        public bool CanRead = true;
        public readonly List<string> Reads = [];
        public readonly List<(string, bool)> Typing = [];
        public int Refused;
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(CanRead);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            if (PrivateReadingGate.Refuses(reading, chatId, "read")) { Refused++; return Task.CompletedTask; }
            Reads.Add(chatId);
            return Task.CompletedTask;
        }
        public bool CanReceive => true;
        public bool CanSend => true;
        public async IAsyncEnumerable<TypingUpdate> WatchAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        { await Task.CompletedTask; yield break; }
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default)
        {
            if (isTyping && PrivateReadingGate.Refuses(reading, chatId, "typing")) { Refused++; return Task.CompletedTask; }
            Typing.Add((chatId, isTyping));
            return Task.CompletedTask;
        }
    }

    private sealed class Reader(ChatSummary[] chats) : IChatReader
    {
        public ChatSummary[] Chats = chats;
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.Single(c => c.Id == chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-private-reading-profile");
    }

    private sealed class Store : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))]);
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Private reading assertion failed at line {line}"); }
}
