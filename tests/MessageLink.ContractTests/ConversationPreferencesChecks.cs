using System.Runtime.CompilerServices;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// The conversation preferences the Windows window and the console share (ConversationPreferences): pin, mute (until
// turned off, timed, and a service's mute set aside), marked unread and remind me later, for one conversation and a
// merged one, over the real preference store (a temporary folder), in-memory snoozes and merges and a real chat list.
// Given up when the profile moves mid-write or the client closed; a failure is said in the module's words. Every
// conversation, profile and time is synthetic; nothing reaches a service.
internal static class ConversationPreferencesChecks
{
    private const string Single = "google-direct:synthetic", Other = "messenger:synthetic", Instagram = "instagram:synthetic:chat:one";

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "MessageLink-conversation-preferences-" + Guid.NewGuid().ToString("N"));
        try
        {
            Offers();
            await SingleAsync(Path.Combine(root, "single"));
            await MergedAsync(Path.Combine(root, "merged"));
            await ServiceMuteAsync(Path.Combine(root, "service"));
            await SnoozeAsync(Path.Combine(root, "snooze"));
            await GivenUpAsync(Path.Combine(root, "given-up"));
            await FailureAsync(Path.Combine(root, "failure"));
            await ToggleAsync(Path.Combine(root, "toggle"));
            await KeptArchiveAsync(Path.Combine(root, "archive"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ---- What is offered ----

    private static void Offers()
    {
        var now = DateTimeOffset.Now;
        var chat = Chat(Single);
        var offers = ConversationPreferences.Offers(chat, null, markUnreadHere: true, now);
        Check(offers.Pin == new PreferenceOffer("Pin", true) && offers.Mute == new PreferenceOffer("Mute", true) &&
            offers.MarkUnread == new PreferenceOffer("Mark as unread", true) && offers.Remind == new PreferenceOffer("Remind me later", true), offers.ToString());
        Check(ConversationPreferences.Offers(chat with { IsPinned = true }, null, true, now).Pin == new PreferenceOffer("Unpin", false));
        // Muted until turned off, muted for a while (saying until when), and a timed mute already over, which offers
        // Mute again.
        Check(ConversationPreferences.Offers(chat with { IsMuted = true }, null, true, now).Mute == new PreferenceOffer("Unmute", false));
        var ends = now.AddHours(1);
        Check(ConversationPreferences.Offers(chat with { IsMuted = true, MutedUntil = ends }, null, true, now).Mute ==
            new PreferenceOffer($"Unmute (muted until {ChatItemViewModel.MuteMoment(ends, now)})", false));
        Check(ConversationPreferences.Offers(chat with { IsMuted = true, MutedUntil = now.AddMinutes(-1) }, null, true, now).Mute == new PreferenceOffer("Mute", true));
        // Mark as read for one marked unread; nothing for one with messages unread; neither where the client does not
        // offer them.
        Check(ConversationPreferences.Offers(chat with { IsMarkedUnread = true }, null, true, now).MarkUnread == new PreferenceOffer("Mark as read", false));
        Check(ConversationPreferences.Offers(chat with { UnreadCount = 2 }, null, true, now).MarkUnread is null);
        Check(ConversationPreferences.Offers(chat, null, markUnreadHere: false, now).MarkUnread is null &&
            ConversationPreferences.Offers(chat with { IsMarkedUnread = true }, null, markUnreadHere: false, now).MarkUnread is null);
        // A reminder still waiting is called off, with its time; one already past offers Remind me later again.
        var at = now.AddHours(3);
        Check(ConversationPreferences.Offers(chat with { SnoozedUntil = at }, null, true, now).Remind == new PreferenceOffer($"Cancel reminder ({at.ToLocalTime():t})", false));
        Check(ConversationPreferences.Offers(chat with { SnoozedUntil = now.AddMinutes(-1) }, null, true, now).Remind == new PreferenceOffer("Remind me later", true));
        Check(ConversationPreferences.ToggleWord(ChatSetting.Muted, true) == "Muted" && ConversationPreferences.ToggleWord(ChatSetting.Muted, false) == "Unmuted" &&
            ConversationPreferences.ToggleWord(ChatSetting.Pinned, true) == "Pinned" && ConversationPreferences.ToggleWord(ChatSetting.Pinned, false) == "Unpinned");
        Check(ConversationPreferences.MuteChoices.Select(choice => choice.Word).SequenceEqual(["1h", "8h", "1w", "always"]) && ConversationPreferences.MuteChoices[^1].Length is null);
        Console.WriteLine("PASS Conversation preferences: Pin, Mute, Mark unread and Remind me later are offered with their words from one place");
    }

    // ---- Writing them ----

    private static async Task SingleAsync(string directory)
    {
        var f = await Fixture.CreateAsync(directory);
        Check(await f.Module.SetAsync(Chat(Single), ChatSetting.Pinned, true) == ConsoleActionResult.Done);
        Check((await f.Store.GetAsync(f.Profile, Single)).Pinned && f.Row(Single).IsPinned);
        Check(await f.Module.SetAsync(Chat(Single), ChatSetting.MarkedUnread, true) == ConsoleActionResult.Done);
        Check((await f.Store.GetAsync(f.Profile, Single)).MarkedUnread && f.Row(Single).IsMarkedUnread);
        // Timed: the end is saved and shown, and the log has the duration's word.
        var until = DateTimeOffset.UtcNow.AddHours(8);
        Check(await f.Module.MuteAsync(Chat(Single), true, until, "8h") == ConsoleActionResult.Done);
        Check(await f.Store.GetAsync(f.Profile, Single) is { Muted: true, MutedUntil: { } saved } && Math.Abs((saved - until).TotalMilliseconds) < 1);
        Check(f.Row(Single) is { IsMuted: true, MutedUntil: { } shown } && shown == until && f.Logs.SequenceEqual(["chat mute set duration=8h"]), string.Join(",", f.Logs));
        // Mute until turned off replaces it; unmuting clears it.
        Check(await f.Module.SetAsync(Chat(Single), ChatSetting.Muted, true) == ConsoleActionResult.Done);
        Check(await f.Store.GetAsync(f.Profile, Single) is { Muted: true, MutedUntil: null } && f.Row(Single) is { IsMuted: true, MutedUntil: null });
        Check(await f.Module.MuteAsync(Chat(Single), false, null) == ConsoleActionResult.Done);
        Check(await f.Store.GetAsync(f.Profile, Single) is { Muted: false } && f.Row(Single) is { IsMuted: false, MutedUntil: null } && f.Logs.Count == 1);
        Check(f.Merges.Find(f.Merged) is { Pinned: false, Muted: false, MarkedUnread: false });
        Console.WriteLine("PASS Conversation preferences: one conversation's pin, marked unread and mute (timed, until turned off, off) are its preference rows, shown in the list");
    }

    private static async Task MergedAsync(string directory)
    {
        var f = await Fixture.CreateAsync(directory);
        var merged = f.Row(f.Merged);
        Check(await f.Module.SetAsync(merged, ChatSetting.Pinned, true) == ConsoleActionResult.Done);
        Check(await f.Module.SetAsync(merged, ChatSetting.MarkedUnread, true) == ConsoleActionResult.Done);
        Check(f.Merges.Find(f.Merged) is { Pinned: true, MarkedUnread: true } && f.Row(f.Merged) is { IsPinned: true });
        // Its members' own rows are not touched: the merged conversation's preferences are its merges row.
        Check(f.Merges.Members(f.Merged).Count == 2);
        foreach (var member in f.Merges.Members(f.Merged))
            Check(await f.Store.GetAsync(f.Profile, member.Id) is { Pinned: false, MarkedUnread: false } && f.Calls.Count == 0);
        // A conversation marked unread before the merge keeps the merge marked unread, and the merge's Mark as read takes its mark off too.
        var marked = f.Merges.Members(f.Merged)[1].Id;
        await f.Store.SetAsync(f.Profile, marked, ChatSetting.MarkedUnread, true);
        f.Chats.Inbox.ApplyLocalSetting(marked, ChatSetting.MarkedUnread, true);
        Check(await f.Module.SetAsync(f.Row(f.Merged), ChatSetting.MarkedUnread, false) == ConsoleActionResult.Done);
        Check(f.Merges.Find(f.Merged) is { MarkedUnread: false } && !(await f.Store.GetAsync(f.Profile, marked)).MarkedUnread && !f.Row(f.Merged).IsMarkedUnread,
            "Mark as read left the merge or its conversation marked unread");
        var until = DateTimeOffset.UtcNow.AddHours(1);
        Check(await f.Module.MuteAsync(merged, true, until, "1h") == ConsoleActionResult.Done);
        Check(f.Merges.MutedUntil(f.Merged) == until && f.Row(f.Merged) is { IsMuted: true, MutedUntil: { } shown } && shown == until);
        // The menu's Unmute says when, from the merges row.
        var local = DateTimeOffset.Now;
        Check(ConversationPreferences.Offers(f.Row(f.Merged) with { MutedUntil = null }, f.Merges, true, local).Mute ==
            new PreferenceOffer($"Unmute (muted until {ChatItemViewModel.MuteMoment(until, local)})", false));
        // Mute until turned off on a merged conversation gives a timed mute still running way, as for one conversation.
        Check(await f.Module.SetAsync(f.Row(f.Merged), ChatSetting.Muted, true) == ConsoleActionResult.Done);
        Check(f.Merges.Find(f.Merged) is { Muted: true, MutedUntil: null } && f.Row(f.Merged) is { IsMuted: true, MutedUntil: null });
        Check(await f.Module.MuteAsync(f.Row(f.Merged), false, null) == ConsoleActionResult.Done && f.Merges.Find(f.Merged) is { Muted: false, MutedUntil: null });
        Check(f.Logs.SequenceEqual(["chat mute set duration=1h"]), string.Join(",", f.Logs));
        Console.WriteLine("PASS Conversation preferences: a merged conversation's pin, marked unread and mute (timed, until turned off) are its merges row, its members untouched but for Mark as read, which takes their own marks off too");
    }

    private static async Task ServiceMuteAsync(string directory)
    {
        var f = await Fixture.CreateAsync(directory);
        // Muted on the phone: unmuting here sets that mute aside on this side, from the menu's Unmute and from a toggle
        // alike.
        var serviceMute = new ServiceMute(DateTimeOffset.UtcNow.AddDays(2));
        var chat = Chat(Single) with { IsMuted = true, ServiceMute = serviceMute };
        Check(await f.Module.MuteAsync(chat, false, null) == ConsoleActionResult.Done);
        Check(await f.Store.GetAsync(f.Profile, Single) is { Muted: false, ServiceMuteSetAside: { } aside } && aside == serviceMute.Key);
        Check(f.Calls.SequenceEqual(["aside"]), string.Join(",", f.Calls));
        var other = Chat(Other) with { IsMuted = true, ServiceMute = new ServiceMute(null) };
        Check(await f.Module.SetAsync(other, ChatSetting.Muted, false) == ConsoleActionResult.Done);
        Check(await f.Store.GetAsync(f.Profile, Other) is { ServiceMuteSetAside: -1 } && f.Row(Other) is { IsMuted: false });
        // Muting one the service already mutes is an ordinary mute.
        Check(await f.Module.MuteAsync(chat with { IsMuted = false }, true, null) == ConsoleActionResult.Done && f.Calls[^1] == "muted True until=none");
        Console.WriteLine("PASS Conversation preferences: unmuting a conversation its service mutes sets that mute aside, from Unmute and the toggle alike");
    }

    private static async Task SnoozeAsync(string directory)
    {
        var f = await Fixture.CreateAsync(directory);
        var until = DateTimeOffset.UtcNow.AddHours(3);
        Check(await f.Module.SnoozeAsync(Chat(Single), until) == ConsoleActionResult.Done);
        Check(f.Snoozes.Rows[(f.Profile, Single)] == until && f.Row(Single).SnoozedUntil == until);
        Check(await f.Module.SnoozeAsync(Chat(Single), null) == ConsoleActionResult.Done);
        Check(!f.Snoozes.Rows.ContainsKey((f.Profile, Single)) && f.Row(Single).SnoozedUntil is null);
        // Merged: the snooze row and the merges row, both called off by a null moment.
        Check(await f.Module.SnoozeAsync(f.Row(f.Merged), until) == ConsoleActionResult.Done);
        Check(f.Snoozes.Rows[(f.Profile, f.Merged)] == until && f.Merges.Find(f.Merged)?.SnoozedUntil == until && f.Row(f.Merged).SnoozedUntil == until);
        Check(await f.Module.SnoozeAsync(f.Row(f.Merged), null) == ConsoleActionResult.Done);
        Check(!f.Snoozes.Rows.ContainsKey((f.Profile, f.Merged)) && f.Merges.Find(f.Merged)?.SnoozedUntil is null && f.Row(f.Merged).SnoozedUntil is null);
        Console.WriteLine("PASS Conversation preferences: remind me later is the snooze row, and a merged conversation's merges row too; a null moment calls it off");
    }

    private static async Task GivenUpAsync(string directory)
    {
        var refused = new ConsoleActionResult(ConsoleActionOutcome.Refused);
        // The profile changes while the row is written: given up without a word, and the list is not told.
        var f = await Fixture.CreateAsync(directory);
        f.Store.During = () => f.Tokens.Credential = "another-synthetic-credential";
        Check(await f.Module.SetAsync(Chat(Single), ChatSetting.Pinned, true) == refused && !f.Row(Single).IsPinned);
        f.Tokens.Credential = "synthetic-credential";
        Check(await f.Module.MuteAsync(Chat(Single), true, DateTimeOffset.UtcNow.AddHours(1), "1h") == refused && !f.Row(Single).IsMuted && f.Logs.Count == 0);
        f.Store.During = null;
        f.Tokens.Credential = "synthetic-credential";
        f.Snoozes.During = () => f.Tokens.Credential = "another-synthetic-credential";
        Check(await f.Module.SnoozeAsync(Chat(Single), DateTimeOffset.UtcNow.AddHours(1)) == refused && f.Row(Single).SnoozedUntil is null);
        f.Snoozes.During = null;
        // No profile at all: nothing is written.
        f.Tokens.Credential = null;
        var writes = f.Calls.Count;
        Check(await f.Module.SetAsync(Chat(Single), ChatSetting.Pinned, true) == refused && await f.Module.SnoozeAsync(Chat(Single), null) == refused && f.Calls.Count == writes);
        // The client closed meanwhile: written, but nothing is shown.
        f.Tokens.Credential = "synthetic-credential";
        f.Open = false;
        Check(await f.Module.SetAsync(Chat(Other), ChatSetting.Pinned, true) == refused && !f.Row(Other).IsPinned && (await f.Store.GetAsync(f.Profile, Other)).Pinned);
        Check(await f.Module.SnoozeAsync(Chat(Single), DateTimeOffset.UtcNow.AddHours(1)) == refused && f.Row(Single).SnoozedUntil is null);
        // A merged conversation's row is saved, with no profile to move, and reported done; a closed client's list is
        // not redrawn.
        Check(await f.Module.SetAsync(f.Row(f.Merged), ChatSetting.Pinned, true) == ConsoleActionResult.Done && f.Merges.Find(f.Merged) is { Pinned: true } && !f.Row(f.Merged).IsPinned);
        Console.WriteLine("PASS Conversation preferences: a profile that moves mid-write, no profile or a closed client gives up without a word and leaves the list alone");
    }

    private static async Task FailureAsync(string directory)
    {
        var f = await Fixture.CreateAsync(directory);
        f.Store.Fails = true;
        var pin = await f.Module.SetAsync(Chat(Single), ChatSetting.Pinned, true);
        Check(pin.Outcome == ConsoleActionOutcome.Refused && pin.Message == ConversationPreferences.PreferenceFailedWords && !f.Row(Single).IsPinned);
        var mute = await f.Module.MuteAsync(Chat(Single), true, DateTimeOffset.UtcNow.AddHours(1), "1h");
        Check(mute.Outcome == ConsoleActionOutcome.Refused && mute.Message == ConversationPreferences.PreferenceFailedWords);
        f.Snoozes.Fails = true;
        var snooze = await f.Module.SnoozeAsync(Chat(Single), DateTimeOffset.UtcNow.AddHours(1));
        Check(snooze.Outcome == ConsoleActionOutcome.Refused && snooze.Message == ConversationPreferences.ReminderFailedWords);
        // The log has the setting and the failure's type, never a name or an id.
        Check(f.Logs.SequenceEqual(["chat preference failed setting=Pinned error=IOException", "chat preference failed setting=Muted error=IOException",
            "snooze failed error=IOException"]), string.Join(",", f.Logs));
        Check(ConversationPreferences.PreferenceFailedWords == "Could not save this chat preference. Try again." &&
            ConversationPreferences.ReminderFailedWords == "Could not save this reminder. Try again.");
        Console.WriteLine("PASS Conversation preferences: a failed write says so in the module's words and logs only the setting and the failure's type");
    }

    private static async Task ToggleAsync(string directory)
    {
        var f = await Fixture.CreateAsync(directory);
        var pin = await f.Module.ToggleAsync(Chat(Single), ChatSetting.Pinned);
        Check(pin == new PreferenceToggle(ConsoleActionResult.Done, true, "Pinned") && f.Row(Single).IsPinned);
        Check(await f.Module.MuteAsync(Chat(Single), true, DateTimeOffset.UtcNow.AddHours(1)) == ConsoleActionResult.Done && f.Row(Single).IsMuted);
        var unmute = await f.Module.ToggleAsync(f.Row(Single), ChatSetting.Muted);
        Check(unmute == new PreferenceToggle(ConsoleActionResult.Done, false, "Unmuted") && !f.Row(Single).IsMuted);
        var mute = await f.Module.ToggleAsync(f.Row(f.Merged), ChatSetting.Muted);
        Check(mute.On && mute.Word == "Muted" && f.Merges.Find(f.Merged) is { Muted: true, MutedUntil: null });
        Check(f.Logs.SequenceEqual(["shortcut pin on=True", "shortcut mute on=False", "shortcut mute on=True"]), string.Join(",", f.Logs));
        Console.WriteLine("PASS Conversation preferences: a shortcut's toggle sets the other of what the row shows, until turned off, and logs it");
    }

    // Instagram's archive, kept here by ConversationActions through the same module; a merged row's archive stays its
    // merges row.
    private static async Task KeptArchiveAsync(string directory)
    {
        var f = await Fixture.CreateAsync(directory);
        var sides = new Sides();
        var actions = new ConversationActions(new NoService(), new NoService(), sides, f.Module);
        var instagram = Chat(Instagram) with { Network = "Instagram" };
        Check(await actions.ArchiveAsync(instagram, true) == ConsoleActionResult.Done);
        Check((await f.Store.GetAsync(f.Profile, Instagram)).ArchivedAt is not null && sides.Logs.SequenceEqual(["instagram local archive set=True"]));
        f.Store.Fails = true;
        var failed = await actions.ArchiveAsync(instagram with { IsArchived = true }, false);
        Check(failed.Outcome == ConsoleActionOutcome.Refused && failed.Message == ConversationPreferences.PreferenceFailedWords && sides.Logs.Count == 1 && !actions.IsBusy);
        Console.WriteLine("PASS Conversation preferences: Instagram's archive is kept by the same module, its line to Instagram's log, a failure in the module's words");
    }

    // ---- The fixture ----

    private static ChatSummary Chat(string id) => new(id, "a", "Synthetic", "Network", "single", DateTimeOffset.UtcNow.AddMinutes(-10), 0, false, false, false, false,
        null, null, [], null, null, ChatCapabilities.Unknown, [new("p-" + id, "Synthetic person"), new("me", "Me", IsSelf: true)], 2);

    private sealed class Fixture
    {
        public required ConversationPreferences Module;
        public required Store Store;
        public required Snoozes Snoozes;
        public required MergedConversations Merges;
        public required ChatListViewModel Chats;
        public required Tokens Tokens;
        public required string Profile, Merged;
        public readonly List<string> Logs = [];
        public bool Open = true;
        public List<string> Calls => Store.Calls;

        public ChatSummary Row(string id) => Chats.Chats.Single(item => item.Chat.Id == id).Chat;

        public static async Task<Fixture> CreateAsync(string directory)
        {
            var tokens = new Tokens();
            // The merges' own state is keyed by a credential that never changes, so moving the notification profile
            // moves only that.
            var state = new PrivateState(new MemoryState(), new Tokens());
            var merges = new MergedConversations(state);
            var reader = new Reader { Chats = [Chat(Single), Chat(Other), Chat("gvoice:synthetic:t.1") with { Network = "Google Voice" }, Chat("ms:b") with { Network = "Messenger" },
                Chat(Instagram) with { Network = "Instagram" }] };
            var merged = await merges.MergeAsync("Synthetic person", [reader.Chats[2], reader.Chats[3]]);
            var chats = new ChatListViewModel(new InboxState(reader, state, merges), merges: merges);
            await chats.RefreshCommand.ExecuteAsync(null);
            // As the window and mlink do: a merges row that changes redraws the list, while the client is open.
            Fixture? fixture = null;
            merges.Changed += (_, _) => { if (fixture!.Open) chats.Inbox.Publish(); };
            var store = new Store(new LocalChatPreferenceStore(directory));
            var snoozes = new Snoozes();
            var module = new ConversationPreferences(store, snoozes, merges, chats.Inbox, tokens, line => fixture!.Logs.Add(line), () => fixture!.Open);
            fixture = new Fixture
            {
                Module = module, Store = store, Snoozes = snoozes, Merges = merges, Chats = chats, Tokens = tokens,
                Profile = (await NotificationIdentity.ProfileAsync(tokens))!, Merged = merged,
            };
            return fixture;
        }
    }

    // The real store, with the calls it was asked, a failure on request and a hook that runs while it writes.
    private sealed class Store(LocalChatPreferenceStore inner) : ILocalChatPreferences
    {
        public readonly List<string> Calls = [];
        public bool Fails;
        public Action? During;

        private async Task Write(string call, Func<Task> write)
        {
            Calls.Add(call);
            if (Fails) throw new IOException();
            await write();
            During?.Invoke();
        }

        public Task<LocalChatPreferences> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) => inner.GetAsync(profile, chatId, cancellationToken);
        public Task SetAsync(string profile, string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default) =>
            Write($"set {setting}={value}", () => inner.SetAsync(profile, chatId, setting, value, cancellationToken));
        public Task SetMutedAsync(string profile, string chatId, bool muted, DateTimeOffset? until, CancellationToken cancellationToken = default) =>
            Write($"muted {muted} until={(until is null ? "none" : "set")}", () => inner.SetMutedAsync(profile, chatId, muted, until, cancellationToken));
        public Task SetAsideServiceMuteAsync(string profile, string chatId, ServiceMute serviceMute, CancellationToken cancellationToken = default) =>
            Write("aside", () => inner.SetAsideServiceMuteAsync(profile, chatId, serviceMute, cancellationToken));
    }

    private sealed class Snoozes : IChatSnoozes
    {
        public readonly Dictionary<(string Profile, string ChatId), DateTimeOffset> Rows = [];
        public bool Fails;
        public Action? During;

        public Task<DateTimeOffset?> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) =>
            Task.FromResult<DateTimeOffset?>(Rows.TryGetValue((profile, chatId), out var until) ? until : null);
        public Task SetAsync(string profile, string chatId, DateTimeOffset? until, CancellationToken cancellationToken = default)
        {
            if (Fails) throw new IOException();
            if (until is { } at) Rows[(profile, chatId)] = at; else Rows.Remove((profile, chatId));
            During?.Invoke();
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<ChatSnooze>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ChatSnooze>>([.. Rows.Select(row => new ChatSnooze(row.Key.Profile, row.Key.ChatId, row.Value))]);
    }

    private sealed class Tokens : IAccessTokenStore
    {
        public string? Credential = "synthetic-credential";
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Credential);
    }

    private sealed class Reader : IChatReader
    {
        public ChatSummary[] Chats = [];
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.Single(c => c.Id == chatId));
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }

    private sealed class MemoryState : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> rows = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) { lock (rows) return Task.FromResult(rows.GetValueOrDefault(key)); }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { lock (rows) rows[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (rows) rows.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (rows) return Task.FromResult<IReadOnlyList<string>>(rows.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray()); }
    }

    // Nothing here is asked of a service: any call is a failure of the check.
    private sealed class NoService : IChatSettingsBackend, IChatDeletion
    {
        public Task<ChatSettings> GetSettingsAsync(string chatId, CancellationToken cancellationToken = default) => throw new InvalidOperationException("A service was asked.");
        public Task<ChatSummary> SetAsync(string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default) => throw new InvalidOperationException("A service was asked.");
        public Task DeleteChatAsync(string chatId, CancellationToken cancellationToken = default) => throw new InvalidOperationException("A service was asked.");
    }

    private sealed class Sides : IConversationActionSides
    {
        public readonly List<string> Logs = [];
        public Task SetMergedArchivedAsync(string mergedId, bool archived) => Task.CompletedTask;
        public void Show(string chatId, ChatSetting setting, bool value) { }
        public Task DeletedAsync(ChatSummary chat) => Task.CompletedTask;
        public void Log(string line) => Logs.Add(line);
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ConversationPreferencesChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
