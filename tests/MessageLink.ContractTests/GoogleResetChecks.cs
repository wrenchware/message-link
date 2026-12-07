using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Storage;

// Settings > Troubleshooting > Google Messages local data: which ids count as Google's, the range swept in stores that
// keep only digests, and each store's own forget — Google rows go, everything kept for another service or for a person
// stays, and each check says which path it took.
internal static class GoogleResetChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 23, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        Predicate();
        Sweep();
        Renumbering();
        await MergesAsync();
        await LabelsAsync();
        await PinsAsync();
        await DigestsAsync();
        Files();
        await MediaAsync();
        await ArchiveAsync();
        Console.WriteLine("10 Google reset checks passed.");
    }

    private static void Renumbering()
    {
        static GoogleChat Listed(string id, params string[] numbers) => new(id, "Synthetic", [new("self", "You", true, "s"),
            .. numbers.Select((number, index) => new GooglePerson(number, "Synthetic", false, "p" + index))], "", At, false, numbers.Length > 1);
        var before = new[] { Listed("1", "+1 (555) 010-0001"), Listed("2", "5550100002"), Listed("3", "+15550100003"), Listed("4", "+15550100004"),
            Listed("5", "+15550100005", "+15550100006") };
        var saved = GoogleRenumbering.Fingerprints("profile", before);
        // Nothing saved yet: the first list only seeds, and nothing is compared.
        Check(GoogleRenumbering.Compare(new Dictionary<string, string>(), saved) == (false, 0, 0));
        // The same people however their numbers are written and in whatever order they are listed.
        var same = new[] { Listed("1", "15550100001"), Listed("2", "+1 555-010-0002"), Listed("3", "+15550100003"), Listed("4", "+15550100004"),
            Listed("5", "+15550100006", "+15550100005") };
        Check(GoogleRenumbering.Compare(saved, GoogleRenumbering.Fingerprints("profile", same)) == (false, 0, 5));
        // A group gaining a member is one change, which is what groups do: not a renumbering.
        var joined = same.Select(c => c.Id == "5" ? Listed("5", "+15550100005", "+15550100006", "+15550100007") : c);
        Check(GoogleRenumbering.Compare(saved, GoogleRenumbering.Fingerprints("profile", joined)) == (false, 1, 5));
        // Three numbers now naming other people is a renumbering.
        var moved = new[] { Listed("1", "+15550100002"), Listed("2", "+15550100003"), Listed("3", "+15550100001"), Listed("4", "+15550100004"),
            Listed("5", "+15550100005", "+15550100006") };
        Check(GoogleRenumbering.Compare(saved, GoogleRenumbering.Fingerprints("profile", moved)) == (true, 3, 5));
        // Two changed is one when they are more than a fifth of those compared, and not when they are fewer.
        Check(GoogleRenumbering.Compare(saved, GoogleRenumbering.Fingerprints("profile", moved.Take(2).Concat(same.Skip(2)))) == (true, 2, 5));
        var others = Enumerable.Range(10, 18).Select(n => Listed(n.ToString(System.Globalization.CultureInfo.InvariantCulture), "+1555011" + n.ToString("D4", System.Globalization.CultureInfo.InvariantCulture))).ToArray();
        var larger = GoogleRenumbering.Fingerprints("profile", before.Concat(others));
        Check(GoogleRenumbering.Compare(larger, GoogleRenumbering.Fingerprints("profile", moved.Take(2).Concat(same.Skip(2)).Concat(others))) == (false, 2, 23));
        // One-way and per profile: no number is in a fingerprint, and another profile's differ. Nobody named, nothing
        // kept.
        Check(saved.Count == 5 && saved.Values.All(print => print.Length == 32 && !print.Contains("5550100", StringComparison.Ordinal)));
        Check(GoogleRenumbering.Fingerprints("another-profile", before)["1"] != saved["1"]);
        Check(GoogleRenumbering.Fingerprint("profile", new GoogleChat("9", "Empty", [new("self", "You", true, "s")], "", At, false, false)) is null);
        Console.WriteLine("PASS Google renumbering: a first list seeds, a group change is not a renumbering, three moved numbers are, and fingerprints hold no number");
    }

    private static void Predicate()
    {
        Check(GoogleRenumbering.IsGoogleChat("google-direct:42") && GoogleRenumbering.IsGoogleChat("google-direct:abc"));
        foreach (var other in new[] { "messenger:42", "instagram:42", "gvoice:0123456789abcdef:42", "merged:0123", "google-direct:",
                     GoogleModels.Account, "google-direct:pending:7", "google-direct:preview:7", "42", "", null })
            Check(!GoogleRenumbering.IsGoogleChat(other));
        Console.WriteLine("PASS Google reset: only conversations filed under a Google number count, not other services, merges, the account or pending sends");
    }

    private static void Sweep()
    {
        // Numbers: everything up to twice the largest, which reaches conversations no longer listed anywhere.
        Check(GoogleRenumbering.SweepLimit(["google-direct:3", "google-direct:17", "messenger:900"]) == 34);
        var swept = GoogleRenumbering.Sweep(["google-direct:3", "google-direct:17", "messenger:900"], 34);
        Check(swept.Count == 35 && swept.Contains("google-direct:0") && swept.Contains("google-direct:34") && !swept.Contains("messenger:900"));
        Check(GoogleRenumbering.SweepLimit(["google-direct:90000"]) == GoogleRenumbering.SweepCap);
        // Anything else: no range to walk, so only the ids seen.
        Check(GoogleRenumbering.SweepLimit(["google-direct:3", "google-direct:x7"]) is null);
        Check(GoogleRenumbering.SweepLimit(["messenger:1"]) is null && GoogleRenumbering.SweepLimit([]) is null);
        var seenOnly = GoogleRenumbering.Sweep(["google-direct:3", "google-direct:x7"], null);
        Check(seenOnly.SetEquals(["google-direct:3", "google-direct:x7"]));
        Console.WriteLine("PASS Google reset: numeric ids sweep 0 to twice the largest, capped; any other shape sweeps only the ids seen");
    }

    private static async Task MergesAsync()
    {
        var state = new PrivateState(new Store(), new Tokens());
        var merges = new MergedConversations(state);
        ChatSummary google = Chat("google-direct:5"), messenger = Chat("messenger:m"), instagram = Chat("instagram:i"), voice = Chat("gvoice:0123456789abcdef:v");
        var pair = await merges.MergeAsync("Lauren", [google, messenger]);
        var three = await merges.MergeAsync("Jim", [Chat("google-direct:6"), instagram, Chat("messenger:n")]);
        await merges.RememberSendingRouteAsync(three, "google-direct:6");
        var others = await merges.MergeAsync("Mom", [voice, Chat("instagram:j")]);
        var result = await merges.ForgetMembersAsync(GoogleRenumbering.IsGoogleChat);
        // The pair lost its Google member and is gone, handing back the member left; the three-way keeps two and loses
        // the sending choice that named Google; the merge with no Google member is untouched.
        Check(result.Members == 2 && result.Changed.Order().SequenceEqual(new[] { pair, three }.Order()));
        Check(result.Removed.Keys.SequenceEqual([pair]) && result.Removed[pair].SequenceEqual(["messenger:m"]));
        Check(merges.Find(pair) is null && merges.Find(three) is { SendingRoute: null } kept &&
            kept.Members.Select(m => m.Id).SequenceEqual(["instagram:i", "messenger:n"]));
        Check(merges.Find(others) is { Members.Length: 2, SendingRoute: null });
        var reloaded = new MergedConversations(state);
        await reloaded.EnsureLoadedAsync();
        Check(reloaded.GroupIds.Order().SequenceEqual(new[] { three, others }.Order()));
        Check(reloaded.GroupIds.SelectMany(id => reloaded.Find(id)!.Members).All(m => !GoogleRenumbering.IsGoogleChat(m.Id)));
        // A second pass finds nothing and writes nothing new.
        var again = await merges.ForgetMembersAsync(GoogleRenumbering.IsGoogleChat);
        Check(again.Members == 0 && again.Changed.Count == 0 && again.Removed.Count == 0);
        Console.WriteLine("PASS Google reset: merges lose Google members and Google sending choices, fall apart below two, and others are untouched");
    }

    private static async Task LabelsAsync()
    {
        var store = new Store();
        var labels = new LabelStore(new PrivateState(store, new Tokens()));
        await labels.EnsureLoadedAsync();
        var work = labels.Create("Work", "blue");
        foreach (var id in new[] { "google-direct:1", "google-direct:2", "messenger:1", "merged:abc", "instagram:1" }) labels.Set(id, work.Id, true);
        await labels.LastSave;
        var writes = store.Writes;
        Check(labels.ForgetWhere(GoogleRenumbering.IsGoogleChat) == 2);
        await labels.LastSave;
        Check(store.Writes == writes + 1);
        Check(labels.AssignedChatIds.Order().SequenceEqual(["instagram:1", "merged:abc", "messenger:1"]) && labels.Find(work.Id) is not null);
        // Nothing left to match: no change and no write.
        Check(labels.ForgetWhere(GoogleRenumbering.IsGoogleChat) == 0);
        await labels.LastSave;
        Check(store.Writes == writes + 1);
        var reloaded = new LabelStore(new PrivateState(store, new Tokens()));
        await reloaded.EnsureLoadedAsync();
        Check(reloaded.Has("messenger:1", work.Id) && reloaded.Has("merged:abc", work.Id) && !reloaded.Has("google-direct:1", work.Id));
        Console.WriteLine("PASS Google reset: labels come off Google conversations in one write, keeping the label and every other conversation's");
    }

    private static async Task PinsAsync()
    {
        var store = new Store();
        var state = new PrivateState(store, new Tokens());
        var profile = (await state.ProfileAsync())!;
        await state.WriteAsync(profile, "preferences", "pinned-order", new[] { "messenger:1", "google-direct:4", "merged:abc", "google-direct:9", "instagram:2" });
        using var list = new ChatListViewModel(new InboxState(new NoReader(), state));
        Check(await list.Inbox.ForgetPinnedAsync(GoogleRenumbering.IsGoogleChat) == 2);
        Check(list.Inbox.PinnedOrderIds.SequenceEqual(["messenger:1", "merged:abc", "instagram:2"]));
        Check((await state.ReadAsync<string[]>(profile, "preferences", "pinned-order"))!.SequenceEqual(["messenger:1", "merged:abc", "instagram:2"]));
        Check(await list.Inbox.ForgetPinnedAsync(GoogleRenumbering.IsGoogleChat) == 0);
        Console.WriteLine("PASS Google reset: the saved pin order loses Google ids and keeps the others in their order");
    }

    private static async Task DigestsAsync()
    {
        var store = new Store();
        var state = new PrivateState(store, new Tokens());
        var profile = (await state.ProfileAsync())!;
        foreach (var id in new[] { "google-direct:3", "google-direct:12", "messenger:3" })
        {
            await state.WriteAsync(profile, "draft", id, new { Text = "Synthetic", ReplyId = (string?)null, ReplyPreview = (string?)null });
            await state.WriteAsync(profile, "cache", "history:" + id, new { Synthetic = true });
        }
        // Another profile's Google draft is under a different digest and is not this reset's.
        await state.WriteAsync("another-profile", "draft", "google-direct:3", new { Text = "Other" });
        var sweep = GoogleRenumbering.Sweep(["google-direct:3"], GoogleRenumbering.SweepLimit(["google-direct:3", "google-direct:14"]));
        var sender = new NoSender();
        using var composer = new ComposerViewModel(sender, new Outbox(sender), null, state);
        // google-direct:12 was never listed anywhere; only the sweep reaches it.
        Check(await composer.ForgetDraftsAsync(profile, sweep, GoogleRenumbering.IsGoogleChat) == 2);
        var histories = await state.RemoveIdsAsync(profile, "cache", sweep.Select(id => "history:" + id));
        Check(histories.Order().SequenceEqual(["history:google-direct:12", "history:google-direct:3"]));
        Check(await state.ReadAsync<object>(profile, "draft", "messenger:3") is not null && await state.ReadAsync<object>(profile, "cache", "history:messenger:3") is not null);
        Check(await state.ReadAsync<object>("another-profile", "draft", "google-direct:3") is not null);
        Check(await state.ReadAsync<object>(profile, "draft", "google-direct:12") is null && store.Values.Keys.Count(k => k.StartsWith("draft:", StringComparison.Ordinal)) == 2);
        Check((await state.RemoveIdsAsync(profile, "draft", sweep)).Count == 0);
        Console.WriteLine("PASS Google reset: saved drafts and histories are matched by digest, Messenger's and another profile's stay");
    }

    private static void Files()
    {
        var directory = Path.Combine(Path.GetTempPath(), "native-messages-google-reset-" + Guid.NewGuid().ToString("N"));
        try
        {
            var preferences = new LocalChatPreferenceStore(Path.Combine(directory, "prefs"));
            foreach (var id in new[] { "google-direct:2", "messenger:2" })
            {
                preferences.SetAsync("profile", id, ChatSetting.Pinned, true).GetAwaiter().GetResult();
                preferences.SetAsync("profile", id, ChatSetting.Muted, true).GetAwaiter().GetResult();
            }
            Check(preferences.Forget("profile", GoogleRenumbering.Sweep(["google-direct:2"], 4)) == 2);
            Check(preferences.GetAsync("profile", "messenger:2").GetAwaiter().GetResult() is { Pinned: true, Muted: true });
            Check(preferences.GetAsync("profile", "google-direct:2").GetAwaiter().GetResult() is { Pinned: false, Muted: false });
            var names = new LocalContactNameStore(Path.Combine(directory, "names"), new Protector());
            names.SetAsync("profile", "chat:google-direct:2", "Book club").GetAwaiter().GetResult();
            names.SetAsync("profile", "contact:google messages:+15550100", "Lauren").GetAwaiter().GetResult();
            names.SetAsync("profile", "chat:messenger:2", "Team").GetAwaiter().GetResult();
            Check(names.Forget("profile", GoogleRenumbering.Sweep(["google-direct:2"], 4).Select(id => "chat:" + id)) == 1);
            Check(names.GetAsync("profile", "chat:google-direct:2").GetAwaiter().GetResult() is null);
            Check(names.GetAsync("profile", "contact:google messages:+15550100").GetAwaiter().GetResult() == "Lauren");
            Check(names.GetAsync("profile", "chat:messenger:2").GetAwaiter().GetResult() == "Team");
        }
        finally { try { Directory.Delete(directory, true); } catch { } }
        Console.WriteLine("PASS Google reset: pin files and group names on Google numbers go; a person's name and Messenger's stay");
    }

    private static async Task MediaAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "native-messages-google-reset-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var cache = new MediaDiskCache(path, new Protector(), 1024 * 1024);
            foreach (var id in new[] { "chat-avatar:google-direct:4", "avatar:4", "avatar-none:4|9", "chat-avatar:messenger:4", "messenger-image:4", "avatar:4" })
                await cache.WriteAsync("profile", id, [1, 2], TimeSpan.FromDays(1));
            await cache.WriteAsync("other", "chat-avatar:google-direct:4", [3], TimeSpan.FromDays(1));
            var removed = await cache.DeleteAsync("profile", ["chat-avatar:google-direct:4", "avatar:4", "avatar-none:4|9", "avatar:5", "chat-avatar:google-direct:7"]);
            Check(removed == 3);
            Check(await cache.ReadAsync("profile", "chat-avatar:google-direct:4") is null && await cache.ReadAsync("profile", "avatar-none:4|9") is null);
            Check(await cache.ReadAsync("profile", "chat-avatar:messenger:4") is not null && await cache.ReadAsync("profile", "messenger-image:4") is not null);
            Check(await cache.ReadAsync("other", "chat-avatar:google-direct:4") is not null);
            Check(await cache.DeleteAsync("profile", []) == 0);
        }
        finally { try { File.Delete(path); } catch { } }
        Console.WriteLine("PASS Google reset: kept and cached Google pictures are deleted by id; Messenger's and another profile's stay");
    }

    private static async Task ArchiveAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "native-messages-google-reset-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var store = new MessageArchive(path, new Protector());
            var archive = new GoogleArchive(store);
            Check(await archive.LoadAsync("account"));
            archive.RememberChats("account", [new GoogleChat("5", "Lauren", [], "", At, false, false)]);
            archive.RememberMessages("account", [new GoogleMessage("m1", "5", "p", "synthetic lunch", At, "INCOMING_COMPLETE")]);
            await archive.FlushAsync();
            await archive.ResetAsync("account");
            // Unloaded: writes queued for the profile after the reset are dropped until it loads again.
            Check(archive.Profile is null && !archive.IsLoaded && archive.ChatsSnapshot().Length == 0 && archive.MessageCount == 0);
            archive.RememberChats("account", [new GoogleChat("6", "Stale", [], "", At, false, false)]);
            Check(archive.ChatsSnapshot().Length == 0);
            var reopened = new GoogleArchive(new MessageArchive(path, new Protector()));
            Check(await reopened.LoadAsync("account") && reopened.ChatsSnapshot().Length == 0 && reopened.Search("lunch").Count == 0);
            Check(await archive.LoadAsync("account") && archive.ChatsSnapshot().Length == 0);
        }
        finally { try { File.Delete(path); } catch { } }
        Console.WriteLine("PASS Google reset: the search archive is emptied in memory and on disk and refuses stale writes until it loads again");
    }

    private static ChatSummary Chat(string id) => new(id, "account", "Synthetic", "Network", "single", At, 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [new(id + ":person", "Synthetic person")], 1);
    private static void Check(bool value) { if (!value) throw new Exception("Google reset assertion failed"); }

    private sealed class Store : IPrivateStateStore
    {
        public readonly Dictionary<string, byte[]> Values = [];
        public int Writes;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) { lock (Values) return Task.FromResult(Values.GetValueOrDefault(key)); }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { lock (Values) { Values[key] = value; Writes++; } return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (Values) Values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (Values) return Task.FromResult<IReadOnlyList<string>>([.. Values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal)]); }
    }
    private sealed class Tokens : IAccessTokenStore
    { public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-google-profile"); }
    private sealed class Protector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.ToArray());
    }
    private sealed class NoReader : IChatReader
    {
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    private sealed class NoSender : IMessageSender
    {
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
