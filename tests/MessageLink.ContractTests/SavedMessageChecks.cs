using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

internal static class SavedMessageChecks
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "messages-saved-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "state.db");
        var count = 0;
        try
        {
            var protector = new Protector();
            var store = new SqlitePrivateStateStore(path, protector);
            var bookmarks = new SavedMessages(store);
            var chat = Chat("messenger:synthetic-thread", "messenger:me", "Messenger");
            var message = Message(chat.Id);
            await bookmarks.SaveAsync("verified-owner-a", chat, message);
            var restarted = new SavedMessages(new SqlitePrivateStateStore(path, protector));
            var saved = (await restarted.ListAsync(["verified-owner-a"])).Single();
            Check(saved.Chat.Id == chat.Id && saved.Chat.AccountId == chat.AccountId && saved.Message.Id == message.Id);
            Check(saved.Message.Text == message.Text && saved.Message.Attachments.Single().Link == message.Attachments.Single().Link);
            Check(saved.Chat.Participants.Count == 0 && saved.Chat.Preview is null && saved.Message.Reactions.Count == 0);
            Pass("snapshot survives restart with original service routing, text and attachment details");

            var bytes = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path));
            foreach (var value in new[] { "synthetic private words", chat.Id, chat.Title, "verified-owner-a", "synthetic-picture.jpg" })
                Check(!bytes.Contains(value, StringComparison.Ordinal));
            Pass("content, identities, titles and filenames stay encrypted on disk");

            Check((await restarted.ListAsync(["verified-owner-b"])).Count == 0);
            Check(!await restarted.ContainsAsync("verified-owner-b", chat.Id, message.Id));
            await restarted.SaveAsync("verified-owner-b", chat, message with { Text = "second owner" });
            Check((await restarted.ListAsync(["verified-owner-a"])).Single().Message.Text == message.Text);
            Check((await restarted.ListAsync(["verified-owner-b"])).Single().Message.Text == "second owner");
            Check((await restarted.ListAsync([])).Count == 0);
            Pass("a fixed provider alias cannot cross verified account scopes");

            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => restarted.SaveAsync("verified-owner-a", chat, message with { Text = "edited later" })));
            var unchanged = (await restarted.ListAsync(["verified-owner-a", "verified-owner-a"])).Single();
            Check(unchanged.Message.Text == message.Text && unchanged.SavedAt == saved.SavedAt);
            Check(SavedMessages.Matches(unchanged, "PRIVATE WORDS"));
            Check(SavedMessages.Matches(unchanged, "synthetic-picture"));
            Check(SavedMessages.Matches(unchanged, "example.test"));
            Check(!SavedMessages.Matches(unchanged, "no match"));
            Pass("duplicate saves are idempotent and saved words, attachments and links are searchable");

            var other = Chat("instagram:owner:chat:two", "instagram:owner:account", "Instagram");
            await restarted.SaveAsync("instagram-owner", other, Message(other.Id));
            Check((await restarted.ListAsync(["verified-owner-a", "instagram-owner"])).Count == 2);
            await restarted.RemoveAsync("verified-owner-a", chat.Id, message.Id);
            Check(!await restarted.ContainsAsync("verified-owner-a", chat.Id, message.Id));
            Check(await restarted.ContainsAsync("verified-owner-b", chat.Id, message.Id));
            Check((await restarted.ListAsync(["instagram-owner"])).Count == 1);
            Pass("all services share one list and unsaving affects only the original account and message");

            var refused = false;
            try { await restarted.SaveAsync("scope", chat, message with { ChatId = "wrong-thread" }); }
            catch (ArgumentException) { refused = true; }
            Check(refused);
            refused = false;
            try { await restarted.SaveAsync("scope", chat, message with { IsDeleted = true }); }
            catch (InvalidOperationException) { refused = true; }
            Check(refused);
            Pass("saving refuses a mismatched source and unavailable message");

            // An unreadable row is isolated, and reads never delete the person's potentially recoverable copy.
            var corruptKey = (await store.KeysAsync("saved:" + NotificationIdentity.Hash("verified-owner-b") + ":")).Single();
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                connection.Open(); using var command = connection.CreateCommand();
                command.CommandText = "UPDATE private_state SET payload=zeroblob(40) WHERE key=$key";
                command.Parameters.AddWithValue("$key", corruptKey); command.ExecuteNonQuery();
            }
            Check((await restarted.ListAsync(["verified-owner-b", "instagram-owner"])).Count == 1);
            Check((await store.KeysAsync("saved:")).Contains(corruptKey));
            Pass("an unreadable bookmark neither hides the rest nor destroys the stored copy");

            Console.WriteLine($"{count} saved message checks passed.");
            void Pass(string label) { count++; Console.WriteLine("PASS Saved messages: " + label); }
        }
        finally { try { Directory.Delete(directory, true); } catch { } }
    }

    private static ChatSummary Chat(string id, string account, string network) => new(id, account, "Synthetic bookmark person", network,
        "single", DateTimeOffset.UtcNow, 0, false, false, false, false, null, null, [], null, null,
        ChatCapabilities.Unknown, [new("synthetic-contact", "Synthetic person")], 1);
    private static ChatMessage Message(string chat) => new("synthetic-message", chat, "synthetic-sender", "Synthetic sender",
        DateTimeOffset.UtcNow, "1", "synthetic private words", "text", false, false, false, null, null,
        [new("synthetic-picture.jpg", "img", "image/jpeg", 200, false, false, false, Id: "synthetic-media", Link: "https://example.test/photo")],
        [new("like", "synthetic-reader")], new(null, null, null, null, new Dictionary<string, bool?>()));
    private static void Check(bool condition) { if (!condition) throw new Exception("Saved message assertion failed."); }
    private sealed class Protector : IStateProtector
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public Task<byte[]> ProtectAsync(byte[] plain)
        {
            var result = new byte[plain.Length + 28]; RandomNumberGenerator.Fill(result.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16); aes.Encrypt(result.AsSpan(0, 12), plain, result.AsSpan(28), result.AsSpan(12, 16));
            return Task.FromResult(result);
        }
        public Task<byte[]> UnprotectAsync(byte[] bytes)
        {
            var plain = new byte[bytes.Length - 28];
            using var aes = new AesGcm(key, 16); aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), plain);
            return Task.FromResult(plain);
        }
    }
}
