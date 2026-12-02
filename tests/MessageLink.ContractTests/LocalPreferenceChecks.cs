using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
internal static class LocalPreferenceChecks
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MessageLink-pref-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tokens = new Tokens(); var profile = (await NotificationIdentity.ProfileAsync(tokens))!;
            var store = new LocalChatPreferenceStore(directory);
            await store.SetAsync(profile, "c", ChatSetting.Pinned, true);
            await store.SetAsync(profile, "c", ChatSetting.Muted, true);
            store = new(directory);
            Check(await store.GetAsync(profile, "c") == new LocalChatPreferences(true, true));
            Console.WriteLine("PASS Local preferences: pin/mute persist across store instances");
            Check(await store.GetAsync("other", "c") == new LocalChatPreferences());
            Check(await store.GetAsync(profile, "other") == new LocalChatPreferences());
            Console.WriteLine("PASS Local preferences: profile and chat isolation");
            await store.SetAsync(profile, "u", ChatSetting.MarkedUnread, true);
            Check(await new LocalChatPreferenceStore(directory).GetAsync(profile, "u") == new LocalChatPreferences(MarkedUnread: true));
            await store.SetAsync(profile, "u", ChatSetting.MarkedUnread, false);
            Check(await store.GetAsync(profile, "u") == new LocalChatPreferences());
            Console.WriteLine("PASS Local preferences: Mark as unread persists and clears");
            var reader = new LocalPreferenceChatReader(new ArchivedChat(), store, tokens);
            var chat = await reader.GetChatAsync("c");
            Check(chat.IsPinned && chat.IsMuted && chat.IsArchived);
            await store.SetAsync(profile, "c", ChatSetting.Muted, false);
            chat = await reader.GetChatAsync("c");
            Check(chat.IsPinned && !chat.IsMuted);
            Console.WriteLine("PASS Local preferences: reader used by list and notifications applies local state");
            foreach (var file in Directory.GetFiles(directory)) Check(!File.ReadAllText(file).Contains("token"));
            Console.WriteLine("4 local preference checks passed.");
        }
        finally
        {
            // Delete only files created in this test's exact unique directory; no recursion.
            if (Directory.Exists(directory)) { foreach (var file in Directory.GetFiles(directory)) File.Delete(file); Directory.Delete(directory); }
        }
    }
    private static void Check(bool value) { if (!value) throw new Exception("Local preference assertion failed"); }
    // The source's own copy: archived there, neither pinned nor muted.
    private sealed class ArchivedChat : IChatReader
    {
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new ChatSummary(chatId, "a",
            "Untitled conversation", "Unknown network", "unknown", null, 0, false, false, true, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("token");
    }
}
