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
// server draws them from its replica (ReplicaChatPreferences, ReplicaContactNames, ReplicaChatSnoozes) once its server
// keeps them, and from its files as before when the server is older; a server serves snoozes.* from its rows and takes
// its own snooze files in once. The server is the shared-state suites' one test server and each client a composed one
// (SharedRig); nothing touches a provider, an account or the person's data.
internal static class ProtocolSharedPreferenceChecks
{
    public static async Task RunAsync()
    {
        Categories();
        await SameRowsAsync();
        await TwoClientsAsync();
        await OldHostAsync();
        await LaunchAsync();
        await ImportAsync();
        await UnreadableImportAsync();
        await OldClientAsync();
        await SpaceAsync();
        await HeldAsync();
        await SettledAsync();
        Composition();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolSharedPreferenceChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static string Clean(string path) =>
        Regex.Replace(File.ReadAllText(Path.Combine(RepositoryRoot(), path.Replace('/', Path.DirectorySeparatorChar))), "//[^\\r\\n]*", "");

    // The snooze files clear their plain bytes once sealed, so the protector they are given must hand back a copy, as a
    // real one does.
    private sealed class Copying : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.ToArray());
    }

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
            && added.Count(category => category.Row is null && category.Category is SharedCategories.ChatPreference or SharedCategories.ContactName or SharedCategories.Snooze) == 3);
        // Version 4 brought no category; version 5 the merges and labels (ProtocolSharedMergeChecks), version 6 the
        // drafts (ProtocolSharedDraftChecks), version 7 the read-here marks and the private reading choice
        // (ProtocolSharedReadChecks), version 8 the saved messages and the avatars (ProtocolSharedSavedChecks), version
        // 9 the scheduled sends and the unsettled ones, the newest category (ServerScheduledChecks); versions 10, 11
        // and 12 brought methods, not categories; version 10 brought no category, only the meaning of a rev of 0 in a
        // scheduled cancel or edit; version 35 renamed one (outbox: to refused:) and brought none; version 37 brought
        // fields of the scheduled rows, not a category; version 38 wrote their state and reason as names.
        Check(SharedCategories.All.Max(category => category.Since) == ProtocolVersion.Hermes && SharedCategories.All.Where(category => category.Since == ProtocolVersion.Hermes).Single().Category == SharedCategories.Repeat && ProtocolVersion.Current == ProtocolVersion.ScheduledNames && ProtocolVersion.ScheduledNames == ProtocolVersion.ScheduledFiles + 1 && ProtocolVersion.ScheduledFiles == ProtocolVersion.Heartbeat + 1 && ProtocolVersion.Heartbeat == ProtocolVersion.RefusedRows + 1 && ProtocolVersion.RefusedRows == ProtocolVersion.HeldSync + 1 && ProtocolVersion.HeldSync == ProtocolVersion.HeldHistory + 1 && ProtocolVersion.HeldHistory == ProtocolVersion.HermesApprovals + 1 && ProtocolVersion.HermesApprovals == ProtocolVersion.Hermes + 1 && ProtocolVersion.Hermes == ProtocolVersion.MultipleAccounts + 1 && ProtocolVersion.MultipleAccounts == ProtocolVersion.PhoneContacts + 1 && ProtocolVersion.PhoneContacts == ProtocolVersion.MovePassword + 1 && ProtocolVersion.ServerSignIn == ProtocolVersion.JoinLinks && ProtocolVersion.RemoteSignIn == ProtocolVersion.StateImport + 1 && ProtocolVersion.ScheduledDiscard == ProtocolVersion.StateImport - 1
            && !SharedCategories.All.Any(category => category.Since == ProtocolVersion.ServerUnarchives));
        // The keys are the files' own digests, under a prefix: a row and the file it replaces name the same thing.
        var digest = NotificationIdentity.Hash(Profile + "\n" + "messenger:pin");
        Check(SharedRows.ChatPreferenceKey(Profile, "messenger:pin", nameof(ChatSetting.Pinned)) == "chatpref:" + digest + ".Pinned", "a preference's key is not its file's digest");
        Check(SharedRows.SnoozeKey(Profile, "messenger:pin") == "snooze:" + digest && SharedRows.ContactNameKey(Profile, "messenger:pin") == "name:" + digest);
        var pinnedOrder = PrivateState.KeyOf(Profile, "preferences", "pinned-order");
        // Shared from version 3 only: a version 2 peer is never given these rows, and a client of one keeps them.
        foreach (var key in new[] { SharedRows.ChatPreferenceKey(Profile, "c", "Muted"), SharedRows.SnoozeKey(Profile, "c"), SharedRows.ContactNameKey(Profile, "contact:x"), pinnedOrder })
        {
            Check(SharedCategories.Match(key, Profile, protocol: 2) is null && SharedCategories.Match(key, Profile, protocol: 3) is not null, key[..10] + " is shared below version 3");
            Check(SharedCategories.SinceOf(key, Profile) == 3);
        }
        // The pinned order is the one row of its category under the profile; the others are every key in theirs (the
        // profile is inside the digest).
        Check(SharedCategories.Match(pinnedOrder, NotificationIdentity.ProfileOf("google-direct:another")) is null && SharedCategories.Match(SharedRows.SnoozeKey("p", "c"), null) is not null);
        Check(SharedCategories.SinceOf("cache:x", Profile) is null && SharedCategories.SinceOf(PrivateState.KeyOf(Profile, "preferences", "emoji-tone"), Profile) is null);
        Console.WriteLine("PASS Version 3 shares the chat preferences, names, snoozes and pinned order, keyed by the digests their files are named by, and none of them below version 3");
    }

    // ---- Files and rows draw the same list, and the rows ask the server nothing ----

    private static async Task SameRowsAsync()
    {
        using var root = new Folder();
        // This PC's files as the in-process app keeps them.
        var protector = new Copying();
        var files = (Preferences: new LocalChatPreferenceStore(root.Sub("ChatPreferences-v1")), Names: new LocalContactNameStore(root.Sub("ContactNames-v1"), protector),
            Snoozes: new SealedChatSnoozeStore(root.Sub("ChatSnoozes-v1"), protector));
        await ChooseAsync(files.Preferences, files.Names, files.Snoozes);
        var fromFiles = await DrawAsync(new LocalPreferenceChatReader(new Chats(List), files.Preferences, new Tokens(LocalKey), files.Names, files.Snoozes));
        Expected(fromFiles, "the files");

        // The same choices as rows of a client's replica, on a server of this version.
        using var host = new TestServer();
        using var device = new TestClient(host, root.Sub("device"), chats: new Chats(List));
        await device.SyncedAsync();
        await ChooseAsync(device.Preferences, device.Names, device.Snoozes);
        var reader = device.Reader;
        var fromRows = await DrawAsync(reader);
        Check(fromRows.Json == fromFiles.Json, "the rows draw another list than the files: " + fromRows.Json + " | " + fromFiles.Json);
        // Nothing went to the device's files, and everything to the server.
        Check(!Directory.Exists(Path.Combine(device.FilesFolder, "ChatPreferences-v1")) && !Directory.Exists(Path.Combine(device.FilesFolder, "ContactNames-v1")), "a row was written to a file");
        await UntilAsync(async () => await device.Replica.PendingCountAsync() == 0, "the writes reaching the host");
        var rows = await host.RowsAsync();
        Check(rows.Count(row => row.Key.StartsWith("chatpref:", StringComparison.Ordinal)) == 5 && rows.Count(row => row.Key.StartsWith("snooze:", StringComparison.Ordinal)) == 1
            && rows.Count(row => row.Key.StartsWith("name:", StringComparison.Ordinal)) == 1, string.Join(",", rows.Select(row => row.Key[..8])));
        // The rows hold the files' own JSON: a timed mute's row is its file.
        var muteFile = Directory.GetFiles(root.Sub("ChatPreferences-v1"), "*.Muted.json").Select(File.ReadAllText).Order().ToArray();
        var muteRows = rows.Where(row => row.Key.EndsWith(".Muted", StringComparison.Ordinal)).Select(row => row.Value!.Value.GetRawText()).Order().ToArray();
        Check(muteFile.SequenceEqual(muteRows), "a mute's row differs from its file");
        Check(device.Lines.Has($"^shared preferences source=rows host_protocol={ProtocolVersion.Current}$"));

        // The design's measure: drawing the list asks the server for no snooze. A client on its files (a version 2
        // server) asks once a conversation a draw.
        var asked = device.Calls.Count(ProtocolMethods.SnoozesGet);
        for (var draw = 0; draw < 5; draw++) await DrawAsync(reader);
        Check(asked == 0 && device.Calls.Count(ProtocolMethods.SnoozesGet) == 0 && host.Served.Count(ProtocolMethods.SnoozesGet) == 0, "a draw asked the host for a snooze");
        using var old = new TestServer(_ => new SealedChatSnoozeStore(root.Sub("old-host-snoozes"), protector)) { Highest = 2 };
        using var before = new TestClient(old, root.Sub("before"), chats: new Chats(List));
        await before.SyncedAsync();
        var oldReader = before.Reader;
        for (var draw = 0; draw < 5; draw++) await DrawAsync(oldReader);
        Check(before.Calls.Count(ProtocolMethods.SnoozesGet) == 5 * List.Count, "a client on its files asked " + before.Calls.Count(ProtocolMethods.SnoozesGet));
        Console.WriteLine($"PASS A list drawn from a client's rows is the list drawn from the files (pin, timed mute, marked unread, archive here, service mute set aside, snooze, name), the rows hold the files' JSON, and five draws ask snoozes.get 0 times where a client on its files asks {before.Calls.Count(ProtocolMethods.SnoozesGet)}");
    }

    // ---- Two clients on one server ----

    private static async Task TwoClientsAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new TestClient(host, root.Sub("a"), chats: new Chats(List));
        using var b = new TestClient(host, root.Sub("b"), chats: new Chats(List));
        await a.SyncedAsync();
        await b.SyncedAsync();
        // B has read its rows before A writes, so what follows reaches rows it already holds in memory.
        var readerB = b.Reader;
        Check(!(await DrawAsync(readerB)).Rows.Values.Any(chat => chat.IsPinned));

        await ChooseAsync(a.Preferences, a.Names, a.Snoozes);
        await a.State.WriteAsync(Profile, "preferences", "pinned-order", new[] { "messenger:pin", "messenger:named" });
        await UntilAsync(async () => (await b.Preferences.GetAsync(Profile, "messenger:pin")).Pinned && await b.Snoozes.GetAsync(Profile, "messenger:snoozed") == SnoozeEnds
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
        await UntilAsync(async () => !(await a.Preferences.GetAsync(Profile, "messenger:pin")).Pinned && await a.Snoozes.GetAsync(Profile, "messenger:snoozed") is null
            && await a.Names.GetAsync(Profile, AvatarOverrideIdentity.ForChat(List[6])) is null, "A following B");
        Check((await a.Snoozes.ListAsync()).Count == 0 && (await host.Snoozes.ListAsync()).Count == 0);
        // Last writer wins per setting: two devices writing different settings of one chat both stand.
        await a.Preferences.SetAsync(Profile, "messenger:plain", ChatSetting.Pinned, true);
        await b.Preferences.SetAsync(Profile, "messenger:plain", ChatSetting.MarkedUnread, true);
        await UntilAsync(async () => await a.Preferences.GetAsync(Profile, "messenger:plain") is { Pinned: true, MarkedUnread: true }
            && await b.Preferences.GetAsync(Profile, "messenger:plain") is { Pinned: true, MarkedUnread: true }, "both settings on both");
        // Nothing logged names a key, a name or a conversation.
        foreach (var line in a.Lines.All.Concat(b.Lines.All).Concat(host.Lines.All))
            Check(!line.Contains("Named", StringComparison.Ordinal) && !line.Contains("messenger:", StringComparison.Ordinal) && !Regex.IsMatch(line, "[0-9A-F]{40}"), line);
        Console.WriteLine("PASS Two clients on one host: A's pin, timed mute, marked unread, archive, snooze, name and pinned order reach B (into rows B already held), B's unpin, snooze end and cleared name reach A, two settings of one chat from two devices both stand, and no line names a key or a name");
    }

    // ---- A server from before protocol 3 ----

    private static async Task OldHostAsync()
    {
        using var root = new Folder();
        var protector = new Copying();
        var hostSnoozes = new SealedChatSnoozeStore(root.Sub("host-snoozes"), protector);
        using var host = new TestServer(_ => hostSnoozes) { Highest = 2 };
        using var device = new TestClient(host, root.Sub("device"), chats: new Chats(List));
        await device.SyncedAsync();
        Check(device.Client.Version == 2);
        await ChooseAsync(device.Preferences, device.Names, device.Snoozes);
        Expected(await DrawAsync(device.Reader), "a client of a version 2 host");
        // Exactly as before protocol 3: the preferences and names in this PC's files, the snooze in the server's own
        // store through snoozes.set, and no row of them.
        Check(Directory.GetFiles(Path.Combine(device.FilesFolder, "ChatPreferences-v1"), "*.json").Length == 5
            && Directory.GetFiles(Path.Combine(device.FilesFolder, "ContactNames-v1"), "*.name").Length == 1, "a client of a version 2 host left its files");
        Check((await hostSnoozes.ListAsync()).Single().ChatId == "messenger:snoozed" && host.Served.Count(ProtocolMethods.SnoozesSet) == 1);
        foreach (var prefix in new[] { "chatpref:", "name:", "snooze:" }) Check((await device.Replica.KeysAsync(prefix)).Count == 0, prefix + " rows were written");
        Check(device.Lines.Has("^shared preferences source=files host_protocol=2$") && !device.Lines.Has("source=rows"));

        // The pinned order is a row of the replica in every mode: it stays here, queued but never sent to a server that
        // would refuse it (and so drop it).
        await device.State.WriteAsync(Profile, "preferences", "pinned-order", new[] { "messenger:pin" });
        await Task.Delay(100);
        Check(await device.Replica.PendingCountAsync() == 1 && host.Served.Count(ProtocolMethods.StatePut) == 0, "a version 2 host was sent a version 3 row");
        Check(await device.State.ReadAsync<string[]>(Profile, "preferences", "pinned-order") is ["messenger:pin"]);
        // A reconnect's sync leaves it too.
        var connection = device.Client.ConnectionNumber;
        host.Sever();
        await device.ConnectedAsync(connection);
        Check(await device.State.ReadAsync<string[]>(Profile, "preferences", "pinned-order") is ["messenger:pin"] && host.Served.Count(ProtocolMethods.StatePut) == 0,
            "a version 2 sync dropped or sent the pinned order");

        // The server is upgraded: the held row goes, and the stores move to rows (this PC's files stay as they were,
        // for the migration).
        host.Highest = ProtocolVersion.Current;
        host.Sever();
        await UntilAsync(async () => await device.Replica.PendingCountAsync() == 0, "the held pinned order going to the upgraded host");
        Check((await host.RowsAsync()).Single().Key == PrivateState.KeyOf(Profile, "preferences", "pinned-order") && host.Served.Count(ProtocolMethods.StatePut) == 1);
        Check(await device.Source.RowsAsync() && Directory.GetFiles(Path.Combine(device.FilesFolder, "ChatPreferences-v1"), "*.json").Length == 5);
        Check(device.Lines.Has($"^shared preferences source=rows host_protocol={ProtocolVersion.Current}$"));

        // And back to an older server whose space was made anew: its snapshot drops only the rows of the categories it
        // knows, so the pinned order (now settled, nothing pending) stays, and the stores go back to the files, which
        // still hold everything.
        host.Highest = 2;
        host.Replace();
        host.Sever();
        await Until(() => device.Lines.Count("^shared sync reset=true") >= 2, "the version 2 snapshot");
        Check(await device.State.ReadAsync<string[]>(Profile, "preferences", "pinned-order") is ["messenger:pin"], "a version 2 snapshot dropped a version 3 row");
        Check(!await device.Source.RowsAsync() && (await device.Preferences.GetAsync(Profile, "messenger:pin")).Pinned, "the stores did not go back to the files");
        Console.WriteLine("PASS A version 3 client of a version 2 host keeps its preferences and names in its files and its snoozes in the host's store, writes no row of them, holds its pinned order (unsent) until the host is upgraded, and a version 2 snapshot later leaves that row alone");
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
            await UntilAsync(async () => await device.Replica.PendingCountAsync() == 0, "the pin reaching the host");
        }
        // The next launch, with the server not there yet: the replica remembers its server keeps the rows, so the list
        // draws them, not the files.
        host.Down = true;
        using var again = new TestClient(host, folder);
        Check(!again.Client.IsConnected && await again.Source.RowsAsync() && (await again.Preferences.GetAsync(Profile, "messenger:pin")).Pinned, "a launch before the connection drew the files");
        // A write made then waits for the server, and goes once it is back.
        await again.Snoozes.SetAsync(Profile, "messenger:snoozed", SnoozeEnds);
        Check(await again.Replica.PendingCountAsync() == 1);
        host.Down = false;
        await UntilAsync(async () => await again.Replica.PendingCountAsync() == 0, "the snooze reaching the host");
        Check((await host.Snoozes.ListAsync()).Single().Until == SnoozeEnds);
        Console.WriteLine("PASS A client whose host kept the rows draws them at its next launch before it connects, and a snooze set then reaches the host once it is back");
    }

    // ---- The server's own snooze files, taken in once ----

    private static async Task ImportAsync()
    {
        using var root = new Folder();
        var protector = new Copying();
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
        var written = SharedRows.SnoozeValue(new ChatSnooze(Profile, "messenger:two", SnoozeEnds.AddDays(3)));
        await plain.PutAsync(new StatePutParams("op-before", [new SharedWrite(SharedRows.SnoozeKey(Profile, "messenger:two"), JsonSerializer.Deserialize<JsonElement>(written))]));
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
        var protector = new Copying();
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

    // ---- A client from before protocol 3 ----

    private static async Task OldClientAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var current = new TestClient(host, root.Sub("current"));
        await current.SyncedAsync();
        // A version 2 client asks snoozes.* as it always did, and is never given a snooze row.
        using var old = new ProtocolClient(host.Connect, "0.0.0-test", protocol: 2) { ReconnectDelay = TimeSpan.FromMilliseconds(5) };
        var heard = 0;
        old.SharedChanged += (_, change) => Interlocked.Add(ref heard, change.Rows.Count);
        using var oldFeedStop = new CancellationTokenSource();
        var oldFeed = new RealtimeFeedProxy(old) { RetryDelay = TimeSpan.FromMilliseconds(20) }.RunAsync((_, _) => Task.CompletedTask, oldFeedStop.Token);
        var proxy = new SnoozeProxy(old);
        await proxy.SetAsync(Profile, "messenger:old", SnoozeEnds);
        Check(old.Version == 2);
        // Served from the rows: the current client hears it as a row and draws it with no call.
        await UntilAsync(async () => await current.Snoozes.GetAsync(Profile, "messenger:old") == SnoozeEnds, "the current client holding the old client's snooze");
        await current.Snoozes.SetAsync(Profile, "messenger:current", SnoozeEnds.AddHours(1));
        await UntilAsync(async () => await current.Replica.PendingCountAsync() == 0, "the current client's snooze reaching the host");
        Check(await proxy.GetAsync(Profile, "messenger:current") == SnoozeEnds.AddHours(1) && (await proxy.ListAsync()).Count == 2, "the old client does not see the row");
        await proxy.SetAsync(Profile, "messenger:current", null);
        await UntilAsync(async () => await current.Snoozes.GetAsync(Profile, "messenger:current") is null, "the old client's end reaching the current client");
        Check(Volatile.Read(ref heard) == 0 && (await new SharedStateProxy(old).SyncAsync(new StateSyncParams())).Rows.Count == 0, "a version 2 client was given a snooze row");
        Check(current.Calls.Count(ProtocolMethods.SnoozesGet) == 0 && current.Calls.Count(ProtocolMethods.SnoozesSet) == 0);
        oldFeedStop.Cancel();
        try { await oldFeed.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        Console.WriteLine("PASS A version 2 client's snoozes.get, set and list are served from the rows: a version 3 client hears its snooze as a row and the other way round, and the version 2 client is never given a row it does not know");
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
        new(op, [new SharedWrite(PrivateState.KeyOf(NotificationIdentity.ProfileOf(localKey)!, QuickReplyBook.Category, QuickReplyBook.RowId), JsonSerializer.Deserialize<JsonElement>("[]"))]);

    private static async Task SpaceAsync()
    {
        using var root = new Folder();
        var protector = new Copying();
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
        var snoozeRow = new SharedWrite(SharedRows.SnoozeKey(Profile, "messenger:bare"), JsonSerializer.Deserialize<JsonElement>(SharedRows.SnoozeValue(new ChatSnooze(Profile, "messenger:bare", SnoozeEnds))));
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
        var key = SharedRows.ChatPreferenceKey(Profile, "messenger:pin", nameof(ChatSetting.Pinned));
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
        await UntilAsync(async () => await device.Replica.PendingCountAsync() == 0 && await device.Replica.ReadAsync(key) is null, "the held write going and the noted row read back");
        Check(host.Served.Count(ProtocolMethods.StateGet) >= 1 && host.Served.Count(ProtocolMethods.StatePut) == 1
            && (await host.RowsAsync()).Single().Value!.Value.GetRawText() == "[\"messenger:2\"]");
        Console.WriteLine("PASS Writes held for a version 2 host fold into one per key as they are queued, and a version 3 row noted to be read back is left alone until a host that knows it answers");
    }

    // ---- The move to the rows waits for the rows ----

    // Holds every state.sync until let go.
    private sealed class HeldSync(SharedStateStore store, Task release) : ISharedState
    {
        public async Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol, CancellationToken cancellationToken = default)
        {
            await release.WaitAsync(cancellationToken);
            return await store.SyncAsync(request, protocol, cancellationToken);
        }
        public Task<StateGetResult> GetAsync(StateGetParams request, int protocol, CancellationToken cancellationToken = default) => store.GetAsync(request, protocol, cancellationToken);
        public Task<StatePutResult> PutAsync(StatePutParams request, int protocol, CancellationToken cancellationToken = default) => store.PutAsync(request, protocol, cancellationToken);
    }

    private static async Task SettledAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Serving = new HeldSync(host.Store, release.Task);
        using var device = new TestClient(host, root.Sub("device"));
        // What the window composes: the reminders follow ObservedChatSnoozes.Changed (NotificationSnoozeService).
        var observed = device.Composed.Snoozes;
        var changes = 0;
        observed.Changed += (_, _) => Interlocked.Increment(ref changes);
        await Until(() => device.Client.IsConnected, "the connection");
        // Connected at version 3, its first sync not applied: still where the last settled connection left it (none:
        // the server's store), never an empty replica.
        Check(device.Client.Version == ProtocolVersion.Current && !await device.Source.RowsAsync(), "the rows were used before the connection's sync");
        release.SetResult();
        await device.SyncedAsync();
        Check(await device.Source.RowsAsync(), "the rows were not used after the sync");
        await Until(() => Volatile.Read(ref changes) >= 1, "the move to the rows reaching the reminders");
        // Another device's snooze reaches the reminders as a change, with no set here.
        host.Serving = null;
        using var other = new TestClient(host, root.Sub("other"));
        await other.SyncedAsync();
        Check((await observed.ListAsync()).Count == 0);
        var before = Volatile.Read(ref changes);
        await other.Snoozes.SetAsync(Profile, "messenger:snoozed", SnoozeEnds);
        await Until(() => Volatile.Read(ref changes) > before, "the other device's snooze reaching the reminders");
        Check((await observed.ListAsync()).Single().ChatId == "messenger:snoozed");
        Console.WriteLine("PASS A client draws from the rows only once its connection's first sync is applied, and the move to them and another device's snooze both reach the reminders (ObservedChatSnoozes.Changed)");
    }

    // ---- Who registers what ----

    private static void Composition()
    {
        // The ports alone register none of it: the stores are AddLocal's, over the replica.
        var ports = new ServiceCollection();
        ClientPortRegistrations.AddPorts(ports, _ => throw new InvalidOperationException());
        var replicaTypes = new[] { typeof(ReplicaPreferenceSource), typeof(ReplicaChatSnoozes), typeof(ILocalChatPreferences), typeof(ILocalContactNames), typeof(IChatSnoozes) };
        Check(!ports.Any(descriptor => replicaTypes.Contains(descriptor.ServiceType)), "the ports register a preference store");
        // The sample keeps the file stores in its own folder and its snoozes for its run (its port set's), and names
        // none of the row stores.
        var sample = new ServiceCollection();
        sample.AddSingleton<IStateProtector, ProtocolTransportChecks.ClientProtector>();
        sample.AddSingleton<PrivateReading>();
        sample.AddSingleton<IUiDispatcher, ProtocolLocalChecks.Dispatcher>();
        MessageLink.App.SampleConversations.Configure(sample);
        Check(sample.Single(descriptor => descriptor.ServiceType == typeof(ILocalChatPreferences)).ImplementationFactory is not null
            && sample.Any(descriptor => descriptor.ServiceType == typeof(ILocalContactNames)) && !sample.Any(descriptor => replicaTypes[..2].Contains(descriptor.ServiceType)), "the sample lost its file stores");
        using (var provider = sample.BuildServiceProvider())
            Check(provider.GetRequiredService<ILocalChatPreferences>() is LocalChatPreferenceStore && provider.GetRequiredService<ILocalContactNames>() is LocalContactNameStore, "the sample's stores are not this PC's files");
        // The observed snoozes are the replica's rows over the port set's, or with no replica the port set's own: the
        // client composition's, never the app's.
        var app = Clean("src/MessageLink.App/App.xaml.cs") + Clean("src/MessageLink.App/App.Protocol.cs");
        var client = Clean("src/MessageLink.Client/ComposedClient.cs");
        Check(client.Contains("new ReplicaChatSnoozes(preferenceSource.Value, ports.Snoozes)", StringComparison.Ordinal)
            && client.Contains("new ObservedChatSnoozes(replicaSnoozes.Value)", StringComparison.Ordinal) && client.Contains("new ObservedChatSnoozes(ports.Snoozes)", StringComparison.Ordinal)
            && !app.Contains("ObservedChatSnoozes", StringComparison.Ordinal) && !app.Contains("ProtectedChatSnoozeStore", StringComparison.Ordinal)
            && !app.Contains("ReplicaChatPreferences", StringComparison.Ordinal) && !app.Contains("ReplicaContactNames", StringComparison.Ordinal), "the app composes the stores otherwise");
        // The client modes alone put the rows in place of the files, over the replica.
        var local = new ServiceCollection();
        ClientPortRegistrations.AddLocal(local, _ => throw new InvalidOperationException());
        Check(local.Count(descriptor => descriptor.ServiceType == typeof(ILocalChatPreferences)) == 1 && local.Count(descriptor => descriptor.ServiceType == typeof(ILocalContactNames)) == 1
            && local.Any(descriptor => descriptor.ServiceType == typeof(ReplicaChatSnoozes)) && local.Any(descriptor => descriptor.ServiceType == typeof(ReplicaPreferenceSource)));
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
        Console.WriteLine("PASS Only a client of a server registers the row stores (over the replica, falling back on the files and the proxy); the sample keeps the files in its own folder, and only the two servers serve snoozes from rows");
    }
}
