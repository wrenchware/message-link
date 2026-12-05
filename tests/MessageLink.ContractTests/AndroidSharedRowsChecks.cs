using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Protocol;

// The shared rows Message Link for Android writes, read with the PC's own types: the phone's checks make each kind from
// fixed inputs and hold them against Fixtures/android-shared-rows.json
// (android/app/src/test/.../SharedRowsFixtureTest.kt), and this reads the same file as the PC reads a row another
// device wrote. A row the phone writes that the PC cannot read, or reads otherwise, fails here: a merge member missing
// a list the PC reads without checking, a time in a shape it cannot parse, a preference it reads as off.
internal static class AndroidSharedRowsChecks
{
    public static async Task RunAsync()
    {
        var path = Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "android-shared-rows.json");
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var rows = file.RootElement;
        T Read<T>(string name) => rows.GetProperty(name).Deserialize<T>() ?? throw new Exception($"{name} read as nothing");

        // Merges: the PC's MergedConversation, members with every list it reads, the merge's own setting, and a member
        // the PC would have let merge.
        var merges = Read<MergedConversation[]>("merges");
        Check(merges is [{ Id: "merged:00112233445566778899aabbccddeeff", Title: "Dad", Archived: true, Pinned: false, MutedUntil: null } merge] &&
            merge.Members.Length == 2, "merge");
        Check(merges[0].Members.All(m => m.MemberChatIds is { Count: 0 } && m.Participants is { Count: 2 } && m.Capabilities is { Reply: 1 } &&
            m.LastActivity == new DateTimeOffset(2026, 10, 16, 16, 0, 0, TimeSpan.Zero) && m.Preview is null), "merge members");
        Check(merges[0].Members.All(MergedConversations.CanMerge), "a member the PC would not have merged");
        Console.WriteLine("PASS Android rows: a merge the phone made reads as the PC's own, its members with every list the PC reads");

        // Labels: the book, the label on the merge it moved to.
        var labels = Read<KeptBook>("labels");
        Check(labels.Labels is [{ Id: "0123456789abcdef0123456789abcdef", Name: "Errands", Color: "teal" }] &&
            labels.Assignments.Count == 1 && labels.Assignments["merged:00112233445566778899aabbccddeeff"] is ["0123456789abcdef0123456789abcdef"], "labels");
        Console.WriteLine("PASS Android rows: the label book reads as the PC's, the label moved onto the merge");

        // Per-conversation settings, through the PC's own decoding (LocalChatPreferenceStore.Decode).
        LocalChatPreferenceStore.Read Pref(string name) => LocalChatPreferenceStore.Decode(Read<LocalChatPreferenceStore.Entry>(name), null);
        Check(Pref("pinned").On && !Pref("unpinned").On, "pin");
        Check(Pref("mutedUntil") is { On: true, Until: { } until } && until == new DateTimeOffset(2026, 10, 16, 17, 0, 0, TimeSpan.Zero), "timed mute");
        Check(Pref("serviceMuteSetAside") is { On: false, SetAside: -1 }, "a service mute set aside");
        Check(Pref("archivedHere") is { On: true, At: { } at } && at == new DateTimeOffset(2026, 10, 16, 16, 0, 0, TimeSpan.Zero), "archive here");
        Check(Read<string[]>("pinnedOrder") is ["google-direct:dad"], "pinned order");
        Console.WriteLine("PASS Android rows: pin, timed mute, a service mute set aside, archive here and the pinned order read as the PC writes them");

        // Remind me later, through the PC's reader; a draft and the read-here marks.
        Check(SharedRows.Snoozes.Decode(JsonSerializer.SerializeToUtf8Bytes(rows.GetProperty("snooze"))) is { Profile: "0A1B2C", ChatId: "google-direct:dad" } snooze &&
            snooze.Until == new DateTimeOffset(2026, 10, 16, 16, 30, 0, TimeSpan.Zero), "reminder");
        Check(Read<Draft>("draft") is { Text: "Pick up milk", ReplyId: null, ReplyPreview: null }, "draft");
        Check(Read<Dictionary<string, DateTimeOffset>>("readHere") is { Count: 1 } marks &&
            marks["google-direct:dad"] == new DateTimeOffset(2026, 10, 16, 16, 0, 0, TimeSpan.Zero), "read-here marks");
        Console.WriteLine("PASS Android rows: a reminder, a draft and the read-here marks read as the PC writes them");

        // A merged conversation's route: pinned (the pin and the choice both), the pin taken off (the choice stays),
        // and a plain choice on another member.
        var noon = new DateTimeOffset(2026, 10, 16, 16, 0, 0, TimeSpan.Zero);
        Check(Read<MergedConversation[]>("pinnedRoute") is [{ PinnedRoute: { ChatId: "google-direct:dad" } pin, SendingRoute: { ChatId: "google-direct:dad" } chosen, Archived: true }] &&
            pin.PinnedAt == noon && chosen.ChosenAt == noon, "a pinned route");
        Check(Read<MergedConversation[]>("unpinnedRoute") is [{ PinnedRoute: null, SendingRoute: { ChatId: "google-direct:dad" } kept }] && kept.ChosenAt == noon.AddMinutes(1),
            "the pin taken off, the choice kept");
        Check(Read<MergedConversation[]>("chosenRoute") is [{ PinnedRoute: null, SendingRoute: { ChatId: "google-direct:dad2" } other }] && other.ChosenAt == noon, "a chosen route");
        Console.WriteLine("PASS Android rows: a merged conversation's chosen and pinned route read as the PC's Send using and Always send with");

        // Labels renamed, recoloured and deleted; read-here marks the service caught up with, gone.
        Check(Read<KeptBook>("labelEdited") is { Labels: [{ Name: "Chores", Color: "pink" }] } edited && edited.Assignments.Count == 1, "a label renamed and recoloured");
        Check(Read<KeptBook>("labelDeleted") is { Labels.Length: 0, Assignments.Count: 0 }, "a label deleted, and off every conversation");
        Check(Read<Dictionary<string, DateTimeOffset>>("readHereSettled") is { Count: 0 }, "a read-here mark the service caught up with");
        Console.WriteLine("PASS Android rows: labels renamed, recoloured and deleted, and read-here marks dropped, read as the PC writes them");

        // A draft's reply: with words, and alone (a draft to the PC all the same), each with the line the PC itself
        // words for that message.
        Check(Read<Draft>("draftReply") is { Text: "On my way", ReplyId: "dad-m1", ReplyPreview: "Running late? See you at 6" }, "a draft with a reply");
        Check(Read<Draft>("draftReplyOnly") is { Text: "", ReplyId: "dad-m2", ReplyPreview: "Photo" }, "a reply with no words yet");
        var previews = 0;
        foreach (var item in rows.GetProperty("replyPreviews").EnumerateArray())
        {
            var message = ProtocolJson.FromElement<ChatMessage>(item.GetProperty("message")) ?? throw new Exception("a message read as nothing");
            var phone = item.GetProperty("preview").GetString();
            var pc = MessageRow.PreviewText(message);
            Check(pc == phone, $"reply preview of {message.Id}: the PC says \"{pc}\", the phone \"{phone}\"");
            previews++;
        }
        Check(previews >= 10, "reply previews");
        Console.WriteLine($"PASS Android rows: a draft's reply reads as the PC's, its line worded as the PC words it ({previews} messages)");

        // A scheduled row as the phone reads it, with the words it gives each status the server writes: the PC reads the same row (names only) and words
        // it the same.
        var statuses = 0;
        foreach (var item in rows.GetProperty("scheduledWords").EnumerateArray())
        {
            var row = ScheduledRowJson.Read(System.Text.Encoding.UTF8.GetBytes(item.GetProperty("row").GetRawText())) ?? throw new Exception("a scheduled row read as nothing");
            var status = new ScheduledStatus(row.State, row.Reason);
            var pc = ScheduledSendRows.Describe(status, "8:00 PM");
            var phone = item.GetProperty("words").GetString();
            Check(pc == phone, $"{status}: the PC says \"{pc}\", the phone \"{phone}\"");
            statuses++;
        }
        Check(statuses >= 8, "scheduled statuses");
        Console.WriteLine($"PASS Android rows: a scheduled row's state and reason read as the PC's names, each worded as the PC words it ({statuses} statuses)");

        // The merges the phone refuses for a Google Voice person merged elsewhere: its judgement of each pair is the
        // PC's SameVoicePerson.
        var pairs = 0;
        foreach (var item in rows.GetProperty("voicePeople").EnumerateArray())
        {
            var member = ProtocolJson.FromElement<ChatSummary>(item.GetProperty("member")) ?? throw new Exception("a member read as nothing");
            var candidate = ProtocolJson.FromElement<ChatSummary>(item.GetProperty("candidate")) ?? throw new Exception("a candidate read as nothing");
            var same = item.GetProperty("same").GetBoolean();
            Check(MergedConversations.SameVoicePerson(member, candidate) == same, $"same Voice person: {member.Id} and {candidate.Id}");
            pairs++;
        }
        Check(pairs >= 6, "Voice pairs");
        Console.WriteLine($"PASS Android rows: the phone takes the same conversations for one Google Voice person as the PC ({pairs} pairs)");

        // Photos: each conversation's photo filed under the id the PC's AvatarOverrideIdentity gives it, at the PC's
        // own key; a photo's row and the row that shows the service's picture again, as LocalAvatarRows reads them.
        var photos = 0;
        foreach (var item in rows.GetProperty("avatarIds").EnumerateArray())
        {
            var chat = ProtocolJson.FromElement<ChatSummary>(item.GetProperty("chat")) ?? throw new Exception("a conversation read as nothing");
            var id = AvatarOverrideIdentity.ForChat(chat);
            Check(item.GetProperty("id").GetString() == id, $"photo id of {chat.Id}: the PC says {id}, the phone {item.GetProperty("id").GetString()}");
            Check(item.GetProperty("key").GetString() == PrivateState.KeyOf("0A1B2C", LocalAvatarRows.Category, id), $"photo key of {chat.Id}");
            photos++;
        }
        Check(photos >= 6, "photo ids");
        Check(Read<AvatarRow>("avatarPhoto").Bytes is [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], "a photo's row");
        Check(rows.GetProperty("avatarService").GetProperty("Bytes").ValueKind == JsonValueKind.Null && Read<AvatarRow>("avatarService").Bytes is null,
            "the service's picture again");
        Console.WriteLine($"PASS Android rows: a photo chosen on the phone is filed where the PC files it ({photos} conversations), and its row reads as the PC's");

        // Names: under the photos' ids (checked above), at the key ReplicaContactNames reads, trimmed as it trims one.
        Check(rows.GetProperty("nameKey").GetString() == SharedCategories.ContactName.KeyOf("0A1B2C", "contact:google voice:p:dad"), "a name's key");
        Check(SharedRows.Names.Decode(JsonSerializer.SerializeToUtf8Bytes(rows.GetProperty("nameRow"))) == "Dad's cell", "a name's row");
        Console.WriteLine("PASS Android rows: a name given on the phone is filed where the PC files it, and its row reads as the PC's");

        await StarredOnThePcAsync();
        await StarredOnThePhoneAsync(rows);
    }

    private const string GoogleScope = "google:0A1B2C", VoiceScope = "gvoice:5a4d91e0c3b2f817";
    private static readonly DateTimeOffset Noon = new(2026, 10, 16, 16, 0, 0, TimeSpan.Zero);

    // Star on the phone: each row read by SavedMessages' own reader under the key the phone gave it (the key's digest
    // is of the PC's JSON of the ids, which the Voice message's ids test with every character it escapes), cut as the
    // PC's Snapshot cuts one, listed by the PC's Saved Messages newest first, found where the PC's Save looks, left
    // alone by a Save on the PC, and deleted by its Unsave.
    private static async Task StarredOnThePhoneAsync(JsonElement rows)
    {
        var made = rows.GetProperty("savedRows").EnumerateArray()
            .Select(item => (Key: item.GetProperty("key").GetString()!, Row: JsonSerializer.SerializeToUtf8Bytes(item.GetProperty("row")))).ToArray();
        Check(made.Length == 2, "the phone's saved rows");
        var store = new Store();
        foreach (var (key, row) in made)
        {
            var saved = SavedMessages.FromRow(key, row.ToArray()) ?? throw new Exception($"a saved row the PC does not read, or not under its own key: {key}");
            Check(saved.Chat.Preview is null && saved.Chat.Participants.Count == 0 && saved.Chat.AvatarUrl is null && saved.Chat.MemberChatIds.Count == 0 &&
                saved.Chat.MergedIntoChatId is null && saved.Message.Reactions.Count == 0 && saved.Message.Delivery is { SendState: null, Seen: null, SeenBy.Count: 0 } &&
                saved.RemindAt is null && saved.RemindedAt is null && saved.RaisedAt is null, $"a saved row cut as the PC's Snapshot: {saved.Message.Id}");
            await store.WriteAsync(key, row);
        }
        using var saves = new SavedMessages(store);
        var listed = await saves.ListAsync([GoogleScope, VoiceScope]);
        Check(listed.Count == 2, "the phone's stars in the PC's Saved Messages");
        Check(listed[0] is { Scope: VoiceScope, Chat: { Title: "Grandma", Network: "Google Voice" }, Message: { Text: "Call me back", CallKind: "voicemail", Attachments: [{ Type: "audio", DurationSeconds: 12.5 }] } } &&
            listed[0].SavedAt == Noon.AddMinutes(1) && listed[0].Message.Id.StartsWith("vm \"1\" <b>&'`\\/ ", StringComparison.Ordinal), "the Voice star, newest first");
        Check(listed[1] is { Scope: GoogleScope, Chat: { Id: "google-direct:dad", Title: "Dad", Capabilities.Reply: 1 }, Message: { Id: "dad-m3", Text: "Look at this", Attachments: [{ Type: "img", Id: "p1" }] } } &&
            listed[1].SavedAt == Noon, "the Google star");
        Check(await saves.ContainsAsync(GoogleScope, "google-direct:dad", "dad-m3") && await saves.ContainsAsync(VoiceScope, listed[0].Chat.Id, listed[0].Message.Id),
            "the PC finds each star where its Save looks");
        // Saved on the PC as well: already saved, so the phone's row (its time) stands, as a second Save on one device
        // leaves the first.
        var before = store.Values[made[0].Key].ToArray();
        await saves.SaveAsync(GoogleScope, Summary("google-direct:dad", "google-direct:paired", "Dad", "Google Messages"), listed[1].Message);
        Check(store.Values[made[0].Key].AsSpan().SequenceEqual(before), "a Save on the PC over the phone's star");
        await saves.RemoveAsync(GoogleScope, "google-direct:dad", "dad-m3");
        Check(!store.Values.ContainsKey(made[0].Key) && (await saves.ListAsync([GoogleScope, VoiceScope])).Count == 1, "Unsave on the PC deletes the phone's row");
        Console.WriteLine("PASS Android rows: a star made on the phone is the PC's saved message, listed in Saved Messages, and the PC's Unsave takes it off");
    }

    // Star on the PC: rows SavedMessages itself writes, made from fixed inputs into Fixtures/android-saved-pc.json,
    // which the phone's checks list as the PC does (android/app/src/test/.../SavedRowsTest.kt). A reminder set, and a
    // row of an account signed out since (another scope), which no list shows. The file is written when missing or with
    // MESSAGES_SAVED_FIXTURE_WRITE=1 (FixtureFiles.Written); otherwise the PC must still write it as it is.
    private static async Task StarredOnThePcAsync()
    {
        var clock = new Clock { Now = Noon };
        var store = new Store();
        using var saves = new SavedMessages(store, clock);
        var dad = Summary("google-direct:dad", "google-direct:paired", "Dad", "Google Messages");
        var maya = Summary("instagram:sample:thread-maya", "instagram:sample:account", "Maya Chen", "Instagram");
        await saves.SaveAsync(GoogleScope, dad, Message("dad-m1", dad.Id, "Running late?"));
        clock.Now = Noon.AddMinutes(1);
        await saves.SaveAsync("instagram:sample", maya, Message("maya-m1", maya.Id, null, new MessageAttachment(null, "img", "image/jpeg", 2048, false, false, false, "ig-photo-1", Width: 640, Height: 480)));
        await saves.SetReminderAsync("instagram:sample", maya, Message("maya-m1", maya.Id, null), Noon.AddDays(1));
        clock.Now = Noon.AddMinutes(2);
        await saves.SaveAsync("google:signed-out-since", dad, Message("dad-m2", dad.Id, "From before"));
        var scopes = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["google-direct:paired"] = GoogleScope, ["instagram:sample:account"] = "instagram:sample" };
        var listed = (await saves.ListAsync(scopes.Values)).Select(s => s.Message.Id).ToArray();
        Check(listed is ["maya-m1", "dad-m1"], "the PC's own list");
        var text = JsonSerializer.Serialize(new
        {
            note = "Saved messages written by the PC's SavedMessages from fixed inputs (AndroidSharedRowsChecks); the phone's SavedRowsTest lists them as the PC does.",
            scopes,
            rows = store.Values.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => new { key = entry.Key, row = JsonDocument.Parse(entry.Value).RootElement }),
            listed,
        }, new JsonSerializerOptions { WriteIndented = true }).ReplaceLineEndings("\n") + "\n";
        FixtureFiles.Written("android-saved-pc.json", text, "MESSAGES_SAVED_FIXTURE_WRITE", "the PC's saved rows");
        Console.WriteLine("PASS Android rows: saved messages the PC writes are in the fixture the phone lists them from");
    }

    private static ChatSummary Summary(string id, string account, string title, string network) => new(id, account, title, network, "single", Noon, 1, false, false, false,
        false, "avatar:" + id, null, [], null, null, new ChatCapabilities(1, null, 1, 1, true, true), [new ChatParticipant("p:" + id, title, IsSelf: false), new ChatParticipant("me", "Me", IsSelf: true)], 2);

    private static ChatMessage Message(string id, string chatId, string? text, params MessageAttachment[] attachments) => new(id, chatId, "p:" + chatId, "Pat", Noon, id,
        text, "text", false, false, false, null, null, attachments, [new MessageReaction("like", "me")],
        new MessageDelivery("SUCCESS", 1, true, Noon, new Dictionary<string, bool?> { ["me"] = true }));

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // SavedMessages clears the bytes it reads, so each read is a copy.
    private sealed class Store : MessageLink.Core.Services.IPrivateStateStore
    {
        public readonly Dictionary<string, byte[]> Values = new(StringComparer.Ordinal);
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Values.GetValueOrDefault(key)?.ToArray());
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { Values[key] = value.ToArray(); return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { Values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(Values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray());
    }

    // ComposerDrafts.SavedDraft is internal to Presentation; the same shape.
    private sealed record Draft(string Text, string? ReplyId, string? ReplyPreview);
    // LocalAvatarRows.Saved is private to it; the same shape.
    private sealed record AvatarRow(byte[]? Bytes);

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at AndroidSharedRowsChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
