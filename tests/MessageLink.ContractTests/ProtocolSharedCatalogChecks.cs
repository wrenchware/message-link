using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

// The shared categories as one list (SharedCategories.All): each entry's key rules, the version that brought it and one
// row as the PC or the server writes it are written into Fixtures/shared-categories.json, which the phone's own
// catalogue and readers are held to (android/app/src/test/.../SharedCategoriesTest.kt). A category added, moved to
// another version, filed otherwise or written in another shape changes the file, so the phone fails until it is held
// to the same list. The file is written when missing or with
// MESSAGES_CATEGORY_FIXTURE_WRITE=1 (FixtureFiles.Written).
internal static class ProtocolSharedCatalogChecks
{
    public static Task RunAsync()
    {
        Catalogue();
        Entries();
        return Task.CompletedTask;
    }

    private static void Catalogue()
    {
        var text = JsonSerializer.Serialize(new
        {
            note = "The shared categories as the PC and the server file them (SharedCategories.All, ProtocolSharedCatalogChecks); the phone's SharedKeys is held to this list.",
            categories = SharedCategories.All.Select(entry => new
            {
                category = entry.Category,
                row = entry.Row,
                since = entry.Since,
                policy = entry.Policy == SharedConflictPolicy.CompareAndSet ? "compareAndSet" : "lastWriterWins",
                hostOwned = entry.HostOwned,
            }),
            rows = RowSamples().Select(sample => new { category = sample.Category.Category, row = sample.Category.Row, key = sample.Key, value = JsonDocument.Parse(sample.Value).RootElement }),
        }, FixtureFiles.Json);
        FixtureFiles.Written("shared-categories.json", text, "MESSAGES_CATEGORY_FIXTURE_WRITE", "the shared categories");
        // Every category came with a version a peer may still speak or an older one, and none with a version newer than
        // this build's: a server hands a connection only the categories its version knows.
        Check(SharedCategories.All.All(entry => entry.Since is >= ProtocolVersion.SharedState and <= ProtocolVersion.Current), "a category's version is outside the protocol");
        Check(SharedCategories.All.Select(entry => (entry.Category, entry.Row)).Distinct().Count() == SharedCategories.All.Count, "a category is listed twice");
        Check(RowSamples().Select(sample => sample.Category).ToHashSet().SetEquals(SharedCategories.All), "a category has no row in the fixture, or one too many");
        Console.WriteLine($"PASS The {SharedCategories.All.Count} shared categories are in the fixture the phone's catalogue is held to, each once with a row as the PC writes it, none newer than protocol {ProtocolVersion.Current}");
    }

    // An entry files a row's key from the profile and the id, and holds only the keys under its own prefix.
    private static void Entries()
    {
        var snooze = SharedCategories.Snooze;
        var key = snooze.KeyOf("profile-sample", "chat-sample");
        Check(key == SharedCategories.KeyOf("profile-sample", "snooze", "chat-sample") && key.StartsWith("snooze:", StringComparison.Ordinal), "a snooze's key");
        Check(snooze.Holds(key) && !snooze.Holds("snoozed:" + key[7..]) && !snooze.Holds("chatpref:" + key[7..]), "the prefix a snooze holds");
        Check(SharedRows.Snoozes.Category == snooze && SharedRows.Snoozes.KeyOf("profile-sample", new ChatSnooze("profile-sample", "chat-sample", DateTimeOffset.UnixEpoch)) == key,
            "a snooze's row is not filed under its conversation");
        // Verify KeyOf and ChatPreferencePrefix/ChatPreferenceKey match exact SHA-256 upper-case hex across short, UTF-8, and >512-byte inputs.
        static string RefKey(string profile, string category, string id) =>
            category + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(profile + "\n" + id)));
        (string Profile, string Category, string Id)[] keyCases =
        [
            ("profile-sample", "snooze", "chat-sample"),
            ("", "name", ""),
            ("utf8-\u4F60\u597D-\U0001F600", "chatpref", "chat:\u00E9\u00F1"),
            (new string('p', 400), "draft", new string('c', 400)),
            (new string('\u4E2D', 300), "chat-list", string.Concat(Enumerable.Repeat("\U0001F600", 200))),
        ];
        foreach (var (p, c, id) in keyCases)
        {
            Check(SharedCategories.KeyOf(p, c, id) == RefKey(p, c, id), $"KeyOf mismatch for lengths ({p.Length}, {id.Length})");
            Check(SharedCategories.ChatPreferencePrefix(p, id) == RefKey(p, "chatpref", id) + ".", $"ChatPreferencePrefix mismatch for lengths ({p.Length}, {id.Length})");
            Check(SharedCategories.ChatPreferenceKey(p, id, "Muted") == RefKey(p, "chatpref", id) + ".Muted", $"ChatPreferenceKey mismatch for lengths ({p.Length}, {id.Length})");
        }
        Console.WriteLine("PASS A category's entry files a row's key from the profile and the id, and holds only its own prefix");
    }

    // One row of each category as the PC or the server writes it, under the key it is filed by for one profile. The
    // phone reads each with its own reader (SharedCategoriesTest), so a row the PC spells otherwise fails there; the
    // rows the phone writes are held the other way (AndroidSharedRowsChecks).
    private const string Profile = "0A1B2C", Chat = "google-direct:dad";
    private static readonly DateTimeOffset Noon = new(2026, 10, 16, 16, 0, 0, TimeSpan.Zero);

    private static IReadOnlyList<(SharedCategory Category, string Key, byte[] Value)> RowSamples()
    {
        var state = PrivateStateJson.Options;
        var hermes = HermesIds.Scope + "sample";
        var label = "0123456789abcdef0123456789abcdef";
        var dad = Summary(Chat, "Dad");
        var cell = Summary("google-voice:dad", "Dad's cell");
        var draft = typeof(PrivateState).Assembly.GetType("MessageLink.Presentation.Services.SavedDraft")!;
        var marker = typeof(PrivateState).Assembly.GetType("MessageLink.Presentation.Services.DraftOwnerMarker")!;
        var avatar = typeof(LocalAvatarRows).GetNestedType("Saved", BindingFlags.NonPublic)!;
        var saved = JsonSerializer.Deserialize<SavedMessage>(
            """{"Scope":"google-direct:","Chat":{"Id":"google-direct:dad","AccountId":"google-direct:paired","Title":"Dad","Network":"google","Type":"single"},"Message":{"Id":"dad-m1","ChatId":"google-direct:dad","SenderId":"p:dad","Timestamp":"2026-10-16T15:00:00+00:00","SortKey":"1","Text":"See you at 6"},"SavedAt":"2026-10-16T16:00:00+00:00"}""")!;
        return
        [
            (SharedCategories.QuickReplies, SharedCategories.QuickReplies.KeyOf(Profile), JsonSerializer.SerializeToUtf8Bytes(new[] { new QuickReply("q1", "Late", "Running late") }, state)),
            (SharedCategories.PinnedOrder, SharedCategories.PinnedOrder.KeyOf(Profile), JsonSerializer.SerializeToUtf8Bytes(new[] { Chat }, state)),
            (SharedCategories.ChatPreference, SharedCategories.ChatPreferenceKey(Profile, Chat, "Muted"),
                JsonSerializer.SerializeToUtf8Bytes(new LocalChatPreferenceStore.Entry(1, true, Until: Noon.AddHours(1).ToUnixTimeMilliseconds()), LocalChatPreferenceStore.Writing)),
            (SharedCategories.ContactName, SharedCategories.ContactName.KeyOf(Profile, "contact:google voice:p:dad"), SharedRows.Names.Encode("Dad's cell")),
            (SharedCategories.Snooze, SharedCategories.Snooze.KeyOf(Profile, Chat), SharedRows.Snoozes.Encode(new ChatSnooze(Profile, Chat, Noon.AddHours(2)))),
            (SharedCategories.Merges, SharedCategories.Merges.KeyOf(Profile),
                JsonSerializer.SerializeToUtf8Bytes(new[] { new MergedConversation("merged:00112233445566778899aabbccddeeff", "Dad", [dad, cell], Archived: true) }, state)),
            (SharedCategories.Labels, SharedCategories.Labels.KeyOf(Profile),
                JsonSerializer.SerializeToUtf8Bytes(LabelBook.Of([new Label(label, "Errands", "teal")], new() { [Chat] = [label] }), state)),
            (SharedCategories.ReadHere, SharedCategories.ReadHere.KeyOf(Profile), JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, DateTimeOffset> { [Chat] = Noon }, state)),
            .. SharedCategories.PrivateReading.Select(row => (row, row.KeyOf(Profile), JsonSerializer.SerializeToUtf8Bytes(false, state))),
            (SharedCategories.Draft, SharedCategories.Draft.KeyOf(Profile, Chat), JsonSerializer.SerializeToUtf8Bytes(Activator.CreateInstance(draft, "Pick up milk", null, null), draft, state)),
            (SharedCategories.DraftOwner, SharedCategories.DraftOwner.KeyOf(Profile, "marker"), JsonSerializer.SerializeToUtf8Bytes(Activator.CreateInstance(marker, "messenger:owner"), marker, state)),
            (SharedCategories.Scheduled, SharedCategories.Scheduled.KeyOf(Profile, "host:scheduled:sample"), ScheduledRowJson.Rows.Encode(
                new ScheduledSend("host:scheduled:sample", Chat, "On my way", Noon.AddHours(3), Noon, State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Late))),
            (SharedCategories.Refused, SharedCategories.Refused.KeyOf(Profile, "op-sample"),
                SharedUnsettledSend.Rows.Encode(new SharedUnsettledSend("op-sample", Chat, null, UnsettledStates.Unknown, Noon, RecordedAt: Noon))),
            (SharedCategories.Saved, (string)typeof(SavedMessages).GetMethod("Key", BindingFlags.NonPublic | BindingFlags.Static, [typeof(string), typeof(string), typeof(string)])!
                .Invoke(null, [saved.Scope, saved.Chat.Id, saved.Message.Id])!,
                (byte[])typeof(SavedMessages).GetMethod("Serialize", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [saved])!),
            (SharedCategories.Avatar, SharedCategories.Avatar.KeyOf(Profile, "chat:" + Chat),
                JsonSerializer.SerializeToUtf8Bytes(Activator.CreateInstance(avatar, [new byte[] { 0x89, 0x50, 0x4E, 0x47 }]), avatar, state)),
            (SharedCategories.Repeat, SharedCategories.Repeat.KeyOf(Profile, "repeat-sample"), HermesThreads.RepeatRows.Encode(
                new RepeatingSend("repeat-sample", hermes, "Morning brief", RepeatRule.Weekdays, 7 * 60, Noon, Noon.AddDays(1)))),
        ];
    }

    private static ChatSummary Summary(string id, string title) => new(id, id[..(id.IndexOf(':') + 1)], title, id.StartsWith("google-voice:", StringComparison.Ordinal) ? "Google Voice" : "Google Messages",
        "single", Noon, 0, false, false, false, false, null, null, [], null, null, new ChatCapabilities(1, null, 1, 1, true, true),
        [new ChatParticipant("p:" + id, title, IsSelf: false), new ChatParticipant("me", "Me", IsSelf: true)], 2);

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolSharedCatalogChecks.cs:{line} {what}");
    }
}
