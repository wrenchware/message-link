using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// A read a service took and then did not keep (one conversation on Messenger after the server's nightly restart): the
// router's drift check sees it in what passes back to the clients and tells the service once more, and the list shows
// the service's answer again once a read's grace is over. Nothing here reaches a service.
internal static class ReadDriftChecks
{
    private static readonly DateTimeOffset Base = new(2026, 10, 22, 9, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        var grace = ReadDrift.Grace;
        var trust = InboxState.ReadTrustGrace;
        ReadDrift.Grace = TimeSpan.FromMilliseconds(150);
        InboxState.ReadTrustGrace = TimeSpan.FromMilliseconds(150);
        try
        {
            await RevertedReadIsToldOnceAsync();
            await NewerActivityIsNotDriftAsync();
            await UnreadWithinGraceIsAskedAgainAsync();
            await AskedAgainOnceWhateverTheClockAsync();
            await InstagramIsJudgedOnWhatItSaidAsync();
            await WithheldAndFailedAreCountedAsync();
            // On one thread, as the window's list is: two graces ending together on two pool threads would touch its
            // lists at once.
            using (var ui = new UiThread()) await ui.InvokeAsync(ListShowsServiceAfterGraceAsync);
        }
        finally { ReadDrift.Grace = grace; InboxState.ReadTrustGrace = trust; }
    }

    private static async Task RevertedReadIsToldOnceAsync()
    {
        var lines = new List<string>();
        var sent = new List<(string Chat, string Message)>();
        ReadDrift? drift = null;
        var chat = Chat("messenger:1", 0, 0);
        // Asked again, the service still says unread, and its answer passes back through the drift check as the router's
        // does.
        drift = new ReadDrift((chat, message, _) => { sent.Add((chat, message)); drift!.Accepted(chat, message); return Task.FromResult(true); },
            AskedAgain(_ => { drift!.Observe(chat with { UnreadCount = 1 }); return chat with { UnreadCount = 1 }; }), lines.Add);
        drift.Observe(chat);
        drift.Accepted(chat.Id, chat.Preview!.Id);
        // Fixed: the grace is real time since the read.
        await Task.Delay(ReadDrift.Grace + TimeSpan.FromMilliseconds(50));
        // Read on the service, then unread again for the same newest message: told once more.
        drift.Observe(chat with { UnreadCount = 1 });
        await Until(() => lines.Count == 1);
        Check(sent.SequenceEqual([(chat.Id, chat.Preview.Id)]));
        Check(lines[0] == $"read drift reverted service=messenger chat={ReadDrift.Tag(chat.Id)} resend=accepted accepted=2 reverted=1 resent=1 resend_failed=0 stuck=0");
        // Seen unread again on every later read of it: one line per drift, not per look.
        drift.Observe(chat with { UnreadCount = 1 });
        // Fixed: the grace is real time since the read.
        await Task.Delay(ReadDrift.Grace + TimeSpan.FromMilliseconds(50));
        // The resent read drifts too: counted, never sent a third time.
        drift.Observe(chat with { UnreadCount = 1 });
        await Until(() => lines.Count == 2);
        Check(sent.Count == 1 && lines[1].StartsWith("read drift reverted service=messenger", StringComparison.Ordinal) && lines[1].Contains(" resend=already ") && lines[1].EndsWith(" stuck=1", StringComparison.Ordinal));
        Check(lines.All(line => !line.Contains("messenger:1", StringComparison.Ordinal) && !line.Contains(chat.Preview.Id, StringComparison.Ordinal)));
        Console.WriteLine("PASS A read the service took and then lost is told again once per conversation and message, and counted after that");
    }

    private static async Task NewerActivityIsNotDriftAsync()
    {
        var lines = new List<string>();
        var sent = 0;
        var drift = new ReadDrift((_, _, _) => { sent++; return Task.FromResult(true); }, AskedAgain(_ => throw new InvalidOperationException()), lines.Add);
        var chat = Chat("google-direct:2", 0, 0);
        drift.Observe(chat);
        drift.Accepted(chat.Id, chat.Preview!.Id);
        // Fixed: the grace is real time since the read.
        await Task.Delay(ReadDrift.Grace + TimeSpan.FromMilliseconds(50));
        // Something arrived after the read: unread is the service's honest answer, never a reason to read it.
        drift.Observe(Chat(chat.Id, 1, 1));
        drift.Observe(Chat(chat.Id, 0, 1));
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(50);
        Check(sent == 0 && lines.Count == 0);
        // With no activity known at the read, a different newest message says the same.
        var voice = Chat("gvoice:" + new string('a', 64) + ":t.1", 0, 0);
        drift.Accepted(voice.Id, voice.Preview!.Id);
        // Fixed: the grace is real time since the read.
        await Task.Delay(ReadDrift.Grace + TimeSpan.FromMilliseconds(50));
        drift.Observe(voice with { UnreadCount = 1, Preview = voice.Preview with { Id = "newer" } });
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(50);
        Check(sent == 0 && lines.Count == 0);
        Console.WriteLine("PASS Unread after something newer arrived is not drift and is never read for the person");
    }

    private static async Task UnreadWithinGraceIsAskedAgainAsync()
    {
        var lines = new List<string>();
        var sent = 0;
        var chat = Chat("gvoice:" + new string('b', 64) + ":t.2", 0, 0);
        var later = chat with { UnreadCount = 0 };
        var asked = 0;
        ReadDrift? drift = null;
        drift = new ReadDrift((_, _, _) => { sent++; return Task.FromResult(true); },
            AskedAgain(_ => { asked++; drift!.Observe(later); return later; }), lines.Add);
        drift.Observe(chat);
        drift.Accepted(chat.Id, chat.Preview!.Id);
        // The service's unread trails the read it took: asked again once the grace is over, and by then it says read.
        drift.Observe(chat with { UnreadCount = 1 });
        drift.Observe(chat with { UnreadCount = 1 });
        await Until(() => asked == 1);
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(50);
        Check(asked == 1 && sent == 0 && lines.Count == 0);
        // Still unread when asked again: that is drift.
        later = chat with { UnreadCount = 1 };
        drift.Accepted(chat.Id, chat.Preview.Id);
        drift.Observe(chat with { UnreadCount = 1 });
        await Until(() => lines.Count == 1);
        Check(asked == 2 && sent == 1 && lines[0].Contains("service=gvoice ", StringComparison.Ordinal) && !lines[0].Contains(new string('b', 16), StringComparison.Ordinal));
        Console.WriteLine("PASS Unread within the grace of a read is asked again once the grace is over before it counts as drift");
    }

    // A service asked again is asked once, even with a clock that steps back: a second ask whose answer passed through
    // still unread would be a second chance to resend.
    private static async Task AskedAgainOnceWhateverTheClockAsync()
    {
        var asked = 0;
        var chat = Chat("messenger:9", 0, 0);
        var drift = new ReadDrift((_, _, _) => Task.FromResult(true), AskedAgain(_ => { Interlocked.Increment(ref asked); return chat; }), _ => { },
            new Backward(Base));
        drift.Observe(chat);
        drift.Accepted(chat.Id, chat.Preview!.Id);
        drift.Observe(chat with { UnreadCount = 1 });
        await Until(() => Volatile.Read(ref asked) == 1);
        // Fixed: the grace is real time since the read.
        await Task.Delay(ReadDrift.Grace * 3);
        Check(Volatile.Read(ref asked) == 1);
        Console.WriteLine("PASS A conversation asked again after a read's grace is asked once, even when the clock steps back");
    }

    // Each reading a millisecond earlier than the last. Not ManualClock, whose time moves only when a check moves it,
    // never by being read.
    private sealed class Backward(DateTimeOffset start) : TimeProvider
    {
        private long reads;
        public override DateTimeOffset GetUtcNow() => start.AddMilliseconds(-Interlocked.Increment(ref reads));
    }

    private static async Task InstagramIsJudgedOnWhatItSaidAsync()
    {
        var lines = new List<string>();
        var sent = 0;
        var asked = 0;
        // What Instagram's own sweeps begun after the read said of it (InstagramReadMarker.Kept).
        bool? kept = null;
        var patience = TimeSpan.FromMilliseconds(600);
        var instagram = new MessageLink.App.Services.Instagram.InstagramReadKept((_, _) => kept, patience);
        var others = new ReadAskedAgain((_, _) => { asked++; throw new InvalidOperationException(); });
        var drift = new ReadDrift((_, _, _) => { sent++; return Task.FromResult(true); },
            id => id.StartsWith("instagram:", StringComparison.Ordinal) ? instagram : others, lines.Add);
        var chat = Chat("instagram:acct:chat:3", 0, 0);
        drift.Observe(chat);
        drift.Accepted(chat.Id, chat.Preview!.Id);
        // Unread from a list read begun before the read landed, and nothing since by the end of the grace: not drift.
        drift.Observe(chat with { UnreadCount = 1 });
        // Fixed: the grace is real time since the read.
        await Task.Delay(ReadDrift.Grace + TimeSpan.FromMilliseconds(100));
        Check(asked == 0 && sent == 0 && lines.Count == 0);
        // A sweep begun after it later still says unread, with nothing newer than the read: told once more, with nothing
        // else passing through to prompt it.
        kept = false;
        await Until(() => lines.Count == 1);
        // Never asked again (that is a request to Instagram).
        Check(asked == 0 && sent == 1 && lines[0].StartsWith("read drift reverted service=instagram ", StringComparison.Ordinal) && !lines[0].Contains("acct", StringComparison.Ordinal));
        // Unread for a newer item than the read reached (a shown message after it) is the thread's honest state: not
        // reverted, never resent, at the end of the grace or after it.
        var other = Chat("instagram:acct:chat:8", 0, 0);
        kept = true;
        drift.Observe(other);
        drift.Accepted(other.Id, other.Preview!.Id);
        drift.Observe(other with { UnreadCount = 1 });
        // Fixed: the grace is real time since the read.
        await Task.Delay(ReadDrift.Grace + TimeSpan.FromMilliseconds(100));
        drift.Observe(other with { UnreadCount = 1 });
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(50);
        Check(sent == 1 && lines.Count == 1);
        // A copy still unread passing through after the grace is never Instagram's word on the read: it can come from a
        // list read begun before the read landed.
        var late = Chat("instagram:acct:chat:10", 0, 0);
        kept = null;
        drift.Observe(late);
        drift.Accepted(late.Id, late.Preview!.Id);
        // Fixed: the grace is real time since the read.
        await Task.Delay(ReadDrift.Grace + TimeSpan.FromMilliseconds(50));
        drift.Observe(late with { UnreadCount = 1 });
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(50);
        Check(sent == 1 && lines.Count == 1);
        // Never judged: asked of memory until the patience runs out, then let go without a resend.
        var quiet = Chat("instagram:acct:chat:9", 0, 0);
        kept = null;
        drift.Observe(quiet);
        drift.Accepted(quiet.Id, quiet.Preview!.Id);
        drift.Observe(quiet with { UnreadCount = 1 });
        // Fixed: the grace is real time since the read.
        await Task.Delay(ReadDrift.Grace + patience + ReadDrift.Grace + TimeSpan.FromMilliseconds(100));
        kept = false;
        // Fixed: the grace is real time since the read.
        await Task.Delay(ReadDrift.Grace + TimeSpan.FromMilliseconds(100));
        Check(sent == 1 && lines.Count == 1);
        Console.WriteLine("PASS Instagram's drift is judged only from its own sweeps begun after the read, without asking it again");
    }

    private static async Task WithheldAndFailedAreCountedAsync()
    {
        var lines = new List<string>();
        var failing = true;
        var drift = new ReadDrift((_, _, _) => failing ? throw new InvalidOperationException("mark_read_failed") : Task.FromResult(false),
            AskedAgain(_ => throw new InvalidOperationException()), lines.Add);
        var a = Chat("messenger:4", 0, 0);
        var b = Chat("messenger:5", 0, 0);
        foreach (var chat in new[] { a, b }) { drift.Observe(chat); drift.Accepted(chat.Id, chat.Preview!.Id); }
        // Fixed: the grace is real time since the read.
        await Task.Delay(ReadDrift.Grace + TimeSpan.FromMilliseconds(50));
        drift.Observe(a with { UnreadCount = 1 });
        await Until(() => lines.Count == 1);
        failing = false;
        // Private reading turned on meanwhile: the router keeps the read from the service, and the line says so.
        drift.Observe(b with { UnreadCount = 1 });
        await Until(() => lines.Count == 2);
        Check(lines[0].Contains(" resend=failed ", StringComparison.Ordinal) && lines[0].Contains(" resend_failed=1 ", StringComparison.Ordinal));
        Check(lines[1].Contains(" resend=withheld ", StringComparison.Ordinal) && lines[1].Contains(" resent=0 ", StringComparison.Ordinal));
        Console.WriteLine("PASS A resend that fails or that private reading withholds is counted as such");
    }

    private static async Task ListShowsServiceAfterGraceAsync()
    {
        var notKept = new List<string>();
        var messenger = Chat("messenger:6", 0, 2);
        var instagram = Chat("instagram:acct:chat:7", 0, 1);
        var reader = new Reader([messenger, instagram]);
        using var chats = new ChatListViewModel(new InboxState(reader));
        chats.Inbox.ReadNotKept += (_, id) => notKept.Add(id);
        await chats.RefreshCommand.ExecuteAsync(null);
        Check(chats.Inbox.UnreadChatCount == 2);
        foreach (var chat in new[] { messenger, instagram })
            chats.Inbox.ApplyAcknowledgedRead(chat.Id, chat.LastActivity, chats.Inbox.ApplyPendingRead(chat.Id, chat.LastActivity));
        // Read at once, whatever the service says next, within the grace.
        Check(chats.Inbox.UnreadChatCount == 0);
        await Until(() => notKept.Count == 2);
        // After it the service's answer shows: Messenger asked once more (it still says unread), Instagram judged on
        // what it said.
        Check(chats.Inbox.UnreadChatCount == 2 && reader.Asked.SequenceEqual([messenger.Id]) && notKept.Order().SequenceEqual([instagram.Id, messenger.Id]));
        // A read the service kept stays read.
        reader.Chats = [messenger with { UnreadCount = 0 }, instagram];
        notKept.Clear();
        await chats.RefreshCommand.ExecuteAsync(null);
        chats.Inbox.ApplyAcknowledgedRead(messenger.Id, messenger.LastActivity, chats.Inbox.ApplyPendingRead(messenger.Id, messenger.LastActivity));
        // Fixed: the grace is real time since the read.
        await Task.Delay(InboxState.ReadTrustGrace + TimeSpan.FromMilliseconds(150));
        Check(notKept.Count == 0 && chats.Inbox.UnreadChatCount == 1);
        Console.WriteLine("PASS The list shows a read at once and the service's own answer once the read's grace is over");
    }

    // Every conversation asked again of the router, as Messenger's, Google Messages' and Voice's are.
    private static Func<string, IReadKept> AskedAgain(Func<string, ChatSummary> reread)
    {
        var asked = new ReadAskedAgain((id, _) => Task.FromResult(reread(id)));
        return _ => asked;
    }

    private static ChatMessage Message(string id, string chatId, DateTimeOffset at) =>
        new(id, chatId, "them", "Them", at, id, "text", "TEXT", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private static ChatSummary Chat(string id, int minutes, int unread) =>
        new(id, "account", id, "Network", "single", Base.AddMinutes(minutes), unread, false, false, false, false, null,
            Message("m-" + minutes, id, Base.AddMinutes(minutes)), [], null, null, ChatCapabilities.Unknown, [new("them", "Them", null, false)], 2);

    private sealed class Reader(ChatSummary[] chats) : IChatReader
    {
        public ChatSummary[] Chats = chats;
        public readonly List<string> Asked = [];
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            lock (Asked) Asked.Add(chatId);
            return Task.FromResult(Chats.Single(c => c.Id == chatId));
        }
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Read drift assertion failed at line {line}"); }
}
