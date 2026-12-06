using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Storage;

// A Google photo or video stays openable after the helper forgot its reference (a restart, or its map's clear-out): the
// search archive says which message it came from, the helper re-learns it from one page of that conversation, and the
// read is tried once more. Without that, a video the helper holds no reference for answers media_unavailable.
internal static class GoogleMediaRelearnChecks
{
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await SavedSourceAsync();
        await RelearnAsksOnlyWithARecordAsync();
        await DownloadRelearnsOnceAsync();
        await DownloadRefusesAChangedSizeAsync();
    }

    private static GoogleMedia Video(string id) => new(id, "clip.mp4", "video/mp4", 1000, 640, 480);

    // The archive keeps which message each attachment came from across a reopen, and the page that reads it again
    // starts at the next newer saved message of the same conversation, in the cursor shape the helper's history pages
    // use.
    private static async Task SavedSourceAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MessageLink-media-relearn-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "google-archive.db");
            var protector = new Protector();
            var archive = new GoogleArchive(new MessageArchive(path, protector));
            Check(await archive.LoadAsync("account"));
            archive.RememberMessages("account", [
                new("old", "chat", "p1", "", Now.AddDays(-5), "OUTGOING_COMPLETE", Media: [Video("video-id")]),
                new("newer", "chat", "p1", "Synthetic", Now.AddDays(-5).AddMinutes(3), "INCOMING_COMPLETE"),
                new("newest", "chat", "p1", "Synthetic", Now.AddDays(-1), "INCOMING_COMPLETE"),
                new("elsewhere", "other", "p1", "Synthetic", Now.AddDays(-5).AddMinutes(1), "INCOMING_COMPLETE"),
                new("head", "other", "p1", "", Now, "INCOMING_COMPLETE", Media: [Video("head-id")]),
                new("card", "other", "p1", "https://example.invalid", Now, "INCOMING_COMPLETE",
                    Media: [new GoogleMedia("link-preview:card", "Shared link", "image/jpeg", 0, 1, 1, Link: "https://example.invalid")])]);
            await archive.FlushAsync();

            var reopened = new GoogleArchive(new MessageArchive(path, protector));
            Check(await reopened.LoadAsync("account"));
            var source = reopened.MediaSource("video-id");
            Check(source is { ChatId: "chat", MessageId: "old", NewerId: "newer" } && source.NewerAt == Now.AddDays(-5).AddMinutes(3));
            var sent = JsonSerializer.SerializeToElement(source!.Parameters("video-id"));
            Check(sent.GetProperty("id").GetString() == "video-id" && sent.GetProperty("chatId").GetString() == "chat" &&
                sent.GetProperty("cursor").GetProperty("lastItemID").GetString() == "newer" &&
                sent.GetProperty("cursor").GetProperty("lastItemTimestamp").GetInt64() == Now.AddDays(-5).AddMinutes(3).ToUnixTimeMilliseconds());
            Check(sent.GetProperty("messageId").GetString() == "old" && sent.GetProperty("anchor").GetString() == "newer");
            // The newest saved message of its conversation: not the newest page, which misses it once Google holds a
            // page of newer messages, but a page anchored a millisecond after the message itself, which the helper
            // checks holds it.
            var head = reopened.MediaSource("head-id");
            var headSent = JsonSerializer.SerializeToElement(head!.Parameters("head-id"));
            Check(head is { ChatId: "other", MessageId: "head", NewerId: null } && headSent.GetProperty("cursor").ValueKind == JsonValueKind.Object
                && headSent.GetProperty("cursor").GetProperty("lastItemID").GetString() == "head"
                && headSent.GetProperty("cursor").GetProperty("lastItemTimestamp").GetInt64() == Now.ToUnixTimeMilliseconds() + 1
                && headSent.GetProperty("messageId").GetString() == "head" && headSent.GetProperty("anchor").GetString() == "self");
            // A link card never came through the phone, and an unknown id has nothing saved.
            Check(reopened.MediaSource("link-preview:card") is null && reopened.MediaSource("never-seen") is null);
            await reopened.ResetAsync("account");
            Check(reopened.MediaSource("video-id") is null);
            Console.WriteLine("PASS The search archive keeps which Google message each photo or video came from, and the page that reads it again");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in Directory.GetFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    // An attachment with nothing saved asks the helper nothing; one with a record asks once, and only "found" is a
    // reason to read it again.
    private static async Task RelearnAsksOnlyWithARecordAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MessageLink-media-relearn-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var archive = new GoogleArchive(new MessageArchive(Path.Combine(directory, "google-archive.db"), new Protector()));
            Check(await archive.LoadAsync("account"));
            archive.RememberMessages("account", [new("old", "chat", "p1", "", Now.AddDays(-5), "OUTGOING_COMPLETE", Media: [Video("video-id")])]);
            var asked = new List<JsonElement>();
            Func<object, CancellationToken, Task<JsonElement>> answering(string outcome) => (parameters, _) =>
            {
                asked.Add(JsonSerializer.SerializeToElement(parameters));
                return Task.FromResult(JsonSerializer.SerializeToElement(new { outcome }));
            };
            Check(!await GoogleMessagesBackend.RelearnMediaAsync(archive, "never-seen", answering("found"), CancellationToken.None) && asked.Count == 0);
            Check(!await GoogleMessagesBackend.RelearnMediaAsync(archive, "video-id", null, CancellationToken.None) && asked.Count == 0);
            Check(await GoogleMessagesBackend.RelearnMediaAsync(archive, "video-id", answering("found"), CancellationToken.None) && asked.Count == 1 &&
                asked[0].GetProperty("chatId").GetString() == "chat" && asked[0].GetProperty("id").GetString() == "video-id");
            foreach (var outcome in new[] { "missing", "missed", "limited", "known", "something-else" })
                Check(!await GoogleMessagesBackend.RelearnMediaAsync(archive, "video-id", answering(outcome), CancellationToken.None));
            // A helper that fails the read (an older one without the method, or the phone not answering) is no record
            // found.
            Check(!await GoogleMessagesBackend.RelearnMediaAsync(archive, "video-id", (_, _) => throw new InvalidOperationException("unsupported_method"), CancellationToken.None));
            Console.WriteLine("PASS A Google attachment is re-learned only when the archive saved its message, and only a found one is read again");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in Directory.GetFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    // The download re-learns once on a first media_unavailable and reads again; never twice, never mid-file, and a
    // re-learn that finds nothing still answers media_unavailable.
    private static async Task DownloadRelearnsOnceAsync()
    {
        var attachment = new MessageAttachment("clip.mp4", "video", "video/mp4", 3, false, false, false, "google-media:video-id");
        var whole = JsonSerializer.SerializeToElement(new { data = Convert.ToBase64String([1, 2, 3]), total = 3, next = 3 });
        Exception Unavailable() => new InvalidOperationException("media_unavailable");

        // Forgotten, re-learned, then read.
        var reads = 0; var relearns = 0;
        using (var into = new MemoryStream())
        {
            await GoogleMediaBackend.DownloadAsync(attachment, into,
                (parameters, _) => ++reads == 1 ? Task.FromException<JsonElement>(Unavailable()) : Task.FromResult(whole),
                _ => { relearns++; return Task.FromResult(true); }, CancellationToken.None);
            Check(reads == 2 && relearns == 1 && into.ToArray() is [1, 2, 3]);
        }
        // A received video of 60 MB is read, not refused over a 50 MB cap before anything is asked; one over the 100
        // MB Google sends is not.
        reads = 0;
        using (var into = new MemoryStream())
        {
            await GoogleMediaBackend.DownloadAsync(attachment with { Size = 60L * 1024 * 1024 }, into, (_, _) => { reads++; return Task.FromResult(whole); }, _ => Task.FromResult(false), CancellationToken.None);
            Check(reads == 1 && into.ToArray() is [1, 2, 3]);
        }
        reads = 0;
        var tooLarge = await Catch(() => GoogleMediaBackend.DownloadAsync(attachment with { Size = GoogleMediaBackend.DownloadLimit + 1L }, Stream.Null,
            (_, _) => { reads++; return Task.FromResult(whole); }, _ => Task.FromResult(false), CancellationToken.None));
        Check(tooLarge is BackendException { Failure: BackendFailure.Unsupported } && reads == 0 && GoogleMediaBackend.DownloadLimit == 100 * 1024 * 1024);
        // Nothing found: the first answer stands, read once.
        reads = 0; relearns = 0;
        var failure = await Catch(() => GoogleMediaBackend.DownloadAsync(attachment, Stream.Null,
            (_, _) => { reads++; return Task.FromException<JsonElement>(Unavailable()); },
            _ => { relearns++; return Task.FromResult(false); }, CancellationToken.None));
        Check(failure is InvalidOperationException { Message: "media_unavailable" } && reads == 1 && relearns == 1);
        // Found but still unavailable: one more read, no second re-learn.
        reads = 0; relearns = 0;
        failure = await Catch(() => GoogleMediaBackend.DownloadAsync(attachment, Stream.Null,
            (_, _) => { reads++; return Task.FromException<JsonElement>(Unavailable()); },
            _ => { relearns++; return Task.FromResult(true); }, CancellationToken.None));
        Check(failure is InvalidOperationException { Message: "media_unavailable" } && reads == 2 && relearns == 1);
        // Mid-file, the reference was held: that is the download failing, not a reference to re-learn.
        reads = 0; relearns = 0;
        var half = JsonSerializer.SerializeToElement(new { data = Convert.ToBase64String([1]), total = 3, next = 1 });
        failure = await Catch(() => GoogleMediaBackend.DownloadAsync(attachment, Stream.Null,
            (_, _) => ++reads == 1 ? Task.FromResult(half) : Task.FromException<JsonElement>(Unavailable()),
            _ => { relearns++; return Task.FromResult(true); }, CancellationToken.None));
        Check(failure is InvalidOperationException { Message: "media_unavailable" } && reads == 2 && relearns == 0);
        // Any other failure is not a forgotten reference.
        reads = 0; relearns = 0;
        failure = await Catch(() => GoogleMediaBackend.DownloadAsync(attachment, Stream.Null,
            (_, _) => { reads++; return Task.FromException<JsonElement>(new InvalidOperationException("pairing_required")); },
            _ => { relearns++; return Task.FromResult(true); }, CancellationToken.None));
        Check(failure is InvalidOperationException { Message: "pairing_required" } && reads == 1 && relearns == 0);
        // An empty answer is a failure, never a zero-byte photo to cache (a photo sent from the PC can read back
        // empty).
        var empty = JsonSerializer.SerializeToElement(new { data = "", total = 0, next = 0 });
        failure = await Catch(() => GoogleMediaBackend.DownloadAsync(attachment, Stream.Null,
            (_, _) => Task.FromResult(empty), _ => Task.FromResult(false), CancellationToken.None));
        Check(failure is BackendException { Failure: BackendFailure.Unavailable });
        Console.WriteLine("PASS A forgotten Google photo or video is re-learned once and read again; nothing else re-learns");
    }

    // A file whose size changes partway would be stitched together from two downloads, so it is refused, as every
    // other service's is.
    private static async Task DownloadRefusesAChangedSizeAsync()
    {
        var attachment = new MessageAttachment("photo.jpg", "image", "image/jpeg", 3, false, false, false, "google-media:photo-id");
        JsonElement Chunk(byte[] data, int total, int next) => JsonSerializer.SerializeToElement(new { data = Convert.ToBase64String(data), total, next });
        JsonElement[] answers = [Chunk([1], 3, 1), Chunk([2, 3], 4, 3), Chunk([4], 4, 4)];
        var reads = 0;
        using var into = new MemoryStream();
        var failure = await Catch(() => GoogleMediaBackend.DownloadAsync(attachment, into,
            (_, _) => Task.FromResult(answers[Math.Min(reads++, answers.Length - 1)]), _ => Task.FromResult(false), CancellationToken.None));
        Check(failure is IOException { Message: "Invalid media chunk." } && reads == 2);
        Console.WriteLine("PASS A Google photo whose size changes partway through its download is refused");
    }

    private static async Task<Exception?> Catch(Func<Task> run)
    {
        try { await run(); return null; }
        catch (Exception ex) { return ex; }
    }

    private static void Check(bool value, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Google media relearn assertion failed at line {line}");
    }

    private sealed class Protector : IStateProtector
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public Task<byte[]> ProtectAsync(byte[] value)
        {
            var output = new byte[value.Length + 28]; RandomNumberGenerator.Fill(output.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16); aes.Encrypt(output.AsSpan(0, 12), value, output.AsSpan(28), output.AsSpan(12, 16)); return Task.FromResult(output);
        }
        public Task<byte[]> UnprotectAsync(byte[] value)
        {
            var output = new byte[value.Length - 28]; using var aes = new AesGcm(key, 16);
            aes.Decrypt(value.AsSpan(0, 12), value.AsSpan(28), value.AsSpan(12, 16), output); return Task.FromResult(output);
        }
    }
}
