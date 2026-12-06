using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.Messenger;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// A Messenger mute set on another device shows here (received only), Settings says when the
// encrypted connection is down, and an existing ordinary group can be renamed and have people added or removed, each
// once, from a dialog that says everybody in the group sees it. Every conversation, person and moment is synthetic,
// and nothing here starts a helper or reaches an account.
internal static class MessengerGroupChecks
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "MessageLink-messenger-group-" + Guid.NewGuid().ToString("N"));
        try
        {
            ModelMapping();
            await ServiceMuteReadAsync(Path.Combine(root, "reader"));
            await SetAsideStoreAsync(Path.Combine(root, "store"));
            EncryptedStatus();
            GroupChangeWords();
            await NotOfferedIsNotSentAsync();
            SourceRules();
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    // The helper's chat shape carries the mute and the offered changes; the app maps them and nothing else.
    private static void ModelMapping()
    {
        var future = DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeMilliseconds();
        var muted = JsonSerializer.Deserialize<MessengerChat>(
            $$"""{"id":"40","title":"Synthetic group","participants":[],"preview":"","at":"2026-10-04T00:00:00Z","unread":false,"group":true,"mutedUntil":{{future}},"canRename":true,"canAddMembers":true}""", Json)!;
        var mapped = MessengerModels.Map(muted);
        Check(mapped.ServiceMute is { Until: { } until } && until.ToUnixTimeMilliseconds() == future);
        Check(mapped.Capabilities is { RenameGroup: true, AddMembers: true, RemoveMembers: null, ReadReceipts: true });
        // The local mute is not the provider's to set: the mapped summary stays unmuted until the reader decides.
        Check(!mapped.IsMuted);
        Check(MessengerModels.Map(muted with { MutedUntil = -1 }).ServiceMute is { Until: null });
        Check(MessengerModels.Map(muted with { MutedUntil = 0 }).ServiceMute is null);
        Check(MessengerModels.ServiceMuteOf(long.MaxValue) is null);
        // A one-to-one never offers a group change, whatever a damaged answer says; a group that offers none stays
        // unknown.
        Check(MessengerModels.Map(muted with { Group = false }).Capabilities is { RenameGroup: null, AddMembers: null, RemoveMembers: null });
        Check(MessengerModels.Map(muted with { CanRename = false, CanAddMembers = false }).Capabilities is { RenameGroup: null, AddMembers: null, RemoveMembers: null });
        Check(ChatCapabilities.Unknown is { RenameGroup: null, AddMembers: null, RemoveMembers: null });
        // A group's line names who wrote it as its messages do (fb:<id>, the helper's name); never this account's own
        // line or a one-to-one's.
        var written = JsonSerializer.Deserialize<MessengerChat>(
            """{"id":"41","title":"Synthetic group","participants":[],"preview":"Synthetic words","at":"2026-10-28T00:00:00Z","unread":true,"group":true,"previewSender":"300","previewName":"Synthetic Writer"}""", Json)!;
        Check(MessengerModels.Map(written).Preview is { SenderId: "fb:300", SenderName: "Synthetic Writer" });
        Check(MessengerModels.Map(written with { PreviewOutgoing = true }).Preview is { SenderId: "", SenderName: null });
        Check(MessengerModels.Map(written with { Group = false }).Preview is { SenderId: "", SenderName: null });
        Console.WriteLine("PASS Messenger group: the helper's mute and offered group changes map onto the conversation, and nothing else does");
    }

    private static ChatSummary Chat(string id, ServiceMute? mute) => new(id, MessengerModels.Account, "Synthetic", "Messenger", "single",
        DateTimeOffset.UtcNow.AddMinutes(-5), 1, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown,
        [new("fb:200", "Synthetic person")], 2, ServiceMute: mute);

    private static async Task ServiceMuteReadAsync(string directory)
    {
        var tokens = new Tokens(); var profile = (await NotificationIdentity.ProfileAsync(tokens))!;
        var store = new LocalChatPreferenceStore(directory);
        var soon = DateTimeOffset.UtcNow.AddHours(1);
        var later = DateTimeOffset.UtcNow.AddHours(5);
        var source = new Reader
        {
            Chats = [Chat("messenger:phone", new(null)), Chat("messenger:timed", new(soon)), Chat("messenger:ended", new(DateTimeOffset.UtcNow.AddMinutes(-1))),
                Chat("messenger:both", new(soon)), Chat("messenger:aside", new(null)), Chat("messenger:none", null)],
        };
        var reader = new LocalPreferenceChatReader(source, store, tokens);
        Check(await reader.GetChatAsync("messenger:phone") is { IsMuted: true, MutedUntil: null });
        Check(await reader.GetChatAsync("messenger:timed") is { IsMuted: true, MutedUntil: { } end } && end == soon);
        Check(await reader.GetChatAsync("messenger:ended") is { IsMuted: false, MutedUntil: null });
        Check(await reader.GetChatAsync("messenger:none") is { IsMuted: false });
        // Muted here as well: the longer of the two holds, and until turned off beats a moment.
        await store.SetMutedAsync(profile, "messenger:both", true, later);
        Check(await reader.GetChatAsync("messenger:both") is { IsMuted: true, MutedUntil: { } longer } && Math.Abs((longer - later).TotalMilliseconds) < 1);
        await store.SetMutedAsync(profile, "messenger:both", true, null);
        Check(await reader.GetChatAsync("messenger:both") is { IsMuted: true, MutedUntil: null });
        Console.WriteLine("PASS Messenger mute: a mute from another device shows muted, a timed one until its end, an ended one not at all, and a mute here still adds to it");

        // Unmuted here: set aside for as long as Messenger reports that same mute; a different one shows again.
        await store.SetAsideServiceMuteAsync(profile, "messenger:aside", new(null));
        Check(await reader.GetChatAsync("messenger:aside") is { IsMuted: false, MutedUntil: null });
        source.Chats = [.. source.Chats.Select(chat => chat.Id == "messenger:aside" ? chat with { ServiceMute = new(soon) } : chat)];
        Check(await reader.GetChatAsync("messenger:aside") is { IsMuted: true, MutedUntil: { } again } && again == soon);
        // Muting here again replaces the set-aside, as any mute does.
        await store.SetAsideServiceMuteAsync(profile, "messenger:aside", new(soon));
        Check(await reader.GetChatAsync("messenger:aside") is { IsMuted: false });
        await store.SetAsync(profile, "messenger:aside", ChatSetting.Muted, true);
        Check(await reader.GetChatAsync("messenger:aside") is { IsMuted: true, MutedUntil: null });
        Console.WriteLine("PASS Messenger mute: unmuting here sets the phone's mute aside on this PC only, until Messenger reports a different one");

        // No profile: nothing local applies, but what the service says still shows.
        var signedOut = new LocalPreferenceChatReader(source, store, new NoTokens());
        Check(await signedOut.GetChatAsync("messenger:phone") is { IsMuted: true, IsPinned: false });
        Check(await signedOut.GetChatAsync("messenger:none") is { IsMuted: false });
        Console.WriteLine("PASS Messenger mute: with no profile the service's own mute still shows");
    }

    // The set-aside is the mute file itself, in the shape every build and the backup already read.
    private static async Task SetAsideStoreAsync(string directory)
    {
        var tokens = new Tokens(); var profile = (await NotificationIdentity.ProfileAsync(tokens))!;
        var store = new LocalChatPreferenceStore(directory);
        var mute = new ServiceMute(DateTimeOffset.FromUnixTimeMilliseconds(1_900_000_000_000));
        await store.SetAsideServiceMuteAsync(profile, "messenger:file", mute);
        var file = Path.Combine(directory, NotificationIdentity.Hash(profile + "\n" + "messenger:file") + "." + ChatSetting.Muted + ".json");
        Check(File.ReadAllText(file) == """{"Version":1,"Value":false,"Until":1900000000000}""");
        Check(await store.GetAsync(profile, "messenger:file") is { Muted: false, MutedUntil: null, ServiceMuteSetAside: 1_900_000_000_000 });
        await store.SetAsideServiceMuteAsync(profile, "messenger:file", new(null));
        Check(await store.GetAsync(profile, "messenger:file") is { Muted: false, ServiceMuteSetAside: -1 });
        // Unmuting with no service mute removes the file, set-aside and all.
        await store.SetMutedAsync(profile, "messenger:file", false, null);
        Check(!File.Exists(file) && await store.GetAsync(profile, "messenger:file") is { ServiceMuteSetAside: null });
        // A store that keeps no set-aside still unmutes its own.
        ILocalChatPreferences plain = new Plain();
        await plain.SetAsideServiceMuteAsync(profile, "x", mute);
        Check(((Plain)plain).Unmuted == "x");
        Console.WriteLine("PASS Messenger mute: the set-aside is the mute file with Value false and Until naming the mute, which older builds read as no mute");
    }

    private static readonly string[] DeveloperWords = ["helper", "Build.ps1", "ebuild", "library", "session", "browser-trust", "socket"];

    private static void EncryptedStatus()
    {
        Check(MessengerEncryptedStatus.Parse("ready", false) == MessengerEncryption.Ready);
        Check(MessengerEncryptedStatus.Parse("down", false) == MessengerEncryption.Down);
        Check(MessengerEncryptedStatus.Parse("connecting", false) == MessengerEncryption.Connecting);
        Check(MessengerEncryptedStatus.Parse("off", false) == MessengerEncryption.Off);
        Check(MessengerEncryptedStatus.Parse("device_gone", false) == MessengerEncryption.DeviceGone);
        // An older helper says only deviceGone; that still wins.
        Check(MessengerEncryptedStatus.Parse(null, true) == MessengerEncryption.DeviceGone);
        Check(MessengerEncryptedStatus.Parse(null, false) == MessengerEncryption.Unknown);
        Check(MessengerEncryptedStatus.Parse("ready", true) == MessengerEncryption.DeviceGone);

        // Turned on and not carrying anything is said plainly; turned off, or working, adds nothing.
        Check(MessengerEncryptedStatus.Problem(MessengerEncryption.Down, true) == MessengerEncryptedStatus.Down);
        Check(MessengerEncryptedStatus.Problem(MessengerEncryption.Off, true) == MessengerEncryptedStatus.Down);
        Check(MessengerEncryptedStatus.Problem(MessengerEncryption.Connecting, true) == MessengerEncryptedStatus.Connecting);
        Check(MessengerEncryptedStatus.Problem(MessengerEncryption.Ready, true) is null);
        Check(MessengerEncryptedStatus.Problem(MessengerEncryption.Unknown, true) is null);
        Check(MessengerEncryptedStatus.Problem(MessengerEncryption.Off, false) is null);
        Check(MessengerEncryptedStatus.Problem(MessengerEncryption.Down, false) is null);
        Check(MessengerEncryptedStatus.Problem(MessengerEncryption.DeviceGone, false) == MessengerEncryptedStatus.DeviceGone);
        Check(MessengerEncryptedStatus.Down.Contains("down", StringComparison.Ordinal) && MessengerEncryptedStatus.Down.Contains("can't send or receive", StringComparison.Ordinal));
        // The pill is not On while nothing is carried.
        Check(MessengerEncryptedStatus.Pill(MessengerEncryption.Ready) == ("On", true));
        Check(MessengerEncryptedStatus.Pill(MessengerEncryption.Unknown) == ("On", true));
        foreach (var state in new[] { MessengerEncryption.Down, MessengerEncryption.Off, MessengerEncryption.Connecting, MessengerEncryption.DeviceGone })
            Check(MessengerEncryptedStatus.Pill(state) is { Healthy: false, Label: not "On" });
        foreach (var sentence in Enum.GetValues<MessengerEncryption>().Select(MessengerEncryptedStatus.Description)
            .Concat([MessengerEncryptedStatus.Down, MessengerEncryptedStatus.Connecting, MessengerEncryptedStatus.DeviceGone]))
            Check(!DeveloperWords.Any(word => sentence.Contains(word, StringComparison.OrdinalIgnoreCase)) && !sentence.Contains('_'));
        // DescribeAsync and the Settings card read it, never a bare "Connected" line.
        var describe = Source(@"src\MessageLink.Backends\Services\Messenger\MessengerBackend.cs");
        Check(describe.Contains("MessengerEncryptedStatus.Problem(encrypted, EncryptionEnabled)", StringComparison.Ordinal));
        // Signed out: the switch and the keys stay, but nothing runs, so the card says a neutral Off
        // rather than a green On.
        Check(MessengerEncryptedStatus.Card(MessengerEncryption.Unknown, signedIn: false) == ("Off", null, MessengerEncryptedStatus.SignedOut)
            && MessengerEncryptedStatus.Card(MessengerEncryption.Ready, signedIn: true) == ("On", true, MessengerEncryptedStatus.Description(MessengerEncryption.Ready)));
        Check(!DeveloperWords.Any(word => MessengerEncryptedStatus.SignedOut.Contains(word, StringComparison.OrdinalIgnoreCase)));
        // What the card makes of it is ConnectionRows' (ConnectionRowChecks); the window hands it these words.
        Check(Source(@"src\MessageLink.App\MainWindow.Settings.cs").Contains("ConnectionRows.MessengerEncrypted(messenger, MessengerEncryptedStatus.Card)", StringComparison.Ordinal));
        Check(MessengerEncryptedStatus.DeviceGone.Contains("Sign in to Messenger again", StringComparison.Ordinal));
        // Settings has no button for it: a new sign-in on the server's page turns it on.
        Check(!Source(@"src\MessageLink.App\MainWindow.Settings.cs").Contains("MessengerEncryptedButton", StringComparison.Ordinal));
        Check(Source(@"helpers\Messenger\helper\main.go").Contains("\"encrypted\": encryptedNow", StringComparison.Ordinal));
        Console.WriteLine("PASS Messenger encrypted state: Settings says plainly when encrypted conversations are on but their connection is down, in fixed words");
    }

    private static void GroupChangeWords()
    {
        foreach (var confirmation in new[] { GroupChangeWording.RenameExplanation, GroupChangeWording.AddConfirm(["Ann", "Bo"], "Synthetic"),
            GroupChangeWording.RemoveConfirm("Ann", "Synthetic") })
            Check(confirmation.Contains("Everyone in the group will see", StringComparison.Ordinal));
        Check(GroupChangeWording.AddConfirm(["Ann", "Bo", "Cy"], "G").StartsWith("Ann, Bo and Cy will be added to “G”.", StringComparison.Ordinal));
        Check(GroupChangeWording.AddConfirmTitle(1) == "Add 1 person to the group?" && GroupChangeWording.AddConfirmTitle(3) == "Add 3 people to the group?");
        // Refused before or by Messenger is said to be; anything else may have happened and is never "failed".
        foreach (var code in new[] { "invalid_input", "unknown_chat", "login_required", "not_connected" })
            Check(!Change(code).OutcomeUnknown && Change(code).Message != MessengerGroupChanges.Unknown);
        foreach (var code in new[] { "change_uncertain", "upstream prose" })
            Check(Change(code).OutcomeUnknown && Change(code).Message == MessengerGroupChanges.Unknown);
        // The helper's own answers to a change (groupstate.go): Messenger's refusal, and its check that the group offers
        // the change, say nothing changed; an error or no answer may still mean it was made.
        foreach (var method in new[] { "ui.renameGroup", "ui.addGroupMembers", "ui.removeGroupMember" })
        {
            foreach (var code in new[] { "change_rejected", "not_allowed" })
                Check(Change(code, method) is { OutcomeUnknown: false } refused && refused.Message == MessengerGroupChanges.Explain(code).Text &&
                    refused.Message != MessengerGroupChanges.Unknown);
            Check(MessageLink.App.Services.Helpers.HelperErrorCodes.Sanitize("change_uncertain") == "change_uncertain" &&
                Change("change_uncertain", method) is { OutcomeUnknown: true, Message: MessengerGroupChanges.Unknown });
        }
        foreach (var failure in new Exception[] { new IOException("synthetic"), new TimeoutException() })
            Check(MessengerFailure.Failed(failure, MessengerGroupChanges.Explain, send: false) is { OutcomeUnknown: true, Message: MessengerGroupChanges.Unknown });
        // One that never reached the helper changed nothing.
        Check(!MessengerFailure.Failed(HelperConnection.Answered("ui.renameGroup", "request_cancelled"), MessengerGroupChanges.Explain, send: false).OutcomeUnknown);
        Check(MessengerGroupChanges.Unknown.Contains("Check the group in Messenger before trying again", StringComparison.Ordinal));
        foreach (var sentence in new[] { MessengerGroupChanges.Unknown, MessengerGroupChanges.NotHere, MessengerGroupChanges.OtherService,
            MessengerGroupChanges.Explain("change_rejected"), MessengerGroupChanges.Explain("invalid_input") })
            Check(!DeveloperWords.Any(word => sentence.Contains(word, StringComparison.OrdinalIgnoreCase)) && !sentence.Contains('_'));
        Console.WriteLine("PASS Messenger group: every confirmation says everyone in the group will see it, and an unanswered change is unknown, never failed");
    }

    // A conversation the helper offered nothing for is refused before anything is asked of it.
    private static Task NotOfferedIsNotSentAsync()
    {
        MessengerChat Group(bool rename, bool add, bool remove, bool group = true) => new("40", "Synthetic", [new("200", "Ann", false, "200"), new("1", "Me", true, "1")],
            "", DateTimeOffset.UtcNow, false, group, CanRename: rename, CanAddMembers: add, CanRemoveMembers: remove);
        // Only a Messenger conversation the helper offered that change for, and only a group.
        Check(MessengerGroupChanges.Offered("messenger:40", [Group(true, false, false)], chat => chat.CanRename) is { Id: "40" });
        Check(MessengerGroupChanges.Offered("messenger:40", [Group(false, true, true)], chat => chat.CanRename) is null);
        Check(MessengerGroupChanges.Offered("messenger:40", [Group(true, true, true, group: false)], chat => chat.CanRename) is null);
        Check(MessengerGroupChanges.Offered("messenger:41", [Group(true, true, true)], chat => chat.CanRename) is null);
        Check(MessengerGroupChanges.Offered("instagram:synthetic:chat:40", [Group(true, true, true)], chat => chat.CanRename) is null);
        Check(MessengerGroupChanges.Offered("google-direct:40", [Group(true, true, true)], chat => chat.CanRename) is null);
        // Refused before anything is asked: no name, a long one, nobody, somebody twice, this account, somebody already
        // in it.
        Check(MessengerGroupChanges.RenameRefusal("", 100) == "Enter a group name." && MessengerGroupChanges.RenameRefusal(new string('x', 101), 100) is not null);
        Check(MessengerGroupChanges.RenameRefusal("Name", 100) is null);
        ContactPerson Person(string id, string name, bool self = false) => new(MessengerModels.Account, id, name, null, null, null, false, self);
        var known = Group(true, true, true);
        Check(MessengerGroupChanges.AddRefusal(known, [], 50) is not null);
        Check(MessengerGroupChanges.AddRefusal(known, [Person("300", "Bo"), Person("300", "Bo")], 50) is not null);
        Check(MessengerGroupChanges.AddRefusal(known, [Person("1", "Me", self: true)], 50) is not null);
        Check(MessengerGroupChanges.AddRefusal(known, [new("instagram:synthetic", "300", "Bo", null, null, null, false)], 50) is not null);
        Check(MessengerGroupChanges.AddRefusal(known, [Person("200", "Ann")], 50) == GroupChangeWording.AlreadyMember(Person("200", "Ann")));
        Check(MessengerGroupChanges.AddRefusal(known, [Person("300", "Bo"), Person("400", "Cy")], 50) is null);
        Check(MessengerGroupChanges.AddRefusal(known, [.. Enumerable.Range(300, 51).Select(id => Person(id.ToString(), "P"))], 50) is not null);
        var chat = Chat("messenger:40", null) with { Participants = [new("fb:200", "Ann")] };
        Check(MessengerGroupChanges.IsMember(chat, Person("200", "Ann")) && !MessengerGroupChanges.IsMember(chat, Person("300", "Bo")));
        Check(MessengerGroupChanges.NativePerson("fb:200") == "200" && MessengerGroupChanges.NativePerson("200") == "200");
        // The backend refuses through these before it reaches the helper, and calls the helper once per change.
        var backend = Source(@"src\MessageLink.Backends\Services\Messenger\MessengerBackend.Groups.cs");
        Check(backend.Contains("if (MessengerGroupChanges.Offered(chatId, chats, offered) is not { } known) throw new SendException(false, Sentence.Of(MessengerGroupChanges.NotHere));", StringComparison.Ordinal));
        Check(backend.Split("started.CallAsync(method", StringSplitOptions.None).Length == 2);
        Console.WriteLine("PASS Messenger group: a change the helper did not offer, or people it would not mean, are refused before anything is sent");
        return Task.CompletedTask;
    }

    // What the helper and the app hold to in source: the tasks, no retry, no mute sent, Instagram and Google never
    // offered.
    private static void SourceRules()
    {
        var helper = Source(@"helpers\Messenger\helper\groupstate.go");
        Check(helper.Contains("&socket.RenameThreadTask{ThreadKey: key, ThreadName: title, SyncGroup: 1}", StringComparison.Ordinal) &&
            helper.Contains("&socket.AddParticipantsTask{ThreadKey: key, ContactIDs: people, SyncGroup: 1}", StringComparison.Ordinal) &&
            helper.Contains("&socket.RemoveParticipantTask{ThreadID: key, ContactID: person}", StringComparison.Ordinal));
        Check(!Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "helpers", "Messenger", "helper"), "*.go")
            .Where(path => !path.EndsWith("_test.go", StringComparison.Ordinal))
            .Any(path => File.ReadAllText(path).Contains("MuteThreadTask", StringComparison.Ordinal)));
        var instagram = Source(@"src\MessageLink.Backends\Services\Instagram\InstagramModels.cs") + Source(@"src\MessageLink.Backends\Services\GoogleMessages\GoogleMessagesBackend.cs");
        Check(!instagram.Contains("RenameGroup", StringComparison.Ordinal) && !instagram.Contains("AddMembers", StringComparison.Ordinal));
        var window = Source(@"src\MessageLink.App\MainWindow.GroupManagement.cs");
        Check(window.Contains("if (groupChangeBusy) return;", StringComparison.Ordinal) && window.Contains("RemoteSearchRules.Idle", StringComparison.Ordinal));
        Console.WriteLine("PASS Messenger group: the helper sends the bridge's rename, add and remove tasks, never a mute, and no other service offers them");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
    private static string Source(string relative) => File.ReadAllText(Path.Combine(RepositoryRoot(), relative.Replace('\\', Path.DirectorySeparatorChar)));

    // What Messenger says when its helper answers a group change with the code, as the transport hands that answer over.
    private static SendException Change(string code, string method = "ui.renameGroup") =>
        MessengerFailure.Failed(HelperConnection.Answered(method,MessageLink.App.Services.Helpers.HelperErrorCodes.Sanitize(code)), MessengerGroupChanges.Explain, send: false);

    private static void Check(bool value) { if (!value) throw new Exception("Messenger group assertion failed"); }

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-credential");
    }
    private sealed class NoTokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(null);
    }
    private sealed class Plain : ILocalChatPreferences
    {
        public string? Unmuted;
        public Task<LocalChatPreferences> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new LocalChatPreferences());
        public Task SetAsync(string profile, string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default)
        {
            if (setting == ChatSetting.Muted && !value) Unmuted = chatId;
            return Task.CompletedTask;
        }
    }
    private sealed class Reader : IChatReader
    {
        public ChatSummary[] Chats = [];
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.Single(c => c.Id == chatId));
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }
}
