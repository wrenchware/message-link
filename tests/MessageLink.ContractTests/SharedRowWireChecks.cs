using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static ProtocolSharedPreferenceChecks;
using static SharedRig;

// The bytes the label book, the merges and the read-here marks write, held to fixtures. Android and the server read
// these rows as the Windows client writes them, so a store that changes must write the same key and the same payload
// for the same changes. Each
// store is driven through the interface the window and mlink use, with fixed ids, titles, moments and members, once
// over a real replica against the in-memory server and once over a store that shares nothing (the in-process app's and
// the loopback's state.db); both must write the fixture. An id the store makes itself (a label's, a merge's) is a
// placeholder in the fixture, filled in from what the store handed back.
internal static class SharedRowWireChecks
{
    public static async Task RunAsync()
    {
        await LabelsAsync();
        await MergesAsync();
        await ReadHereAsync();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at SharedRowWireChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static readonly string LabelsKey = PrivateState.KeyOf(Profile, LabelStore.Category, "book");
    private static readonly string MergesKey = PrivateState.KeyOf(Profile, "merges", "groups");
    private static readonly string ReadHereKey = PrivateState.KeyOf(Profile, "preferences", "read-here");
    // Every save and every store's whole run of changes is awaited under this, so one that never lands fails the check
    // rather than holding it.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(4);

    // ---- What a store wrote ----

    // A write of a row, or (no value) its removal: a row removed after its last write would read back as none.
    private sealed record Written(string Key, byte[]? Value);

    private sealed class Writes
    {
        private readonly List<Written> all = [];
        public void Add(string key, byte[]? value) { lock (all) all.Add(new(key, value?.ToArray())); }
        public IReadOnlyList<Written> All { get { lock (all) return [.. all]; } }
    }

    // A store that shares nothing, as state.db is to the stores: it holds what it was given and says what that was.
    private sealed class Local : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> rows = new(StringComparer.Ordinal);
        public Writes Writes { get; } = new();
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default)
        {
            lock (rows) return Task.FromResult(rows.TryGetValue(key, out var value) ? value.ToArray() : null);
        }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            Writes.Add(key, value);
            lock (rows) rows[key] = value.ToArray();
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            Writes.Add(key, null);
            lock (rows) rows.Remove(key);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        {
            lock (rows) return Task.FromResult<IReadOnlyList<string>>([.. rows.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]);
        }
    }

    // The real replica, seen through the seams it offers the stores (ISharedRows, and IConditionalSharedRows, so a
    // store that looks for it finds it as it would in the app): every write and removal passes to it unchanged, and is
    // noted on the way.
    private sealed class Recording(ReplicatedStateStore replica) : IPrivateStateStore, IConditionalSharedRows
    {
        public Task<(byte[]? Value, long Rev, string? Epoch)> ReadWithRevAsync(string key, CancellationToken cancellationToken = default) =>
            replica.ReadWithRevAsync(key, cancellationToken);
        public Task WriteIfAsync(string key, byte[] value, long ifRev, string? epoch, CancellationToken cancellationToken = default)
        {
            Writes.Add(key, value);
            return replica.WriteIfAsync(key, value, ifRev, epoch, cancellationToken);
        }
        public Task WriteAfterPendingAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            Writes.Add(key, value);
            return replica.WriteAfterPendingAsync(key, value, cancellationToken);
        }
        public Writes Writes { get; } = new();
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => replica.ReadAsync(key, cancellationToken);
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            Writes.Add(key, value);
            return replica.WriteAsync(key, value, cancellationToken);
        }
        public Task WriteInPlaceAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            Writes.Add(key, value);
            return replica.WriteInPlaceAsync(key, value, cancellationToken);
        }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            Writes.Add(key, null);
            return replica.DeleteAsync(key, cancellationToken);
        }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) => replica.KeysAsync(prefix, cancellationToken);
        public Task<FollowedRow> FollowAsync(string key, ISharedRowFollower follower, CancellationToken cancellationToken = default) => replica.FollowAsync(key, follower, cancellationToken);
        public bool Shares(string key, string profile) => replica.Shares(key, profile);
        public int SharedValueLimit => replica.SharedValueLimit;
        public Task WriteAsync(string key, byte[] value, long tag, CancellationToken cancellationToken = default)
        {
            Writes.Add(key, value);
            return replica.WriteAsync(key, value, tag, cancellationToken);
        }
        public event EventHandler<IReadOnlyList<string>>? ServerChanged
        {
            add => replica.ServerChanged += value;
            remove => replica.ServerChanged -= value;
        }
    }

    // A client of the test server as the client composition composes one, its stores reading the replica through the
    // recording seam.
    private static TestClient Client(TestServer host, string folder, TimeProvider? clock = null) =>
        new(host, folder, clock: clock, drawsReadHere: true, readHereDelay: TimeSpan.Zero, wrap: replica => new Recording(replica));

    private static Recording Seam(TestClient client) => (Recording)client.Wrapped!;

    // The first connection has settled on the server's version, so the stores load the server's rows (none yet) and the
    // replica shares them.
    private static Task ConnectedAsync(TestClient client) => UntilAsync(async () => (await client.Replica.ServerKnownAsync()) is { Settling: false, Version: >= ProtocolVersion.SharedReading },
        "the first connection to settle");

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // The writes against a fixture: as many, each with the fixture's key and its payload byte for byte once the
    // placeholders are filled in. On a difference the writes are printed as they came, for a reader to see what moved.
    // A removal matches no fixture entry. Each placeholder stands for a store-made id's 32 hex digits alone, which it
    // is checked to be, so whatever the fixture says around it (a merge's "merged:") is held as written.
    private static void Same(string what, IReadOnlyList<Written> writes, (string Key, string Payload)[] fixture, IReadOnlyDictionary<string, string> ids)
    {
        foreach (var (placeholder, id) in ids) Check(id.Length == 32 && id.All(char.IsAsciiHexDigitLower), $"{what}: {placeholder} is no Guid's N form");
        string Fill(string payload) => ids.Aggregate(payload, (text, id) => text.Replace(id.Key, id.Value, StringComparison.Ordinal));
        string WithPlaceholders(string payload) => ids.Aggregate(payload, (text, id) => text.Replace(id.Value, id.Key, StringComparison.Ordinal));
        var same = writes.Count == fixture.Length && writes.Zip(fixture).All(pair =>
            pair.First.Key == pair.Second.Key && pair.First.Value is { } value && value.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(Fill(pair.Second.Payload))));
        if (same) return;
        Console.WriteLine($"{what} wrote {writes.Count} (fixture {fixture.Length}):");
        foreach (var write in writes)
            Console.WriteLine($"  {write.Key} {(write.Value is { } value ? WithPlaceholders(Encoding.UTF8.GetString(value)) : "(removed)")}");
        Check(false, what + " wrote other bytes than the fixture");
    }

    // What the server holds of the row once every write reached it: the last write, as other devices and Android read
    // it. The server keeps the JSON, not the bytes (it writes "é" where the client escaped it), so the two are compared
    // as one writer puts them.
    private static async Task HeldAsync(TestServer host, string key, IReadOnlyList<Written> writes, string what)
    {
        static string Plain(JsonElement json) => JsonSerializer.Serialize(json);
        var row = (await host.RowsAsync()).SingleOrDefault(row => row.Key == key);
        // Same has held every write to its fixture, so the last is a value.
        using var expected = JsonDocument.Parse(writes.Last(write => write.Key == key).Value!);
        Check(row?.Value is { } value && Plain(value) == Plain(expected.RootElement), what + ": the server holds another row than the last write");
    }

    // ---- The label book ----

    private static readonly (string Key, string Payload)[] LabelsFixture =
    [
        ("labels:23B79FDBE0B31E0129369AEBDF9E1874D6818CC153B89D12C9709BE1F09AAE34", """{"Labels":[{"Id":"{work}","Name":"Work","Color":"blue"}],"Assignments":{"messenger:alpha":["{work}"]}}"""),
        ("labels:23B79FDBE0B31E0129369AEBDF9E1874D6818CC153B89D12C9709BE1F09AAE34", """{"Labels":[{"Id":"{work}","Name":"Work","Color":"blue"},{"Id":"{cafe}","Name":"Caf\u00E9","Color":"green"}],"Assignments":{"messenger:alpha":["{work}"]}}"""),
        ("labels:23B79FDBE0B31E0129369AEBDF9E1874D6818CC153B89D12C9709BE1F09AAE34", """{"Labels":[{"Id":"{work}","Name":"Work","Color":"blue"},{"Id":"{cafe}","Name":"Caf\u00E9","Color":"green"}],"Assignments":{"messenger:alpha":["{work}"],"google-direct:beta":["{cafe}"]}}"""),
        ("labels:23B79FDBE0B31E0129369AEBDF9E1874D6818CC153B89D12C9709BE1F09AAE34", """{"Labels":[{"Id":"{work}","Name":"Office","Color":"blue"},{"Id":"{cafe}","Name":"Caf\u00E9","Color":"green"}],"Assignments":{"messenger:alpha":["{work}"],"google-direct:beta":["{cafe}"]}}"""),
        ("labels:23B79FDBE0B31E0129369AEBDF9E1874D6818CC153B89D12C9709BE1F09AAE34", """{"Labels":[{"Id":"{work}","Name":"Office","Color":"blue"},{"Id":"{cafe}","Name":"Caf\u00E9","Color":"purple"}],"Assignments":{"messenger:alpha":["{work}"],"google-direct:beta":["{cafe}"]}}"""),
        ("labels:23B79FDBE0B31E0129369AEBDF9E1874D6818CC153B89D12C9709BE1F09AAE34", """{"Labels":[{"Id":"{work}","Name":"Office","Color":"blue"},{"Id":"{cafe}","Name":"Caf\u00E9","Color":"purple"}],"Assignments":{"merged:fixed":["{work}","{cafe}"]}}"""),
        ("labels:23B79FDBE0B31E0129369AEBDF9E1874D6818CC153B89D12C9709BE1F09AAE34", """{"Labels":[{"Id":"{cafe}","Name":"Caf\u00E9","Color":"purple"}],"Assignments":{"merged:fixed":["{cafe}"]}}"""),
    ];

    // Two labels made (one straight onto a conversation, one with a name outside ASCII), one put on another
    // conversation, renamed, recolored, the two conversations merged (their labels move to the merged row), and one
    // deleted.
    private static async Task<IReadOnlyDictionary<string, string>> ChangeLabelsAsync(LabelStore labels)
    {
        await labels.EnsureLoadedAsync();
        var work = labels.Create("Work", "blue", applyTo: "messenger:alpha");
        await labels.LastSave.WaitAsync(Bound);
        var cafe = labels.Create("Café", "green");
        await labels.LastSave.WaitAsync(Bound);
        Check(labels.Set("google-direct:beta", cafe.Id, true));
        await labels.LastSave.WaitAsync(Bound);
        Check(labels.Rename(work.Id, "Office"));
        await labels.LastSave.WaitAsync(Bound);
        Check(labels.Recolor(cafe.Id, "purple"));
        await labels.LastSave.WaitAsync(Bound);
        // Recoloring to the color it has changes nothing, and writes nothing.
        Check(!labels.Recolor(cafe.Id, "purple"));
        Check(labels.Merge("merged:fixed", ["messenger:alpha", "google-direct:beta"]));
        await labels.LastSave.WaitAsync(Bound);
        Check(labels.Delete(work.Id) == 1);
        await labels.LastSave.WaitAsync(Bound);
        return new Dictionary<string, string> { ["{work}"] = work.Id, ["{cafe}"] = cafe.Id };
    }

    private static async Task LabelsAsync()
    {
        using var host = new TestServer();
        using (var client = Client(host, host.Folder.Sub("labels")))
        {
            await ConnectedAsync(client);
            var ids = await ChangeLabelsAsync(client.Labels).WaitAsync(Bound);
            await client.SettledAsync("every write to reach the server");
            Same("the label book over a replica", Seam(client).Writes.All, LabelsFixture, ids);
            await HeldAsync(host, LabelsKey, Seam(client).Writes.All, "the label book");
        }
        var local = new Local();
        var made = await ChangeLabelsAsync(new LabelStore(new PrivateState(local, new Tokens(LocalKey)))).WaitAsync(Bound);
        Same("the label book over state.db", local.Writes.All, LabelsFixture, made);
        Console.WriteLine("PASS The label book writes the fixture's key and bytes for a create, an assignment, a rename, a recolor, a merge's move and a delete, over a replica and over state.db alike");
    }

    // ---- The merges ----

    // Each change's own save is awaited (the merge calls return once it lands), so each is one write.

    private static readonly (string Key, string Payload)[] MergesFixture =
    [
        ("merges:90577ACB3FB8C927CCBD3F035DAEC98A18EB5798063F9C679B286FCF08A8DF61", """[{"Id":"merged:{sam}","Title":"Sam","Members":[{"Id":"messenger:alpha","AccountId":"account","Title":"Chat messenger:alpha","Network":"Messenger","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-messenger:alpha","DisplayName":"Number person-messenger:alpha","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null},{"Id":"google-direct:beta","AccountId":"account","Title":"Chat google-direct:beta","Network":"Google Messages","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-google-direct:beta","DisplayName":"Number person-google-direct:beta","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null}],"Archived":false,"Pinned":false,"Muted":false,"MarkedUnread":false,"SnoozedUntil":null,"SendingRoute":null,"MutedUntil":null,"PinnedRoute":null,"PinEnded":null}]"""),
        ("merges:90577ACB3FB8C927CCBD3F035DAEC98A18EB5798063F9C679B286FCF08A8DF61", """[{"Id":"merged:{sam}","Title":"Sam","Members":[{"Id":"messenger:alpha","AccountId":"account","Title":"Chat messenger:alpha","Network":"Messenger","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-messenger:alpha","DisplayName":"Number person-messenger:alpha","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null},{"Id":"google-direct:beta","AccountId":"account","Title":"Chat google-direct:beta","Network":"Google Messages","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-google-direct:beta","DisplayName":"Number person-google-direct:beta","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null}],"Archived":false,"Pinned":false,"Muted":true,"MarkedUnread":false,"SnoozedUntil":null,"SendingRoute":null,"MutedUntil":"2027-01-16T13:00:00+00:00","PinnedRoute":null,"PinEnded":null}]"""),
        ("merges:90577ACB3FB8C927CCBD3F035DAEC98A18EB5798063F9C679B286FCF08A8DF61", """[{"Id":"merged:{sam}","Title":"Sam","Members":[{"Id":"messenger:alpha","AccountId":"account","Title":"Chat messenger:alpha","Network":"Messenger","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-messenger:alpha","DisplayName":"Number person-messenger:alpha","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null},{"Id":"google-direct:beta","AccountId":"account","Title":"Chat google-direct:beta","Network":"Google Messages","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-google-direct:beta","DisplayName":"Number person-google-direct:beta","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null}],"Archived":false,"Pinned":false,"Muted":true,"MarkedUnread":false,"SnoozedUntil":null,"SendingRoute":{"ChatId":"google-direct:beta","ChosenAt":"2027-01-15T13:00:00+00:00"},"MutedUntil":"2027-01-16T13:00:00+00:00","PinnedRoute":null,"PinEnded":null}]"""),
        ("merges:90577ACB3FB8C927CCBD3F035DAEC98A18EB5798063F9C679B286FCF08A8DF61", """[{"Id":"merged:{sam}","Title":"Sam","Members":[{"Id":"messenger:alpha","AccountId":"account","Title":"Chat messenger:alpha","Network":"Messenger","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-messenger:alpha","DisplayName":"Number person-messenger:alpha","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null},{"Id":"google-direct:beta","AccountId":"account","Title":"Chat google-direct:beta","Network":"Google Messages","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-google-direct:beta","DisplayName":"Number person-google-direct:beta","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null},{"Id":"instagram:gamma","AccountId":"account","Title":"Chat instagram:gamma","Network":"Instagram","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-instagram:gamma","DisplayName":"Number person-instagram:gamma","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null}],"Archived":false,"Pinned":false,"Muted":true,"MarkedUnread":false,"SnoozedUntil":null,"SendingRoute":{"ChatId":"google-direct:beta","ChosenAt":"2027-01-15T13:00:00+00:00"},"MutedUntil":"2027-01-16T13:00:00+00:00","PinnedRoute":null,"PinEnded":null}]"""),
        ("merges:90577ACB3FB8C927CCBD3F035DAEC98A18EB5798063F9C679B286FCF08A8DF61", """[{"Id":"merged:{sam}","Title":"Sam Lee","Members":[{"Id":"messenger:alpha","AccountId":"account","Title":"Chat messenger:alpha","Network":"Messenger","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-messenger:alpha","DisplayName":"Number person-messenger:alpha","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null},{"Id":"google-direct:beta","AccountId":"account","Title":"Chat google-direct:beta","Network":"Google Messages","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-google-direct:beta","DisplayName":"Number person-google-direct:beta","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null},{"Id":"instagram:gamma","AccountId":"account","Title":"Chat instagram:gamma","Network":"Instagram","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-instagram:gamma","DisplayName":"Number person-instagram:gamma","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null}],"Archived":false,"Pinned":true,"Muted":true,"MarkedUnread":false,"SnoozedUntil":null,"SendingRoute":{"ChatId":"google-direct:beta","ChosenAt":"2027-01-15T13:00:00+00:00"},"MutedUntil":"2027-01-16T13:00:00+00:00","PinnedRoute":null,"PinEnded":null}]"""),
        ("merges:90577ACB3FB8C927CCBD3F035DAEC98A18EB5798063F9C679B286FCF08A8DF61", """[{"Id":"merged:{sam}","Title":"Sam Lee","Members":[{"Id":"messenger:alpha","AccountId":"account","Title":"Chat messenger:alpha","Network":"Messenger","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-messenger:alpha","DisplayName":"Number person-messenger:alpha","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null},{"Id":"google-direct:beta","AccountId":"account","Title":"Chat google-direct:beta","Network":"Google Messages","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-google-direct:beta","DisplayName":"Number person-google-direct:beta","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null}],"Archived":false,"Pinned":true,"Muted":true,"MarkedUnread":false,"SnoozedUntil":null,"SendingRoute":{"ChatId":"google-direct:beta","ChosenAt":"2027-01-15T13:00:00+00:00"},"MutedUntil":"2027-01-16T13:00:00+00:00","PinnedRoute":null,"PinEnded":null}]"""),
        ("merges:90577ACB3FB8C927CCBD3F035DAEC98A18EB5798063F9C679B286FCF08A8DF61", """[{"Id":"merged:{sam}","Title":"Sam Lee","Members":[{"Id":"messenger:alpha","AccountId":"account","Title":"Chat messenger:alpha","Network":"Messenger","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-messenger:alpha","DisplayName":"Number person-messenger:alpha","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null},{"Id":"google-direct:beta","AccountId":"account","Title":"Chat google-direct:beta","Network":"Google Messages","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-google-direct:beta","DisplayName":"Number person-google-direct:beta","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null}],"Archived":false,"Pinned":true,"Muted":true,"MarkedUnread":false,"SnoozedUntil":null,"SendingRoute":{"ChatId":"google-direct:beta","ChosenAt":"2027-01-15T13:00:00+00:00"},"MutedUntil":"2027-01-16T13:00:00+00:00","PinnedRoute":null,"PinEnded":null},{"Id":"merged:{lee}","Title":"Lee","Members":[{"Id":"messenger:delta","AccountId":"account","Title":"Chat messenger:delta","Network":"Messenger","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-messenger:delta","DisplayName":"Number person-messenger:delta","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null},{"Id":"messenger:epsilon","AccountId":"account","Title":"Chat messenger:epsilon","Network":"Messenger","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-messenger:epsilon","DisplayName":"Number person-messenger:epsilon","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null}],"Archived":false,"Pinned":false,"Muted":false,"MarkedUnread":false,"SnoozedUntil":null,"SendingRoute":null,"MutedUntil":null,"PinnedRoute":null,"PinEnded":null}]"""),
        ("merges:90577ACB3FB8C927CCBD3F035DAEC98A18EB5798063F9C679B286FCF08A8DF61", """[{"Id":"merged:{lee}","Title":"Lee","Members":[{"Id":"messenger:delta","AccountId":"account","Title":"Chat messenger:delta","Network":"Messenger","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-messenger:delta","DisplayName":"Number person-messenger:delta","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null},{"Id":"messenger:epsilon","AccountId":"account","Title":"Chat messenger:epsilon","Network":"Messenger","Type":"single","LastActivity":"1970-01-01T00:00:00+00:00","UnreadCount":0,"IsMuted":false,"IsPinned":false,"IsArchived":false,"IsReadOnly":false,"AvatarUrl":null,"Preview":null,"MemberChatIds":[],"DefaultMemberChatId":null,"MergedIntoChatId":null,"Capabilities":{"Reply":0,"Edit":0,"Delete":0,"Reaction":0,"ReadReceipts":false,"TypingNotifications":true,"MaxTextLength":null,"RenameGroup":null,"AddMembers":null,"RemoveMembers":null},"Participants":[{"Id":"person-messenger:epsilon","DisplayName":"Number person-messenger:epsilon","AvatarUrl":null,"IsSelf":null,"Phone":null,"Username":null,"IsContact":null}],"ParticipantCount":1,"ExpectedTransport":null,"AvatarColor":null,"IsEncrypted":null,"IsMarkedUnread":false,"IsSpam":false,"SnoozedUntil":null,"IsCallHistory":false,"SavedSwitch":null,"MutedUntil":null,"ReadUpTo":null,"ServiceMute":null}],"Archived":false,"Pinned":false,"Muted":false,"MarkedUnread":false,"SnoozedUntil":null,"SendingRoute":null,"MutedUntil":null,"PinnedRoute":null,"PinEnded":null}]"""),
    ];

    private static readonly DateTimeOffset MergeNow = new(2027, 1, 15, 13, 0, 0, TimeSpan.Zero);
    private static ChatSummary Person(string id, string network) => Chat(id, network, person: "person-" + id);

    // A merge made (its title trimmed), muted until a moment, given a sending choice, given a third conversation,
    // renamed and pinned, the third taken out again, a second merge made, and the first unmerged. No change leaves a
    // merge as it was: the shared row writes nothing for one, so the fixture holds only changes that write. A member
    // is the whole ChatSummary as saved, so a field appended to it changes these bytes, as it changes what Android
    // reads.
    private static async Task<IReadOnlyDictionary<string, string>> ChangeMergesAsync(MergedConversations merges)
    {
        await merges.EnsureLoadedAsync();
        var sam = await merges.MergeAsync("  Sam  ", [Person("messenger:alpha", "Messenger"), Person("google-direct:beta", "Google Messages")]);
        await merges.SetMutedAsync(sam, true, MergeNow.AddDays(1));
        await merges.RememberSendingRouteAsync(sam, "google-direct:beta");
        await merges.AddMembersAsync(sam, [Person("instagram:gamma", "Instagram")]);
        await merges.SetAsync(sam, group => group with { Title = "Sam Lee", Pinned = true });
        Check((await merges.RemoveMemberAsync(sam, "instagram:gamma")).SequenceEqual(["instagram:gamma"]));
        var lee = await merges.MergeAsync("Lee", [Person("messenger:delta", "Messenger"), Person("messenger:epsilon", "Messenger")]);
        await merges.UnmergeAsync(sam);
        Check(MergedConversations.IsMerged(sam) && MergedConversations.IsMerged(lee), "a merge's id is not merged:<guid>");
        return new Dictionary<string, string> { ["{sam}"] = sam["merged:".Length..], ["{lee}"] = lee["merged:".Length..] };
    }

    private static async Task MergesAsync()
    {
        using var host = new TestServer();
        using (var client = Client(host, host.Folder.Sub("merges"), new FixedClock(MergeNow)))
        {
            await ConnectedAsync(client);
            var ids = await ChangeMergesAsync(client.Merges).WaitAsync(Bound);
            await client.SettledAsync("every write to reach the server");
            Same("the merges over a replica", Seam(client).Writes.All, MergesFixture, ids);
            await HeldAsync(host, MergesKey, Seam(client).Writes.All, "the merges");
        }
        var local = new Local();
        var made = await ChangeMergesAsync(new MergedConversations(new PrivateState(local, new Tokens(LocalKey)), clock: new FixedClock(MergeNow))).WaitAsync(Bound);
        Same("the merges over state.db", local.Writes.All, MergesFixture, made);
        Console.WriteLine("PASS The merges write the fixture's key and bytes for a merge, a timed mute, a sending choice, an added and a removed member, a rename and an unmerge, over a replica and over state.db alike");
    }

    // ---- The read-here marks ----

    private static readonly (string Key, string Payload)[] ReadHereFixture =
    [
        ("preferences:2EB7C5DC0F2F7A86D443B595295A73CDBE27B4EA5DFAECD8E9567F57B6566510", """{"messenger:alpha":"2027-01-15T13:00:00+00:00"}"""),
        ("preferences:2EB7C5DC0F2F7A86D443B595295A73CDBE27B4EA5DFAECD8E9567F57B6566510", """{"messenger:alpha":"2027-01-15T13:00:00+00:00","google-direct:beta":"2027-01-15T09:30:00-05:00"}"""),
        ("preferences:2EB7C5DC0F2F7A86D443B595295A73CDBE27B4EA5DFAECD8E9567F57B6566510", """{"messenger:alpha":"2027-01-15T13:00:00+00:00","google-direct:beta":"2027-01-15T09:30:00-05:00","instagram:gamma":"2027-01-15T13:20:00+00:00"}"""),
        ("preferences:2EB7C5DC0F2F7A86D443B595295A73CDBE27B4EA5DFAECD8E9567F57B6566510", """{"messenger:alpha":"2027-01-15T13:45:00.25+00:00","google-direct:beta":"2027-01-15T09:30:00-05:00","instagram:gamma":"2027-01-15T13:20:00+00:00"}"""),
        ("preferences:2EB7C5DC0F2F7A86D443B595295A73CDBE27B4EA5DFAECD8E9567F57B6566510", """{"messenger:alpha":"2027-01-15T13:45:00.25+00:00","instagram:gamma":"2027-01-15T13:20:00+00:00"}"""),
        ("preferences:2EB7C5DC0F2F7A86D443B595295A73CDBE27B4EA5DFAECD8E9567F57B6566510", """{"messenger:alpha":"2027-01-15T13:45:00.25+00:00"}"""),
    ];

    private static readonly DateTimeOffset ReadAt = new(2027, 1, 15, 13, 0, 0, TimeSpan.Zero);

    // Three conversations read (one at a moment with an offset), one read again later and once earlier (which changes
    // nothing), one dropped because its service caught up, and a service's marks forgotten. A write after each change,
    // as the window's two-second batching makes one for a change on its own.
    private static async Task ChangeReadHereAsync(ReadHereMarks marks)
    {
        await marks.EnsureLoadedAsync();
        marks.Mark("messenger:alpha", ReadAt);
        await marks.Settled.WaitAsync(Bound);
        marks.Mark("google-direct:beta", new DateTimeOffset(2027, 1, 15, 9, 30, 0, TimeSpan.FromHours(-5)));
        await marks.Settled.WaitAsync(Bound);
        marks.Mark("instagram:gamma", ReadAt.AddMinutes(20));
        await marks.Settled.WaitAsync(Bound);
        marks.Mark("messenger:alpha", ReadAt.AddMinutes(45).AddMilliseconds(250));
        await marks.Settled.WaitAsync(Bound);
        marks.Mark("messenger:alpha", ReadAt.AddMinutes(-10));
        await marks.Settled.WaitAsync(Bound);
        marks.Settle([Chat("google-direct:beta", "Google Messages") with { LastActivity = ReadAt.AddHours(2) }]);
        await marks.Settled.WaitAsync(Bound);
        marks.Forget(chatId => chatId.StartsWith("instagram:", StringComparison.Ordinal));
        await marks.Settled.WaitAsync(Bound);
        Check(marks.Count == 1 && marks.Through("messenger:alpha") == ReadAt.AddMinutes(45).AddMilliseconds(250), "the marks held are not the ones made");
    }

    private static async Task ReadHereAsync()
    {
        IReadOnlyDictionary<string, string> none = new Dictionary<string, string>();
        using var host = new TestServer();
        using (var client = Client(host, host.Folder.Sub("read-here")))
        {
            await ConnectedAsync(client);
            await ChangeReadHereAsync(client.Marks).WaitAsync(Bound);
            await client.SettledAsync("every write to reach the server");
            Same("the read-here marks over a replica", Seam(client).Writes.All, ReadHereFixture, none);
            await HeldAsync(host, ReadHereKey, Seam(client).Writes.All, "the read-here marks");
        }
        var local = new Local();
        await ChangeReadHereAsync(new ReadHereMarks(new PrivateState(local, new Tokens(LocalKey)), writeDelay: TimeSpan.Zero)).WaitAsync(Bound);
        Same("the read-here marks over state.db", local.Writes.All, ReadHereFixture, none);
        Console.WriteLine("PASS The read-here marks write the fixture's key and bytes for three reads, a later and an earlier read again, a mark the service caught up with and a forgotten service, over a replica and over state.db alike");
    }
}
