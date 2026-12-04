using System.Runtime.CompilerServices;
using System.Text;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

// Saved Messages keep the original photos (SavedPhotos, SavedPhotoStore): kept once through the media reader as opening
// would read them, protected on disk, outside the media cache, within a budget that takes the oldest saved first, let
// go on unsave unless another saved message shows the photo, cleared without unsaving, and taken by an account's
// sign-out. Temporary folders and a synthetic reader only.
internal static class SavedPhotoChecks
{
    private const string Scope = "verified-owner";

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messagelink-saved-photos-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Eligibility();
            await RetentionAsync(root);
            await BudgetAsync(root);
            await FailureAndUnsaveInFlightAsync(root);
            await SignOutAndClearAsync(root);
            await ApartFromCacheAsync(root);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch (Exception) { } }
    }

    // Photos only, whole and identified: never a card's picture, a sticker, a GIF, a video, or a Google photo the phone
    // has not downloaded in full. Keys are one-way and the same for the same photo wherever it is shown.
    private static void Eligibility()
    {
        Check(SavedPhotos.Keeps(Photo("p1")));
        Check(SavedPhotos.Keeps(new("x.png", "file", "image/png", 10, false, false, false, SourceUrl: "source-only")));
        foreach (var refused in new[]
        {
            Photo("card") with { Link = "https://example.test/" }, Photo("sticker") with { IsSticker = true },
            Photo("gif") with { IsGif = true }, Photo("reel") with { Play = true }, Photo("preview") with { Availability = "preview" },
            Photo("downloading") with { Availability = "downloading" }, new MessageAttachment("v.mp4", "video", "video/mp4", 10, false, false, false, Id: "v"),
            new MessageAttachment("none.jpg", "img", "image/jpeg", 10, false, false, false),
        })
            Check(!SavedPhotos.Keeps(refused));
        Check(SavedPhotos.PhotoKey(Photo("p1")) == SavedPhotos.PhotoKey(Photo("p1") with { Name = "renamed", SourceUrl = "changed" }));
        Check(SavedPhotos.PhotoKey(Photo("p1")) != SavedPhotos.PhotoKey(Photo("p2")));
        Check(!SavedPhotos.PhotoKey(Photo("p1")).Contains("p1", StringComparison.Ordinal) && SavedPhotos.PhotoKey(Photo("p1")).Length == 64);
        Check(SavedPhotos.Reference("a", "chat", "m") != SavedPhotos.Reference("b", "chat", "m"));
        Console.WriteLine("PASS Saved photos: only whole, identified photos are kept, under one-way keys that follow the photo");
    }

    // Saving keeps each photo once, read full size through the media reader; the bytes come back exactly and nothing
    // readable is on disk; saving again, or another saved message showing the same photo, reads nothing more; unsaving
    // lets go only what no other saved message shows.
    private static async Task RetentionAsync(string root)
    {
        var path = Path.Combine(root, "retention", "saved-photos.db");
        var (photos, reader, logs) = Make(path);
        var bookmarks = new SavedMessages(new SqlitePrivateStateStore(Path.Combine(root, "retention", "state.db"), new Protector()), photos: photos);
        var chat = Chat("messenger:synthetic-thread");
        var first = Message(chat.Id, "m1", Photo("p1"), Photo("p2"), Photo("card") with { Link = "https://example.test/" },
            Photo("gif") with { IsGif = true }, Photo("p1"));
        await bookmarks.SaveAsync(Scope, chat, first);
        await photos.WhenIdleAsync();
        Check(reader.Reads.Order().SequenceEqual(["p1:full", "p2:full"]));
        Check((await photos.ReadAsync(Photo("p1")))?.SequenceEqual(Bytes("p1")) == true);
        Check((await photos.ReadAsync(Photo("p2") with { SourceUrl = "a later address" }))?.SequenceEqual(Bytes("p2")) == true);
        Check(await photos.ReadAsync(Photo("card") with { Link = "https://example.test/" }) is null);
        Check(await photos.UsageAsync() is { Photos: 2 });
        Check(logs.Contains("saved photos kept outcome=done photos=2 held=0 failed=0 kb=0"));
        var disk = Encoding.Latin1.GetString(File.ReadAllBytes(path));
        foreach (var plain in new[] { "PHOTO-BYTES-p1", "PHOTO-BYTES-p2", chat.Id, "synthetic-thread", Scope })
            Check(!disk.Contains(plain, StringComparison.Ordinal));
        // Kept apart from the media cache: its own file, sized on its own line in Storage.
        Check(StorageUsage.Classify("saved-photos.db") == StorageUsage.SavedPhotos && StorageUsage.Classify("saved-photos.db-journal") == StorageUsage.SavedPhotos);

        await bookmarks.SaveAsync(Scope, chat, first);
        await photos.WhenIdleAsync();
        Check(reader.Reads.Count == 2);
        var second = Message(chat.Id, "m2", Photo("p1"));
        await bookmarks.SaveAsync(Scope, chat, second);
        await photos.WhenIdleAsync();
        Check(reader.Reads.Count == 2 && logs.Contains("saved photos kept outcome=done photos=0 held=1 failed=0 kb=0"));

        await bookmarks.RemoveAsync(Scope, chat.Id, first.Id);
        Check(await photos.HoldsAsync(Photo("p1")) && !await photos.HoldsAsync(Photo("p2")));
        Check(await photos.UsageAsync() is { Photos: 1 } && logs.Contains("saved photos released photos=1 kb=0"));
        await bookmarks.RemoveAsync(Scope, chat.Id, second.Id);
        Check(!await photos.HoldsAsync(Photo("p1")) && await photos.UsageAsync() is { Photos: 0, Bytes: 0 });

        // A reminder that saves a message keeps its photos as saving does; ending it does not let them go.
        var reminded = Message(chat.Id, "m3", Photo("p3"));
        await bookmarks.SetReminderAsync(Scope, chat, reminded, DateTimeOffset.UtcNow.AddHours(1));
        await photos.WhenIdleAsync();
        await bookmarks.SetReminderAsync(Scope, chat, reminded, null);
        Check(await photos.HoldsAsync(Photo("p3")) && reader.Reads.Count == 3);

        // A restart finds what was kept.
        var reopened = new SavedPhotos(new SavedPhotoStore(path, new Protector()), () => null);
        Check((await reopened.ReadAsync(Photo("p3")))?.SequenceEqual(Bytes("p3")) == true);
        Console.WriteLine("PASS Saved photos: saving keeps each photo once, protected and apart from the cache; a shared photo outlives one unsave");
    }

    // Over budget, the photos saved longest ago go first, with a fixed-word line; the one just kept never does, and a
    // photo larger than the whole budget is not kept.
    private static async Task BudgetAsync(string root)
    {
        var path = Path.Combine(root, "budget", "saved-photos.db");
        var (photos, reader, logs) = Make(path, capacity: 3 * 1000);
        reader.Size = 1000;
        var chat = Chat("google-direct:12");
        var bookmarks = new SavedMessages(new SqlitePrivateStateStore(Path.Combine(root, "budget", "state.db"), new Protector()), photos: photos);
        foreach (var id in new[] { "b1", "b2", "b3" })
        {
            await bookmarks.SaveAsync(Scope, chat, Message(chat.Id, "m-" + id, Photo(id)));
            await photos.WhenIdleAsync();
            // Fixed: eviction goes by save time on the real clock, so each save has to be stamped later than the last.
            await Task.Delay(5);
        }
        Check(await photos.UsageAsync() is { Photos: 3, Bytes: 3000 });
        await bookmarks.SaveAsync(Scope, chat, Message(chat.Id, "m-b4", Photo("b4")));
        await photos.WhenIdleAsync();
        Check(!await photos.HoldsAsync(Photo("b1")) && await photos.HoldsAsync(Photo("b2")) && await photos.HoldsAsync(Photo("b4")));
        Check(await photos.UsageAsync() is { Photos: 3, Bytes: 3000 });
        Check(logs.Contains("saved photos evicted reason=budget photos=1 kb=0"));
        // Saving b2 again (another message showing it) makes it the newest, so b3 goes next.
        await bookmarks.SaveAsync(Scope, chat, Message(chat.Id, "m-b2-again", Photo("b2")));
        await photos.WhenIdleAsync();
        // Fixed: eviction goes by save time on the real clock, so each save has to be stamped later than the last.
        await Task.Delay(5);
        await bookmarks.SaveAsync(Scope, chat, Message(chat.Id, "m-b5", Photo("b5")));
        await photos.WhenIdleAsync();
        Check(!await photos.HoldsAsync(Photo("b3")) && await photos.HoldsAsync(Photo("b2")));
        reader.Size = 4000;
        await bookmarks.SaveAsync(Scope, chat, Message(chat.Id, "m-huge", Photo("huge")));
        await photos.WhenIdleAsync();
        Check(!await photos.HoldsAsync(Photo("huge")) && await photos.UsageAsync() is { Photos: 3 } &&
            logs.Contains("saved photos kept outcome=done photos=0 held=0 failed=1 kb=0"));
        Check(SavedPhotoStore.DefaultCapacity == 1024L * 1024 * 1024);
        Console.WriteLine("PASS Saved photos: the 1 GB budget takes the photos saved longest ago first and logs it in fixed words");
    }

    // A photo that cannot be read is tried once and nothing is kept; an unsave while its photo is still being read
    // keeps nothing either.
    private static async Task FailureAndUnsaveInFlightAsync(string root)
    {
        var path = Path.Combine(root, "inflight", "saved-photos.db");
        var (photos, reader, logs) = Make(path);
        var chat = Chat("messenger:synthetic-thread");
        var bookmarks = new SavedMessages(new SqlitePrivateStateStore(Path.Combine(root, "inflight", "state.db"), new Protector()), photos: photos);
        reader.Fail = true;
        await bookmarks.SaveAsync(Scope, chat, Message(chat.Id, "m-fail", Photo("f1")));
        await photos.WhenIdleAsync();
        Check(reader.Reads.Count == 1 && !await photos.HoldsAsync(Photo("f1")) && logs.Contains("saved photos kept outcome=done photos=0 held=0 failed=1 kb=0"));
        reader.Fail = false;

        reader.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await bookmarks.SaveAsync(Scope, chat, Message(chat.Id, "m-slow", Photo("slow")));
        await Until(() => reader.Reads.Count >= 2, "the slow photo being read again");
        await bookmarks.RemoveAsync(Scope, chat.Id, "m-slow");
        reader.Gate.TrySetResult();
        await photos.WhenIdleAsync();
        Check(reader.Reads.Count == 2 && !await photos.HoldsAsync(Photo("slow")) && await photos.UsageAsync() is { Photos: 0 });
        Check(logs.Any(line => line.StartsWith("saved photos kept outcome=stopped photos=0", StringComparison.Ordinal)));
        Console.WriteLine("PASS Saved photos: a failed read is tried once, and an unsave while a photo is read keeps nothing");
    }

    // An account signing out takes the copies of its own conversations' saved messages and no other's; Clear saved
    // photos takes them all and unsaves nothing.
    private static async Task SignOutAndClearAsync(string root)
    {
        var path = Path.Combine(root, "signout", "saved-photos.db");
        var (photos, _, logs) = Make(path);
        var bookmarks = new SavedMessages(new SqlitePrivateStateStore(Path.Combine(root, "signout", "state.db"), new Protector()), photos: photos);
        var messenger = Chat("messenger:synthetic-thread");
        var voice = Chat("gvoice:account-one:thread");
        var otherVoice = Chat("gvoice:account-two:thread");
        await bookmarks.SaveAsync(Scope, messenger, Message(messenger.Id, "m1", Photo("s1"), Photo("shared")));
        await bookmarks.SaveAsync(Scope, voice, Message(voice.Id, "v1", Photo("s2")));
        await bookmarks.SaveAsync(Scope, otherVoice, Message(otherVoice.Id, "v2", Photo("s3"), Photo("shared")));
        await photos.WhenIdleAsync();
        Check(await photos.UsageAsync() is { Photos: 4 });

        var change = await photos.ForgetAsync("messenger:", "signed_out");
        Check(change.Photos == 1 && change.References == 2);
        Check(!await photos.HoldsAsync(Photo("s1")) && await photos.HoldsAsync(Photo("shared")) && await photos.HoldsAsync(Photo("s2")));
        Check(logs.Contains("saved photos forgotten reason=signed_out photos=1 kb=0"));
        await photos.ForgetAsync("gvoice:account-one:", "signed_out");
        Check(!await photos.HoldsAsync(Photo("s2")) && await photos.HoldsAsync(Photo("s3")));
        Check((await bookmarks.ListAsync([Scope])).Count == 3);

        var cleared = await photos.ClearAsync();
        Check(cleared.Photos == 2 && await photos.UsageAsync() is { Photos: 0, Bytes: 0 } && !await photos.HoldsAsync(Photo("s3")));
        Check((await bookmarks.ListAsync([Scope])).Count == 3);
        Check(await new SavedPhotoStore(Path.Combine(root, "signout", "never.db"), new Protector()).ClearAsync() == SavedPhotoChange.None);
        Check(!File.Exists(Path.Combine(root, "signout", "never.db")));
        Console.WriteLine("PASS Saved photos: a sign-out takes only its own account's copies, and clearing them unsaves nothing");
    }

    // The media cache's own clearing never reaches them: Clear pictures empties media.db and the kept photo still
    // reads.
    private static async Task ApartFromCacheAsync(string root)
    {
        var directory = Path.Combine(root, "apart");
        var (photos, _, _) = Make(Path.Combine(directory, "saved-photos.db"));
        var cache = new MediaDiskCache(Path.Combine(directory, "media.db"), new Protector());
        await cache.WriteAsync("profile", "a1", Bytes("a1"), TimeSpan.FromDays(30));
        var bookmarks = new SavedMessages(new SqlitePrivateStateStore(Path.Combine(directory, "state.db"), new Protector()), photos: photos);
        var chat = Chat("google-direct:7");
        await bookmarks.SaveAsync(Scope, chat, Message(chat.Id, "m", Photo("a1")));
        await photos.WhenIdleAsync();
        Check((await cache.ClearAsync()).Entries == 1);
        Check((await photos.ReadAsync(Photo("a1")))?.SequenceEqual(Bytes("a1")) == true);
        Console.WriteLine("PASS Saved photos: clearing the picture cache leaves the kept originals");
    }

    private static (SavedPhotos Photos, Reader Reader, List<string> Logs) Make(string path, long capacity = SavedPhotoStore.DefaultCapacity)
    {
        var logs = new List<string>();
        var reader = new Reader();
        var photos = new SavedPhotos(new SavedPhotoStore(path, new Protector(), capacity), () => reader, line => { lock (logs) logs.Add(line); });
        return (photos, reader, logs);
    }

    private static MessageAttachment Photo(string id) => new(id + ".jpg", "img", "image/jpeg", 100, false, false, false, Id: id, SourceUrl: "src-" + id);
    private static byte[] Bytes(string id) => Encoding.UTF8.GetBytes("PHOTO-BYTES-" + id);

    private static ChatSummary Chat(string id) => new(id, "account", "Synthetic person", "Network", "single", DateTimeOffset.UtcNow, 0,
        false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 1);

    private static ChatMessage Message(string chat, string id, params MessageAttachment[] attachments) =>
        new(id, chat, "sender", "Sender", DateTimeOffset.UtcNow, id, null, "text", false, false, false, null, null, attachments, [],
            new(null, null, null, null, new Dictionary<string, bool?>()));

    // Hands back each photo's own bytes (or Size bytes of filler), counting every read; can fail, or wait to be let go.
    private sealed class Reader : IMediaReader
    {
        public readonly List<string> Reads = [];
        public bool Fail;
        public int Size;
        public TaskCompletionSource? Gate;
        public async Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        {
            lock (Reads) Reads.Add(attachment.Id + (inline ? ":inline" : ":full"));
            if (Gate is { } gate) await gate.Task.WaitAsync(cancellationToken);
            if (Fail) throw new IOException("synthetic failure");
            return Size > 0 ? new byte[Size] : Bytes(attachment.Id!);
        }
    }

    // Seals by flipping bits: the same length out as in, which the budget's arithmetic above relies on.
    private sealed class Protector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(Xor(value));
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(Xor(value));
        private static byte[] Xor(byte[] value) => value.Select(b => (byte)(b ^ 0x5A)).ToArray();
    }

    private static void Check(bool value, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Saved photo assertion failed at SavedPhotoChecks.cs:{line}");
    }
}
