using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MessageLink.Protocol;

// The catalogue of shared categories: which keys the shared state keeps, the version that brought each, and how a
// category's rows are typed. It lives below the Protocol project so that every store filing a shared row (the window's
// stores in Presentation, the backup in Backends) files it by the same entry. The protocol itself is
// ProtocolMethods.SharedState.cs.

/// <summary>How the rows of a shared category settle two writes.</summary>
public enum SharedConflictPolicy
{
    /// <summary>The later in the server's commit order wins, whole row.</summary>
    LastWriterWins,
    /// <summary>
    /// Each write is sent with the rev its value was made from (<c>ifRev</c>). One that loses (<c>conflict</c>) is made
    /// again by its writer from the server's row and what that writer changed since, and put again (at most
    /// <c>ReplicatedStateStore.ReapplyLimit</c> times). For a row kept whole whose parts depend on each other (a chat
    /// is in at most one merge), where the later writer winning would undo another device's change.
    /// </summary>
    CompareAndSet,
}

/// <summary>
/// One kind of shared row. With a <paramref name="Row"/> it is the one row <c>PrivateState</c> files as
/// <c>&lt;category&gt;:H(profile, row)</c>, which shares its category with rows that stay on each device (the quick
/// replies beside the emoji recents), so it is told apart by recomputing its digest under the profile. Without one,
/// every key in the category would be shared. <paramref name="Since"/> is the protocol version that brought it: a
/// category is added only together with a new <see cref="ProtocolVersion"/>, so a peer of an older version is never
/// handed a row it would not keep to itself.
/// </summary>
/// <param name="HostOwned">
/// Only the server writes these rows (the scheduled sends): a <c>state.put</c> for one is answered <c>refused</c>
/// whatever its value, and a client's replica never queues a write for one. A client reads them like any other row and
/// changes them only through the typed method that owns them (<c>scheduled.*</c>), which is the server's to carry out.
/// This is what keeps a replicated row from being a way to make the server act.
/// </param>
public sealed record SharedCategory(string Category, string? Row, SharedConflictPolicy Policy, int Since, bool HostOwned = false)
{
    /// <summary>What every key of the category starts with: its name and a colon.</summary>
    public string Prefix => Category + ":";

    /// <summary>Whether <paramref name="key"/> is under the category's prefix: a test of the key alone, which says
    /// nothing of the profile or of a fixed row.</summary>
    public bool Holds(string key) => key.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>The key of the row <paramref name="id"/> names under <paramref name="profile"/>
    /// (<see cref="SharedCategories.KeyOf"/>).</summary>
    public string KeyOf(string profile, string id) => SharedCategories.KeyOf(profile, Category, id);

    /// <summary>The key of the category's fixed <see cref="Row"/> under <paramref name="profile"/>.</summary>
    public string KeyOf(string profile) => KeyOf(profile, Row ?? throw new InvalidOperationException($"{Category} has no fixed row."));

    /// <summary>Whether a store holds the category's rows in memory as a follower or a composer does
    /// (ISharedRows.Shares), so that every key under its prefix counts as shared from the key alone, without the
    /// profile: the drafts, who owns them, the saved messages and the avatars. The chat preferences, names and snoozes
    /// are shared the same way, but no store holds them so.</summary>
    public bool Followed { get; init; }

    /// <summary>The id of the row an older version kept under the same prefix (a whole list, where the category now
    /// has a row an item). It is no part of the category: <see cref="SharedCategories.Match"/> leaves it out, so a
    /// replica never sends it, never drops it for a snapshot and never takes a server's row over it.</summary>
    public string? LegacyRow { get; init; }

    /// <summary>Whether a server's backup carries the category's rows. A send of unknown outcome is never replayed on
    /// another server, so the refused sends stay out.</summary>
    public bool InBackup { get; init; } = true;

    /// <summary>Whether <paramref name="key"/> is the older version's row (<see cref="LegacyRow"/>) under
    /// <paramref name="profile"/>.</summary>
    public bool IsLegacy(string key, string profile) =>
        LegacyRow is { } legacy && string.Equals(key, KeyOf(profile, legacy), StringComparison.Ordinal);
}

/// <summary>
/// A category's rows read and written as one type: the id a value is filed under, and how a value becomes its row's
/// JSON and back. Bound once, beside the type, and taken by every reader and writer of the rows (the server's
/// SharedSpaceView, a client's ReplicaCategory), so the two sides can never spell a row differently.
/// </summary>
/// <param name="idOf">A value's id, or null when the value is not one of the category's (what tells a profile's rows
/// from the rest, since a key cannot be taken apart). Left out, the rows carry no id a reader can list them by.</param>
/// <param name="encode">The value's JSON; System.Text.Json's default spelling when left out (PascalCase).</param>
/// <param name="decode">A row's value, or null when it is not one this version reads; System.Text.Json's default when
/// left out.</param>
public sealed class SharedRowCodec<T>(SharedCategory category, Func<T, string?>? idOf = null, Func<T, byte[]>? encode = null, Func<byte[], T?>? decode = null)
    where T : class
{
    public SharedCategory Category => category;

    /// <summary>Whether the rows carry an id a reader can list them by.</summary>
    public bool HasIds => idOf is not null;

    public string? IdOf(T value) => (idOf ?? throw new InvalidOperationException("This category's rows carry no id."))(value);

    public byte[] Encode(T value) => encode is null ? JsonSerializer.SerializeToUtf8Bytes(value) : encode(value);

    public T? Decode(byte[] value)
    {
        if (decode is not null) return decode(value);
        try { return JsonSerializer.Deserialize<T>(value); }
        catch (JsonException) { return null; }
    }

    /// <summary>The key <paramref name="value"/>'s row has under <paramref name="profile"/>, or null when the value is
    /// not one of the category's.</summary>
    public string? KeyOf(string profile, T value) => IdOf(value) is { } id ? category.KeyOf(profile, id) : null;

    /// <summary>The same rows read by <paramref name="read"/> instead: for a reader that takes fewer of them than the
    /// writer does (a client takes only the rows it can draw), with the same ids and the same spelling.</summary>
    public SharedRowCodec<T> ReadingWith(Func<byte[], T?> read) => new(category, idOf, encode, read);
}

/// <summary>
/// The allowlist of shared keys (protocol 2 the quick replies, 3 the chat preferences, names, snoozes and pinned order,
/// 5 the merges and labels, 6 the drafts and who owns them, 7 the read-here marks and the private reading choice, 8 the
/// saved messages and the custom avatars). The server refuses every other key and a client keeps every other key to
/// itself, so anything not named here stays on the device that wrote it. Adding a category means raising
/// <see cref="ProtocolVersion.Current"/> and giving the category that version (a harness check holds every category's
/// version to at most the current one, and the newest to the last version that brought categories,
/// <see cref="ProtocolVersion.SharedSaved"/>; version 4 brought none).
/// </summary>
public static class SharedCategories
{
    /// <summary>The protected state's category the fixed rows below share with the per-device ones (the emoji
    /// recents and tone).</summary>
    public const string Preferences = "preferences";
    /// <summary>The quick replies: <c>preferences:&lt;H(profile, "quick-replies")&gt;</c> (QuickReplyBook), read when
    /// shown, never cached.</summary>
    public static SharedCategory QuickReplies { get; } = new(Preferences, "quick-replies", SharedConflictPolicy.LastWriterWins, ProtocolVersion.SharedState);
    /// <summary>The pinned order: <c>preferences:&lt;H(profile, "pinned-order")&gt;</c>, a list of chat ids
    /// (ChatListViewModel).</summary>
    public static SharedCategory PinnedOrder { get; } = new(Preferences, "pinned-order", SharedConflictPolicy.LastWriterWins, ProtocolVersion.SharedPreferences);
    // The three stores a peer below protocol 3 keeps as files on each PC (LocalChatPreferenceStore,
    // LocalContactNameStore) or on the server (the ChatSnoozes-v1 stores). Every key in them is shared: the profile is
    // inside the digest, which neither side can take apart, and a row under another profile is never asked for.
    /// <summary>One chat preference: <c>chatpref:&lt;H(profile, chat)&gt;.&lt;setting&gt;</c>
    /// (<see cref="ChatPreferenceKey"/>), holding its <c>ChatPreferences-v1</c> file's own JSON. Each setting of a
    /// chat is its own key, so the last writer wins per setting.</summary>
    public static SharedCategory ChatPreference { get; } = new("chatpref", null, SharedConflictPolicy.LastWriterWins, ProtocolVersion.SharedPreferences);
    /// <summary>A name kept for a person or a group: <c>name:&lt;H(profile, identity)&gt;</c>. Its rows are
    /// <see cref="SharedRows.Names"/>.</summary>
    public static SharedCategory ContactName { get; } = new("name", null, SharedConflictPolicy.LastWriterWins, ProtocolVersion.SharedPreferences);
    /// <summary>A snooze: <c>snooze:&lt;H(profile, chat)&gt;</c>, whose value names its conversation (the reminder
    /// fires with nothing else to go on). Its rows are <see cref="SharedRows.Snoozes"/>.</summary>
    public static SharedCategory Snooze { get; } = new("snooze", null, SharedConflictPolicy.LastWriterWins, ProtocolVersion.SharedPreferences);
    // The merges and the labels are each one row kept whole, because its parts depend on each other: a chat is in at
    // most one merge, across groups, and an assignment names a label of the same book. A write that lost to another
    // device's is therefore made again from the server's row, never written over it.
    /// <summary>The merges: <c>merges:&lt;H(profile, "groups")&gt;</c>, one <c>MergedConversation[]</c>
    /// (MergedConversations).</summary>
    public static SharedCategory Merges { get; } = new("merges", "groups", SharedConflictPolicy.CompareAndSet, ProtocolVersion.SharedMerges);
    /// <summary>The labels: <c>labels:&lt;H(profile, "book")&gt;</c>, one <c>LabelBook</c> (LabelStore).</summary>
    public static SharedCategory Labels { get; } = new("labels", "book", SharedConflictPolicy.CompareAndSet, ProtocolVersion.SharedMerges);
    /// <summary>
    /// The read-here marks (protocol 7): <c>preferences:&lt;H(profile, "read-here")&gt;</c>, one <c>chat id →
    /// moment</c> object (ReadHereMarks), at most 2,000 entries. Its entries are independent facts ("read here through
    /// this moment"), merged by the later moment per chat; compare-and-set so that a write made from an older row is
    /// made again over the server's, never over it.
    /// </summary>
    public static SharedCategory ReadHere { get; } = new(Preferences, "read-here", SharedConflictPolicy.CompareAndSet, ProtocolVersion.SharedReading);
    /// <summary>
    /// The private reading choice (protocol 7), one row a service:
    /// <c>preferences:&lt;H(profile, "private-reading.&lt;word&gt;")&gt;</c> holding a JSON boolean, <c>true</c> for
    /// private. The words are <c>PrivateReading.Word</c>'s; the harness holds the two together, since this library
    /// cannot reference it. No row means no device has chosen, which every client reads as private
    /// (SharedPrivateReading). Each service's row is its own, last writer wins: one row for all four would lose a
    /// toggle of another service made at the same time, and a toggle is whole by itself.
    /// </summary>
    public const string PrivateReadingRowPrefix = "private-reading.";
    public static readonly IReadOnlyList<string> PrivateReadingWords = ["google-messages", "messenger", "instagram", "google-voice"];
    public static IReadOnlyList<SharedCategory> PrivateReading { get; } =
        [.. PrivateReadingWords.Select(word => new SharedCategory(Preferences, PrivateReadingRowPrefix + word, SharedConflictPolicy.LastWriterWins, ProtocolVersion.SharedReading))];
    // Every chat's draft is its own row, and the person typing now wins (the composer's editing guard decides what a
    // remote draft may replace; nothing here is compared). The words kept for no account yet ("draft-unfiled:") name
    // this device's composer and stay on it: no category, so no key of theirs is ever sent, whatever digest it has.
    /// <summary>A chat's draft: <c>draft:&lt;H(profile, chat)&gt;</c>, the text and the reply it answers
    /// (ComposerViewModel). A Messenger chat's is filed under the profile and the account that wrote it.</summary>
    public static SharedCategory Draft { get; } = new("draft", null, SharedConflictPolicy.LastWriterWins, ProtocolVersion.SharedDrafts) { Followed = true };
    /// <summary>The rows noting who owns what (DraftOwners): <c>draft-owner:&lt;H(profile, id)&gt;</c>, the attribution
    /// marker, the conversations taken over and the accounts seen.</summary>
    public static SharedCategory DraftOwner { get; } = new("draft-owner", null, SharedConflictPolicy.LastWriterWins, ProtocolVersion.SharedDrafts) { Followed = true };
    /// <summary>A scheduled send: <c>scheduled:&lt;H(profile, id)&gt;</c>, one <c>ScheduledSend</c> a row
    /// (<c>ScheduledRowJson.Rows</c>), written by the server alone (<see cref="SharedCategory.HostOwned"/>), so the
    /// policy is never consulted. The one row of an older version's own schedule, <c>scheduled:&lt;H(profile,
    /// "all")&gt;</c> (a whole list, kept by a PC that fired its own), is no part of it
    /// (<see cref="SharedCategory.LegacyRow"/>).</summary>
    public static SharedCategory Scheduled { get; } =
        new("scheduled", null, SharedConflictPolicy.LastWriterWins, ProtocolVersion.ServerScheduled, HostOwned: true) { LegacyRow = "all" };
    /// <summary>
    /// The server's record of a send refused or of unknown outcome: <c>refused:&lt;H(profile, operation id)&gt;</c>,
    /// one <c>SharedUnsettledSend</c> a row (<c>SharedUnsettledSend.Rows</c>), written by the server alone and removed
    /// by its <c>outbox.dismiss</c>; every client draws it as "may not have sent". The record an older version's app
    /// kept, <c>refused:&lt;H(profile, "unsettled")&gt;</c> (a whole list), shares the prefix and is no part of it.
    /// Filed as <see cref="RefusedBefore"/> below protocol 35, and still so on the wire to a peer below it
    /// (<see cref="ToWire(string, int)"/>), which is why it keeps the version that brought it.
    /// </summary>
    public static SharedCategory Refused { get; } =
        new("refused", null, SharedConflictPolicy.LastWriterWins, ProtocolVersion.ServerScheduled, HostOwned: true) { LegacyRow = "unsettled", InBackup = false };
    /// <summary>
    /// The refused sends' category below <see cref="ProtocolVersion.RefusedRows"/> (protocol 35), where "outbox" names
    /// them as well as a client's sends on their way. Only the wire to a peer below 35 says it, and the one-time
    /// renames of the files that held it (SharedStateStore, SqlitePrivateStateStore, ReplicatedStateStore). It goes
    /// when the support window passes 35.
    /// </summary>
    public const string RefusedBefore = "outbox";
    /// <summary>
    /// A saved message (protocol 8): <c>saved:&lt;sha(account scope)&gt;:&lt;sha(["chat","message"])&gt;</c>, one
    /// <c>SavedMessage</c> with its reminder time (SavedMessages). Filed by account scope, not by profile, so it needs
    /// no profile to be told from the rows beside it. Saving it is a create-only write (ifRev 0: "already saved"
    /// counts as done, as it does on one device) made by SavedMessages through ISharedRows.WriteIfAsync, and unsaving
    /// deletes; the reminder time and the moment it was raised are written without a condition, last writer wins,
    /// except that the mark "raised" is conditional on the rev it was made from, so a stale mark never undoes a time
    /// set meanwhile.
    /// </summary>
    public static SharedCategory Saved { get; } = new("saved", null, SharedConflictPolicy.LastWriterWins, ProtocolVersion.SharedSaved) { Followed = true };
    /// <summary>A custom avatar (protocol 8): <c>avatar-v2:&lt;H(profile, "chat:" + id | "contact:" + network + ":" +
    /// person)&gt;</c>, a 256 px picture or the choice to use the provider's (LocalAvatarRows). One over 64 KiB comes
    /// by its size and is read with state.get, which the replica does for any row.</summary>
    public static SharedCategory Avatar { get; } = new("avatar-v2", null, SharedConflictPolicy.LastWriterWins, ProtocolVersion.SharedSaved) { Followed = true };
    /// <summary>A repeating scheduled send (protocol 31): <c>repeat:&lt;H(profile, id)&gt;</c>, one
    /// <c>RepeatingSend</c> a row (<c>HermesThreads.RepeatRows</c>), written by the server alone (ServerRepeats) like
    /// the scheduled sends; a client changes them only through repeats.create and repeats.cancel. Hermes threads
    /// only.</summary>
    public static SharedCategory Repeat { get; } = new("repeat", null, SharedConflictPolicy.LastWriterWins, ProtocolVersion.Hermes, HostOwned: true);

    public static IReadOnlyList<SharedCategory> All { get; } =
    [
        QuickReplies, PinnedOrder, ChatPreference, ContactName, Snooze, Merges, Labels, ReadHere, .. PrivateReading,
        Draft, DraftOwner, Scheduled, Refused, Saved, Avatar, Repeat,
    ];

    /// <summary>The row of one service's private reading choice (<see cref="PrivateReadingRowPrefix"/>), as
    /// <c>PrivateState</c> files it.</summary>
    public static string PrivateReadingKey(string profile, string word) => KeyOf(profile, Preferences, PrivateReadingRowPrefix + word);

    /// <summary>A chat preference's prefix (<c>chatpref:&lt;H(profile, chat)&gt;.</c>): hashed once per conversation before looking up its settings.</summary>
    public static string ChatPreferencePrefix(string profile, string chatId) =>
        string.Create("chatpref:".Length + SHA256.HashSizeInBytes * 2 + 1, (profile, chatId), static (span, state) =>
        {
            TryFormatChatPreferencePrefix(state.profile, state.chatId, span, out _);
        });

    /// <summary>Formats <c>chatpref:&lt;H(profile, chat)&gt;.</c> directly into <paramref name="destination"/> without allocating.</summary>
    public static bool TryFormatChatPreferencePrefix(string profile, string chatId, Span<char> destination, out int written)
    {
        const int PrefixLen = 9; // "chatpref:".Length
        var length = PrefixLen + SHA256.HashSizeInBytes * 2 + 1;
        if (destination.Length < length) { written = 0; return false; }
        "chatpref:".CopyTo(destination);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        HashProfileId(profile, chatId, hash);
        Convert.TryToHexString(hash, destination[PrefixLen..], out _);
        destination[PrefixLen + SHA256.HashSizeInBytes * 2] = '.';
        written = length;
        return true;
    }

    /// <summary>A chat preference's key: the digest its <c>ChatPreferences-v1</c> file is named by, a dot and the
    /// setting's name, so each setting of a chat is a row of its own.</summary>
    public static string ChatPreferenceKey(string profile, string chatId, string setting) =>
        string.Create("chatpref:".Length + SHA256.HashSizeInBytes * 2 + 1 + setting.Length, (profile, chatId, setting), static (span, state) =>
        {
            TryFormatChatPreferencePrefix(state.profile, state.chatId, span, out var pos);
            state.setting.CopyTo(span[pos..]);
        });

    /// <summary>
    /// The category <paramref name="key"/> belongs to, or null when it is not shared by a peer of
    /// <paramref name="protocol"/>. <paramref name="profile"/> is the profile the keys are filed under
    /// (<c>NotificationIdentity.ProfileOf</c> of the local key); without one no single row is shared.
    /// </summary>
    public static SharedCategory? Match(string key, string? profile, int protocol = ProtocolVersion.Current)
    {
        foreach (var category in All)
        {
            if (category.Since > protocol || !category.Holds(key)) continue;
            if (profile is not null && category.IsLegacy(key, profile)) continue;
            if (category.Row is null) return category;
            if (profile is not null && string.Equals(key, KeyOf(profile, category.Category, category.Row), StringComparison.Ordinal)) return category;
        }
        return null;
    }

    /// <summary>
    /// The version that brought the category <paramref name="key"/> would be shared under at the newest version, or
    /// null when it is not shared at all. A client holds a write of a newer category than its server speaks rather than
    /// sending it to be refused (and then dropped as a key the server does not keep).
    /// </summary>
    public static int? SinceOf(string key, string? profile) => Match(key, profile)?.Since;

    /// <summary>
    /// A key as a peer of <paramref name="protocol"/> names it: below 35 a refused send's key says
    /// <see cref="RefusedBefore"/>. The rest of the key is the same digest either way (<see cref="KeyOf"/> hashes the
    /// profile and the id, not the category), so a row keeps its identity across the rename.
    /// </summary>
    public static string ToWire(string key, int protocol) =>
        protocol < ProtocolVersion.RefusedRows && Refused.Holds(key) ? RefusedBefore + key[Refused.Category.Length..] : key;

    /// <summary>A key a peer of <paramref name="protocol"/> named, as this build files it: below 35
    /// <see cref="RefusedBefore"/> is a refused send's key.</summary>
    public static string FromWire(string key, int protocol) =>
        protocol < ProtocolVersion.RefusedRows && key.StartsWith(RefusedBefore + ":", StringComparison.Ordinal) ? Refused.Category + key[RefusedBefore.Length..] : key;

    /// <summary>Whether a key's category holds any shared row at all: a cheap test that needs no profile, for the many
    /// keys that are never shared.</summary>
    public static bool MayBeShared(string key)
    {
        foreach (var category in All)
            if (category.Holds(key)) return true;
        return false;
    }

    /// <summary>
    /// The key <c>PrivateState</c> files a row under: the category, a colon, and the SHA-256 (upper-case hex) of the
    /// profile, a line break and the row's id. <c>PrivateState.KeyOf</c> is this.
    /// </summary>
    public static string KeyOf(string profile, string category, string id) =>
        string.Create(category.Length + 1 + SHA256.HashSizeInBytes * 2, (category, profile, id), static (span, state) =>
        {
            TryFormatKey(state.profile, state.category, state.id, span, out _);
        });

    /// <summary>Formats <see cref="KeyOf"/> directly into <paramref name="destination"/> without allocating.</summary>
    public static bool TryFormatKey(string profile, string category, string id, Span<char> destination, out int written)
    {
        var length = category.Length + 1 + SHA256.HashSizeInBytes * 2;
        if (destination.Length < length) { written = 0; return false; }
        category.CopyTo(destination);
        var pos = category.Length;
        destination[pos++] = ':';
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        HashProfileId(profile, id, hash);
        Convert.TryToHexString(hash, destination[pos..], out _);
        written = length;
        return true;
    }

    private static void HashProfileId(string profile, string id, Span<byte> hash)
    {
        profile ??= string.Empty;
        id ??= string.Empty;
        var maxBytes = Encoding.UTF8.GetMaxByteCount(profile.Length) + 1 + Encoding.UTF8.GetMaxByteCount(id.Length);
        byte[]? rented = null;
        var buffer = maxBytes <= 512 ? stackalloc byte[512] : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
        try
        {
            var written = Encoding.UTF8.GetBytes(profile, buffer);
            buffer[written++] = (byte)'\n';
            written += Encoding.UTF8.GetBytes(id, buffer[written..]);
            SHA256.HashData(buffer[..written], hash);
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
