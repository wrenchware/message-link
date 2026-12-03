using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Send's change-of-service card in a merged conversation: when it asks, what it says, and the pinned route's one-time
// reminder.
internal static class RouteConfirmationChecks
{
    private static readonly DateTimeOffset At = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private const string Merged = "merged:alex";
    private static readonly ConversationMember Rcs = new("google:rcs", "Google Messages · Alex", "Google Messages", Detail: "+15550100100", Kind: "RCS");
    private static readonly ConversationMember Sms = new("google:sms", "Google Messages · Alex", "Google Messages", Detail: "+15550100100", Kind: "SMS");
    private static readonly ConversationMember OtherNumber = new("google:work", "Google Messages · Alex", "Google Messages", Detail: "+15550100200");
    private static readonly ConversationMember Messenger = new("messenger:alex", "Messenger · Alex", "Messenger");
    private static readonly ConversationMember Voice = new("gvoice:alex", "Google Voice · Alex", "Google Voice");
    private static readonly ConversationMember[] Routes = [Rcs, Messenger, Voice];

    public static Task RunAsync()
    {
        static bool Never(string _) => false;
        RouteAsk? Ask(string selected, IEnumerable<ChatMessage> rows, bool replying = false, PinnedSendingRoute? pin = null,
            Func<string, bool>? seen = null, IReadOnlyList<ConversationMember>? routes = null, string transport = "", IEnumerable<OutgoingMessage>? sending = null) =>
            RouteConfirmation.Ask(routes ?? Routes, selected, transport, MergedRoute.Choose(null, [.. (routes ?? Routes).Select(Summary)], _ => false, rows, sending),
                replying, Merged, pin, seen ?? Never);

        // Nothing sent here yet: nothing to set the route against.
        Check(Ask(Messenger.Id, [Said(Rcs, "in", 1)]) is null);
        // The last message sent went by Google; the next would go by Messenger.
        var change = Ask(Messenger.Id, [Sent(Rcs, "out", 1, "RCS"), Said(Messenger, "in", 2)]);
        Check(change is { Kind: RouteAskKind.Change, ReminderKey: null } && change.Route == Messenger && change.Other == Rcs);
        Check(Text(change!.Title) == "Send with Messenger?" && Text(change.Line("Alex")) == "Your last message went by Google Messages · RCS.");
        // The service names carry their service, Google with its route, for their colour.
        Check(change.Title[1] is { Network: "Messenger", Transport: "" } && change.Line("Alex")[1] is { Network: "Google Messages", Transport: "RCS" });
        Check(change.KeepWords("Alex") == "Always use for Alex");
        Check(change.Spoken("Alex") == "Send with Messenger? Your last message went by Google Messages · RCS.");
        // The same route as the last one sent asks nothing; the newest sent message decides, by time.
        Check(Ask(Messenger.Id, [Sent(Rcs, "a", 1), Sent(Messenger, "b", 2)]) is null);
        Check(Ask(Messenger.Id, [Sent(Messenger, "b", 2), Sent(Rcs, "a", 1)]) is null);
        Check(Ask(Rcs.Id, [Sent(Messenger, "b", 2), Sent(Rcs, "a", 1)]) is { Kind: RouteAskKind.Change });
        // A reply's route is the quoted message's: never asked.
        Check(Ask(Messenger.Id, [Sent(Rcs, "out", 1)], replying: true) is null);
        // One route, or a route not among them, never asks.
        Check(Ask(Messenger.Id, [Sent(Rcs, "out", 1)], routes: [Messenger]) is null);
        Check(Ask("gone", [Sent(Rcs, "out", 1)]) is null);
        Console.WriteLine("PASS route confirmation asks when the next message leaves by another service than the last one sent, never for a reply");

        // Google's RCS and SMS threads at one number are one route here: the phone decides between them. Another number
        // is another route.
        Check(Ask(Sms.Id, [Sent(Rcs, "out", 1)], routes: [Rcs, Sms, Messenger]) is null);
        Check(Ask(Rcs.Id, [Sent(Sms, "out", 1)], routes: [Rcs, Sms, Messenger]) is null);
        Check(Ask(OtherNumber.Id, [Sent(Rcs, "out", 1)], routes: [Rcs, OtherNumber, Messenger]) is { Kind: RouteAskKind.Change });
        // A number not known is not taken for the same one.
        Check(Ask(Sms.Id, [Sent(Rcs, "out", 1)], routes: [Rcs with { Detail = null }, Sms, Messenger]) is { Kind: RouteAskKind.Change });
        Console.WriteLine("PASS route confirmation leaves Google's RCS and SMS at one number to the phone, and asks for another number");

        // A send still on its way counts as sent, so two quick sends ask once; one its service refused, or one kept for
        // later, does not. A send on its way counts by when it was made (the outbox), not where its row is drawn: the
        // row goes after what was sent before it and is filtered with the history. Drawn after a newer Google message
        // from another device, it still is the older one.
        Check(Ask(Messenger.Id, [Sent(Rcs, "out", 3), Local(Sent(Messenger, "local:1", 4), LocalSendState.Pending)],
            sending: [Outgoing(Messenger, 2, OutgoingState.Pending)]) is { Kind: RouteAskKind.Change, Other.Id: "google:rcs" });
        Check(Ask(Messenger.Id, [Sent(Rcs, "out", 1), Local(Sent(Messenger, "local:1", 2), LocalSendState.Pending)]) is { Kind: RouteAskKind.Change });
        // A send its service says failed did not go.
        Check(Ask(Rcs.Id, [Sent(Messenger, "out", 1), Sent(Rcs, "failed", 2) with { Delivery = Delivery("FAIL_PERMANENT") }]) is { Kind: RouteAskKind.Change });
        // The outbox's own send counts where the history does not draw it (filtered to one service): a refused one does
        // not.
        Check(Ask(Messenger.Id, [Sent(Rcs, "out", 1)], sending: [Outgoing(Messenger, 2, OutgoingState.Sending)]) is null);
        Check(Ask(Messenger.Id, [Sent(Rcs, "out", 1)], sending: [Outgoing(Messenger, 2, OutgoingState.Pending)]) is null);
        Check(Ask(Messenger.Id, [Sent(Rcs, "out", 1)], sending: [Outgoing(Messenger, 2, OutgoingState.Rejected)]) is { Kind: RouteAskKind.Change });
        Check(Ask(Messenger.Id, [Sent(Rcs, "out", 3)], sending: [Outgoing(Messenger, 2, OutgoingState.Pending)]) is { Kind: RouteAskKind.Change, Other.Id: "google:rcs" });
        Check(Ask(Rcs.Id, [Sent(Rcs, "out", 1)], sending: [Outgoing(Messenger, 2, OutgoingState.Sending)]) is { Kind: RouteAskKind.Change, OtherTransport: "" });
        Check(Ask(Messenger.Id, [Sent(Rcs, "out", 1), Sent(Messenger, "later", 9) with { Delivery = Delivery(ScheduledSendRows.Scheduled) }]) is { Kind: RouteAskKind.Change });
        // Deleted, hidden and system rows are not a message sent.
        Check(Ask(Messenger.Id, [Sent(Rcs, "out", 1), Sent(Messenger, "gone", 2) with { IsDeleted = true }]) is { Kind: RouteAskKind.Change });
        Check(Ask(Messenger.Id, [Sent(Rcs, "out", 1), Sent(Messenger, "sys", 2) with { Type = "system" }]) is { Kind: RouteAskKind.Change });
        // A row in the history twice (the loaded copy and the drawn one) is still one message.
        var row = Sent(Rcs, "out", 1);
        Check(Ask(Messenger.Id, [row, row]) is { Kind: RouteAskKind.Change });
        Console.WriteLine("PASS route confirmation counts a send on its way, and not a refused, scheduled or deleted one");

        // "Always use" on: the change card never shows; the reminder shows when the person's last message came by
        // another service.
        var pin = new PinnedSendingRoute(Rcs.Id, At);
        Check(Ask(Rcs.Id, [Sent(Messenger, "out", 1)], pin: pin) is null);
        var reminder = Ask(Rcs.Id, [Sent(Rcs, "out", 1, "RCS"), Said(Messenger, "in", 2)], pin: pin, transport: "RCS");
        Check(reminder is { Kind: RouteAskKind.PinReminder } && reminder.Route == Rcs && reminder.Other == Messenger &&
            reminder.ReminderKey == RouteConfirmation.ReminderKey(Merged, pin));
        Check(Text(reminder!.Title) == "Send with Google Messages · RCS?" &&
            Text(reminder.Line("Alex")) == "\"Always use\" is on for Alex. Their last message came by Messenger.");
        // Once confirmed on this device, it doesn't ask again for that pin.
        Check(Ask(Rcs.Id, [Said(Messenger, "in", 2)], pin: pin, seen: key => key == reminder.ReminderKey) is null);
        // Another number of the pinned service, or Google's other thread at the number, is not another service.
        var voiceWork = new ConversationMember("gvoice:work", "Google Voice · Alex", "Google Voice", Detail: "+15550100300");
        Check(Ask(Voice.Id, [Said(voiceWork, "in", 2)], pin: pin with { ChatId = Voice.Id }, routes: [Rcs, Voice, voiceWork]) is null);
        Check(Ask(Rcs.Id, [Said(Sms, "in", 2)], pin: pin, routes: [Rcs, Sms, Messenger]) is null);
        // Their last message came by the pinned route, or nothing came: nothing to say. Their older message elsewhere
        // doesn't count.
        Check(Ask(Rcs.Id, [Said(Messenger, "in", 1), Said(Rcs, "in2", 2)], pin: pin) is null);
        Check(Ask(Rcs.Id, [Sent(Rcs, "out", 1)], pin: pin) is null);
        // Pinned again (a new time), or another route pinned, is a new pin: it asks again.
        Check(RouteConfirmation.ReminderKey(Merged, pin) != RouteConfirmation.ReminderKey(Merged, pin with { PinnedAt = At.AddMinutes(1) }) &&
            RouteConfirmation.ReminderKey(Merged, pin) != RouteConfirmation.ReminderKey(Merged, pin with { ChatId = Messenger.Id }) &&
            RouteConfirmation.ReminderKey(Merged, pin) != RouteConfirmation.ReminderKey("merged:other", pin));
        // The tag is one-way: no conversation id or number in it.
        Check(RouteConfirmation.ReminderKey(Merged, pin) is { Length: 16 } tag && !tag.Contains("google", StringComparison.Ordinal) && !tag.Contains("555", StringComparison.Ordinal));
        // A reply is exempt here too, and a pin passed over (its service waits on sign-in) asks as any other route
        // does.
        Check(Ask(Rcs.Id, [Said(Messenger, "in", 2)], pin: pin, replying: true) is null);
        Check(Ask(Messenger.Id, [Sent(Rcs, "out", 1)], pin: pin) is { Kind: RouteAskKind.Change });
        Console.WriteLine("PASS route confirmation's pinned reminder shows once per pin when the person wrote by another service");

        // The picker's pin words and the card's are one: a route whose service another route shares names the number.
        Check(OtherNumber.AlwaysUseFor([Rcs, OtherNumber], "Alex") == "Always use for +15550100200" && Messenger.AlwaysUseFor(Routes, "Alex") == "Always use for Alex");
        Console.WriteLine("PASS route confirmation and Send using say Always use in one way");
        return Task.CompletedTask;
    }

    private static string Text(IEnumerable<RouteAskWords> words) => string.Concat(words.Select(w => w.Text));

    // A route as the merged route's rule sees it: only its id counts for where the person last wrote and the last
    // message sent.
    private static ChatSummary Summary(ConversationMember route) => new(route.Id, "account", "Alex", route.Network, "single", At, 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [], 2);

    private static MessageDelivery Delivery(string? state = null) => new(state, null, null, null, new Dictionary<string, bool?>());

    private static ChatMessage Said(ConversationMember route, string id, int minute) =>
        new(id, route.Id, "person", "Alex", At.AddMinutes(minute), minute.ToString("D6") + id, "hi", "text", false, false, false, null, null, [], [], Delivery());

    private static ChatMessage Sent(ConversationMember route, string id, int minute, string? transport = null) =>
        new(id, route.Id, "self", "You", At.AddMinutes(minute), minute.ToString("D6") + id, "hi", "text", true, false, false, null, null, [], [], Delivery(), transport);

    private static OutgoingMessage Outgoing(ConversationMember route, int minute, OutgoingState state) =>
        new("local:" + minute, route.Id, "hi", At.AddMinutes(minute), state);

    private static ChatMessage Local(ChatMessage message, LocalSendState state) => message with { Delivery = message.Delivery with { Local = new(state) } };

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Route confirmation assertion failed at RouteConfirmationChecks.cs:{line}"); }
}
