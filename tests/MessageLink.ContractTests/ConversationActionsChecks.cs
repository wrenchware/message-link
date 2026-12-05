using System.Runtime.CompilerServices;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// The conversation actions the Windows menu and the console share (ConversationActions): one table of what is offered
// for every service and kind of conversation, with the words each asks, and the running path over fakes of the client's
// side and the service: shown ahead and put back on a refusal or an unknown outcome, one change at a time, each asked
// once.
internal static class ConversationActionsChecks
{
    public static async Task RunAsync()
    {
        Offers();
        Words();
        await ArchiveAsync();
        await BusyAsync();
        await DeleteAsync();
        await SpamAsync();
    }

    // ---- What is offered ----

    private static readonly (string Name, string Id, string Network)[] Services =
    [
        ("google", "google-direct:conv", "Google Messages"),
        ("messenger", "messenger:conv", "Messenger"),
        ("voice", "gvoice:0123456789abcdef:t.1", "Google Voice"),
        ("instagram", "instagram:acct:chat:conv", "Instagram"),
        ("hermes", "hermes:agent:thread", "Hermes"),
        ("merged", "merged:person", ""),
        ("unknown", "synthetic:conv", "Google Messages"),
    ];

    private static readonly string[] Kinds = ["single", "group", "spam", "archived", "call"];

    // Archive (s on the service, h kept here, - none), Delete, Block, Not spam: one row per service, one cell per kind.
    private static readonly Dictionary<string, string[]> Expected = new()
    {
        ["google"] = ["sDB-", "sD--", "sD-N", "sDB-", "sD--"],
        ["messenger"] = ["sD--", "sD--", "sD--", "sD--", "sD--"],
        ["voice"] = ["sD--", "sD--", "sD-N", "sD--", "sD--"],
        ["instagram"] = ["h---", "h---", "h---", "h---", "h---"],
        ["hermes"] = ["----", "----", "----", "----", "----"],
        ["merged"] = ["h---", "h---", "h---", "h---", "h---"],
        ["unknown"] = ["----", "----", "----", "----", "----"],
    };

    private static ChatSummary Chat(string id, string network, string kind) =>
        new(id, "account", "Alex", network, kind == "group" ? "group" : "single", DateTimeOffset.UnixEpoch, 0, false, false, kind == "archived", false,
            null, null, [], null, null, ChatCapabilities.Unknown, [new("me", "Me", IsSelf: true), new("alex", "Alex")], 2)
        { IsSpam = kind == "spam", IsCallHistory = kind == "call" };

    private static string Cell(ConversationOffers offers) =>
        (offers.Archive switch { ArchivePlace.OnService => "s", ArchivePlace.KeptHere => "h", _ => "-" }) +
        (offers.Delete ? "D" : "-") + (offers.Block ? "B" : "-") + (offers.NotSpam ? "N" : "-");

    private static void Offers()
    {
        foreach (var (name, id, network) in Services)
            for (var k = 0; k < Kinds.Length; k++)
            {
                var chat = Chat(id, network, Kinds[k]);
                var cell = Cell(ConversationActions.Offers(chat));
                Check(cell == Expected[name][k], $"{name} {Kinds[k]}: {cell}, expected {Expected[name][k]}");
                // Delete asks exactly where it is offered.
                Check((ConversationActions.DeleteQuestion(chat) is not null) == cell.Contains('D'), $"{name} {Kinds[k]} delete question");
            }
        // A Hermes thread is known by its network too, whatever its id.
        Check(Cell(ConversationActions.Offers(Chat("google-direct:x", "Hermes", "single"))) == "----");
        Console.WriteLine("PASS Conversation actions: one table of archive, delete, block and not spam for every service and kind; none for Hermes or an id no service owns");
    }

    private static void Words()
    {
        var google = Chat("google-direct:conv", "Google Messages", "single");
        var instagram = Chat("instagram:acct:chat:conv", "Instagram", "single");
        var merged = Chat("merged:person", "", "single");
        Check(ConversationActions.DeleteQuestion(google) == "“Alex” will be deleted from your phone. This can't be undone.");
        Check(ConversationActions.DeleteQuestion(Chat("messenger:conv", "Messenger", "single")) ==
            "“Alex” will be deleted from Messenger, along with the history Message Link keeps of it. This can't be undone.");
        Check(ConversationActions.DeleteQuestion(Chat("gvoice:0123456789abcdef:t.1", "Google Voice", "single")) ==
            "“Alex” will be deleted from your Google Voice account. The people in it keep their copy. This can't be undone.");
        Check(ConversationActions.DeleteTitle == "Delete this conversation?" && ConversationActions.DeleteItem == "Delete…");
        Check(ConversationActions.BlockTitle == "Block and report spam?" && ConversationActions.BlockItem == "Block and report spam…" && ConversationActions.BlockButton == "Block" &&
            ConversationActions.BlockQuestion == "Your phone blocks this number, Google gets a spam report, and the conversation moves to Spam. Not spam moves it back and unblocks the number.");
        Check(ConversationActions.ArchiveItem(google) == "Archive" && ConversationActions.ArchiveItem(google with { IsArchived = true }) == "Unarchive");
        Check(ConversationActions.ArchiveItem(instagram) == "Archive in Message Link" && ConversationActions.ArchiveItem(merged) == "Archive");
        Check(ConversationActions.ArchiveTip(instagram) == ConversationActions.InstagramArchiveTip && ConversationActions.ArchiveTip(google) is null && ConversationActions.ArchiveTip(merged) is null);
        Check(ConversationActions.ArchiveDone("Alex", google, true) == "Archived Alex on Google Messages.");
        Check(ConversationActions.ArchiveDone("Bob", instagram, true) == "Archived Bob in Message Link (Instagram can't archive from Message Link).");
        Check(ConversationActions.ArchiveDone("Sam", merged, false) == "Unarchived Sam in Message Link.");
        Check(ConversationActions.NotOffered("delete", "Sam", merged) == "Sam links several conversations; delete each one from its own conversation.");
        Check(ConversationActions.NotOffered("delete", "Bob", instagram) == "Instagram conversations can't be deleted from Message Link.");
        Check(ConversationActions.NotOffered("archive", "X", Chat("synthetic:conv", "Google Messages", "single")) == "Message Link can't tell which service X is on, so it can't change it.");
        Check(ConversationActions.NotOffered("block", "Hermes", Chat("hermes:a:t", "Hermes", "single")) == "Hermes conversations have no spam.");
        Check(ConversationActions.NotOffered("block", "Team", Chat("google-direct:t", "Google Messages", "group")) == "Only one person's conversation can be blocked, not a group or a call.");
        Check(ConversationActions.NotOffered("notspam", "Alex", google) == "Alex isn't in Spam.");
        Console.WriteLine("PASS Conversation actions: the menu's and the console's words come from one place");
    }

    // ---- Running them ----

    private static ConversationActions Actions(Service service, Sides sides) => new(service, service, sides, Kept(sides));

    // An archive kept here (Instagram's) is ConversationPreferences', over a store that traces it;
    // ConversationPreferencesChecks holds the rest.
    private static ConversationPreferences Kept(Sides sides)
    {
        var state = new PrivateState(new MemoryState(), new Tokens());
        var merges = new MergedConversations(state);
        return new(new KeptStore(sides), new NoSnoozes(), merges, new MessageLink.Presentation.ViewModels.ChatListViewModel(new NoChats(), state, merges), new Tokens(), sides.Log);
    }

    private static async Task ArchiveAsync()
    {
        var chat = Chat("google-direct:conv", "Google Messages", "single");
        // Kept: shown before the service is asked, asked once.
        var service = new Service();
        var sides = new Sides { Trace = service.Trace };
        Check(await Actions(service, sides).ArchiveAsync(chat, true) == ConsoleActionResult.Done);
        Check(service.Trace.SequenceEqual(["show Archived=True", "set Archived=True"]), string.Join(",", service.Trace));
        Check(sides.Logs.Single().StartsWith("archive shown ahead set=True result=kept service ms=", StringComparison.Ordinal));
        // The service answered differently: shown as it answered.
        service = new Service { Answer = (c, _, _) => c with { IsArchived = false } };
        sides = new Sides { Trace = service.Trace };
        Check(await Actions(service, sides).ArchiveAsync(chat, true) == ConsoleActionResult.Done);
        Check(service.Trace.SequenceEqual(["show Archived=True", "set Archived=True", "show Archived=False"]) && sides.Logs[0].Contains("result=service differs", StringComparison.Ordinal));
        // Refused, unknown by the service's word, or an answer lost: put back, said, asked once.
        foreach (var (failure, outcome, words) in new (Exception, ConsoleActionOutcome, string)[]
        {
            (new BackendException(BackendFailure.Forbidden, $"Google Messages refused."), ConsoleActionOutcome.Refused, "Google Messages refused."),
            (new SendException(false, $"Not archived."), ConsoleActionOutcome.Refused, "Not archived."),
            (new SendException(true, $"Maybe archived."), ConsoleActionOutcome.Unknown, "Maybe archived."),
            (new TimeoutException(), ConsoleActionOutcome.Unknown, ConversationActions.ArchiveUnknownWords),
        })
        {
            service = new Service { Answer = (_, _, _) => throw failure };
            sides = new Sides { Trace = service.Trace };
            var result = await Actions(service, sides).ArchiveAsync(chat, true);
            Check(result.Outcome == outcome && result.Message == words, $"{failure.GetType().Name}: {result}");
            Check(service.Trace.SequenceEqual(["show Archived=True", "set Archived=True", "show Archived=False"]), string.Join(",", service.Trace));
            Check(sides.Logs[^1] == "archive shown ahead set=True result=put back");
        }
        // A closed window shows nothing, ahead or after; the service is still asked once.
        service = new Service();
        sides = new Sides { Trace = service.Trace, Closed = true };
        Check(await Actions(service, sides).ArchiveAsync(chat, true) == ConsoleActionResult.Done && service.Trace.SequenceEqual(["set Archived=True"]));
        // A merged row is its merges row, Instagram a preference here: the service is never asked.
        service = new Service();
        sides = new Sides { Trace = service.Trace };
        var actions = Actions(service, sides);
        Check(await actions.ArchiveAsync(Chat("merged:person", "", "single"), true) == ConsoleActionResult.Done);
        Check(await actions.ArchiveAsync(Chat("instagram:acct:chat:conv", "Instagram", "single"), true) == ConsoleActionResult.Done);
        sides.Keeps = false;
        Check((await actions.ArchiveAsync(Chat("instagram:acct:chat:conv", "Instagram", "single"), false)).Outcome == ConsoleActionOutcome.Refused);
        Check(service.Trace.SequenceEqual(["merged Archived=True", "kept Archived=True", "kept Archived=False"]), string.Join(",", service.Trace));
        // Hermes and an id no service owns: nothing is asked of anyone.
        Check(await actions.ArchiveAsync(Chat("hermes:agent:thread", "Hermes", "single"), true) == ConsoleActionResult.Unavailable);
        Check(await actions.ArchiveAsync(Chat("synthetic:conv", "Google Messages", "single"), true) == ConsoleActionResult.Unavailable);
        Check(service.Trace.Count == 3 && !actions.IsBusy);
        Console.WriteLine("PASS Conversation actions: archive is shown ahead, put back on a refusal or an unknown outcome, asked once; merged and Instagram stay here");
    }

    private static async Task BusyAsync()
    {
        var chat = Chat("google-direct:conv", "Google Messages", "single");
        var held = new TaskCompletionSource<ChatSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new Service { Answer = (_, _, _) => held.Task };
        var sides = new Sides { Trace = service.Trace };
        var actions = Actions(service, sides);
        var first = actions.ArchiveAsync(chat, true);
        Check(actions.IsBusy);
        // One change at a time: each other change is refused in words, and nothing more is asked.
        var busy = ConsoleActionResult.Unavailable with { Outcome = ConsoleActionOutcome.Refused, Message = ConversationActions.BusyWords };
        Check(await actions.ArchiveAsync(chat, false) == busy);
        Check(await actions.DeleteAsync(chat) == busy);
        Check(await actions.SetSpamAsync(chat, true) == busy);
        Check(service.Trace.SequenceEqual(["show Archived=True", "set Archived=True"]) && service.Deletes == 0);
        held.SetResult(chat with { IsArchived = true });
        Check(await first == ConsoleActionResult.Done && !actions.IsBusy);
        // The client's own change under way counts too.
        sides.Busy = true;
        Check(actions.IsBusy && await actions.ArchiveAsync(chat, true) == busy && service.Trace.Count == 2);
        Console.WriteLine("PASS Conversation actions: one change at a time, the client's own included; the others are refused, never queued");
    }

    private static async Task DeleteAsync()
    {
        var chat = Chat("messenger:conv", "Messenger", "single");
        var service = new Service();
        var sides = new Sides { Trace = service.Trace };
        Check(await Actions(service, sides).DeleteAsync(chat) == ConsoleActionResult.Done && service.Trace.SequenceEqual(["delete", "deleted"]));
        // Refused or unknown: the list keeps it, asked once.
        foreach (var (failure, outcome, words) in new (Exception, ConsoleActionOutcome, string)[]
        {
            (new BackendException(BackendFailure.Unsupported, $"Not here."), ConsoleActionOutcome.Refused, "Not here."),
            (new SendException(true, $"Check Messenger."), ConsoleActionOutcome.Unknown, "Check Messenger."),
            (new IOException(), ConsoleActionOutcome.Unknown, ConversationActions.DeleteUnknownWords),
        })
        {
            service = new Service { Deleting = () => throw failure };
            sides = new Sides { Trace = service.Trace };
            var result = await Actions(service, sides).DeleteAsync(chat);
            Check(result.Outcome == outcome && result.Message == words && service.Trace.SequenceEqual(["delete"]), $"{failure.GetType().Name}: {result}");
        }
        // Deleted on the service, then the client's tidying fails: still done, and logged without names.
        service = new Service();
        sides = new Sides { Trace = service.Trace, DeletedFails = true };
        Check(await Actions(service, sides).DeleteAsync(chat) == ConsoleActionResult.Done && sides.Logs[^1] == "conversation delete tidy failed error=InvalidOperationException");
        // A closed window: deleted, nothing tidied.
        service = new Service();
        sides = new Sides { Trace = service.Trace, Closed = true };
        Check(await Actions(service, sides).DeleteAsync(chat) == ConsoleActionResult.Done && service.Trace.SequenceEqual(["delete"]));
        // Not offered (Instagram, a merged row, Hermes, an unknown id): nothing asked.
        service = new Service();
        var actions = Actions(service, new Sides { Trace = service.Trace });
        foreach (var (id, network) in new[] { ("instagram:acct:chat:conv", "Instagram"), ("merged:person", ""), ("hermes:a:t", "Hermes"), ("synthetic:conv", "Google Messages") })
            Check(await actions.DeleteAsync(Chat(id, network, "single")) == ConsoleActionResult.Unavailable, id);
        Check(service.Deletes == 0);
        Console.WriteLine("PASS Conversation actions: delete is asked once and changes the list only once the service has said so");
    }

    private static async Task SpamAsync()
    {
        var gina = Chat("google-direct:gina", "Google Messages", "single");
        var service = new Service { Answer = (c, _, value) => c with { IsSpam = value } };
        var sides = new Sides { Trace = service.Trace };
        var actions = Actions(service, sides);
        Check(await actions.SetSpamAsync(gina, true) == ConsoleActionResult.Done && service.Trace.SequenceEqual(["set Spam=True", "show Spam=True"]));
        Check(await actions.SetSpamAsync(gina with { IsSpam = true }, false) == ConsoleActionResult.Done && service.Trace[^1] == "show Spam=False");
        var voice = Chat("gvoice:0123456789abcdef:t.1", "Google Voice", "spam");
        Check(await actions.SetSpamAsync(voice, false) == ConsoleActionResult.Done);
        // Not offered: a group, a call, Messenger, Instagram, Voice's block, Hermes; nothing asked.
        var count = service.Trace.Count;
        foreach (var chat in new[]
        {
            Chat("google-direct:team", "Google Messages", "group"), Chat("google-direct:call", "Google Messages", "call"), Chat("messenger:conv", "Messenger", "single"),
            Chat("instagram:acct:chat:conv", "Instagram", "single"), Chat("gvoice:0123456789abcdef:t.1", "Google Voice", "single"), Chat("hermes:a:t", "Hermes", "single"),
        })
            Check(await actions.SetSpamAsync(chat, true) == ConsoleActionResult.Unavailable, chat.Id);
        Check(await actions.SetSpamAsync(gina, false) == ConsoleActionResult.Unavailable && service.Trace.Count == count);
        // Refused or unknown: nothing is shown, in the menu's words.
        service = new Service { Answer = (_, _, _) => throw new TimeoutException() };
        sides = new Sides { Trace = service.Trace };
        var result = await Actions(service, sides).SetSpamAsync(gina, true);
        Check(result.Outcome == ConsoleActionOutcome.Unknown && result.Message == ConversationActions.BlockUnknownWords && service.Trace.SequenceEqual(["set Spam=True"]));
        result = await Actions(service, sides).SetSpamAsync(voice, false);
        Check(result.Outcome == ConsoleActionOutcome.Unknown && result.Message == ConversationActions.NotSpamUnknownWords);
        service = new Service { Answer = (_, _, _) => throw new BackendException(BackendFailure.Forbidden, $"Google refused.") };
        result = await Actions(service, new Sides { Trace = service.Trace }).SetSpamAsync(gina, true);
        Check(result == new ConsoleActionResult(ConsoleActionOutcome.Refused, "Google refused.") && service.Trace.Count == 1);
        Console.WriteLine("PASS Conversation actions: block and not spam only where offered, shown as the service answered, asked once");
    }

    // ---- Fakes ----

    private sealed class Service : IChatSettingsBackend, IChatDeletion
    {
        public readonly List<string> Trace = [];
        public int Deletes;
        public Func<ChatSummary, ChatSetting, bool, object> Answer { get; init; } = (c, setting, value) => setting == ChatSetting.Archived ? c with { IsArchived = value } : c with { IsSpam = value };
        public Action Deleting { get; init; } = () => { };

        public Task<ChatSettings> GetSettingsAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async Task<ChatSummary> SetAsync(string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default)
        {
            Trace.Add($"set {setting}={value}");
            var chat = Chat(chatId, "", "single");
            return Answer(chat, setting, value) switch
            {
                Task<ChatSummary> task => await task,
                ChatSummary summary => summary,
                var other => throw new InvalidOperationException(other?.GetType().Name),
            };
        }

        public Task DeleteChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            Trace.Add("delete");
            Deletes++;
            Deleting();
            return Task.CompletedTask;
        }
    }

    private sealed class Sides : IConversationActionSides
    {
        public List<string> Trace { get; init; } = [];
        public readonly List<string> Logs = [];
        public bool Closed { get; set; }
        public bool Busy { get; set; }
        public bool Keeps { get; set; } = true;
        public bool DeletedFails { get; init; }

        public Task SetMergedArchivedAsync(string mergedId, bool archived) { Trace.Add($"merged Archived={archived}"); return Task.CompletedTask; }
        public void Show(string chatId, ChatSetting setting, bool value) => Trace.Add($"show {setting}={value}");
        public Task DeletedAsync(ChatSummary chat)
        {
            if (DeletedFails) throw new InvalidOperationException();
            Trace.Add("deleted");
            return Task.CompletedTask;
        }
        public void Log(string line) => Logs.Add(line);
    }

    private sealed class KeptStore(Sides sides) : ILocalChatPreferences
    {
        public Task<LocalChatPreferences> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new LocalChatPreferences());
        public Task SetAsync(string profile, string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default)
        {
            sides.Trace.Add($"kept {setting}={value}");
            return sides.Keeps ? Task.CompletedTask : throw new IOException();
        }
    }

    private sealed class NoSnoozes : IChatSnoozes
    {
        public Task<DateTimeOffset?> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);
        public Task SetAsync(string profile, string chatId, DateTimeOffset? until, CancellationToken cancellationToken = default) => throw new InvalidOperationException();
        public Task<IReadOnlyList<ChatSnooze>> ListAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ChatSnooze>>([]);
    }

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-credential");
    }

    private sealed class NoChats : IChatReader
    {
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => throw new InvalidOperationException();
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([], false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }

    private sealed class MemoryState : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> rows = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(rows.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { rows[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { rows.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. rows.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]);
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ConversationActionsChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
