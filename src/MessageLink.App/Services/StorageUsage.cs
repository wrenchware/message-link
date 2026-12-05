using MessageLink.Storage;

namespace MessageLink.App.Services;

/// <summary>One kind of thing Message Link keeps on this PC: its key in the log, its name on screen, its size in bytes and
/// how much of that compacting would give back.</summary>
internal sealed record StorageBucket(string Key, string Name, long Bytes, long Reclaimable);

/// <summary>What Message Link keeps on this PC, by kind. Reclaimable counts only the app's own three databases; Messenger's
/// free space is measured for the log alone, because Message Link never changes that database.</summary>
internal sealed record StorageSizes(IReadOnlyList<StorageBucket> Buckets, long MessengerReclaimable)
{
    public long Total => Buckets.Sum(bucket => bucket.Bytes);
    public long Reclaimable => Buckets.Where(bucket => StorageUsage.Compactable.Contains(bucket.Key)).Sum(bucket => bucket.Reclaimable);
    public long this[string key] => Buckets.FirstOrDefault(bucket => bucket.Key == key)?.Bytes ?? 0;

    /// <summary>The line app.log gets: sizes in kilobytes, by key, and how long measuring took. No names or paths.</summary>
    public string LogLine(long ms) =>
        $"storage sizes total_kb={Kb(Total)} " + string.Join(" ", Buckets.Select(bucket => $"{bucket.Key}_kb={Kb(bucket.Bytes)}")) +
        $" reclaimable_kb={Kb(Reclaimable)} messenger_free_kb={Kb(MessengerReclaimable)} ms={ms}";

    public static long Kb(long bytes) => bytes / 1024;
}

/// <summary>
/// Measures everything under the data root by kind, from the sizes the folder listing already carries. Nothing is
/// opened but the first 100 bytes of the app's own databases and Messenger's, to count their free pages; nothing is
/// written, and a file another process holds, Messenger's history included, is still sized.
/// </summary>
internal static class StorageUsage
{
    public const string State = "state", Media = "media", SavedPhotos = "saved_photos", Archive = "archive", Messenger = "messenger",
        Profiles = "profiles", Logs = "logs", Other = "other";
    public static readonly IReadOnlySet<string> Compactable = new HashSet<string>(StringComparer.Ordinal) { State, Media, Archive };

    /// <summary>The buckets in the order the dialog lists them, with their names on screen.</summary>
    public static readonly IReadOnlyList<(string Key, string Name)> Order =
    [
        (State, "Settings, drafts and saved history"),
        (Media, "Pictures and videos kept for quick display"),
        // Saved messages' original photos (SavedPhotos): a line of its own, because Clear pictures never touches them.
        (SavedPhotos, "Saved photos"),
        (Archive, "Google Messages search archive"),
        (Messenger, "Messenger history"),
        (Profiles, "Sign-in browser profiles"),
        (Logs, "Logs"),
        (Other, "Everything else"),
    ];

    public static StorageSizes Measure(string root)
    {
        var bytes = Order.ToDictionary(bucket => bucket.Key, _ => 0L, StringComparer.Ordinal);
        long messengerFree = 0, replicaFree = 0;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (Directory.Exists(full))
        {
            // Hidden and system files count too. A junction is not followed: what it points at is not kept here.
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint,
                ReturnSpecialDirectories = false,
            };
            try
            {
                foreach (var file in new DirectoryInfo(full).EnumerateFiles("*", options))
                {
                    long length;
                    try { length = file.Length; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                    var relative = Path.GetRelativePath(full, file.FullName);
                    var key = Classify(relative);
                    bytes[key] += length;
                    if (key == Messenger && Is(file.Name, "messages.db")) messengerFree += SqliteFileHeader.Reclaimable(file.FullName);
                    // The client modes' replica of a server's shared state is this PC's protected state there (ReplicatedStateStore), and compacts as state.db does.
                    if (key == State && Is(file.Name, "state.db") && !Is(relative, "state.db")) replicaFree += SqliteFileHeader.Reclaimable(file.FullName);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* What was listed before the folder went away still counts. */ }
        }
        var reclaimable = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            [State] = SqliteFileHeader.Reclaimable(Path.Combine(full, "state.db")) + replicaFree,
            [Media] = SqliteFileHeader.Reclaimable(Path.Combine(full, "media.db")),
            [Archive] = SqliteFileHeader.Reclaimable(Path.Combine(full, "archive.db")),
        };
        return new(Order.Select(bucket => new StorageBucket(bucket.Key, bucket.Name, bytes[bucket.Key], reclaimable.GetValueOrDefault(bucket.Key))).ToArray(),
            messengerFree);
    }

    /// <summary>Which bucket a file belongs to, by its path relative to the data root.</summary>
    public static string Classify(string relative)
    {
        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return Other;
        var name = parts[^1];
        if (parts.Length == 1)
        {
            if (IsDatabaseFile(name, "state.db")) return State;
            if (IsDatabaseFile(name, "media.db")) return Media;
            if (IsDatabaseFile(name, "saved-photos.db")) return SavedPhotos;
            if (IsDatabaseFile(name, "archive.db")) return Archive;
        }
        // The stills a client of a Message Link Server makes from videos (Server\video-stills.db, ClientVideoStills): pictures kept for quick display, as media.db's are, and
        // cleared with them.
        if (parts.Length == 2 && Is(parts[0], "Server") && IsDatabaseFile(name, ClientVideoStills.FileName)) return Media;
        // The client modes' replica of each server's shared state (Replica\<server id>\state.db) holds what state.db holds without a server.
        if (parts.Length == 3 && Is(parts[0], "Replica") && IsDatabaseFile(name, "state.db")) return State;
        // Messenger's helper keeps each account's history in its own folder; an older build kept one beside them.
        if (Is(parts[0], "Messenger") && IsDatabaseFile(name, "messages.db") &&
            ((parts.Length == 4 && Is(parts[1], "accounts")) || parts.Length == 2))
            return Messenger;
        // The persistent WebView2 profiles Google Messages and Google Voice sign in through, and the file naming
        // Google Messages' current one.
        if (parts.Length >= 3 && (Is(parts[0], "GoogleMessages") || Is(parts[0], "GoogleVoice")) && Is(parts[1], "WebViewProfiles")) return Profiles;
        if (parts.Length == 2 && Is(parts[0], "GoogleMessages") && Is(name, "browser-profile")) return Profiles;
        if (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".log.previous", StringComparison.OrdinalIgnoreCase)) return Logs;
        return Other;
    }

    /// <summary>
    /// Clear pictures: the picture cache (<c>media.db</c>) and the video stills a client of a Message Link Server made (<c>Server\video-stills.db</c>, null when there are none),
    /// each emptied inside its own gate. One that fails does not stop the other; the result says which failed, each by its exception's type only.
    /// </summary>
    public static async Task<PicturesCleared> ClearPicturesAsync(MediaDiskCache? media, MediaDiskCache? stills)
    {
        var (mediaEntries, mediaBytes, mediaFailure) = await ClearOneAsync(media);
        var (stillEntries, stillBytes, stillFailure) = await ClearOneAsync(stills);
        return new(mediaEntries, mediaBytes, stillEntries, stillBytes, mediaFailure, stillFailure);
    }

    private static async Task<(int Entries, long Bytes, string? Failure)> ClearOneAsync(MediaDiskCache? cache)
    {
        if (cache is null) return (0, 0, null);
        try
        {
            var (entries, bytes) = await cache.ClearAsync();
            return (entries, bytes, null);
        }
        catch (Exception e) { return (0, 0, e.GetType().Name); }
    }

    // The database and whatever SQLite keeps beside it under its name while it works: -journal, -wal and -shm.
    private static bool IsDatabaseFile(string name, string database) => name.StartsWith(database, StringComparison.OrdinalIgnoreCase);

    private static bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>What Clear pictures emptied: the picture cache's entries and bytes, the video stills', and the type of each store's failure, if it failed.</summary>
internal sealed record PicturesCleared(int MediaEntries, long MediaBytes, int StillEntries, long StillBytes, string? MediaFailure = null, string? StillFailure = null)
{
    public bool Failed => MediaFailure is not null || StillFailure is not null;

    /// <summary>The line app.log gets: counts and kilobytes, and which store failed by its exception's type; no names.</summary>
    public string LogLine(long ms) =>
        $"storage media {(Failed ? "clear failed" : "cleared")} entries={MediaEntries} kb={StorageSizes.Kb(MediaBytes)} stills={StillEntries} stills_kb={StorageSizes.Kb(StillBytes)}"
        + (MediaFailure is { } media ? $" media_reason={media}" : "") + (StillFailure is { } still ? $" stills_reason={still}" : "") + $" ms={ms}";
}
