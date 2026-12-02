using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.ViewModels;

internal static class AvatarChecks
{
    public static async Task RunAsync()
    {
        // Inside the harness's own root: the cache's batched read marks land a couple of seconds after the last read
        // and would recreate a file deleted from the shared temp folder, leaving it behind.
        var cachePath = Path.Combine(HarnessIsolation.DataRoot, "native-messages-avatar-" + Guid.NewGuid().ToString("N") + ".db");
        var disk = new MessageLink.Storage.MediaDiskCache(cachePath, new Protector(), 2 * 1024 * 1024);
        var chats = new Reader();
        var media = new Media();
        var tokens = new Tokens();
        using var reader = new MessageLink.App.Services.ProviderAvatarReader(chats, media, tokens, disk);
        Check((await reader.ReadAsync("chat", "empty", default))!.SequenceEqual(new byte[] { 1, 2, 3 }));
        Check(media.Requests.SequenceEqual(new[] { "empty", "working" }));
        Console.WriteLine("PASS Avatar reader tries the remaining sources after an empty image response");

        media.Requests.Clear();
        media.ChangeAccount = () => tokens.Value = "another-account";
        Check(await reader.ReadAsync("other-chat", "working", default) is null);
        Check(media.Requests.Count == 1);
        Console.WriteLine("PASS Avatar reader discards a result when the account changes during the read");

        tokens.Value = "synthetic-account";
        media.ChangeAccount = null;
        media.Requests.Clear();
        Check((await reader.ReadAsync("chat", "messenger-media:working", default))!.SequenceEqual(new byte[] { 1, 2, 3 }));
        media.Requests.Clear();
        using var restarted = new MessageLink.App.Services.ProviderAvatarReader(chats, media, tokens, disk)
            { RefreshDelay = TimeSpan.FromHours(1) };
        Check((await restarted.ReadAsync("chat", "messenger-media:working", default))!.SequenceEqual(new byte[] { 1, 2, 3 }));
        Check(media.Requests.Count == 0);
        Console.WriteLine("PASS Messenger avatar survives restart in the encrypted media cache without waiting for the helper");

        media.Result = [4, 5, 6];
        var refreshed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var refreshing = new MessageLink.App.Services.ProviderAvatarReader(chats, media, tokens, disk) { RefreshDelay = TimeSpan.Zero })
        {
            refreshing.Changed += (_, source) => refreshed.TrySetResult(source);
            Check((await refreshing.ReadAsync("chat", "messenger-media:working", default))!.SequenceEqual(new byte[] { 1, 2, 3 }));
            Check(await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(2)) == "messenger-media:working");
        }
        media.Requests.Clear();
        using var afterRefresh = new MessageLink.App.Services.ProviderAvatarReader(chats, media, tokens, disk)
            { RefreshDelay = TimeSpan.FromHours(1) };
        Check((await afterRefresh.ReadAsync("chat", "messenger-media:working", default))!.SequenceEqual(new byte[] { 4, 5, 6 }));
        Check(media.Requests.Count == 0);
        Console.WriteLine("PASS Cached Messenger avatars refresh through the helper and publish changed bytes");

        // The same picture again renews the kept entry instead of rewriting it, announces nothing, and says so in the
        // one summary line, so an unchanged avatar is not protected and written again after each launch.
        var sameChanged = false;
        using (var unchanged = new MessageLink.App.Services.ProviderAvatarReader(chats, media, tokens, disk)
            { RefreshDelay = TimeSpan.Zero, SummaryDelay = TimeSpan.FromMilliseconds(200) })
        {
            unchanged.Changed += (_, _) => sameChanged = true;
            Check((await unchanged.ReadAsync("chat", "messenger-media:working", default))!.SequenceEqual(new byte[] { 4, 5, 6 }));
            for (var wait = 0; wait < 100 && unchanged.RefreshCounts.Same == 0; wait++) await Task.Delay(20);
            Check(unchanged.RefreshCounts == (1, 0, 0, 1) && !sameChanged);
            Check(await LogContainsAsync("avatar refresh same=1 changed=0 dropped=0 renewed=1"));
        }
        using (var afterSame = new MessageLink.App.Services.ProviderAvatarReader(chats, media, tokens, disk) { RefreshDelay = TimeSpan.FromHours(1) })
            Check((await afterSame.ReadAsync("chat", "messenger-media:working", default))!.SequenceEqual(new byte[] { 4, 5, 6 }));
        Console.WriteLine("PASS An unchanged avatar renews its kept entry instead of rewriting it, and the refresh summary counts it");

        media.Result = [7, 8, 9];
        media.Requests.Clear(); media.Ids.Clear();
        const string voiceAvatar = "gvoice-media:0123456789abcdef:avatar:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        Check((await reader.ReadAsync("chat", voiceAvatar, default))!.SequenceEqual(new byte[] { 7, 8, 9 }));
        Check(media.Requests.SequenceEqual([voiceAvatar]) && media.Ids.SequenceEqual([voiceAvatar]));
        media.Requests.Clear(); media.Ids.Clear();
        using var voiceRestarted = new MessageLink.App.Services.ProviderAvatarReader(chats, media, tokens, disk)
            { RefreshDelay = TimeSpan.FromHours(1) };
        Check((await voiceRestarted.ReadAsync("chat", voiceAvatar, default))!.SequenceEqual(new byte[] { 7, 8, 9 }));
        Check(media.Requests.Count == 0);
        Console.WriteLine("PASS Google Voice avatar handles route to their helper and survive restart in the encrypted cache");

        // Every provider has to be named as cacheable or its avatars are downloaded again at every launch. The table
        // that names them is checked below.
        media.Result = [4, 5, 6];
        media.Requests.Clear(); media.Ids.Clear();
        const string instagramAvatar = "instagram-media:0123456789abcdef0123456789abcdef";
        Check((await reader.ReadAsync("chat", instagramAvatar, default))!.SequenceEqual(new byte[] { 4, 5, 6 }));
        Check(media.Requests.SequenceEqual([instagramAvatar]));
        media.Requests.Clear(); media.Ids.Clear();
        using var instagramRestarted = new MessageLink.App.Services.ProviderAvatarReader(chats, media, tokens, disk)
            { RefreshDelay = TimeSpan.FromHours(1) };
        Check((await instagramRestarted.ReadAsync("chat", instagramAvatar, default))!.SequenceEqual(new byte[] { 4, 5, 6 }));
        Check(media.Requests.Count == 0);
        Console.WriteLine("PASS Instagram avatars survive restart in the encrypted cache instead of downloading again");

        // Google names an avatar differently in every helper session. The conversation's own id finds its last
        // picture at once after a restart, and a later check announces a changed picture under that id.
        media.Result = [3, 1, 4];
        media.Requests.Clear();
        Check((await reader.ReadAsync("google-chat", "google-media:session-one-working", default))!.SequenceEqual(new byte[] { 3, 1, 4 }));
        media.Requests.Clear();
        using (var googleRestarted = new MessageLink.App.Services.ProviderAvatarReader(chats, media, tokens, disk) { RefreshDelay = TimeSpan.FromHours(1) })
        {
            Check((await googleRestarted.ReadAsync("google-chat", "google-media:session-two-working", default))!.SequenceEqual(new byte[] { 3, 1, 4 }));
            Check(media.Requests.Count == 0);
        }
        media.Result = [2, 7, 1];
        var keptChanged = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var googleRefreshing = new MessageLink.App.Services.ProviderAvatarReader(chats, media, tokens, disk) { RefreshDelay = TimeSpan.Zero })
        {
            googleRefreshing.Changed += (_, id) => keptChanged.TrySetResult(id);
            Check((await googleRefreshing.ReadAsync("google-chat", "google-media:session-three-working", default))!.SequenceEqual(new byte[] { 3, 1, 4 }));
            Check(await keptChanged.Task.WaitAsync(TimeSpan.FromSeconds(2)) == "google-chat");
        }
        Console.WriteLine("PASS A conversation's last avatar shows at once after restart when its provider renames avatars per session");

        // A group member's face has no conversation of its own; it is kept under the member's id instead.
        media.Result = [5, 5, 5];
        Check((await reader.ReadAsync(null, "google-media:member-session-one-working", default, "member:p1"))!.SequenceEqual(new byte[] { 5, 5, 5 }));
        media.Requests.Clear();
        using (var membersRestarted = new MessageLink.App.Services.ProviderAvatarReader(chats, media, tokens, disk) { RefreshDelay = TimeSpan.FromHours(1) })
        {
            Check((await membersRestarted.ReadKeptAsync(null, "google-media:member-session-two-working", default, "member:p1"))!.SequenceEqual(new byte[] { 5, 5, 5 }));
            Check(await membersRestarted.ReadKeptAsync(null, "google-media:member-session-two-working", default, "member:p2") is null);
            Check(media.Requests.Count == 0);
        }
        Console.WriteLine("PASS A group member's face is kept under the member's id and read back without asking the service");

        // The kept picture is checked a little later. A service that fails to answer leaves it alone; one that answers
        // there is no picture takes it off the disk and says so under the conversation's id.
        media.Result = [9, 9, 9];
        Check((await reader.ReadAsync("google-gone", "google-media:gone-one-working", default))!.SequenceEqual(new byte[] { 9, 9, 9 }));
        var pictureless = new Reader { Chat = chats.Chat with { AvatarUrl = null } };
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        media.Fail = () => failed.TrySetResult();
        var uncertainChanged = false;
        using (var uncertain = new MessageLink.App.Services.ProviderAvatarReader(pictureless, media, tokens, disk) { RefreshDelay = TimeSpan.Zero })
        {
            uncertain.Changed += (_, _) => uncertainChanged = true;
            Check((await uncertain.ReadAsync("google-gone", "google-media:gone-two", default))!.SequenceEqual(new byte[] { 9, 9, 9 }));
            await failed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(250);
        }
        media.Fail = null;
        using (var afterFailure = new MessageLink.App.Services.ProviderAvatarReader(pictureless, media, tokens, disk) { RefreshDelay = TimeSpan.FromHours(1) })
            Check(!uncertainChanged && (await afterFailure.ReadKeptAsync("google-gone", "google-media:gone-three", default))!.SequenceEqual(new byte[] { 9, 9, 9 }));
        var dropped = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var answered = new MessageLink.App.Services.ProviderAvatarReader(pictureless, media, tokens, disk) { RefreshDelay = TimeSpan.Zero })
        {
            answered.Changed += (_, id) => dropped.TrySetResult(id);
            Check((await answered.ReadAsync("google-gone", "google-media:gone-four", default))!.SequenceEqual(new byte[] { 9, 9, 9 }));
            Check(await dropped.Task.WaitAsync(TimeSpan.FromSeconds(2)) == "google-gone");
        }
        using (var afterAnswer = new MessageLink.App.Services.ProviderAvatarReader(pictureless, media, tokens, disk) { RefreshDelay = TimeSpan.FromHours(1) })
            Check(await afterAnswer.ReadKeptAsync("google-gone", "google-media:gone-five", default) is null);
        // Another conversation's kept picture is untouched by that answer.
        Check((await new MessageLink.App.Services.ProviderAvatarReader(chats, media, tokens, disk) { RefreshDelay = TimeSpan.FromHours(1) }
            .ReadKeptAsync("google-chat", "google-media:session-four", default)) is { Length: > 0 });
        // The line the letter-tile acceptance looks for, written only to the harness's own log (HarnessIsolation).
        Check(await LogContainsAsync("avatar kept dropped provider=google"));
        Console.WriteLine("PASS A kept avatar is dropped when its service answers there is no picture, and kept when it fails to answer");

        // The avatar cache test, the avatar read's identifier rule and the video-still test in MessageBubble all read
        // one table, where an omission fails silently and looks like something else. So the table itself must be
        // complete: each provider distinctly named and prefixed, every prefix ending in the separator the identifiers
        // actually use, and the four the app ships all present. A fifth provider that forgets an entry fails here.
        var providers = MessageLink.Presentation.Services.ProviderMedia.All;
        Check(providers.Count >= 4);
        Check(providers.Select(p => p.MediaPrefix).Distinct(StringComparer.Ordinal).Count() == providers.Count);
        Check(providers.Select(p => p.Diagnostic).Distinct(StringComparer.Ordinal).Count() == providers.Count);
        Check(providers.All(p => p.MediaPrefix.EndsWith(':') && p.MediaPrefix.Length > 1));
        Check(providers.All(p => p.StillPrefix is null || p.StillPrefix.EndsWith(':')));
        Check(providers.All(p => !string.IsNullOrWhiteSpace(p.Diagnostic) && p.Diagnostic.All(char.IsAsciiLetterLower)));
        foreach (var prefix in new[] { "google-media:", "messenger-media:", "gvoice-media:", "instagram-media:" })
            Check(MessageLink.Presentation.Services.ProviderMedia.For(prefix + "id") is not null);
        // And the table's answers to those three questions.
        Check(MessageLink.Presentation.Services.ProviderMedia.AvatarIsCacheable("messenger-media:x")
            && MessageLink.Presentation.Services.ProviderMedia.AvatarIsCacheable("gvoice-media:x")
            && MessageLink.Presentation.Services.ProviderMedia.AvatarIsCacheable("instagram-media:x")
            && !MessageLink.Presentation.Services.ProviderMedia.AvatarIsCacheable("google-media:x"));
        Check(MessageLink.Presentation.Services.ProviderMedia.AvatarCarriesItsId("gvoice-media:x")
            && !MessageLink.Presentation.Services.ProviderMedia.AvatarCarriesItsId("messenger-media:x"));
        Check(MessageLink.Presentation.Services.ProviderMedia.IsVideoStill("google-preview:x")
            && MessageLink.Presentation.Services.ProviderMedia.IsVideoStill("messenger-media:x")
            && MessageLink.Presentation.Services.ProviderMedia.IsVideoStill("instagram-media:x")
            && !MessageLink.Presentation.Services.ProviderMedia.IsVideoStill("gvoice-media:x")
            && !MessageLink.Presentation.Services.ProviderMedia.IsVideoStill(null));
        Check(MessageLink.Presentation.Services.ProviderMedia.DiagnosticFor("instagram-media:x") == "instagram"
            && MessageLink.Presentation.Services.ProviderMedia.DiagnosticFor("something-else:x") == "other"
            && MessageLink.Presentation.Services.ProviderMedia.DiagnosticFor(null) == "other");
        Console.WriteLine("PASS Every provider declares its media prefix and capabilities in one table the lists read from");

        var row = new ChatItemViewModel(chats.Chat);
        var notifications = 0;
        row.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(row.Chat)) notifications++; };
        var updated = chats.Chat with { Participants = [new("member", "Member", "new-face", false)] };
        row.Update(updated);
        Check(notifications == 1 && row.Chat.Participants[0].AvatarUrl == "new-face");
        row.Update(updated with { Participants = updated.Participants.ToArray() });
        Check(notifications == 1);
        Console.WriteLine("PASS Group member avatar changes notify row bindings; equivalent snapshots do not");

        var direct = chats.Chat with { Type = "single", Participants = [new("self", "You", IsSelf: true), new("person", "Person", IsSelf: false)] };
        var sameContact = direct with { Id = "another-chat" };
        Check(MessageLink.Presentation.Services.AvatarOverrideIdentity.ForChat(direct) == MessageLink.Presentation.Services.AvatarOverrideIdentity.ForChat(sameContact));
        Check(MessageLink.Presentation.Services.AvatarOverrideIdentity.ForChat(chats.Chat) != MessageLink.Presentation.Services.AvatarOverrideIdentity.ForChat(chats.Chat with { Id = "another-group" }));
        Console.WriteLine("PASS Custom avatar identity follows a direct contact while groups remain conversation-specific");

        var candidateMembers = new ChatParticipant[] {
            new("self", "You", IsSelf: true), new("lauren", "Lauren", "photo", false),
            new("jim", "Jim", null, false), new("lauren", "Lauren duplicate", "photo", false) };
        Check(MessageLink.Presentation.Services.AvatarComposite.Members(candidateMembers, false).Count == 0);
        var composite = MessageLink.Presentation.Services.AvatarComposite.Members(candidateMembers, true);
        Check(composite.Count == 2 && composite[0].DisplayName == "Lauren" && composite[1].DisplayName == "Jim" && composite[1].AvatarUrl is null);
        Console.WriteLine("PASS Only group avatars retain generic members and deduplicate repeated identities");
        try { File.Delete(cachePath); } catch { }
    }
    private static void Check(bool value) { if (!value) throw new Exception("Avatar assertion failed"); }
    // The log drains in the background, so the line is waited for rather than expected at once. Read sharing writes: an
    // append that finds the file held gives up on the log for the rest of the run (AppLog).
    private static async Task<bool> LogContainsAsync(string line)
    {
        for (var wait = 0; wait < 100; wait++)
        {
            try
            {
                await using var file = new FileStream(MessageLink.App.Services.AppLog.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if ((await new StreamReader(file).ReadToEndAsync()).Contains(line)) return true;
            }
            catch (IOException) { }
            await Task.Delay(50);
        }
        return false;
    }
    private sealed class Reader : IChatReader
    {
        public ChatSummary Chat = new("chat", "account", "Group", "Messenger", "group", null, 0,
            false, false, false, false, "working", null, [], null, null, ChatCapabilities.Unknown,
            [new("member", "Member", "old-face", false)], 1);
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    private sealed class Media : IMediaReader
    {
        public List<string> Requests = [];
        public List<string?> Ids = [];
        public Action? ChangeAccount;
        // Set: every read fails, as a service that cannot answer does, after telling the check it was asked.
        public Action? Fail;
        public byte[] Result = [1, 2, 3];
        public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        {
            Requests.Add(attachment.SourceUrl!);
            Ids.Add(attachment.Id);
            ChangeAccount?.Invoke();
            if (Fail is { } fail) { fail(); throw new IOException("Synthetic avatar failure."); }
            return Task.FromResult<byte[]>(attachment.SourceUrl?.EndsWith("working", StringComparison.Ordinal) == true ||
                attachment.SourceUrl?.StartsWith("gvoice-media:", StringComparison.Ordinal) == true ||
                attachment.SourceUrl?.StartsWith("instagram-media:", StringComparison.Ordinal) == true ? Result : []);
        }
    }
    private sealed class Tokens : IAccessTokenStore
    {
        public string Value = "synthetic-account";
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(Value);
    }
    private sealed class Protector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.ToArray());
    }
}

// Only the platform logging sink is replaced; the contract harness runs the actual avatar reader.
namespace MessageLink.App.Services.Messenger
{
    internal static class MessengerLog
    {
        public static void Avatar(string? chatId, string? supplied, int attempted, int bytes) { }
    }
}
