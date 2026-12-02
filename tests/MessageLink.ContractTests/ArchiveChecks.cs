using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;
using MessageLink.App.Services.GoogleMessages;
using Kind = MessageLink.Storage.MessageArchive.Kind;

internal static class ArchiveChecks
{
    public static async Task RunAsync()
    {
        var count = 0;
        var directory = Path.Combine(Path.GetTempPath(), "MessageLink-archive-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "archive.db");
        try
        {
            var protector = new Protector();
            var archive = new MessageArchive(path, protector);
            await archive.UpsertAsync("profile-a", [new(Kind.Message, "native-message-1", Encoding.UTF8.GetBytes("private archived text")),
                new(Kind.Chat, "native-chat-1", Encoding.UTF8.GetBytes("chat title"))]);
            archive = new MessageArchive(path, protector);
            Check(Encoding.UTF8.GetString((await archive.ReadAsync("profile-a", Kind.Message, "native-message-1"))!) == "private archived text");
            Check((await archive.ReadAllAsync("profile-a", Kind.Message)).Count == 1 && (await archive.ReadAllAsync("profile-a", Kind.Chat)).Count == 1);
            Check(await archive.ReadAsync("profile-b", Kind.Message, "native-message-1") is null && (await archive.ReadAllAsync("profile-b", Kind.Message)).Count == 0);
            var raw = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path));
            Check(!raw.Contains("private archived text") && !raw.Contains("native-message-1") && !raw.Contains("native-chat-1") && !raw.Contains("profile-a"));
            Pass("records persist encrypted with hashed identities and isolated profiles");

            await archive.UpsertAsync("profile-a", [new(Kind.Message, "native-message-1", Encoding.UTF8.GetBytes("edited"))]);
            Check(Encoding.UTF8.GetString((await archive.ReadAsync("profile-a", Kind.Message, "native-message-1"))!) == "edited" &&
                (await archive.ReadAllAsync("profile-a", Kind.Message)).Count == 1);
            await archive.DeleteAsync("profile-a", Kind.Message, ["native-message-1"]);
            Check(await archive.ReadAsync("profile-a", Kind.Message, "native-message-1") is null);
            Pass("upsert replaces and delete removes by native identity");

            await archive.UpsertAsync("profile-a", [new(Kind.Message, "x", "one"u8.ToArray()), new(Kind.Message, "y", "two"u8.ToArray())]);
            using (var db = Db(path))
            {
                using var command = db.CreateCommand();
                command.CommandText = "SELECT id, payload FROM records WHERE kind=2 ORDER BY id";
                var rows = new List<(string Id, byte[] Payload)>();
                using (var reader = command.ExecuteReader()) while (reader.Read()) rows.Add((reader.GetString(0), (byte[])reader[1]));
                Check(rows.Count == 2);
                command.CommandText = "UPDATE records SET payload=$payload WHERE id=$id";
                command.Parameters.AddWithValue("$payload", rows[1].Payload); command.Parameters.AddWithValue("$id", rows[0].Id); command.ExecuteNonQuery();
                command.Parameters.Clear();
                command.Parameters.AddWithValue("$payload", rows[0].Payload); command.Parameters.AddWithValue("$id", rows[1].Id); command.ExecuteNonQuery();
            }
            Check(await archive.ReadAsync("profile-a", Kind.Message, "x") is null && await archive.ReadAsync("profile-a", Kind.Message, "y") is null);
            Check((await archive.ReadAllAsync("profile-a", Kind.Message)).Count == 0);
            Pass("swapped or tampered rows are rejected as misses");

            using (var db = Db(path)) { using var command = db.CreateCommand(); command.CommandText = "UPDATE meta SET key=zeroblob(40)"; command.ExecuteNonQuery(); }
            archive = new MessageArchive(path, protector);
            Check((await archive.ReadAllAsync("profile-a", Kind.Chat)).Count == 0);
            await archive.UpsertAsync("profile-a", [new(Kind.Chat, "c", "fresh"u8.ToArray())]);
            Check(Encoding.UTF8.GetString((await archive.ReadAsync("profile-a", Kind.Chat, "c"))!) == "fresh");
            Pass("unreadable key starts a fresh profile archive");

            await archive.ClearAsync("profile-a");
            Check(await archive.ReadAsync("profile-a", Kind.Chat, "c") is null);
            Pass("clear removes profile records and key");

            using (var db = Db(path)) { using var command = db.CreateCommand(); command.CommandText = "PRAGMA user_version=99"; command.ExecuteNonQuery(); }
            try { await new MessageArchive(path, protector).ReadAllAsync("profile-a", Kind.Chat); throw new Exception("Expected future version rejection"); }
            catch (InvalidDataException) { }
            Pass("newer archive schema rejected");

            var streamingPath = Path.Combine(directory, "streaming.db");
            var streaming = new MessageArchive(streamingPath, protector);
            await streaming.UpsertAsync("stream", Enumerable.Range(0, 301)
                .Select(i => new MessageArchive.Entry(Kind.Message, i.ToString(), Encoding.UTF8.GetBytes(i.ToString()))).ToArray());
            await streaming.UpsertAsync("other", [new(Kind.Message, "foreign", "other profile"u8.ToArray())]);
            await streaming.UpsertAsync("stream", [new(Kind.Chat, "chat", "other kind"u8.ToArray())]);
            var streamed = new List<string>();
            var batches = 0;
            await foreach (var batch in streaming.ReadBatchesAsync("stream", Kind.Message))
            {
                Check(batch.Count is > 0 and <= 128);
                streamed.AddRange(batch.Select(Encoding.UTF8.GetString));
                if (++batches == 1)
                    await streaming.UpsertAsync("stream", [new(Kind.Message, "late", "late"u8.ToArray())]).WaitAsync(TimeSpan.FromSeconds(5));
            }
            Check(batches == 3 && streamed.Count == 302 && streamed.Distinct().Count() == 302 && streamed.Contains("late"));
            using (var db = Db(streamingPath))
            {
                using var command = db.CreateCommand();
                command.CommandText = "UPDATE records SET payload=zeroblob(32) WHERE rowid<=128";
                command.ExecuteNonQuery();
            }
            streamed.Clear();
            await foreach (var batch in streaming.ReadBatchesAsync("stream", Kind.Message)) streamed.AddRange(batch.Select(Encoding.UTF8.GetString));
            Check(streamed.Count == 174); // An entirely corrupt first batch still advances.
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                try { await foreach (var _ in streaming.ReadBatchesAsync("stream", Kind.Message, cancelled.Token)) { } throw new Exception("Expected cancellation"); }
                catch (OperationCanceledException) { }
            }
            Check(await streaming.ReadAsync("stream", Kind.Message, "late") is not null);
            Pass("bounded archive batches preserve profile/kind isolation, skip corrupt batches, permit writes while yielded and release on cancellation");

            var index = new TextSearchIndex();
            index.Set("1", "Dinner at the Café Restaurant tonight?");
            index.Set("2", "Call me at 202-555-0100");
            index.Set("3", "restroom break");
            Check(index.Query("rest caf").SequenceEqual(["1"]));
            Check(index.Query("REST").Order().SequenceEqual(["1", "3"]));
            Check(index.Query("cafe").SequenceEqual(["1"]) && index.Query("0100").SequenceEqual(["2"]));
            Check(index.Query("tonight dinner").Count == 1 && index.Query("tonight restroom").Count == 0 && index.Query("  ").Count == 0);
            index.Set("1", "Dinner at the Café Restaurant tonight?");
            index.Set("3", "coffee later");
            Check(index.Query("rest").SequenceEqual(["1"]) && index.Query("coffee").SequenceEqual(["3"]));
            index.Remove("2");
            Check(index.Query("555").Count == 0 && index.Count == 2);
            Pass("word-prefix index ignores case and accents, requires all words, replaces and removes documents");

            var now = DateTimeOffset.UtcNow;
            var googlePath = Path.Combine(directory, "google-archive.db");
            var google = new GoogleArchive(new MessageArchive(googlePath, protector));
            Check(await google.LoadAsync("account-1"));
            var chat = new GoogleChat("c1", "Alex", [], "", now, false, false);
            google.RememberChats("account-1", [chat, chat with { Id = "c2", Title = "Sam" }]);
            google.RememberMessages("account-1", [
                new("m1", "c1", "p", "Lunch at noon?", now.AddDays(-400), "INCOMING_COMPLETE"),
                new("m2", "c2", "p", "lunch tomorrow", now.AddDays(-1), "INCOMING_COMPLETE"),
                new("m3", "c1", "p", "lunch deleted", now, "INCOMING_DELETED")]);
            Check(google.Search("lunch").Select(h => h.MessageId).SequenceEqual(["m2", "m1"]));
            Check(google.Search("lunch", "c1").Select(h => h.MessageId).SequenceEqual(["m1"]));
            Check((await google.ReadMessageAsync("account-1", "m1", default))?.Text == "Lunch at noon?");
            var attachmentOnly = new GoogleMessage("media-only", "c1", "p", "", now, "INCOMING_COMPLETE",
                Media: [new GoogleMedia("picture", "", "image/jpeg", 1, 100, 100, Caption: "Synthetic birthday")]);
            google.RememberMessages("account-1", [attachmentOnly]);
            Check(google.Search("", filters: new(Content: SearchContent.Photos)).Single().MessageId == "media-only");
            Check(google.Search("birth", filters: new(Content: SearchContent.Photos)).Single().MessageId == "media-only");
            Check(google.Search("", filters: new(Content: SearchContent.Videos)).Count == 0);
            Check(google.Search("", filters: new(Through: DateOnly.FromDateTime(now.LocalDateTime).AddDays(-1), Content: SearchContent.Photos)).Count == 0);
            google.RememberMessages("account-1", [attachmentOnly with { Status = "INCOMING_DELETED" }]);
            Check(google.Search("", filters: new(Content: SearchContent.Photos)).Count == 0);
            Pass("protected archive finds attachment-only photos and captions with date/type metadata and excludes removed media");
            google.SaveContacts("account-1", [new("+12025550100", "Alex Smith", "+12025550100")]);
            google.SetCrawlState("account-1", new("c1", "{\"lastItemID\":\"m1\"}", true, 2, 2, now));
            google.RememberMessages("account-2", [new("x", "c1", "p", "lunch other account", now, "INCOMING_COMPLETE")]);
            await google.FlushAsync();
            var reopened = new GoogleArchive(new MessageArchive(googlePath, protector));
            Check(await reopened.LoadAsync("account-1"));
            Check(reopened.Search("lunch").Select(h => h.MessageId).SequenceEqual(["m2", "m1"]) && reopened.MessageCount == 2);
            Check(reopened.Chat("c2")?.Title == "Sam" && reopened.Contacts?.Contacts.Single().Name == "Alex Smith");
            Check(reopened.CrawlState("c1") is { Done: true, Fetched: 2 } && reopened.Contains("m3") && !reopened.Contains("x"));
            var crawl = new GoogleCrawlState("c", "oldest", true, 10, 10, now, NewestBoundary: "old-head");
            var partial = GoogleCrawlProgress.CatchUp(crawl, now.AddMinutes(5), ["new-head", "foreground-cached"], null, "page-2");
            Check(!partial.Complete && partial.State.CatchUpCursor == "page-2" && partial.State.UpdatedAt == now);
            var complete = GoogleCrawlProgress.CatchUp(partial.State, now.AddMinutes(5), ["missing-middle", "old-head"], "page-2", "page-3");
            Check(complete.Complete && complete.State.NewestBoundary == "new-head" && complete.State.CatchUpCursor is null && complete.State.UpdatedAt == now.AddMinutes(5));
            var legacy = new GoogleCrawlState("legacy", "oldest", true, 10, 10, now);
            var legacyPartial = GoogleCrawlProgress.CatchUp(legacy, now.AddMinutes(5), ["new-head", "uncached"], null, "page-2");
            Check(!legacyPartial.Complete && legacyPartial.State.CatchUpHead == "new-head");
            var legacyComplete = GoogleCrawlProgress.CatchUp(legacyPartial.State, now.AddMinutes(5), ["already-archived"], "page-2", "page-3", reachedLegacyKnown: true);
            Check(legacyComplete.Complete && legacyComplete.State.NewestBoundary == "new-head" && legacyComplete.State.CatchUpCursor is null && legacyComplete.State.UpdatedAt == now.AddMinutes(5));
            Check((await reopened.ReadMessageAsync("account-1", "m2", default))?.Text == "lunch tomorrow");
            Check(await reopened.LoadAsync("account-2") && reopened.MessageCount == 0 && reopened.Chat("c2") is null);
            Pass("Google archive restores chats, messages, contacts and crawl state per account; deleted messages stay unsearchable");

            // What an opening may draw before the phone answers.
            var caughtUp = new GoogleCrawlState("c", null, true, 10, 10, now, NewestBoundary: "head");
            Check(GoogleHeldRules.Refusal(true, caughtUp, now) is null && GoogleHeldRules.Refusal(true, caughtUp, now.AddMinutes(-1)) is null);
            Check(GoogleHeldRules.Refusal(true, caughtUp, now.AddMinutes(1)) == "behind" && GoogleHeldRules.Refusal(true, caughtUp, null) == "not_listed");
            Check(GoogleHeldRules.Refusal(false, caughtUp, now) == "not_connected");
            Check(GoogleHeldRules.Refusal(true, caughtUp with { Done = false }, now) == "crawl_not_done" &&
                GoogleHeldRules.Refusal(true, caughtUp with { CatchUpCursor = "page-2" }, now) == "crawl_not_done" && GoogleHeldRules.Refusal(true, null, now) == "crawl_not_done");
            Check(GoogleHeldRules.NeedsCatchUp(caughtUp, now.AddSeconds(1)) && !GoogleHeldRules.NeedsCatchUp(caughtUp, now) &&
                !GoogleHeldRules.NeedsCatchUp(caughtUp with { Done = false }, now.AddSeconds(1)) && !GoogleHeldRules.NeedsCatchUp(null, now));
            // Held from a boundary: at or past it from memory; before it, memory only for a first drawing with enough
            // rows, otherwise the archive once loaded, otherwise nothing.
            Check(GoogleHeldRules.Source(now, now, 0, 50, false) == GoogleHeldSource.Memory && GoogleHeldRules.Source(now.AddMinutes(1), now, 0, 50, false) == GoogleHeldSource.Memory);
            Check(GoogleHeldRules.Source(now.AddMinutes(-1), now, 3, 50, false) == GoogleHeldSource.None &&
                GoogleHeldRules.Source(now.AddMinutes(-1), now, 3, 50, true) == GoogleHeldSource.Archive &&
                GoogleHeldRules.Source(DateTimeOffset.MinValue, now, 50, 50, false) == GoogleHeldSource.Memory);
            Check(GoogleHeldRules.Source(now, null, 0, 50, false) == GoogleHeldSource.None && GoogleHeldRules.Source(now, null, 0, 50, true) == GoogleHeldSource.Archive);
            Pass("An opening Google conversation is drawn early only from what is known to hold every message to now: memory once caught up, else the loaded archive");

            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var paced = new GoogleArchive(new MessageArchive(googlePath, protector));
            var warming = paced.LoadAsync("account-1", async () => { paused.TrySetResult(); await resume.Task; });
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!paced.IsLoaded && paced.MessageCount == 0);
            // The catch-up at connect reads crawl records while the paced load is still paused.
            Check(await paced.LoadCrawlStatesAsync("account-1") && paced.CrawlState("c1") is { Done: true } && !paced.IsLoaded);
            paced.RememberMessages("account-1", [new("m1", "c1", "p", "fresh revision", now, "INCOMING_COMPLETE")]);
            await paced.FlushAsync().WaitAsync(TimeSpan.FromSeconds(5));
            resume.SetResult();
            Check(await warming.WaitAsync(TimeSpan.FromSeconds(5)) && paced.IsLoaded);
            Check(paced.Search("fresh revision").Single().MessageId == "m1" && paced.Search("lunch").All(h => h.MessageId != "m1"));
            Pass("archive warm-up can pause before reading messages without blocking live writes or replacing newer live data");

            // A load that failed is not the answer for the rest of the session, which would leave search and history
            // indexing off until a restart.
            var flaky = new FlakyProtector(protector) { Failing = true };
            var failing = new GoogleArchive(new MessageArchive(Path.Combine(directory, "google-flaky.db"), flaky));
            Check(!await failing.LoadAsync("account-1") && !failing.IsLoaded);
            flaky.Failing = false;
            Check(!await failing.LoadAsync("account-1") && !failing.IsLoaded);
            failing.LoadRetryAfter = TimeSpan.Zero;
            Check(await failing.LoadAsync("account-1") && failing.IsLoaded);
            Pass("a failed archive load is tried again after a pause instead of being kept for the session");

            var people = new[] { new GoogleContact("a", "Alex Adams", "+1 202 555 0101"), new GoogleContact("b", "Alex Brown", "+1 202 555 0102") };
            Check(GoogleDirectory.Find(people, "alex").Select(p => p.Name).SequenceEqual(["Alex Adams", "Alex Brown"]));
            var recent = new Dictionary<string, DateTimeOffset> { [GoogleDirectory.PhoneKey("(202) 555-0102")] = now };
            Check(GoogleDirectory.Find(people, "alex", recent).Select(p => p.Name).SequenceEqual(["Alex Brown", "Alex Adams"]));
            Check(GoogleDirectory.PhoneKey("+1 (202) 555-0102") == GoogleDirectory.PhoneKey("202.555.0102"));
            Pass("contact lookup ranks recent conversation partners first and matches numbers with or without a country code");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in Directory.GetFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
        Console.WriteLine($"{count} archive checks passed.");
        void Pass(string message) { count++; Console.WriteLine("PASS Archive: " + message); }
    }

    private static SqliteConnection Db(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        return db;
    }
    private static void Check(bool value) { if (!value) throw new Exception("Archive assertion failed"); }
    // Refuses to seal while Failing, as a key store that cannot be reached for a moment does.
    private sealed class FlakyProtector(IStateProtector inner) : IStateProtector
    {
        public volatile bool Failing;
        public Task<byte[]> ProtectAsync(byte[] value) => Failing ? throw new CryptographicException("unavailable") : inner.ProtectAsync(value);
        public Task<byte[]> UnprotectAsync(byte[] value) => Failing ? throw new CryptographicException("unavailable") : inner.UnprotectAsync(value);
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
