using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Server.Linux;
using static ProtocolTransportChecks;
using static SharedRig;

// The shared state: the chat preferences, names, snoozes and pinned order as rows, protocol version 3. A client of a
// server draws them from its replica (ReplicaChatPreferences, ReplicaContactNames, ReplicaChatSnoozes) alone, and moves
// the preference files it kept before into those rows once (PreferenceFiles); a server serves snoozes.* from its rows
// and takes its own snooze files in once. The server is the shared-state suites' one test server and each client a composed one
// (SharedRig); nothing touches a provider, an account or the person's data.
internal static class ProtocolSharedPreferenceChecks
{
    public static async Task RunAsync()
    {
        Categories();
        await SameRowsAsync();
        await TwoClientsAsync();
        await LaunchAsync();
        await FilesMovedAsync();
        await ClearedSinceAsync();
        await StaleFilesAsync();
        await HeldFileAsync();
        await ImportAsync();
        await UnreadableImportAsync();
        await SpaceAsync();
        await HeldAsync();
        await RemindersAsync();
        Composition();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolSharedPreferenceChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static string Clean(string path) =>
        Regex.Replace(File.ReadAllText(Path.Combine(RepositoryRoot(), path.Replace('/', Path.DirectorySeparatorChar))), "//[^\\r\\n]*", "");

    // ---- The list every fixture draws ----

    internal static ChatSummary Chat(string id, string network, string? person = null, ServiceMute? serviceMute = null) =>
        new(id, "account", "Chat " + id, network, "single", DateTimeOffset.UnixEpoch, 0, false, false, false, false, null, null, [], null, null,
            new(0, 0, 0, 0, false, true), person is null ? [] : [new ChatParticipant(person, "Number " + person)], person is null ? 0 : 1, ServiceMute: serviceMute);

    private static readonly IReadOnlyList<ChatSummary> List =
    [
        Chat("messenger:pin", "Messenger"),
        Chat("messenger:timed", "Messenger"),
        Chat("google-direct:unread", "Google Messages"),
        Chat("instagram:archived", "Instagram"),
        Chat("messenger:service-muted", "Messenger", serviceMute: new ServiceMute(null)),
        Chat("messenger:snoozed", "Messenger"),
        Chat("messenger:named", "Messenger", person: "person-7"),
        Chat("messenger:plain", "Messenger"),
    ];

    // Whole milliseconds, which is what a timed mute keeps.
    private static readonly DateTimeOffset MuteEnds = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(5).ToUnixTimeMilliseconds());
    private static readonly DateTimeOffset SnoozeEnds = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(6).ToUnixTimeMilliseconds());

    // The same choices, made through the ports the window calls, whichever store is behind them.
    private static async Task ChooseAsync(ILocalChatPreferences preferences, ILocalContactNames names, IChatSnoozes snoozes)
    {
        await preferences.SetAsync(Profile, "messenger:pin", ChatSetting.Pinned, true);
        await preferences.SetMutedAsync(Profile, "messenger:timed", true, MuteEnds);
        await preferences.SetAsync(Profile, "google-direct:unread", ChatSetting.MarkedUnread, true);
        await preferences.SetAsync(Profile, "instagram:archived", ChatSetting.Archived, true);
        await preferences.SetAsideServiceMuteAsync(Profile, "messenger:service-muted", new ServiceMute(null));
        // Set and taken off again: nothing is left of it either way.
        await preferences.SetAsync(Profile, "messenger:plain", ChatSetting.Muted, true);
        await preferences.SetAsync(Profile, "messenger:plain", ChatSetting.Muted, false);
        await snoozes.SetAsync(Profile, "messenger:snoozed", SnoozeEnds);
        await names.SetAsync(Profile, AvatarOverrideIdentity.ForChat(List[6]), "  Named Seven  ");
    }

    // The rows as the list would hold them, and as text to compare whole.
    private sealed record Drawn(string Json, IReadOnlyDictionary<string, ChatSummary> Rows);

    private static async Task<Drawn> DrawAsync(IChatReader reader)
    {
        var items = (await reader.GetChatsAsync()).Items;
        return new(JsonSerializer.Serialize(items), items.ToDictionary(chat => chat.Id));
    }

    private static void Expected(Drawn drawn, string what)
    {
        var rows = drawn.Rows;
        Check(rows["messenger:pin"].IsPinned && rows["messenger:timed"] is { IsMuted: true } timed && timed.MutedUntil == MuteEnds
            && rows["google-direct:unread"].IsMarkedUnread && rows["instagram:archived"].IsArchived && !rows["messenger:service-muted"].IsMuted
            && rows["messenger:snoozed"].SnoozedUntil == SnoozeEnds && rows["messenger:named"].Title == "Named Seven"
            && rows["messenger:plain"] is { IsPinned: false, IsMuted: false, IsMarkedUnread: false, IsArchived: false, SnoozedUntil: null }, what + " drew other rows: " + drawn.Json);
    }

    // ---- What is shared ----

    private static void Categories()
    {
        // The four of protocol 3; the allowlist's newest is the build's version (ProtocolSharedStateChecks holds every
        // category to that).
        var added = SharedCategories.All.Where(category => category.Since == ProtocolVersion.SharedPreferences).ToList();
        Check(added.Count == 4 && added.All(category => category.Policy == SharedConflictPolicy.LastWriterWins)
            && added.Any(category => category is { Category: "preferences", Row: "pinned-order" })
            && added.Count(category => category.Row is null && (category == SharedCategories.ChatPreference || category == SharedCategories.ContactName || category == SharedCategories.Snooze)) == 3);
        // The keys are the files' own digests, under a prefix: a row and the file it replaces name the same thing.
        var digest = NotificationIdentity.Hash(Profile + "\n" + "messenger:pin");
        Check(SharedCategories.ChatPreferenceKey(Profile, "messenger:pin", nameof(ChatSetting.Pinned)) == "chatpref:" + digest + ".Pinned", "a preference's key is not its file's digest");
        Check(SharedCategories.Snooze.KeyOf(Profile, "messenger:pin") == "snooze:" + digest && SharedCategories.ContactName.KeyOf(Profile, "messenger:pin") == "name:" + digest);
        var pinnedOrder = PrivateState.KeyOf(Profile, "preferences", "pinned-order");
        // Shared from version 3 only: a version 2 peer is never given these rows, and a client of one keeps them.
        foreach (var key in new[] { SharedCategories.ChatPreferenceKey(Profile, "c", "Muted"), SharedCategories.Snooze.KeyOf(Profile, "c"), SharedCategories.ContactName.KeyOf(Profile, "contact:x"), pinnedOrder })
        {
            Check(SharedCategories.Match(key, Profile, protocol: 2) is null && SharedCategories.Match(key, Profile, protocol: 3) is not null, key[..10] + " is shared below version 3");
            Check(SharedCategories.SinceOf(key, Profile) == 3);
        }
        // The pinned order is the one row of its category under the profile; the others are every key in theirs (the
        // profile is inside the digest).
        Check(SharedCategories.Match(pinnedOrder, NotificationIdentity.ProfileOf("google-direct:another")) is null && SharedCategories.Match(SharedCategories.Snooze.KeyOf("p", "c"), null) is not null);
        Check(SharedCategories.SinceOf("cache:x", Profile) is null && SharedCategories.SinceOf(PrivateState.KeyOf(Profile, "preferences", "emoji-tone"), Profile) is null);
        Console.WriteLine("PASS Version 3 shares the chat preferences, names, snoozes and pinned order, keyed by the digests their files are named by, and none of them below version 3");
    }

    // ---- Files and rows draw the same list, and the rows ask the server nothing ----

    private static async Task SameRowsAsync()
    {
        using var root = new Folder();
        // This PC's files as the in-process app keeps them.
        var protector = new CopyingProtector();
        var files = (Preferences: new LocalChatPreferenceStore(root.Sub("ChatPreferences-v1")), Names: new LocalContactNameStore(root.Sub("ContactNames-v1"), protector),
            Snoozes: new SealedChatSnoozeStore(root.Sub("ChatSnoozes-v1"), protector));
        await ChooseAsync(files.Preferences, files.Names, files.Snoozes);
        var fromFiles = await DrawAsync(new LocalPreferenceChatReader(new ListedChats(List), files.Preferences, new FakeTokens(LocalKey), files.Names, files.Snoozes));
        Expected(fromFiles, "the files");

        // The same choices as rows of a client's replica, on a server of this version.
        using var host = new TestServer();
        using var device = new TestClient(host, root.Sub("device"), chats: new ListedChats(List));
        await device.SyncedAsync();
        await ChooseAsync(device.Preferences, device.Names, device.Snoozes);
        var reader = device.Reader;
        var fromRows = await DrawAsync(reader);
        Check(fromRows.Json == fromFiles.Json, "the rows draw another list than the files: " + fromRows.Json + " | " + fromFiles.Json);
        // Nothing went to the device's files, and everything to the server.
        Check(!Directory.Exists(Path.Combine(device.FilesFolder, "ChatPreferences-v1")) && !Directory.Exists(Path.Combine(device.FilesFolder, "ContactNames-v1")), "a row was written to a file");
        await Until(async () => await device.Replica.PendingCountAsync() == 0, "the writes reaching the host");
        var rows = await host.RowsAsync();
        Check(rows.Count(row => row.Key.StartsWith("chatpref:", StringComparison.Ordinal)) == 5 && rows.Count(row => row.Key.StartsWith("snooze:", StringComparison.Ordinal)) == 1
            && rows.Count(row => row.Key.StartsWith("name:", StringComparison.Ordinal)) == 1, string.Join(",", rows.Select(row => row.Key[..8])));
        // The rows hold the files' own JSON: a timed mute's row is its file.
        var muteFile = Directory.GetFiles(root.Sub("ChatPreferences-v1"), "*.Muted.json").Select(File.ReadAllText).Order().ToArray();
        var muteRows = rows.Where(row => row.Key.EndsWith(".Muted", StringComparison.Ordinal)).Select(row => row.Value!.Value.GetRawText()).Order().ToArray();
        Check(muteFile.SequenceEqual(muteRows), "a mute's row differs from its file");

        // The design's measure: drawing the list asks the server for no snooze.
        var asked = device.Calls.Count(ProtocolMethods.SnoozesGet);
        for (var draw = 0; draw < 5; draw++) await DrawAsync(reader);
        Check(asked == 0 && device.Calls.Count(ProtocolMethods.SnoozesGet) == 0 && host.Served.Count(ProtocolMethods.SnoozesGet) == 0, "a draw asked the host for a snooze");
        Console.WriteLine("PASS A list drawn from a client's rows is the list drawn from the files (pin, timed mute, marked unread, archive here, service mute set aside, snooze, name), the rows hold the files' JSON, and five draws ask snoozes.get 0 times");
    }

    // ---- Two clients on one server ----

    private static async Task TwoClientsAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new TestClient(host, root.Sub("a"), chats: new ListedChats(List));
        using var b = new TestClient(host, root.Sub("b"), chats: new ListedChats(List));
        await a.SyncedAsync();
        await b.SyncedAsync();
        // B has read its rows before A writes, so what follows reaches rows it already holds in memory.
        var readerB = b.Reader;
        Check(!(await DrawAsync(readerB)).Rows.Values.Any(chat => chat.IsPinned));

        await ChooseAsync(a.Preferences, a.Names, a.Snoozes);
        await a.State.WriteAsync(Profile, "preferences", "pinned-order", new[] { "messenger:pin", "messenger:named" });
        await Until(async () => (await b.Preferences.GetAsync(Profile, "messenger:pin")).Pinned && await b.Snoozes.GetAsync(Profile, "messenger:snoozed") == SnoozeEnds
            && await b.Names.GetAsync(Profile, AvatarOverrideIdentity.ForChat(List[6])) == "Named Seven"
            && await b.State.ReadAsync<string[]>(Profile, "preferences", "pinned-order") is ["messenger:pin", "messenger:named"], "B holding A's choices");
        var drawnB = await DrawAsync(readerB);
        Expected(drawnB, "B");
        Check(drawnB.Json == (await DrawAsync(a.Reader)).Json, "B draws another list than A");
        Check((await b.Snoozes.ListAsync()).Single() is { ChatId: "messenger:snoozed" } snooze && snooze.Until == SnoozeEnds);

        // The other way, and ends: B unpins, ends the snooze and forgets the name; A follows, and the server's own
        // snoozes.list agrees.
        await b.Preferences.SetAsync(Profile, "messenger:pin", ChatSetting.Pinned, false);
        await b.Snoozes.SetAsync(Profile, "messenger:snoozed", null);
        await b.Names.SetAsync(Profile, AvatarOverrideIdentity.ForChat(List[6]), "");
        await Until(async () => !(await a.Preferences.GetAsync(Profile, "messenger:pin")).Pinned && await a.Snoozes.GetAsync(Profile, "messenger:snoozed") is null
            && await a.Names.GetAsync(Profile, AvatarOverrideIdentity.ForChat(List[6])) is null, "A following B");
        Check((await a.Snoozes.ListAsync()).Count == 0 && (await host.Snoozes.ListAsync()).Count == 0);
        // Last writer wins per setting: two devices writing different settings of one chat both stand.
        await a.Preferences.SetAsync(Profile, "messenger:plain", ChatSetting.Pinned, true);
        await b.Preferences.SetAsync(Profile, "messenger:plain", ChatSetting.MarkedUnread, true);
        await Until(async () => await a.Preferences.GetAsync(Profile, "messenger:plain") is { Pinned: true, MarkedUnread: true }
            && await b.Preferences.GetAsync(Profile, "messenger:plain") is { Pinned: true, MarkedUnread: true }, "both settings on both");
        // Nothing logged names a key, a name or a conversation.
        foreach (var line in a.Lines.All.Concat(b.Lines.All).Concat(host.Lines.All))
            Check(!line.Contains("Named", StringComparison.Ordinal) && !line.Contains("messenger:", StringComparison.Ordinal) && !Regex.IsMatch(line, "[0-9A-F]{40}"), line);
        Console.WriteLine("PASS Two clients on one host: A's pin, timed mute, marked unread, archive, snooze, name and pinned order reach B (into rows B already held), B's unpin, snooze end and cleared name reach A, two settings of one chat from two devices both stand, and no line names a key or a name");
    }

    // ---- A launch before the connection ----

    private static async Task LaunchAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        var folder = root.Sub("device");
        using (var device = new TestClient(host, folder))
        {
            await device.SyncedAsync();
            await device.Preferences.SetAsync(Profile, "messenger:pin", ChatSetting.Pinned, true);
            await Until(async () => await device.Replica.PendingCountAsync() == 0, "the pin reaching the host");
        }
        // The next launch, with the server not there yet: the list draws the rows the replica kept.
        host.Down = true;
        using var again = new TestClient(host, folder);
        Check(!again.Client.IsConnected && (await again.Preferences.GetAsync(Profile, "messenger:pin")).Pinned, "a launch before the connection did not draw the rows");
        // A write made then waits for the server, and goes once it is back.
        await again.Snoozes.SetAsync(Profile, "messenger:snoozed", SnoozeEnds);
        Check(await again.Replica.PendingCountAsync() == 1);
        host.Down = false;
        await Until(async () => await again.Replica.PendingCountAsync() == 0, "the snooze reaching the host");
        Check((await host.Snoozes.ListAsync()).Single().Until == SnoozeEnds);
        Console.WriteLine("PASS A client whose host kept the rows draws them at its next launch before it connects, and a snooze set then reaches the host once it is back");
    }

    // ---- The files a client kept before its rows held them ----

    // This PC's preference and name files as a client from before shared rows kept them beside its replica, and the
    // list they draw (no snooze: a client's snoozes were always the server's).
    private static async Task<Drawn> FilesAsync(string folder, IStateProtector protector)
    {
        var preferences = new LocalChatPreferenceStore(Path.Combine(folder, "ChatPreferences-v1"));
        var names = new LocalContactNameStore(Path.Combine(folder, "ContactNames-v1"), protector);
        var snoozes = new SealedChatSnoozeStore(Path.Combine(folder, "no-snoozes"), protector);
        await ChooseAsync(preferences, names, new SealedChatSnoozeStore(Path.Combine(folder, "snoozes-left-out"), protector));
        var drawn = await DrawAsync(new LocalPreferenceChatReader(new ListedChats(List), preferences, new FakeTokens(LocalKey), names, snoozes));
        Directory.Delete(Path.Combine(folder, "snoozes-left-out"), recursive: true);
        return drawn;
    }

    private static int FileCount(string folder) =>
        new[] { "ChatPreferences-v1", "ContactNames-v1" }.Sum(sub => Directory.Exists(Path.Combine(folder, sub)) ? Directory.GetFiles(Path.Combine(folder, sub)).Length : 0);

    private static async Task FilesMovedAsync()
    {
        using var root = new Folder();
        var protector = new CopyingProtector();
        var folder = root.Sub("device");
        var fromFiles = await FilesAsync(folder, protector);
        // An archive written before every archive kept its moment: the file's own time is what it showed.
        var archivedAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddDays(-3).ToUnixTimeMilliseconds());
        var oldArchive = Path.Combine(folder, "ChatPreferences-v1", NotificationIdentity.Hash(Profile + "\n" + "instagram:old") + ".Archived.json");
        await File.WriteAllTextAsync(oldArchive, "{\"Version\":1,\"Value\":true}");
        File.SetLastWriteTimeUtc(oldArchive, archivedAt.UtcDateTime);
        var files = FileCount(folder);
        // Another device's timed mute of one of the same conversations is on the server already.
        using var host = new TestServer();
        var serverMute = DateTimeOffset.FromUnixTimeMilliseconds(MuteEnds.AddHours(2).ToUnixTimeMilliseconds());
        await host.Store.PutAsync(new StatePutParams(ProtocolClient.NewOperationId(), [new SharedWrite(SharedCategories.ChatPreferenceKey(Profile, "messenger:timed", nameof(ChatSetting.Muted)),
            JsonSerializer.SerializeToElement(new LocalChatPreferenceStore.Entry(1, true, Until: serverMute.ToUnixTimeMilliseconds()), LocalChatPreferenceStore.Writing))]));

        // A launch with no replica yet and the server not reached: the rows show what the files showed, and the files
        // are gone.
        using (var device = new TestClient(host, folder, startCut: true, chats: new ListedChats(List), protector: protector))
        {
            var before = await DrawAsync(device.Reader);
            Check(before.Json == fromFiles.Json, "the rows before the first sync show other than the files: " + before.Json + " | " + fromFiles.Json);
            Check((await device.Preferences.GetAsync(Profile, "instagram:old")).ArchivedAt == archivedAt, "an archive without its moment lost the file's time");
            Check(FileCount(folder) == 0 && !Directory.Exists(Path.Combine(folder, "ChatPreferences-v1")) && !Directory.Exists(Path.Combine(folder, "ContactNames-v1")), "the files were left");
            Check(device.Lines.Has($"^shared files moved preferences={files - 1} names=1 carried={files} unreadable=0 left=0$"), string.Join(" | ", device.Lines.All.Where(line => line.StartsWith("shared files", StringComparison.Ordinal))));

            // The first sync: the same list, but for the mute another device had set, which the server keeps.
            device.Mend();
            await device.SyncedAsync();
            await device.SettledAsync("the moved rows reaching the host");
            await Until(async () => (await device.Preferences.GetAsync(Profile, "messenger:timed")).MutedUntil == serverMute, "the server's mute over the file's");
            var after = await DrawAsync(device.Reader);
            Check(after.Rows["messenger:timed"].MutedUntil == serverMute, "a file was written over the server's row");
            Check(JsonSerializer.Serialize(after.Rows.Values.Where(chat => chat.Id != "messenger:timed")) == JsonSerializer.Serialize(fromFiles.Rows.Values.Where(chat => chat.Id != "messenger:timed")),
                "the rows after the first sync show other than the files: " + after.Json);
            var rows = await host.RowsAsync();
            Check(rows.Count(row => row.Key.StartsWith("chatpref:", StringComparison.Ordinal)) == files - 1 && rows.Count(row => row.Key.StartsWith("name:", StringComparison.Ordinal)) == 1,
                string.Join(",", rows.Select(row => row.Key[..8])));
            // Nothing logged names a key, a name or a conversation.
            foreach (var line in device.Lines.All) Check(!line.Contains("Named", StringComparison.Ordinal) && !Regex.IsMatch(line, "[0-9A-F]{40}"), line);
        }
        // The next start moves nothing.
        using var again = new TestClient(host, folder, chats: new ListedChats(List), protector: protector);
        await again.SyncedAsync();
        Check((await DrawAsync(again.Reader)).Rows["messenger:pin"].IsPinned && !again.Lines.Has("^shared files"), "the next start moved files again");
        Console.WriteLine("PASS A client from before shared rows shows the pins, mutes, marks, archives and names of its files from its rows before and after the first sync, the server's own row winning; the files are gone and the next start moves nothing");
    }

    // Two PCs kept files. A moved first, then archived a chat and named a person and took both off again, which the
    // server keeps as deletes. B moves its files after: its archive and name lose to those deletes on every device,
    // while the rest of its files, which the server never held, still move.
    private static async Task ClearedSinceAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        var archived = SharedCategories.ChatPreferenceKey(Profile, "instagram:archived", nameof(ChatSetting.Archived));
        var named = SharedCategories.ContactName.KeyOf(Profile, AvatarOverrideIdentity.ForChat(List[6]));
        using (var a = new TestClient(host, root.Sub("a"), chats: new ListedChats(List)))
        {
            await a.SyncedAsync();
            await a.Preferences.SetAsync(Profile, "instagram:archived", ChatSetting.Archived, true);
            await a.Names.SetAsync(Profile, AvatarOverrideIdentity.ForChat(List[6]), "Named Seven");
            await a.SettledAsync("A's archive and name reaching the host");
            await a.Preferences.SetAsync(Profile, "instagram:archived", ChatSetting.Archived, false);
            await a.Names.SetAsync(Profile, AvatarOverrideIdentity.ForChat(List[6]), "");
            await a.SettledAsync("A's clears reaching the host");
        }
        Check((await host.Store.GetAsync(new StateGetParams([archived, named]))).Rows is { Count: 2 } kept && kept.All(row => row.Deleted), "the setup: the host keeps A's clears as deletes");

        var protector = new CopyingProtector();
        var folder = root.Sub("b");
        var fromFiles = await FilesAsync(folder, protector);
        using var b = new TestClient(host, folder, startCut: true, chats: new ListedChats(List), protector: protector);
        Check((await DrawAsync(b.Reader)).Json == fromFiles.Json, "B before its first sync shows other than its files");
        b.Mend();
        await b.SyncedAsync();
        await b.SettledAsync("B's moved rows answered");
        await Until(async () => (await b.Preferences.GetAsync(Profile, "instagram:archived")).ArchivedAt is null && await b.Names.GetAsync(Profile, AvatarOverrideIdentity.ForChat(List[6])) is null,
            "B taking the host's clears");
        Check((await host.Store.GetAsync(new StateGetParams([archived, named]))).Rows is { Count: 2 } cleared && cleared.All(row => row.Deleted), "B's file undid a clear another device made since");
        var after = (await DrawAsync(b.Reader)).Rows;
        Check(after["messenger:pin"].IsPinned && after["google-direct:unread"].IsMarkedUnread && after["messenger:timed"].MutedUntil == MuteEnds
            && !after["instagram:archived"].IsArchived && after["messenger:named"].Title != "Named Seven", "B after the sync: " + JsonSerializer.Serialize(after.Values));
        using var again = new TestClient(host, root.Sub("a"), chats: new ListedChats(List));
        await again.SyncedAsync();
        var onA = (await DrawAsync(again.Reader)).Rows;
        Check(onA["messenger:pin"].IsPinned && !onA["instagram:archived"].IsArchived && onA["messenger:named"].Title != "Named Seven", "A after B's move: " + JsonSerializer.Serialize(onA.Values));
        Console.WriteLine("PASS A PC moving its files after another device turned an archive and a name off since keeps them off on both devices, while the files' settings the server never held still move");
    }

    // A client whose server already kept the rows never showed its files: they go, and nothing of them comes back.
    private static async Task StaleFilesAsync()
    {
        using var root = new Folder();
        var protector = new CopyingProtector();
        var folder = root.Sub("device");
        using var host = new TestServer();
        using (var first = new TestClient(host, folder, protector: protector))
        {
            await first.SyncedAsync();
            await first.Preferences.SetAsync(Profile, "messenger:named", ChatSetting.Pinned, true);
            await first.SettledAsync("the pin reaching the host");
        }
        await FilesAsync(folder, protector);
        host.Down = true;
        using var device = new TestClient(host, folder, chats: new ListedChats(List), protector: protector);
        var drawn = await DrawAsync(device.Reader);
        Check(drawn.Rows["messenger:named"].IsPinned && !drawn.Rows["messenger:pin"].IsPinned && drawn.Rows["messenger:named"].Title != "Named Seven", "stale files were shown: " + drawn.Json);
        Check(FileCount(folder) == 0 && device.Lines.Has("^shared files moved preferences=5 names=1 carried=0 unreadable=0 left=0$"), "the stale files were not removed");
        host.Down = false;
        await device.SyncedAsync();
        await device.SettledAsync("nothing waiting");
        Check((await host.RowsAsync()).Count(row => row.Key.StartsWith("chatpref:", StringComparison.Ordinal)) == 1, "a stale file reached the host");
        Console.WriteLine("PASS A client whose server kept the rows removes the files it never showed, unread, and nothing of them reaches the server");
    }

    // A move stopped half way (a file another program held open) finishes at the next start, though the first sync
    // since told the replica its server keeps the rows: the move's own mark, not the version heard, says it is owed.
    private static async Task HeldFileAsync()
    {
        using var root = new Folder();
        var protector = new CopyingProtector();
        var folder = root.Sub("device");
        var fromFiles = await FilesAsync(folder, protector);
        var nameFile = Directory.GetFiles(Path.Combine(folder, "ContactNames-v1")).Single();
        using var host = new TestServer();
        using (var held = new FileStream(nameFile, FileMode.Open, FileAccess.Read, FileShare.None))
        using (var device = new TestClient(host, folder, startCut: true, chats: new ListedChats(List), protector: protector))
        {
            Check(File.Exists(nameFile) && (await DrawAsync(device.Reader)).Rows["messenger:named"].Title != fromFiles.Rows["messenger:named"].Title, "a held file was read");
            Check(device.Lines.Has("^shared files moved preferences=5 names=1 carried=5 unreadable=0 left=1$"), string.Join(" | ", device.Lines.All.Where(line => line.StartsWith("shared files", StringComparison.Ordinal))));
            device.Mend();
            await device.SyncedAsync();
            await device.SettledAsync("the moved rows reaching the host");
        }
        using var again = new TestClient(host, folder, chats: new ListedChats(List), protector: protector);
        await again.SyncedAsync();
        Check(again.Lines.Has("^shared files moved preferences=0 names=1 carried=1 unreadable=0 left=0$") && FileCount(folder) == 0, "the rest of the move was not carried");
        Check((await DrawAsync(again.Reader)).Json == fromFiles.Json, "the list after the move finished shows other than the files: " + (await DrawAsync(again.Reader)).Json);
        Console.WriteLine("PASS A move stopped half way by a file held open carries the rest at the next start, after a sync that heard rows kept, and the list is the files' list");
    }

    // ---- The server's own snooze files, taken in once ----

    private static async Task ImportAsync()
    {
        using var root = new Folder();
        var protector = new CopyingProtector();
        var files = new SealedChatSnoozeStore(root.Sub("ChatSnoozes-v1"), protector);
        await files.SetAsync(Profile, "messenger:one", SnoozeEnds);
        await files.SetAsync(Profile, "messenger:two", SnoozeEnds.AddHours(1));
        await files.SetAsync(NotificationIdentity.ProfileOf("local:unpaired")!, "messenger:three", SnoozeEnds.AddHours(2));
        string Fingerprint() => string.Join(";", Directory.GetFiles(root.Sub("ChatSnoozes-v1")).Order().Select(file => Path.GetFileName(file) + "=" + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))));
        var before = Fingerprint();
        var path = root.Sub(Path.Combine("Server", SharedStateStore.FileName));
        var lines = new Lines();

        // Nothing until the store is first used; then every file, verbatim: the file's digest is the row's key and its
        // entry the row's value.
        var store = new SharedStateStore(path, protector, lines.Add);
        var snoozes = SharedChatSnoozes.Over(store, files);
        store.Attach(null, _ => Task.FromResult<string?>(Profile));
        Check(!File.Exists(path) && !lines.Has("^shared import"));
        var listed = await snoozes.ListAsync();
        Check(listed.Count == 3 && lines.Has("^shared import kind=snoozes added=3 skipped=0 refused=0 ms=\\d+$"), string.Join(" | ", lines.All));
        var rows = (await store.SyncAsync(new StateSyncParams())).Rows;
        var names = Directory.GetFiles(root.Sub("ChatSnoozes-v1"), "*.protected").Select(file => "snooze:" + Path.GetFileNameWithoutExtension(file)).Order().ToArray();
        Check(rows.Select(row => row.Key).Order().SequenceEqual(names) && rows.All(row => row.Rev == 1), "the rows are not the files");
        Check(await snoozes.GetAsync(Profile, "messenger:two") == SnoozeEnds.AddHours(1));

        // One ends here. The next run takes nothing in again, so it stays ended, and the files are as they were.
        await snoozes.SetAsync(Profile, "messenger:one", null);
        var again = new SharedStateStore(path, protector, lines.Add);
        var snoozesAgain = SharedChatSnoozes.Over(again, files);
        again.Attach(null, _ => Task.FromResult<string?>(Profile));
        Check((await snoozesAgain.ListAsync()).Select(snooze => snooze.ChatId).Order().SequenceEqual(["messenger:three", "messenger:two"]), "the ended snooze came back");
        Check(lines.Has("^shared import kind=snoozes outcome=before$") && lines.Count("^shared import kind=snoozes added=") == 1);
        Check(await snoozesAgain.GetAsync(Profile, "messenger:one") is null && Fingerprint() == before, "the import changed the files");

        // A store made before protocol 3 (no imports table) takes them in at its first use by this build; a key a
        // client already wrote there is kept, not replaced.
        var older = root.Sub(Path.Combine("older", SharedStateStore.FileName));
        var plain = new SharedStateStore(older, protector);
        plain.Attach(null, _ => Task.FromResult<string?>(Profile));
        var written = SharedRows.Snoozes.Encode(new ChatSnooze(Profile, "messenger:two", SnoozeEnds.AddDays(3)));
        await plain.PutAsync(new StatePutParams("op-before", [new SharedWrite(SharedCategories.Snooze.KeyOf(Profile, "messenger:two"), JsonSerializer.Deserialize<JsonElement>(written))]));
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = older, Pooling = false }.ToString()))
        {
            connection.Open();
            using var drop = connection.CreateCommand();
            drop.CommandText = "DROP TABLE imports";
            drop.ExecuteNonQuery();
        }
        var upgraded = new SharedStateStore(older, protector, lines.Add);
        var upgradedSnoozes = SharedChatSnoozes.Over(upgraded, files);
        upgraded.Attach(null, _ => Task.FromResult<string?>(Profile));
        Check(await upgradedSnoozes.GetAsync(Profile, "messenger:two") == SnoozeEnds.AddDays(3), "an import replaced a row written in the space");
        Check(lines.Has("^shared import kind=snoozes added=2 skipped=1 refused=0 ms=\\d+$") && (await upgradedSnoozes.ListAsync()).Count == 3);
        // A source that fails is logged and tried again on the next run; the store serves meanwhile.
        var failing = new SharedStateStore(root.Sub(Path.Combine("failing", SharedStateStore.FileName)), protector, lines.Add);
        failing.ImportOnce("broken", _ => throw new IOException("unreadable"));
        failing.Attach(null, _ => Task.FromResult<string?>(Profile));
        Check((await failing.SyncAsync(new StateSyncParams())).Rows.Count == 0 && lines.Has("^shared import kind=broken failed error=IOException$"));
        Check(lines.All.Where(line => line.StartsWith("shared import", StringComparison.Ordinal)).All(line => !line.Contains("messenger", StringComparison.Ordinal)));
        Console.WriteLine("PASS A server takes its own snooze files in once, at its store's first use, as rows keyed by the files' digests: a later run adds nothing (an ended snooze stays ended), the files are untouched, a row already written is kept, and a source that fails is logged and tried next run");
    }

    // ---- A snooze file that cannot be read during the import ----

    // One file is locked while the first start takes the files in, and readable again at the
    // next start.
    private static async Task UnreadableImportAsync()
    {
        using var root = new Folder();
        var protector = new CopyingProtector();
        var files = new SealedChatSnoozeStore(root.Sub("ChatSnoozes-v1"), protector);
        await files.SetAsync(Profile, "messenger:one", SnoozeEnds);
        await files.SetAsync(Profile, "messenger:locked", SnoozeEnds.AddHours(1));
        var lockedPath = Path.Combine(root.Sub("ChatSnoozes-v1"), NotificationIdentity.Hash(Profile + "\n" + "messenger:locked") + ".protected");
        var storePath = root.Sub(Path.Combine("Server", SharedStateStore.FileName));
        var marker = root.Sub(Path.Combine("Server", SharedChatSnoozes.ImportName + ".imported"));
        var lines = new Lines();
        SharedChatSnoozes Start()
        {
            var store = new SharedStateStore(storePath, protector, lines.Add);
            var snoozes = SharedChatSnoozes.Over(store, files);
            store.Attach(null, _ => Task.FromResult<string?>(Profile));
            return snoozes;
        }
        long Scalar(string sql)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = storePath, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar());
        }

        // First start, one file locked: what could be read comes in, and nothing is recorded finished.
        using (new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var first = Start();
            Check((await first.ListAsync()).Single().ChatId == "messenger:one", "the readable snooze was not taken in");
            Check(lines.Has("^shared import kind=snoozes added=1 skipped=0 refused=0 ms=\\d+$") && lines.Has("^shared import kind=snoozes unreadable=1$"), string.Join(" | ", lines.All));
            Check(!File.Exists(marker) && Scalar("SELECT COUNT(*) FROM imports") == 0, "an import that missed a file was recorded finished");
            // Ended here before the retry.
            await first.SetAsync(Profile, "messenger:one", null);
        }
        // Its delete forgotten, as one is after 90 days: only the import's own record keeps the old copy from bringing
        // it back.
        Check(Scalar("DELETE FROM rows WHERE deleted = 1; SELECT changes()") == 1);

        // Next start, the file readable again: the snooze it missed comes in, the ended one does not, and the import is
        // finished.
        var second = Start();
        Check((await second.ListAsync()).Single().ChatId == "messenger:locked", "the missed snooze was not taken in, or the ended one came back");
        Check(lines.Has("^shared import kind=snoozes added=1 skipped=1 refused=0 ms=\\d+$") && lines.Count("^shared import kind=snoozes unreadable=") == 1);
        Check(File.Exists(marker) && Scalar("SELECT COUNT(*) FROM imports") == 1);
        // And the start after that takes nothing in.
        await Start().ListAsync();
        Check(lines.Has("^shared import kind=snoozes outcome=before$") && lines.Count("^shared import kind=snoozes added=") == 2);
        Console.WriteLine("PASS A snooze file locked during the import leaves it unfinished (what was read comes in, nothing is recorded done, unreadable=1 is logged); the next start takes the missed one in, never a key taken in before, and finishes");
    }

    // ---- A server's space key beside the imported snoozes ----

    // The server's own identity as its files give it.
    private sealed class Live(string? key) : IServerIdentity
    {
        public volatile string? Key = key;
        public bool GooglePaired => false;
        public Task<ServerIdentity> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ServerIdentity(false, Key, []));
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public event EventHandler? Changed { add { } remove { } }
    }

    private static StatePutParams QuickPut(string op, string localKey) =>
        new(op, [new SharedWrite(SharedCategories.QuickReplies.KeyOf(NotificationIdentity.ProfileOf(localKey)!), JsonSerializer.Deserialize<JsonElement>("[]"))]);

    private static async Task SpaceAsync()
    {
        using var root = new Folder();
        var protector = new CopyingProtector();
        var files = new SealedChatSnoozeStore(root.Sub("ChatSnoozes-v1"), protector);
        await files.SetAsync(Profile, "messenger:one", SnoozeEnds);
        await files.SetAsync(Profile, "messenger:two", SnoozeEnds.AddHours(1));
        var storePath = root.Sub(Path.Combine("Server", SharedStateStore.FileName));
        var spacePath = root.Sub(Path.Combine("Server", SharedSpace.FileName));
        var lines = new Lines();
        var live = new Live(LocalKey);
        // A server as it composes itself: its snoozes over its store, then the space attached with its identity
        // (ProtocolServer).
        (SharedStateStore Store, SharedChatSnoozes Snoozes, IServerIdentity Served) Start()
        {
            var store = new SharedStateStore(storePath, protector, lines.Add);
            var snoozes = SharedChatSnoozes.Over(store, files);
            return (store, snoozes, store.AttachSpace(null, live));
        }

        // A fresh server with snooze files: its identity is read before anything is stored, then the first use takes
        // the files in.
        var (store, snoozes, served) = Start();
        Check((await served.ReadAsync()).LocalKey == LocalKey && !File.Exists(storePath));
        Check((await store.SyncAsync(new StateSyncParams())).Rows.Count == 2 && lines.Has("^shared import kind=snoozes added=2 skipped=0 refused=0 ms=\\d+$"));
        // Started again before any write: the imported snoozes alone neither lock the space nor pin it.
        (store, snoozes, served) = Start();
        Check((await served.ReadAsync()).LocalKey == LocalKey && (await store.SyncAsync(new StateSyncParams())).Rows.Count == 2 && !File.Exists(spacePath));
        // The first write pins the key; snoozes.* answer throughout, and nothing was refused.
        Check((await store.PutAsync(QuickPut("op-1", LocalKey))).Results.Single().Status == SharedWriteStatus.Written && File.Exists(spacePath)
            && lines.Has("^space key pinned via=write$"), "the first write did not pin over the imported snoozes");
        Check(await snoozes.GetAsync(Profile, "messenger:two") == SnoozeEnds.AddHours(1));
        await snoozes.SetAsync(Profile, "messenger:three", SnoozeEnds);
        // Ending a snooze that was never set commits nothing, as the files did nothing.
        var rev = (await store.SyncAsync(new StateSyncParams())).Rev;
        await snoozes.SetAsync(Profile, "messenger:never", null);
        Check((await store.SyncAsync(new StateSyncParams())).Rev == rev, "ending a snooze that was never set committed");
        Check(!lines.Has("^space key (pin )?refused") && !lines.Has("refused reason=(space|no_key)"), string.Join(" | ", lines.All));
        // Started again under another pairing: the pin is served, state.* and snoozes.* work, nothing is taken in
        // again.
        live.Key = "google-direct:another-device";
        (store, snoozes, served) = Start();
        Check((await served.ReadAsync()).LocalKey == LocalKey && (await store.SyncAsync(new StateSyncParams())).Rows.Count == 4);
        Check((await snoozes.ListAsync()).Count == 3 && lines.Has("^shared import kind=snoozes outcome=before$"));

        // shared.db made anew (the space file stays): the record beside it keeps the files from coming in again, so
        // ended snoozes stay ended.
        SqliteConnection.ClearAllPools();
        File.Delete(storePath);
        (store, snoozes, served) = Start();
        Check((await snoozes.ListAsync()).Count == 0 && lines.Has("^shared import kind=snoozes outcome=before source=marker$"), "the files came in again");
        Check(File.Exists(root.Sub(Path.Combine("Server", SharedChatSnoozes.ImportName + ".imported"))));

        // Nothing signed in and nothing pinned: state.* has no key to file under and answers unavailable; snoozes.*
        // answer from the rows as before.
        using var bare = new Folder();
        var nobody = new Live(null);
        var empty = new SharedStateStore(bare.Sub(Path.Combine("Server", SharedStateStore.FileName)), protector, lines.Add);
        var emptySnoozes = SharedChatSnoozes.Over(empty, new SealedChatSnoozeStore(bare.Sub("ChatSnoozes-v1"), protector));
        empty.AttachSpace(null, nobody);
        var snoozeRow = new SharedWrite(SharedCategories.Snooze.KeyOf(Profile, "messenger:bare"), JsonSerializer.Deserialize<JsonElement>(SharedRows.Snoozes.Encode(new ChatSnooze(Profile, "messenger:bare", SnoozeEnds))));
        Check(await Catch(() => empty.PutAsync(new StatePutParams("op-bare", [snoozeRow]))) is BackendException { Failure: BackendFailure.Unavailable }, "a row was kept with no key");
        Check(await Catch(() => empty.SyncAsync(new StateSyncParams())) is BackendException { Failure: BackendFailure.Unavailable } && lines.Has("^shared put refused reason=no_key$"));
        await emptySnoozes.SetAsync(Profile, "messenger:bare", SnoozeEnds);
        Check(await emptySnoozes.GetAsync(Profile, "messenger:bare") == SnoozeEnds && !File.Exists(bare.Sub(Path.Combine("Server", SharedSpace.FileName))));
        // Once the server has a key, the first write pins it beside that snooze.
        nobody.Key = LocalKey;
        Check((await empty.PutAsync(QuickPut("op-later", LocalKey))).Results.Single().Status == SharedWriteStatus.Written && File.Exists(bare.Sub(Path.Combine("Server", SharedSpace.FileName))));

        // A store from before the space key holding only a pinned order adopts the key it was made under (every fixed
        // row of a category is a candidate).
        using var early = new Folder();
        var earlyPath = early.Sub(Path.Combine("Server", SharedStateStore.FileName));
        var plain = new SharedStateStore(earlyPath, protector);
        plain.Attach(null, _ => Task.FromResult<string?>(Profile));
        Check((await plain.PutAsync(new StatePutParams("op-order", [new SharedWrite(PrivateState.KeyOf(Profile, "preferences", "pinned-order"), JsonSerializer.Deserialize<JsonElement>("[\"c\"]"))])))
            .Results.Single().Status == SharedWriteStatus.Written);
        var adoptLines = new Lines();
        var adopting = new SharedStateStore(earlyPath, protector, adoptLines.Add);
        Check((await adopting.AttachSpace(null, new Live(LocalKey)).ReadAsync()).LocalKey == LocalKey && adoptLines.Has("^space key adopted rows=1 matched=1$"),
            "a pinned order did not adopt its key: " + string.Join(" | ", adoptLines.All));
        Console.WriteLine("PASS A server with snooze files keeps its space open through the import and a restart, pins at the first write and serves the pin after; ending a never-set snooze commits nothing; a remade shared.db does not take the files in again; with no key state.* is unavailable while snoozes.* still answer; a pinned order adopts its key");
    }

    // ---- Writes held for a server of an older version ----

    private static async Task HeldAsync()
    {
        using var root = new Folder();
        using var host = new TestServer { Highest = 2 };
        var folder = root.Sub("device");
        using var device = new TestClient(host, folder);
        await device.SyncedAsync();
        // Every pin and reorder writes the pinned order: while it waits for a server that takes it, the queue holds one
        // write of it.
        for (var i = 0; i < 3; i++) await device.State.WriteAsync(Profile, "preferences", "pinned-order", new[] { "messenger:" + i });
        Check(await device.Replica.PendingCountAsync() == 1, "held writes piled up");
        // Away, then back: the next sync goes on from the replica's position (no snapshot, which would forget what was
        // noted).
        host.Down = true;
        host.Sever();
        await Until(() => !device.Client.IsConnected, "the device noticing");
        // A version 3 row a connection to a version 3 server left to be read back (noted, nothing pending): a version 2
        // server would answer it missing.
        var key = SharedCategories.ChatPreferenceKey(Profile, "messenger:pin", nameof(ChatSetting.Pinned));
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(folder, ReplicatedStateStore.FolderName, ReplicatedStateStore.LocalServer, ReplicatedStateStore.FileName), Pooling = false,
        }.ToString()))
        {
            connection.Open();
            using var plant = connection.CreateCommand();
            plant.CommandText = "INSERT INTO rows(key, payload, rev, updated) VALUES($key, $payload, 5, 0); INSERT INTO overtaken(key, rev) VALUES($key, 0);";
            plant.Parameters.AddWithValue("$key", key);
            plant.Parameters.AddWithValue("$payload", "{\"Version\":1,\"Value\":true}"u8.ToArray());
            plant.ExecuteNonQuery();
        }
        host.Down = false;
        await device.SyncedAsync(2);
        Check(device.Lines.Count("^shared sync reset=false") == 1, "the reconnect's sync was a snapshot");
        Check(await device.Replica.ReadAsync(key) is not null && host.Served.Count(ProtocolMethods.StateGet) == 0, "a version 3 row was read back from a version 2 host and dropped");
        Check(host.Served.Count(ProtocolMethods.StatePut) == 0 && await device.Replica.PendingCountAsync() == 1);
        // The server upgraded: the held write goes, once, and the noted row is read back from a server that knows it
        // (which holds none, so it goes).
        host.Highest = ProtocolVersion.Current;
        host.Sever();
        await Until(async () => await device.Replica.PendingCountAsync() == 0 && await device.Replica.ReadAsync(key) is null, "the held write going and the noted row read back");
        Check(host.Served.Count(ProtocolMethods.StateGet) >= 1 && host.Served.Count(ProtocolMethods.StatePut) == 1
            && (await host.RowsAsync()).Single().Value!.Value.GetRawText() == "[\"messenger:2\"]");
        Console.WriteLine("PASS Writes held for a version 2 host fold into one per key as they are queued, and a version 3 row noted to be read back is left alone until a host that knows it answers");
    }

    // ---- Another device's snooze reaches the reminders ----

    private static async Task RemindersAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var device = new TestClient(host, root.Sub("device"));
        // What the window composes: the reminders follow ObservedChatSnoozes.Changed (NotificationSnoozeService).
        var observed = device.Composed.Snoozes;
        var changes = 0;
        observed.Changed += (_, _) => Interlocked.Increment(ref changes);
        await device.SyncedAsync();
        // Another device's snooze reaches the reminders as a change, with no set here.
        using var other = new TestClient(host, root.Sub("other"));
        await other.SyncedAsync();
        Check((await observed.ListAsync()).Count == 0);
        var before = Volatile.Read(ref changes);
        await other.Snoozes.SetAsync(Profile, "messenger:snoozed", SnoozeEnds);
        await Until(() => Volatile.Read(ref changes) > before, "the other device's snooze reaching the reminders");
        Check((await observed.ListAsync()).Single().ChatId == "messenger:snoozed");
        Console.WriteLine("PASS Another device's snooze reaches the reminders (ObservedChatSnoozes.Changed) with no set here");
    }

    // ---- Who registers what ----

    private static void Composition()
    {
        // The ports alone register none of it: the stores are AddLocal's, over the replica.
        var ports = new ServiceCollection();
        ClientPortRegistrations.AddPorts(ports, _ => throw new InvalidOperationException());
        var replicaTypes = new[] { typeof(ReplicaChatSnoozes), typeof(ILocalChatPreferences), typeof(ILocalContactNames), typeof(IChatSnoozes) };
        Check(!ports.Any(descriptor => replicaTypes.Contains(descriptor.ServiceType)), "the ports register a preference store");
        // The sample keeps the file stores in its own folder and its snoozes for its run (its port set's), and names
        // none of the row stores.
        var sample = new ServiceCollection();
        sample.AddSingleton<IStateProtector, CopyingProtector>();
        sample.AddSingleton<PrivateReading>();
        sample.AddSingleton<IUiDispatcher, AtOnceDispatcher>();
        MessageLink.App.SampleConversations.Configure(sample);
        Check(sample.Single(descriptor => descriptor.ServiceType == typeof(ILocalChatPreferences)).ImplementationFactory is not null
            && sample.Any(descriptor => descriptor.ServiceType == typeof(ILocalContactNames)) && !sample.Any(descriptor => descriptor.ServiceType == typeof(ReplicaChatSnoozes)), "the sample lost its file stores");
        using (var provider = sample.BuildServiceProvider())
            Check(provider.GetRequiredService<ILocalChatPreferences>() is LocalChatPreferenceStore && provider.GetRequiredService<ILocalContactNames>() is LocalContactNameStore, "the sample's stores are not this PC's files");
        // The observed snoozes are the replica's rows, or with no replica the port set's own: the client composition's,
        // never the app's.
        var app = Clean("src/MessageLink.App/App.xaml.cs") + Clean("src/MessageLink.App/App.Protocol.cs");
        var client = Clean("src/MessageLink.Client/ComposedClient.cs");
        Check(client.Contains("new ReplicaChatSnoozes(Replica!)", StringComparison.Ordinal)
            && client.Contains("new ObservedChatSnoozes(replicaSnoozes.Value)", StringComparison.Ordinal) && client.Contains("new ObservedChatSnoozes(ports.Snoozes)", StringComparison.Ordinal)
            && !app.Contains("ObservedChatSnoozes", StringComparison.Ordinal) && !app.Contains("ProtectedChatSnoozeStore", StringComparison.Ordinal)
            && !app.Contains("ReplicaChatPreferences", StringComparison.Ordinal) && !app.Contains("ReplicaContactNames", StringComparison.Ordinal), "the app composes the stores otherwise");
        // The client modes alone put the rows in place of the files, over the replica.
        var local = new ServiceCollection();
        ClientPortRegistrations.AddLocal(local, _ => throw new InvalidOperationException());
        Check(local.Count(descriptor => descriptor.ServiceType == typeof(ILocalChatPreferences)) == 1 && local.Count(descriptor => descriptor.ServiceType == typeof(ILocalContactNames)) == 1
            && local.Any(descriptor => descriptor.ServiceType == typeof(ReplicaChatSnoozes)));
        Check(!local.Any(descriptor => descriptor.ImplementationType == typeof(LocalChatPreferenceStore)), "a client still registers the files themselves");
        // Only the two servers serve snoozes from rows, over their own files.
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(RepositoryRoot(), file).Replace('\\', '/');
            if (Regex.Replace(File.ReadAllText(file), "//[^\\r\\n]*", "").Contains("SharedChatSnoozes.Over(", StringComparison.Ordinal))
                Check(name is "src/MessageLink.Server/Composition/ServerComposition.cs", name + " serves snoozes from rows");
        }
        // Each server's rows over its own files: the Linux image's sealed ones are asked of the composed server
        // (ServerCompositionChecks); the PC's protected ones are Windows' own, which the harness cannot build, so they
        // are read from its adapter.
        Check(Clean("src/MessageLink.Server.Windows/WindowsServerStartup.cs").Contains("new ProtectedChatSnoozeStore(AppPaths.Combine(ProtectedChatSnoozeStore.FolderName))", StringComparison.Ordinal));
        Console.WriteLine("PASS Only a client of a server registers the row stores (over the replica alone); the sample keeps the files in its own folder, and only the two servers serve snoozes from rows");
    }
}
