using System.Security.Cryptography;
using System.Text;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// Names this PC keeps for people the provider does not name. Local only: nothing here reaches an account.
internal static class ContactNameChecks
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "native-messages-names-" + Guid.NewGuid().ToString("N"));
        var count = 0;
        try
        {
            var protector = new Protector();
            var names = new MessageLink.App.Services.LocalContactNameStore(directory, protector);
            const string profile = "synthetic-account";
            const string identity = "contact:messenger:fb:12345";

            Check(await names.GetAsync(profile, identity) is null);
            await names.SetAsync(profile, identity, "A Person");
            Check(await names.GetAsync(profile, identity) == "A Person");
            // A different account keeps its own names, and a different person is a different name.
            Check(await names.GetAsync("another-account", identity) is null);
            Check(await names.GetAsync(profile, "contact:messenger:fb:99999") is null);
            Pass("a name is kept for one person on one account and read back");

            // A person's name is contact detail, so unlike the pin and mute booleans beside it this is protected, and
            // the file is named by a digest so the folder listing says nothing either.
            foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
            {
                Check(!Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file)).Contains("A Person"));
                Check(!Path.GetFileName(file).Contains("12345") && !Path.GetFileName(file).Contains(profile));
            }
            Pass("the name is protected on disk and the file name says nothing about who it is");

            // Clearing a name is not storing an empty one: the conversation goes back to the provider's own.
            await names.SetAsync(profile, identity, "   ");
            Check(await names.GetAsync(profile, identity) is null);
            await names.SetAsync(profile, identity, "Named Again");
            await names.SetAsync(profile, identity, null);
            Check(await names.GetAsync(profile, identity) is null);
            Pass("clearing a name removes it rather than keeping an empty one");

            await names.SetAsync(profile, identity, "  Trimmed  ");
            Check(await names.GetAsync(profile, identity) == "Trimmed");
            var tooLong = new string('a', MessageLink.App.Services.LocalContactNameStore.MaxNameLength + 1);
            var refused = false;
            try { await names.SetAsync(profile, identity, tooLong); } catch (ArgumentException) { refused = true; }
            Check(refused && await names.GetAsync(profile, identity) == "Trimmed");
            Pass("a name is trimmed, and one too long to be a name is refused without replacing the old one");

            // A name this Windows user cannot read is not a name; the conversation keeps the provider's own rather
            // than showing nothing.
            var unreadable = new MessageLink.App.Services.LocalContactNameStore(directory, new Protector());
            Check(await unreadable.GetAsync(profile, identity) is null);
            Pass("a name this user cannot decrypt is treated as absent rather than as an error");

            // The identity is the one local contact photos already use, so a name follows a person across their
            // one-to-one conversations and a group keeps a name of its own.
            var direct = Chat("messenger:1", "single", [new("fb:12345", "+1 555 0100")]);
            var group = Chat("messenger:2", "group", [new("fb:12345", "+1 555 0100"), new("fb:222", "Someone")]);
            Check(AvatarOverrideIdentity.ForChat(direct) == identity);
            Check(AvatarOverrideIdentity.ForChat(group) == "chat:messenger:2");
            Pass("a name follows the person in a direct conversation and stays with a group");

            // The reader keys local state by the profile derived from the credential, not by the credential, so the
            // name has to be stored under the same derivation the app uses.
            var derived = await NotificationIdentity.ProfileAsync(new Tokens(profile))
                ?? throw new Exception("no profile derived");
            await names.SetAsync(derived, identity, "Trimmed");

            // The reader prefers a local name over the provider's, because the provider's is what the user replaced.
            var reader = new LocalPreferenceChatReader(new Reader(direct), new Preferences(), new Tokens(profile), names);
            var read = await reader.GetChatAsync(direct.Id);
            Check(read.Title == "Trimmed");
            // The participant carries it too, so a group message from that person is not labelled with the number.
            Check(read.Participants[0].DisplayName == "Trimmed");
            Pass("a local name replaces the provider's title and the person's name beneath it");

            // A one-to-one Google Messages chat is named the same way: over the name the phone's contacts give it, in
            // Message Link only.
            var google = Chat("google-direct:1", "single", [new("p:5", "Phone Contact")]) with { Network = "Google Messages", Title = "Phone Contact" };
            await names.SetAsync(derived, AvatarOverrideIdentity.ForChat(google), "Custom");
            var googleRead = await new LocalPreferenceChatReader(new Reader(google), new Preferences(), new Tokens(profile), names).GetChatAsync(google.Id);
            Check(googleRead.Title == "Custom" && googleRead.Participants[0].DisplayName == "Custom");
            Pass("a one-to-one Google Messages chat takes its custom name over its contact name");

            // A conversation with no local name is untouched, including its participants.
            var other = Chat("messenger:3", "single", [new("fb:777", "Provider Name")]);
            var untouched = await new LocalPreferenceChatReader(new Reader(other), new Preferences(), new Tokens(profile), names).GetChatAsync(other.Id);
            Check(untouched.Title == other.Title && untouched.Participants[0].DisplayName == "Provider Name");
            // With nobody signed in there is nowhere to keep a name, and nothing is invented.
            var anonymous = await new LocalPreferenceChatReader(new Reader(direct), new Preferences(), new Tokens(null), names).GetChatAsync(direct.Id);
            Check(anonymous.Title == direct.Title);
            Pass("a conversation with no name of its own keeps the provider's, signed in or not");

            Console.WriteLine($"{count} contact name checks passed.");
            void Pass(string message) { count++; Console.WriteLine("PASS Contact names: " + message); }
        }
        finally { try { Directory.Delete(directory, true); } catch (Exception) { } }
    }

    private static ChatSummary Chat(string id, string type, ChatParticipant[] people) =>
        new(id, "account", "+1 555 0100", "Messenger", type, DateTimeOffset.UtcNow, 0, false, false, false, false,
            null, null, [], null, null, ChatCapabilities.Unknown, people, people.Length);

    private static void Check(bool value) { if (!value) throw new Exception("Contact name assertion failed"); }

    private sealed class Reader(ChatSummary chat) : IChatReader
    {
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>([chat], false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }

    private sealed class Preferences : ILocalChatPreferences
    {
        public Task<LocalChatPreferences> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalChatPreferences());
        public Task SetAsync(string profile, string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class Tokens(string? value) : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(value);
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
