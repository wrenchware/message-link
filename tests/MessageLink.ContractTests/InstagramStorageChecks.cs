using System.Security.Cryptography;
using System.Text;
using MessageLink.Core.Services;
using MessageLink.Storage;

// Instagram's retained state. The gate these cover is that a restart preserves what it should, an account
// change partitions cleanly, and nothing message-bearing is left unprotected.
internal static class InstagramStorageChecks
{
    private const string AccountA = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
    private const string AccountB = "0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0";

    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MessageLink-instagram-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var count = 0;
        try
        {
            var protector = new Protector();
            var store = new InstagramSessionStore(directory, protector);

            // A session survives a restart, and the store is the one that decides which account it belongs to.
            const string secret = "synthetic-instagram-session-cookie";
            var envelope = Envelope(AccountA, secret);
            Check(!store.HasSession);
            await store.SaveSessionAsync(envelope);
            Check(store.HasSession);
            Check(await store.ActiveAccountAsync() == AccountA);
            var restarted = new InstagramSessionStore(directory, protector);
            Check(Text(await restarted.LoadSessionAsync()) == Encoding.UTF8.GetString(envelope));
            Pass("a saved session is resumed after a restart, under the account the envelope itself names");

            // The conversation list is message-bearing, so it is kept the same way rather than beside it in the clear.
            const string title = "synthetic-conversation-title";
            var chats = Encoding.UTF8.GetBytes($"[{{\"title\":\"{title}\"}}]");
            await store.SaveChatsAsync(AccountA, chats);
            Check(Text(await restarted.LoadChatsAsync(AccountA)) == Encoding.UTF8.GetString(chats));
            Pass("the cached conversation list survives a restart");

            // Nothing readable reaches the disk: not the credential, not the conversation title, not the account name.
            foreach (var value in new[] { secret, title, AccountA })
                foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
                    Check(!Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file)).Contains(value));
            Pass("no credential, conversation title or account name is left in the clear on disk");

            // Signing a second account in must not let it read the first account's conversations.
            await store.SaveSessionAsync(Envelope(AccountB, "a-different-session"));
            Check(await store.ActiveAccountAsync() == AccountB);
            Check(await store.LoadChatsAsync(AccountB) is null);
            Check(Text(await store.LoadSessionAsync()) == Encoding.UTF8.GetString(Envelope(AccountB, "a-different-session")));
            Pass("a second account gets its own partition and cannot see the first account's conversations");

            // An envelope moved into another account's folder is refused rather than handed to the helper. This is the
            // check that makes the partition a boundary instead of a filing convention.
            File.Copy(Path.Combine(directory, "accounts", AccountA, "session.protected"),
                Path.Combine(directory, "accounts", AccountB, "session.protected"), true);
            Check(await store.LoadSessionAsync() is null);
            Pass("a session envelope that does not name the folder it sits in is refused");

            // Forgetting one account leaves nothing of it behind, and does not disturb the other.
            await store.SaveSessionAsync(Envelope(AccountB, "a-different-session"));
            await store.ForgetAsync(AccountB);
            Check(!store.HasSession && await store.ActiveAccountAsync() is null);
            Check(!Directory.Exists(Path.Combine(directory, "accounts", AccountB)));
            Check(Directory.Exists(Path.Combine(directory, "accounts", AccountA)));
            Check(Text(await store.LoadChatsAsync(AccountA)) == Encoding.UTF8.GetString(chats));
            Pass("forgetting an account removes only that account, and leaves no session to resume");

            // Only a verified account hash ever names a directory, so nothing provider-supplied can walk the path.
            foreach (var bad in new[] { "", "..", "../escape", AccountA.ToUpperInvariant(), AccountA[..63], AccountA + "0", AccountA[..63] + "g", "a/b" })
            {
                Check(!InstagramSessionStore.IsAccountKey(bad));
                await Throws(() => store.LoadChatsAsync(bad));
                await Throws(() => store.SaveChatsAsync(bad, chats));
                await Throws(() => store.ForgetAsync(bad));
            }
            Check(InstagramSessionStore.IsAccountKey(AccountA));
            Pass("only a 64-character lowercase-hex account key names a folder; every other shape is refused");

            // An envelope that names no account is a programming error, not something to file under a guess.
            foreach (var malformed in new[] { "{}", "not json", "[]", "{\"accountKey\":\"nope\"}", "{\"accountKey\":7}" })
                await Throws(() => store.SaveSessionAsync(Encoding.UTF8.GetBytes(malformed)));
            Pass("an envelope naming no valid account is never stored");

            // Unreadable state is not readable state: it is simply absent, and the next connection supplies it again.
            await File.WriteAllBytesAsync(Path.Combine(directory, "accounts", AccountA, "chats.protected"), [1, 2, 3]);
            Check(await store.LoadChatsAsync(AccountA) is null);
            await File.WriteAllBytesAsync(Path.Combine(directory, "active.protected"), [4, 5, 6]);
            Check(await store.ActiveAccountAsync() is null && await store.LoadSessionAsync() is null);
            Pass("state this Windows user cannot decrypt is treated as absent rather than as content");

            // Writes replace rather than accumulate, and leave no half-written file to be read next time.
            Check(Directory.GetFiles(directory, "*.tmp", SearchOption.AllDirectories).Length == 0);
            Pass("no partially written file is left behind");

            // Instagram keeps no message archive. The provider serves its own history, so this is a decision rather
            // than an omission, and it is worth failing if a change quietly reverses it.
            Check(Directory.GetFiles(directory, "*.db", SearchOption.AllDirectories).Length == 0);
            Check(Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
                .All(file => Path.GetFileName(file) is "active.protected" or "session.protected" or "chats.protected"));
            Pass("Instagram retains a session and a conversation cache, and no message archive");

            Console.WriteLine($"{count} Instagram storage checks passed.");
            void Pass(string message) { count++; Console.WriteLine("PASS Instagram storage: " + message); }
        }
        finally { try { Directory.Delete(directory, true); } catch (Exception) { } }
    }

    private static byte[] Envelope(string accountKey, string secret) =>
        Encoding.UTF8.GetBytes($"{{\"accountKey\":\"{accountKey}\",\"cookies\":{{\"sessionid\":\"{secret}\"}},\"seqId\":42}}");

    private static string? Text(byte[]? value) => value is null ? null : Encoding.UTF8.GetString(value);

    private static async Task Throws(Func<Task> action)
    {
        try { await action(); }
        catch (ArgumentException) { return; }
        throw new Exception("Instagram storage assertion failed: expected a refusal");
    }

    private static void Check(bool value) { if (!value) throw new Exception("Instagram storage assertion failed"); }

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
