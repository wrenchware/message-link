using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageLink.App.Services;
using MessageLink.App.Services.Backup;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

/// <summary> A backup in the shape a PC wrote: what it read out of the PC's stores, the payload, and the sealed file in
/// its folder. A PC writes none, but a server still restores one (ServerRestore through BackupContents and
/// LocalStateBackup.RestoreAsync), so the restore checks make them here. Kept as code rather
/// than a stored file so each check writes the rows and pages it reads back, under the harness's key derivation.
/// </summary>
internal static class PcBackupFixture
{
    /// <summary>Every id a local row could be stored under for these conversations: the conversation, its members, and
    /// the identities custom photos and names use for it and its people.</summary>
    public static IEnumerable<string> CandidateIds(IEnumerable<ChatSummary> chats)
    {
        foreach (var chat in chats)
        {
            yield return chat.Id;
            yield return "chat:" + chat.Id;
            yield return AvatarOverrideIdentity.ForChat(chat);
            foreach (var member in chat.MemberChatIds) yield return member;
            if (chat.DefaultMemberChatId is { } member1) yield return member1;
            if (chat.MergedIntoChatId is { } parent) yield return parent;
            foreach (var person in chat.Participants)
                if (!string.IsNullOrWhiteSpace(person.Id)) yield return AvatarOverrideIdentity.ForParticipant(chat, person.Id);
        }
    }

    /// <summary>The PC's own choices in <paramref name="stores"/>, as its backup carried them: only the restore's
    /// allowlist, each row named by the id it was stored under when <paramref name="candidates"/> names it.</summary>
    public static async Task<LocalStateSnapshot> CollectAsync(LocalStores stores, string? profile, IEnumerable<string> candidates)
    {
        // Each store keys a row by Hash(profile + "\n" + id) behind its own prefix, so one index serves them all.
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var unreadable = 0;
        // A Messenger draft is filed under the account that wrote it, so its digest names the account's scope as well
        // as the conversation: tried for every account the PC had seen sign in.
        var owned = new Dictionary<string, (string Owner, string Id)>(StringComparer.Ordinal);
        if (profile is not null)
        {
            var conversations = candidates.ToArray();
            // "taken:" + the conversation is how DraftOwners notes that a draft saved with no owning account was taken
            // over.
            foreach (var id in conversations.Concat(conversations.Where(DraftOwners.Partitioned).Select(id => "taken:" + id)).Concat(LocalStateBackup.Categories.Values.SelectMany(ids => ids)))
                names.TryAdd(NotificationIdentity.Hash(profile + "\n" + id), id);
            foreach (var owner in await OwnerScopesAsync(stores.State, profile))
                foreach (var id in conversations.Where(DraftOwners.Partitioned).Distinct(StringComparer.Ordinal))
                    owned.TryAdd(NotificationIdentity.Hash(DraftOwners.FileUnder(profile, id, owner) + "\n" + id), (owner, id));
        }
        string? Name(string digest) => names.GetValueOrDefault(digest);

        var state = new List<StateEntry>();
        foreach (var category in LocalStateBackup.Categories.Keys)
            foreach (var key in await stores.State.KeysAsync(category + ":"))
            {
                if (!LocalStateBackup.IsStateKey(category, key) || await stores.State.ReadAsync(key) is not { } value) continue;
                var digest = category == SharedCategories.Saved.Category ? null : key[(category.Length + 1)..];
                if (category == SharedCategories.Draft.Category && digest is not null && owned.TryGetValue(digest, out var mine)) state.Add(new(key, null, value, mine.Owner, mine.Id));
                else state.Add(new(key, digest is null ? null : Name(digest), value));
            }

        var preferences = new List<ChatPreferenceEntry>();
        foreach (var path in Files(stores.ChatPreferences))
        {
            if (LocalChatPreferenceStore.FileName.Match(Path.GetFileName(path)) is not { Success: true } match) continue;
            var bytes = await File.ReadAllBytesAsync(path);
            if (bytes.Length <= LocalChatPreferenceStore.MaxFileBytes && LocalStateBackup.IsPreference(bytes)) preferences.Add(new(Path.GetFileName(path), Name(match.Groups[1].Value), bytes));
            else unreadable++;
        }

        var contactNames = new List<ContactNameEntry>();
        foreach (var path in Files(stores.ContactNames))
        {
            if (LocalContactNameStore.FileName.Match(Path.GetFileName(path)) is not { Success: true } match) continue;
            var plain = await stores.Protector.UnprotectAsync(await File.ReadAllBytesAsync(path));
            var name = Encoding.UTF8.GetString(plain);
            CryptographicOperations.ZeroMemory(plain);
            if (LocalStateBackup.IsName(name)) contactNames.Add(new(Path.GetFileName(path), Name(match.Groups[1].Value), name));
            else unreadable++;
        }

        var app = stores.ReadAppPreferences() is { } read ? LocalStateBackup.Preferences(read) : null;
        return new(profile is null ? null : LocalStateBackup.ProfileTag(profile), [.. state], [.. preferences], [.. contactNames], app, unreadable);
    }

    /// <summary> The payload: a ZIP of local.json, Messenger's history pages as the helper exported them, one entry
    /// each in order, and manifest.json last, once Messenger's counts are known. A reader finds the manifest through
    /// the ZIP's directory. Without <paramref name="messenger"/>, <paramref name="leftOut"/> says why (not_connected,
    /// not_signed_in, or failed: its history couldn't be read, so the rest was backed up without it).
    /// </summary>
    public static BackupManifest WritePayload(Stream payload, LocalStateSnapshot local, IEnumerable<MessengerHistoryPage>? messenger, string app, DateTimeOffset created,
        string? leftOut = null)
    {
        using var zip = new ZipArchive(payload, ZipArchiveMode.Create, leaveOpen: true);
        Put(zip, BackupArchive.LocalEntry, JsonSerializer.SerializeToUtf8Bytes(local, BackupArchive.Json));
        BackupMessengerSummary? summary = null;
        if (messenger is not null)
        {
            var pages = messenger.ToArray();
            for (var number = 0; number < pages.Length; number++) Put(zip, BackupArchive.PageEntry(number), Encoding.UTF8.GetBytes(pages[number].Raw.GetRawText()));
            summary = new(pages[0].Account, pages.Length, Counts(pages[^1].Raw, "exported"));
        }
        var manifest = new BackupManifest(BackupArchive.Format, BackupArchive.Version, created, app, summary, summary is null ? leftOut : null, LocalCounts(local));
        Put(zip, BackupArchive.ManifestEntry, JsonSerializer.SerializeToUtf8Bytes(manifest, BackupArchive.Json));
        return manifest;
    }

    /// <summary>The sealed backup file, under the next free name the PC would have given it in <paramref
    /// name="folder"/>: its path.</summary>
    public static string WriteFile(string folder, string install, string password, LocalStateSnapshot local, IEnumerable<MessengerHistoryPage>? messenger)
    {
        var path = BackupFolder.NextPath(folder, DateTime.Now, install);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var sealedPayload = BackupFile.Create(file, password);
        WritePayload(sealedPayload, local, messenger, "0.1.999", DateTimeOffset.UtcNow);
        sealedPayload.Complete();
        return path;
    }

    // The Messenger accounts the PC had seen sign in (DraftOwners notes each), and the one the first drafts were
    // attributed to.
    private static async Task<string[]> OwnerScopesAsync(IPrivateStateStore store, string profile)
    {
        string Key(string id) => SharedCategories.DraftOwner.Prefix + NotificationIdentity.Hash(profile + "\n" + id);
        var scopes = new List<string>();
        if (await store.ReadAsync(Key(DraftOwners.KnownScopesId)) is { } seen && JsonSerializer.Deserialize<List<string>>(seen) is { } list) scopes.AddRange(list);
        if (await store.ReadAsync(Key("marker")) is { } marker && JsonNode.Parse(marker) is JsonObject { } node && node["Owner"]?.GetValue<string>() is { } owner) scopes.Add(owner);
        return [.. scopes.Where(scope => scope.StartsWith("messenger:", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal)];
    }

    private static Dictionary<string, int> LocalCounts(LocalStateSnapshot snapshot)
    {
        var counts = LocalStateBackup.Categories.Keys.ToDictionary(category => category, _ => 0, StringComparer.Ordinal);
        foreach (var entry in snapshot.State) counts[entry.Key.Split(':')[0]]++;
        counts["chat-preferences"] = snapshot.ChatPreferences.Length;
        counts["contact-names"] = snapshot.ContactNames.Length;
        counts["app-preferences"] = snapshot.AppPreferences?.Count ?? 0;
        return counts;
    }

    private static Dictionary<string, int> Counts(JsonElement page, string name)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (page.TryGetProperty(name, out var section) && section.ValueKind == JsonValueKind.Object)
            foreach (var count in section.EnumerateObject())
                if (count.Value.ValueKind == JsonValueKind.Number && count.Value.TryGetInt32(out var value)) counts[count.Name] = value;
        return counts;
    }

    private static IEnumerable<string> Files(string directory) => Directory.Exists(directory) ? Directory.GetFiles(directory) : [];

    private static void Put(ZipArchive zip, string name, byte[] content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var stream = entry.Open();
        stream.Write(content);
    }
}
