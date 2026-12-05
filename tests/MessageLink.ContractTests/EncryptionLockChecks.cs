using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// The lock is shown only when encryption is positively known, only under the newest message, and only when that
// message itself went the encrypted way.
internal static class EncryptionLockChecks
{
    public static async Task RunAsync()
    {
        // Google's system lines: switching on, switching off, and lines that say nothing about it.
        Check(ConversationEncryption.FromGoogleStatus("TOMBSTONE_PROTOCOL_SWITCH_TO_ENCRYPTED_RCS") == true);
        Check(ConversationEncryption.FromGoogleStatus("TOMBSTONE_ENCRYPTED_ONE_ON_ONE_RCS_CREATED") == true);
        Check(ConversationEncryption.FromGoogleStatus("MESSAGE_STATUS_TOMBSTONE_PROTOCOL_SWITCH_RCS_TO_E2EE") == true);
        Check(ConversationEncryption.FromGoogleStatus("MESSAGE_STATUS_TOMBSTONE_PROTOCOL_SWITCH_E2EE_TO_RCS") == false);
        Check(ConversationEncryption.FromGoogleStatus("TOMBSTONE_PROTOCOL_SWITCH_TO_TEXT") == false);
        Check(ConversationEncryption.FromGoogleStatus("TOMBSTONE_PROTOCOL_SWITCH_TO_RCS") == false);
        Check(ConversationEncryption.FromGoogleStatus("INCOMING_COMPLETE") is null);
        Console.WriteLine("PASS Google encryption system lines are read in both directions");

        var google = Chat(null);
        Check(!ConversationEncryption.IsKnownEncrypted(google, [Message("1", 1)]));
        Check(ConversationEncryption.IsKnownEncrypted(google, [Message("1", 1, switched: true), Message("2", 2)]));
        Check(!ConversationEncryption.IsKnownEncrypted(google, [Message("1", 1, switched: true), Message("2", 2, switched: false)]));
        Check(ConversationEncryption.IsKnownEncrypted(Chat(true), [Message("1", 1)]));
        Console.WriteLine("PASS Encryption is known from the network or the newest switch, never guessed");

        var encrypted = Chat(true);
        var loaded = new Dictionary<string, ChatMessage>();
        Check(new MessageItemViewModel(Message("2", 2), null, encrypted, loaded, newest: true).ShowLock);
        Check(!new MessageItemViewModel(Message("1", 1), null, encrypted, loaded, newest: false).ShowLock);
        Check(!new MessageItemViewModel(Message("2", 2), null, Chat(null), loaded, newest: true).ShowLock);
        Console.WriteLine("PASS The lock sits under the newest message of an encrypted conversation only");

        // Google words both lines "RCS chat with …"; the one that switched encryption on reads as Messages for Web has
        // it.
        var created = Message("created", 1, switched: false) with { Text = "RCS chat with Synthetic Person", EncryptionSwitch = null };
        var switchedOn = created with { Id = "private", EncryptionSwitch = true };
        var line = new MessageItemViewModel(switchedOn, created, Google(), loaded);
        Check(line.IsEncryptionLine && line.SystemBody == "Private chat with Synthetic Person");
        var plain = new MessageItemViewModel(created, null, Google(), loaded);
        Check(!plain.IsEncryptionLine && plain.SystemBody == "RCS chat with Synthetic Person");
        var other = new MessageItemViewModel(switchedOn with { Text = "Chat is now end-to-end encrypted" }, created, Google(), loaded);
        Check(other.IsEncryptionLine && other.SystemBody == "Chat is now end-to-end encrypted");
        Check(!new MessageItemViewModel(created with { EncryptionSwitch = false }, null, Google(), loaded).IsEncryptionLine);
        Console.WriteLine("PASS The line where a Google conversation became encrypted carries a lock and reads \"Private chat with\", as on the web");

        Evidence();
        Routes();
        await ViewsAsync();
    }

    // Each answer names what it rests on, so every case shows which rule produced it.
    private static void Evidence()
    {
        var google = Google();
        Check(ConversationEncryption.Decide(google, [Message("1", 1)]) == new EncryptionDecision(null, EncryptionEvidence.None));
        Check(ConversationEncryption.Decide(Chat(true), [Message("1", 1)]) == new EncryptionDecision(true, EncryptionEvidence.Network));
        Check(ConversationEncryption.Decide(google, [Message("1", 1, switched: true), Message("2", 2)]) == new EncryptionDecision(true, EncryptionEvidence.SwitchLine));

        // Saved history puts it back when no loaded line says otherwise and nothing after the switch can be missing:
        // the saved history runs on without a gap to minute 5, and loaded history reaches back past it.
        var savedOn = google with { SavedSwitch = new(true, At(1), At(5)) };
        Check(ConversationEncryption.Decide(savedOn, [Message("4", 4), Message("9", 9)]) == new EncryptionDecision(true, EncryptionEvidence.SavedHistory));
        // A gap between minutes 5 and 6 could hold a switch off, so the saved line vouches for nothing: unknown, not
        // "no".
        Check(ConversationEncryption.Decide(savedOn, [Message("6", 6), Message("9", 9)]) == new EncryptionDecision(null, EncryptionEvidence.None));
        // With no run beyond the line itself, loaded history has to reach back to the line.
        var lineOnly = google with { SavedSwitch = new(true, At(3)) };
        Check(ConversationEncryption.Decide(lineOnly, [Message("3", 3), Message("9", 9)]) == new EncryptionDecision(true, EncryptionEvidence.SavedHistory));
        Check(ConversationEncryption.Decide(lineOnly, [Message("4", 4)]).Encrypted is null && ConversationEncryption.Decide(lineOnly, []).Encrypted is null);
        // A saved switch off needs nothing to vouch for it: at worst it hides a lock.
        Check(ConversationEncryption.Decide(google with { SavedSwitch = new(false, At(3)) }, [Message("20", 20)]) == new EncryptionDecision(false, EncryptionEvidence.SavedHistory));
        Console.WriteLine("PASS A switch line in saved history counts, switched on only where nothing after it can be missing");

        // The newest line wins, loaded or saved; at the same moment the loaded one does.
        Check(ConversationEncryption.Decide(savedOn, [Message("4", 4), Message("7", 7, switched: false), Message("9", 9)]) == new EncryptionDecision(false, EncryptionEvidence.SwitchLine));
        Check(ConversationEncryption.Decide(google with { SavedSwitch = new(false, At(8)) }, [Message("2", 2, switched: true), Message("9", 9)]) == new EncryptionDecision(false, EncryptionEvidence.SavedHistory));
        Check(ConversationEncryption.Decide(google with { SavedSwitch = new(false, At(2)) }, [Message("2", 2, switched: true), Message("9", 9)]) == new EncryptionDecision(true, EncryptionEvidence.SwitchLine));
        // What the network says outright beats every line: a Google conversation that sends by text is not encrypting.
        Check(ConversationEncryption.Decide(savedOn with { IsEncrypted = false }, [Message("1", 1, switched: true), Message("4", 4)]) == new EncryptionDecision(false, EncryptionEvidence.Network));
        Console.WriteLine("PASS The newest switch line decides, loaded or saved, and a conversation that sends by text is never encrypted");

        // The MLS line that came with iPhone-to-Android encryption has not been observed, so it says nothing either
        // way: on its own it leaves encryption unknown, and after a switch on it neither adds nor removes the lock.
        Check(ConversationEncryption.FromGoogleStatus("MESSAGE_STATUS_TOMBSTONE_MLS") is null && ConversationEncryption.FromGoogleStatus("276") is null);
        var mls = ConversationEncryption.FromGoogleStatus("MESSAGE_STATUS_TOMBSTONE_MLS");
        Check(ConversationEncryption.Decide(google, [Message("1", 1, switched: mls), Message("2", 2)]) == new EncryptionDecision(null, EncryptionEvidence.None));
        Check(ConversationEncryption.Decide(google, [Message("1", 1, switched: true), Message("2", 2, switched: mls), Message("3", 3)]) == new EncryptionDecision(true, EncryptionEvidence.SwitchLine));
        Console.WriteLine("PASS The MLS line stays unknown and never makes a lock");
    }

    private static void Routes()
    {
        var on = Google() with { IsEncrypted = true };
        // Google marks each message that went encrypted, and only that mark makes its lock: an RCS message it did not
        // mark (one from before a group switched) gets none, however encrypted the conversation is now.
        Check(ConversationEncryption.LockAllowed(Message("1", 1, transport: "RCS", marked: true), on));
        Check(!ConversationEncryption.LockAllowed(Message("1", 1, transport: "RCS"), on));
        Check(ConversationEncryption.LockAllowed(Message("1", 1, transport: "RCS", marked: true), on with { IsEncrypted = null }));
        Check(!ConversationEncryption.LockAllowed(Message("1", 1, transport: "SMS"), on) && !ConversationEncryption.LockAllowed(Message("1", 1, transport: "MMS"), on));
        Check(!ConversationEncryption.LockAllowed(Message("1", 1), on));
        // One still sending is not marked yet, whatever it carried.
        Check(!ConversationEncryption.LockAllowed(Message("1", 1, transport: "RCS", marked: true) with { Delivery = new("LOCAL_SENDING", null, null, null, new Dictionary<string, bool?>()) }, on));
        // Messenger reports no route at all and says encryption outright; a text route still never gets the lock.
        var messenger = Chat(true) with { Id = "messenger:c", Network = "Messenger" };
        Check(ConversationEncryption.LockAllowed(Message("1", 1), messenger) && !ConversationEncryption.LockAllowed(Message("1", 1, transport: "SMS"), messenger));
        // The newest marked message makes a Google conversation encrypted, unless a switch off, loaded or saved,
        // follows it.
        Check(ConversationEncryption.Decide(Google(), [Message("1", 1, transport: "RCS", marked: true)]) == new EncryptionDecision(true, EncryptionEvidence.Message));
        Check(ConversationEncryption.Decide(Google(), [Message("1", 1, transport: "RCS", marked: true), Line(2, false)]) == new EncryptionDecision(false, EncryptionEvidence.SwitchLine));
        Check(ConversationEncryption.Decide(Google() with { SavedSwitch = new(false, At(2)) }, [Message("1", 1, transport: $"RCS", marked: true)]) == new EncryptionDecision(false, EncryptionEvidence.SavedHistory));
        Check(ConversationEncryption.Decide(Google(), [Line(1, false), Message("2", 2, transport: "RCS", marked: true)]) == new EncryptionDecision(true, EncryptionEvidence.Message));
        Check(ConversationEncryption.Decide(Google() with { IsEncrypted = false }, [Message("1", 1, transport: "RCS", marked: true)]).Encrypted == false);
        Console.WriteLine("PASS The lock needs the message itself to have gone encrypted: Google's own mark, never SMS, MMS or an unmarked message");
    }

    private static async Task ViewsAsync()
    {
        var chat = Google();
        // An SMS fallback in an encrypted conversation: the conversation is still known encrypted, and the SMS message,
        // newest though it is, gets no lock. Nor does anything older: there is one place for a lock, and it is empty.
        var smsLast = await OpenAsync(chat, [Line(1, true), Message("2", 2, transport: "RCS", marked: true), Message("3", 3, transport: "SMS", outgoing: true)]);
        Check(smsLast.Locks == 0 && smsLast.NewestEncrypted == true);
        var rcsLast = await OpenAsync(chat, [Line(1, true), Message("2", 2, transport: "SMS"), Message("3", 3, transport: "RCS", marked: true)]);
        Check(rcsLast.Locks == 1 && rcsLast.NewestLocked);
        var unreported = await OpenAsync(chat, [Line(1, true), Message("2", 2)]);
        Check(unreported.Locks == 0 && unreported.NewestEncrypted == true);
        // With no switch line loaded at all, the marked message alone makes both the conversation's answer and the
        // lock.
        var markedOnly = await OpenAsync(chat, [Message("1", 1, transport: "RCS"), Message("2", 2, transport: "RCS", marked: true)]);
        Check(markedOnly.Locks == 1 && markedOnly.NewestLocked && markedOnly.NewestEncrypted == true);
        // An unmarked RCS message after a switch on is not claimed.
        var unmarked = await OpenAsync(chat, [Line(1, true), Message("2", 2, transport: "RCS")]);
        Check(unmarked.Locks == 0 && unmarked.NewestEncrypted == true);
        Console.WriteLine("PASS An SMS fallback or an unmarked message never gets the lock, and a message Google marked encrypted does");

        // Saved history seeds the conversation's answer when the loaded page has no switch line, and a gap after it
        // leaves it unknown; the lock still waits for a marked message.
        var seeded = await OpenAsync(chat with { SavedSwitch = new(true, At(0), At(2)) }, [Message("1", 1, transport: $"RCS"), Message("3", 3, transport: $"RCS", marked: true)]);
        Check(seeded.Locks == 1 && seeded.NewestLocked && seeded.NewestEncrypted == true);
        var gapped = await OpenAsync(chat with { SavedSwitch = new(true, At(0), At(0)) }, [Message("1", 1, transport: $"RCS"), Message("3", 3, transport: $"RCS")]);
        Check(gapped.Locks == 0 && gapped.NewestEncrypted is null);
        // A newer switch off in the loaded page beats the saved switch on.
        var switchedOff = await OpenAsync(chat with { SavedSwitch = new(true, At(0), At(5)) }, [Message("1", 1, transport: $"RCS"), Line(2, false), Message("3", 3, transport: $"RCS")]);
        Check(switchedOff.Locks == 0 && switchedOff.NewestEncrypted == false);
        // Unknown stays unknown for Message details too, rather than "not encrypted".
        var nothing = await OpenAsync(chat, [Message("1", 1, transport: "RCS")]);
        Check(nothing.Locks == 0 && nothing.NewestEncrypted is null);
        Console.WriteLine("PASS Saved history puts the lock back without a switch line loaded, and anything uncertain leaves encryption unknown");
    }

    private static async Task<(int Locks, bool NewestLocked, bool? NewestEncrypted)> OpenAsync(ChatSummary chat, ChatMessage[] rows)
    {
        var reader = new Reader(chat, rows);
        using var history = new ConversationViewModel(reader, new());
        await history.OpenAsync(chat);
        var newest = history.Messages.Last(row => row.Message.Type != "system");
        return (history.Messages.Count(row => row.ShowLock), newest.ShowLock, newest.SourceChat.IsEncrypted);
    }

    private static DateTimeOffset At(int minute) => new(2026, 9, 14, 12, minute, 0, TimeSpan.Zero);
    private static ChatSummary Chat(bool? encrypted) => new("c", "a", "Chat", "Network", "single", null, 0, false, false, false, false,
        null, null, [], null, null, ChatCapabilities.Unknown, [], 0, IsEncrypted: encrypted);
    private static ChatSummary Google() => Chat(null) with { Id = "google-direct:c", Network = "Google Messages" };
    private static ChatMessage Message(string id, int minute, bool? switched = null, string? transport = null, bool outgoing = false, bool marked = false) =>
        new(id, "google-direct:c", outgoing ? "me" : "them", null, At(minute), id, "text", switched is null ? "text" : "system", outgoing, false, false,
            null, null, [], [], new(outgoing ? "SUCCESS" : null, null, null, null, new Dictionary<string, bool?>()), transport, EncryptionSwitch: switched, IsEncrypted: marked ? true : null);
    // A visible system line, as Google words a switch.
    private static ChatMessage Line(int minute, bool on) => Message("line" + minute, minute, switched: on);
    private static void Check(bool value) { if (!value) throw new Exception("Encryption lock assertion failed"); }

    private sealed class Reader(ChatSummary chat, ChatMessage[] rows) : IChatReader
    {
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(rows, false, null, null));
    }
}
