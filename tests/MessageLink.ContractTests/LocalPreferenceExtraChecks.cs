using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.Backup;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Timed mute and Instagram's "Archive on this PC": both kept in the local preference files, both decided when a
// conversation is read, and neither ever asks a service anything. Every conversation, profile and time is synthetic.
internal static class LocalPreferenceExtraChecks
{
    private const string Instagram = "instagram:synthetic:chat:one", Google = "google-direct:synthetic", Messenger = "messenger:synthetic";

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "MessageLink-pref-extra-" + Guid.NewGuid().ToString("N"));
        try
        {
            await StoreShapeAsync(Path.Combine(root, "shape"));
            await ReaderMuteAsync(Path.Combine(root, "reader"));
            await ListExpiryAsync(Path.Combine(root, "list"));
            await MergedMuteAsync();
            await NotificationsAsync(Path.Combine(root, "notify"));
            ForgetTimed(Path.Combine(root, "forget"));
            await InstagramArchiveAsync(Path.Combine(root, "archive"));
            await NothingAskedOfInstagramAsync();
            await BackupAsync(Path.Combine(root, "backup"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static string FileOf(string directory, string profile, string chatId, ChatSetting setting) =>
        Path.Combine(directory, NotificationIdentity.Hash(profile + "\n" + chatId) + "." + setting + ".json");

    private static async Task StoreShapeAsync(string directory)
    {
        var tokens = new Tokens(); var profile = (await NotificationIdentity.ProfileAsync(tokens))!;
        var store = new LocalChatPreferenceStore(directory);
        var until = DateTimeOffset.UtcNow.AddHours(1);
        await store.SetMutedAsync(profile, "timed", true, until);
        using (var json = JsonDocument.Parse(File.ReadAllText(FileOf(directory, profile, "timed", ChatSetting.Muted))))
            Check(json.RootElement.EnumerateObject().Select(field => field.Name).SequenceEqual(["Version", "Value", "Until"]) &&
                json.RootElement.GetProperty("Version").GetInt32() == 1 && json.RootElement.GetProperty("Until").GetInt64() == until.ToUnixTimeMilliseconds());
        await store.SetAsync(profile, "always", ChatSetting.Muted, true);
        Check(File.ReadAllText(FileOf(directory, profile, "always", ChatSetting.Muted)) == """{"Version":1,"Value":true}""");
        await store.SetAsync(profile, "insta", ChatSetting.Archived, true);
        using (var json = JsonDocument.Parse(File.ReadAllText(FileOf(directory, profile, "insta", ChatSetting.Archived))))
            Check(json.RootElement.EnumerateObject().Select(field => field.Name).SequenceEqual(["Version", "Value", "At"]));
        var reopened = new LocalChatPreferenceStore(directory);
        Check(await reopened.GetAsync(profile, "timed") is { Muted: true, MutedUntil: { } saved } && saved == DateTimeOffset.FromUnixTimeMilliseconds(until.ToUnixTimeMilliseconds()));
        Check(await reopened.GetAsync(profile, "always") is { Muted: true, MutedUntil: null });
        Console.WriteLine("PASS Timed mute: a file holds only Version, Value and Until (or At), still version 1, and a mute until turned off is written as before");

        // A file with no Until, so a mute until turned off, and no At, so archived from when it was written.
        File.WriteAllText(FileOf(directory, profile, "old", ChatSetting.Muted), """{"Version":1,"Value":true}""");
        File.WriteAllText(FileOf(directory, profile, "old", ChatSetting.Pinned), """{"Version":1,"Value":true}""");
        File.WriteAllText(FileOf(directory, profile, "old", ChatSetting.Archived), """{"Version":1,"Value":true}""");
        Check(await reopened.GetAsync(profile, "old") is { Pinned: true, Muted: true, MutedUntil: null, ArchivedAt: not null });
        Console.WriteLine("PASS Timed mute: a file without Until reads as a mute until turned off, and an old v1 entry without At still reads");

        File.WriteAllText(FileOf(directory, profile, "bad", ChatSetting.Muted), """{"Version":1,"Value":true,"Until":"soon"}""");
        File.WriteAllText(FileOf(directory, profile, "bad", ChatSetting.Archived), "not json at all");
        File.WriteAllText(FileOf(directory, profile, "worse", ChatSetting.Archived), """{"Version":1,"Value":true,"At":999999999999999999}""");
        Check(await reopened.GetAsync(profile, "bad") == new LocalChatPreferences());
        Check(await reopened.GetAsync(profile, "worse") == new LocalChatPreferences());
        Console.WriteLine("PASS Timed mute and local archive: an unreadable file or moment reads as off");

        await store.SetMutedAsync(profile, "timed", false, null);
        await store.SetAsync(profile, "insta", ChatSetting.Archived, false);
        Check(!File.Exists(FileOf(directory, profile, "timed", ChatSetting.Muted)) && !File.Exists(FileOf(directory, profile, "insta", ChatSetting.Archived)));
        Check(await store.GetAsync(profile, "timed") == new LocalChatPreferences());
        Console.WriteLine("PASS Timed mute: unmuting, and taking an archive off, remove the file");
    }

    private static async Task ReaderMuteAsync(string directory)
    {
        var tokens = new Tokens(); var profile = (await NotificationIdentity.ProfileAsync(tokens))!;
        var store = new LocalChatPreferenceStore(directory);
        var source = new Reader { Chats = [Chat("future"), Chat("past"), Chat("always")] };
        var reader = new LocalPreferenceChatReader(source, store, tokens);
        var until = DateTimeOffset.UtcNow.AddHours(1);
        await store.SetMutedAsync(profile, "future", true, until);
        await store.SetMutedAsync(profile, "past", true, DateTimeOffset.UtcNow.AddMinutes(-1));
        await store.SetMutedAsync(profile, "always", true, null);
        var future = await reader.GetChatAsync("future");
        Check(future.IsMuted && future.MutedUntil is { } end && Math.Abs((end - until).TotalMilliseconds) < 1);
        Check(await reader.GetChatAsync("past") is { IsMuted: false, MutedUntil: null });
        Check(await reader.GetChatAsync("always") is { IsMuted: true, MutedUntil: null });
        Console.WriteLine("PASS Timed mute: Until in the future reads muted, in the past unmuted, and none as a mute until turned off");

        // Decided when read, not when saved: the same file reads unmuted once the reader's moment is past it.
        var clock = new Clock(DateTimeOffset.UtcNow.AddHours(2));
        Check(await new LocalPreferenceChatReader(source, store, tokens, clock: clock).GetChatAsync("future") is { IsMuted: false, MutedUntil: null });
        Check(await new LocalPreferenceChatReader(source, store, tokens, clock: clock).GetChatAsync("always") is { IsMuted: true });
        Console.WriteLine("PASS Timed mute: the reader computes IsMuted at the moment it reads");
    }

    private static async Task ListExpiryAsync(string directory)
    {
        var tokens = new Tokens(); var profile = (await NotificationIdentity.ProfileAsync(tokens))!;
        var store = new LocalChatPreferenceStore(directory);
        var source = new Reader { Chats = [Chat("timed") with { UnreadCount = 2 }, Chat("later") with { UnreadCount = 1 }, Chat("always") with { UnreadCount = 1 }] };
        var soon = DateTimeOffset.UtcNow.AddHours(1); var later = DateTimeOffset.UtcNow.AddHours(8);
        await store.SetMutedAsync(profile, "timed", true, soon);
        await store.SetMutedAsync(profile, "later", true, later);
        await store.SetMutedAsync(profile, "always", true, null);
        using var model = new ChatListViewModel(new InboxState(new LocalPreferenceChatReader(source, store, tokens)));
        var changes = 0; model.Inbox.UnreadChatsChanged += (_, _) => changes++;
        var expiries = new List<DateTimeOffset?>();
        model.Inbox.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(InboxState.NextMuteExpiry)) expiries.Add(model.Inbox.NextMuteExpiry); };
        await model.RefreshCommand.ExecuteAsync(null);
        var first = model.Inbox.NextMuteExpiry ?? DateTimeOffset.MinValue;
        Check(model.Inbox.UnreadChatCount == 3 && Math.Abs((first - soon).TotalMilliseconds) < 1);
        var row = model.Chats.Single(item => item.Chat.Id == "timed");
        Check(row.MuteText.StartsWith("Muted until ", StringComparison.Ordinal) && row.MuteText == "Muted until " + ChatItemViewModel.MuteMoment(first, DateTimeOffset.Now));
        Check(model.Chats.Single(item => item.Chat.Id == "always").MuteText == "Muted");
        Console.WriteLine("PASS Timed mute: the list names the nearest end, and the row says Muted until its time");

        // Nothing has ended yet: nothing changes.
        Check(model.Inbox.ExpireMutes(soon.AddSeconds(-1)) == 0 && model.Inbox.UnreadChatCount == 3);
        var expired = new List<string>();
        var before = changes;
        Check(model.Inbox.ExpireMutes(soon.AddSeconds(1), expired) == 1 && expired.SequenceEqual(["timed"]));
        Check(model.Inbox.UnreadChatCount == 3 && changes == before && !row.Chat.IsMuted && row.Chat.MutedUntil is null && row.MuteText == "Muted");
        Check(model.Inbox.NextMuteExpiry is { } next && Math.Abs((next - later).TotalMilliseconds) < 1 && expiries.Count >= 2);
        // A later rebuild, with the clock still short of the moment the timer saw, does not bring the mute back.
        model.Inbox.ApplyLocalSetting("always", ChatSetting.Pinned, true);
        Check(!model.Chats.Single(item => item.Chat.Id == "timed").Chat.IsMuted && model.Inbox.UnreadChatCount == 3);
        Console.WriteLine("PASS Timed mute: ExpireMutes shows the conversation unmuted once its moment passes, counted unread muted or not");

        model.Inbox.ApplyMute("always", true, later.AddHours(1));
        Check(model.Chats.Single(item => item.Chat.Id == "always").Chat is { IsMuted: true, MutedUntil: not null });
        model.Inbox.ApplyLocalSetting("always", ChatSetting.Muted, true);
        Check(model.Chats.Single(item => item.Chat.Id == "always").Chat is { IsMuted: true, MutedUntil: null });
        Console.WriteLine("PASS Timed mute: a mute set without a moment clears any earlier end");
    }

    private static async Task MergedMuteAsync()
    {
        var tokens = new Tokens();
        var now = DateTimeOffset.UtcNow;
        var clock = new Clock(now);
        var state = new PrivateState(new MemoryState(), tokens);
        var merges = new MergedConversations(state, clock: clock);
        var source = new Reader { Chats = [Person("gm:a", "Google Messages") with { UnreadCount = 1 }, Person("ms:b", "Messenger") with { UnreadCount = 1 }] };
        var merged = await merges.MergeAsync("Synthetic person", source.Chats);
        var until = now.AddHours(1);
        await merges.SetMutedAsync(merged, true, until);
        using var model = new ChatListViewModel(new InboxState(source, state, merges), merges: merges);
        var lapsed = new List<string>();
        model.Inbox.MergedMutesLapsed += (_, ids) => lapsed.AddRange(ids);
        await model.RefreshCommand.ExecuteAsync(null);
        var row = model.Chats.Single(item => item.Chat.Id == merged);
        Check(row.Chat is { IsMuted: true, MutedUntil: { } shown } && shown == until && model.Inbox.NextMuteExpiry == until && model.Inbox.UnreadChatCount == 1);
        Check(merges.IsMuted(merged, until.AddSeconds(-1)) && !merges.IsMuted(merged, until.AddSeconds(1)) && lapsed.Count == 0);
        Check(model.Inbox.ExpireMutes(until.AddSeconds(1)) == 1 && model.Inbox.UnreadChatCount == 1);
        Check(model.Chats.Single(item => item.Chat.Id == merged).Chat is { IsMuted: false, MutedUntil: null } && model.Inbox.NextMuteExpiry is null);
        Console.WriteLine("PASS Timed mute: a merged conversation carries its MutedUntil onto its row and unmutes when it passes");

        // The row reads the end; the console, typing line and repeat reminders read the saved group's Muted. The
        // rebuild that showed it unmuted reports the group, and writing it (as the window does) settles it for every
        // reader.
        Check(lapsed.SequenceEqual([merged]) && merges.Find(merged) is { Muted: true, MutedUntil: not null });
        clock.Now = until.AddSeconds(1);
        await merges.SetAsync(merged, group => group);
        Check(merges.Find(merged) is { Muted: false, MutedUntil: null });
        lapsed.Clear();
        model.Inbox.Publish();
        Check(lapsed.Count == 0 && model.Chats.Single(item => item.Chat.Id == merged).Chat is { IsMuted: false, MutedUntil: null });
        Console.WriteLine("PASS Timed mute: a merged conversation's ended mute is reported by the rebuild and settled in its saved group");

        // Ended while the app was closed: the first rebuild after a start reports it, though no timer ever ran for it.
        clock.Now = until.AddHours(-2);
        await merges.SetMutedAsync(merged, true, until.AddHours(-1));
        clock.Now = until.AddSeconds(1);
        Check(merges.Find(merged) is { Muted: true, MutedUntil: not null });
        using var restarted = new ChatListViewModel(new InboxState(source, state, merges), merges: merges);
        var reported = new List<string>();
        restarted.Inbox.MergedMutesLapsed += (_, ids) => reported.AddRange(ids);
        await restarted.RefreshCommand.ExecuteAsync(null);
        Check(reported.Contains(merged) && restarted.Chats.Single(item => item.Chat.Id == merged).Chat is { IsMuted: false } && restarted.Inbox.NextMuteExpiry is null);
        // Muted again before the settle is written: the settle keeps the new mute rather than clearing it.
        var again = clock.Now.AddHours(8);
        await merges.SetMutedAsync(merged, true, again);
        await merges.SetAsync(merged, group => group);
        Check(merges.Find(merged) is { Muted: true, MutedUntil: { } kept } && kept == again);
        Console.WriteLine("PASS Timed mute: a merged mute that ended while closed is reported at the first rebuild; a new mute survives the settle");
    }

    private static async Task NotificationsAsync(string directory)
    {
        var tokens = new Tokens(); var profile = (await NotificationIdentity.ProfileAsync(tokens))!;
        var store = new LocalChatPreferenceStore(directory);
        var backend = new Backend();
        backend.Chats["lapsed"] = Chat("lapsed") with { UnreadCount = 1 };
        backend.Chats["held"] = Chat("held") with { UnreadCount = 1 };
        await store.SetMutedAsync(profile, "lapsed", true, DateTimeOffset.UtcNow.AddMinutes(-5));
        await store.SetMutedAsync(profile, "held", true, DateTimeOffset.UtcNow.AddHours(1));
        var presenter = new Presenter();
        var observer = new NotificationObserver(new LocalPreferenceChatReader(backend, store, tokens), backend, backend, tokens, new NotificationStore(), presenter, new());
        await observer.ObserveAsync(new(RealtimeKind.Connected), default);
        backend.Timestamp = DateTimeOffset.UtcNow.AddSeconds(1);
        await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "held", ["m1"], IsNewMessage: true), default);
        Check(presenter.Shown == 0);
        await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "lapsed", ["m2"], IsNewMessage: true), default);
        Check(presenter.Shown == 1 && presenter.Last?.Record.ChatId == "lapsed");
        Console.WriteLine("PASS Timed mute: a conversation whose timed mute has ended notifies again, one still muted does not");

        // A merged conversation: its group's end decides, by the time the message arrives.
        var clock = new Clock(DateTimeOffset.UtcNow.AddHours(-2));
        var merges = new MergedConversations(new PrivateState(new MemoryState(), tokens), clock: clock);
        var a = Person("gm:a", "Google Messages") with { UnreadCount = 1 }; var b = Person("ms:b", "Messenger") with { UnreadCount = 1 };
        backend.Chats[a.Id] = a; backend.Chats[b.Id] = b;
        var merged = await merges.MergeAsync("Synthetic person", [a, b]);
        await merges.SetMutedAsync(merged, true, DateTimeOffset.UtcNow.AddHours(-1));
        Check(merges.Find(merged) is { Muted: true, MutedUntil: not null });
        var mergedPresenter = new Presenter();
        var mergedObserver = new NotificationObserver(backend, backend, backend, tokens, new NotificationStore(), mergedPresenter, new(), merges);
        await mergedObserver.ObserveAsync(new(RealtimeKind.Connected), default);
        backend.Timestamp = DateTimeOffset.UtcNow.AddSeconds(1);
        await mergedObserver.ObserveAsync(new(RealtimeKind.MessageChanged, a.Id, ["m3"], IsNewMessage: true), default);
        Check(mergedPresenter.Shown == 1);
        clock.Now = DateTimeOffset.UtcNow;
        await merges.SetMutedAsync(merged, true, DateTimeOffset.UtcNow.AddHours(1));
        await mergedObserver.ObserveAsync(new(RealtimeKind.MessageChanged, b.Id, ["m4"], IsNewMessage: true), default);
        Check(mergedPresenter.Shown == 1);
        Console.WriteLine("PASS Timed mute: a merged conversation's notification honours its MutedUntil");
    }

    private static void ForgetTimed(string directory)
    {
        var store = new LocalChatPreferenceStore(directory);
        store.SetMutedAsync("profile", Google, true, DateTimeOffset.UtcNow.AddHours(8)).GetAwaiter().GetResult();
        store.SetAsync("profile", Google, ChatSetting.Archived, true).GetAwaiter().GetResult();
        store.SetAsync("profile", "kept", ChatSetting.Pinned, true).GetAwaiter().GetResult();
        Check(store.Forget("profile", [Google]) == 2);
        Check(Directory.GetFiles(directory).Length == 1 && store.GetAsync("profile", Google).GetAwaiter().GetResult() == new LocalChatPreferences());
        Console.WriteLine("PASS Timed mute: the Google reset's Forget removes a timed mute and a local archive too");
    }

    private static async Task InstagramArchiveAsync(string directory)
    {
        var tokens = new Tokens(); var profile = (await NotificationIdentity.ProfileAsync(tokens))!;
        var store = new LocalChatPreferenceStore(directory);
        var source = new Reader { Chats = [Chat(Instagram), Chat(Google), Chat(Messenger)] };
        var reader = new LocalPreferenceChatReader(source, store, tokens);
        var lines = new List<string>();
        void Log(string line) { lock (lines) lines.Add(line); }
        LocalPreferenceChatReader.Diagnostic += Log;
        try
        {
            await store.SetAsync(profile, Instagram, ChatSetting.Archived, true);
            var at = (await store.GetAsync(profile, Instagram)).ArchivedAt!.Value;
            var file = FileOf(directory, profile, Instagram, ChatSetting.Archived);
            ChatSummary With(ChatMessage? preview) { source.Chats[0] = Chat(Instagram) with { Preview = preview }; return source.Chats[0]; }

            With(null);
            Check((await reader.GetChatAsync(Instagram)).IsArchived);
            With(Preview(Instagram, at.AddSeconds(-1)));
            Check((await reader.GetChatAsync(Instagram)).IsArchived && (await reader.GetChatsAsync()).Items.Single(c => c.Id == Instagram).IsArchived);
            Console.WriteLine("PASS Instagram archive: archived at T with an incoming preview from before T stays archived");

            foreach (var ignored in new[]
            {
                Preview(Instagram, at.AddSeconds(1)) with { IsOutgoing = true }, Preview(Instagram, at.AddSeconds(1)) with { IsHidden = true },
                Preview(Instagram, at.AddSeconds(1)) with { Type = "system" }, Preview(Instagram, at.AddSeconds(1)) with { IsDeleted = true },
            })
            {
                With(ignored);
                Check((await reader.GetChatAsync(Instagram)).IsArchived);
            }
            await reader.PendingLift;
            Check(File.Exists(file) && lines.Count == 0);
            Console.WriteLine("PASS Instagram archive: an outgoing, hidden, system or deleted preview after T leaves it archived");

            With(Preview(Instagram, at.AddSeconds(1)));
            Check(!(await reader.GetChatAsync(Instagram)).IsArchived);
            await reader.PendingLift;
            Check(!File.Exists(file) && lines.SequenceEqual(["instagram local archive lifted reason=arrival"]));
            // The reply sent afterwards cannot bring the archive back, and a second read removes nothing more.
            With(Preview(Instagram, at.AddSeconds(2)) with { IsOutgoing = true });
            Check(!(await reader.GetChatAsync(Instagram)).IsArchived);
            await reader.PendingLift;
            Check(lines.Count == 1);
            Console.WriteLine("PASS Instagram archive: an arrival after T unarchives it, removes the file once, and a later reply does not re-archive");

            // Another service owns its own archive: a stray file here changes nothing.
            await store.SetAsync(profile, Google, ChatSetting.Archived, true);
            await store.SetAsync(profile, Messenger, ChatSetting.Archived, true);
            Check(!(await reader.GetChatAsync(Google)).IsArchived && !(await reader.GetChatAsync(Messenger)).IsArchived);
            source.Chats[1] = Chat(Google) with { IsArchived = true };
            Check((await reader.GetChatAsync(Google)).IsArchived);
            Console.WriteLine("PASS Instagram archive: a stray Archived file for a Google or Messenger conversation is ignored");

            // A merged row archives through its group, never through a file under its id.
            var merged = "merged:" + new string('a', 32);
            source.Chats = [.. source.Chats, Chat(merged) with { Preview = Preview(merged, DateTimeOffset.UtcNow) }];
            await store.SetAsync(profile, merged, ChatSetting.Archived, true);
            Check(!(await new LocalPreferenceChatReader(source, store, tokens, isInstagram: _ => true).GetChatAsync(merged)).IsArchived);
            Check(File.Exists(FileOf(directory, profile, merged, ChatSetting.Archived)));
            Console.WriteLine("PASS Instagram archive: a merged row is unaffected");
        }
        finally { LocalPreferenceChatReader.Diagnostic -= Log; }
    }

    private static async Task NothingAskedOfInstagramAsync()
    {
        // The router refuses to archive an Instagram conversation by name, before Instagram is asked anything
        // (ConversationOwnersChecks holds the refusal through the lookup), and describes one as unable to archive:
        // Instagram leaves both to the shared defaults.
        var root = RepositoryRoot();
        await using var idle = new TestKit.IdleBackends();
        var router = new MessageLink.App.Services.Messenger.MessagingRouter(idle.Owners());
        try { router.SetAsync("instagram:someone:chat:x", ChatSetting.Archived, true).GetAwaiter().GetResult(); Check(false); }
        catch (MessageLink.Core.Backend.BackendException refused) { Check(refused.Message == "Instagram in Message Link cannot change what a conversation is."); }
        var service = File.ReadAllText(Path.Combine(root, "src/MessageLink.Backends/Services/IConversationService.cs"));
        Check(service.Contains("=> new(await GetChatAsync(chatId, cancellationToken).ConfigureAwait(false), false);", StringComparison.Ordinal)
            && typeof(MessageLink.App.Services.Instagram.InstagramBackend).GetInterfaceMap(typeof(MessageLink.App.Services.IConversationService)).TargetMethods
                .Single(method => method.Name == "GetSettingsAsync").DeclaringType == typeof(MessageLink.App.Services.IConversationService));
        Console.WriteLine("PASS Instagram archive: the router still refuses to archive an Instagram conversation");

        var tokens = new Tokens();
        var backend = new Backend();
        var settings = new Settings { Chat = Chat(Instagram) with { IsArchived = true } };
        var unarchiver = new IncomingMessageUnarchiver(settings, backend, new PrivateState(new MemoryState(), tokens));
        await unarchiver.ObserveAsync(new(RealtimeKind.Connected, ReceivedAt: DateTimeOffset.UtcNow.AddMinutes(-1)), default);
        backend.Timestamp = DateTimeOffset.UtcNow;
        Check(!await unarchiver.ObserveAsync(new(RealtimeKind.MessageChanged, Instagram, ["m"], IsNewMessage: true), default));
        Check(backend.Resolves == 0 && settings.Writes == 0);
        Console.WriteLine("PASS Instagram archive: an arrival in an Instagram conversation never resolves a message or writes a setting");
    }

    private static async Task BackupAsync(string directory)
    {
        var tokens = new Tokens(); var profile = (await NotificationIdentity.ProfileAsync(tokens))!;
        LocalStores Stores(string name) => new(new MemoryState(), new PlainProtector(), Path.Combine(directory, name, "ChatPreferences-v1"),
            Path.Combine(directory, name, "ContactNames-v1"), () => null, _ => (0, 0));
        var here = Stores("here");
        var store = new LocalChatPreferenceStore(here.ChatPreferences);
        await store.SetAsync(profile, Instagram, ChatSetting.Archived, true);
        await store.SetAsync(profile, Google, ChatSetting.Pinned, true);
        await store.SetMutedAsync(profile, Messenger, true, DateTimeOffset.UtcNow.AddDays(7));
        var archivedAt = (await store.GetAsync(profile, Instagram)).ArchivedAt;
        var snapshot = await PcBackupFixture.CollectAsync(here, profile, [Instagram, Google, Messenger]);
        Check(snapshot.ChatPreferences.Length == 3 && snapshot.ChatPreferences.Any(entry => entry.File.EndsWith(".Archived.json", StringComparison.Ordinal)));
        var there = Stores("there");
        var restored = await LocalStateBackup.RestoreAsync(there, snapshot, profile);
        Check(restored.Refused == 0 && restored.Added == 3);
        var back = new LocalChatPreferenceStore(there.ChatPreferences);
        Check(await back.GetAsync(profile, Instagram) is { ArchivedAt: { } at } && at == archivedAt);
        Check(await back.GetAsync(profile, Google) == new LocalChatPreferences(Pinned: true));
        Check(await back.GetAsync(profile, Messenger) is { Muted: true, MutedUntil: not null });
        Console.WriteLine("PASS Backup: an Archived file and a timed mute round-trip through Collect and Restore; a Pinned file is unaffected");

        Check(LocalStateBackup.Categories["preferences"].Contains("quick-replies"));
        // Only the fields the store writes: a file carrying anything else is refused.
        var hostile = snapshot with { ChatPreferences = [new(NotificationIdentity.Hash(profile + "\n" + "x") + ".Archived.json", null,
            """{"Version":1,"Value":true,"At":1,"Note":"extra"}"""u8.ToArray())] };
        Check((await LocalStateBackup.RestoreAsync(Stores("hostile"), hostile with { State = [] }, profile)).Refused == 1);
        Console.WriteLine("PASS Backup: preferences:quick-replies is carried, and a preference file with an unknown field is refused");
    }

    private static ChatSummary Chat(string id) => new(id, "a", "Synthetic", "Network", "single", DateTimeOffset.UtcNow.AddMinutes(-10), 0, false, false, false, false,
        null, null, [], null, null, ChatCapabilities.Unknown, [new("p-" + id, "Synthetic")], 2);
    private static ChatSummary Person(string id, string network) => Chat(id) with { Network = network, Participants = [new("p-" + id, "Synthetic person"), new("me", "Me", IsSelf: true)] };
    private static ChatMessage Preview(string chatId, DateTimeOffset at) => new("pm", chatId, "s", "Sender", at, "1", "Text", "text", false, false, false, null, null, [], [],
        new(null, null, null, null, new Dictionary<string, bool?>()));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
    private static void Check(bool value) { if (!value) throw new Exception("Local preference extra assertion failed"); }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-credential");
    }
    private sealed class Reader : IChatReader
    {
        public ChatSummary[] Chats = [];
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.Single(c => c.Id == chatId));
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }
    private sealed class Backend : IMessageSender, IReadStateWriter, IChatReader
    {
        public Dictionary<string, ChatSummary> Chats = [];
        public DateTimeOffset Timestamp = DateTimeOffset.UtcNow;
        public int Resolves;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(false, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Nothing is sent here.");
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        { Resolves++; return Task.FromResult(Preview(chatId, Timestamp) with { Id = messageId }); }
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Nothing is marked read here.");
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats[chatId]);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([.. Chats.Values], false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }
    private sealed class Settings : IChatSettingsBackend
    {
        public required ChatSummary Chat;
        public int Writes;
        // What the router says of Instagram: described, never offered to change.
        public Task<ChatSettings> GetSettingsAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new ChatSettings(Chat, false));
        public Task<ChatSummary> SetAsync(string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default) { Writes++; return Task.FromResult(Chat); }
    }
    private sealed class NotificationStore : INotificationStore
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
    private sealed class Presenter : INotificationPresenter
    {
        public int Shown;
        public NotificationContent? Last;
        public Task ShowMessageAsync(NotificationContent content) { Shown++; Last = content; return Task.CompletedTask; }
        public Task ShowResultAsync(NotificationRecord record, string status) => Task.CompletedTask;
        public Task RemoveAsync(string id) => Task.CompletedTask;
    }
    private sealed class MemoryState : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> rows = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) { lock (rows) return Task.FromResult(rows.GetValueOrDefault(key)); }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { lock (rows) rows[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (rows) rows.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (rows) return Task.FromResult<IReadOnlyList<string>>(rows.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray()); }
    }
    private sealed class PlainProtector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.ToArray());
    }
}
