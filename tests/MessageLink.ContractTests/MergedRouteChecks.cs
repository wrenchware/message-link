using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// The merged route: which member a merged conversation's text goes through and why, where the person last wrote, the
// last message sent, and the look further back through older pages. The window, its picker, Send's card and mlink all
// read this one answer.
internal static class MergedRouteChecks
{
    private static readonly DateTimeOffset At = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly ChatSummary Google = Chat("google:pat", "Google Messages", 1);
    private static readonly ChatSummary Messenger = Chat("messenger:pat", "Messenger", 2);
    private static readonly ChatSummary Voice = Chat("gvoice:pat", "Google Voice", 3);
    private static readonly ChatSummary[] Routes = [Google, Messenger, Voice];

    public static async Task RunAsync()
    {
        static bool Never(ChatSummary _) => false;
        MergedRoute? Choose(MergedConversation? group = null, IReadOnlyList<ChatSummary>? routes = null, Func<ChatSummary, bool>? signIn = null,
            IEnumerable<ChatMessage>? loaded = null, IEnumerable<OutgoingMessage>? sending = null) =>
            MergedRoute.Choose(group, routes ?? Routes, signIn ?? Never, loaded ?? [], sending);
        var plain = Group();
        var pinned = plain with { PinnedRoute = new(Voice.Id, At) };
        var chosen = plain with { SendingRoute = new(Messenger.Id, At.AddMinutes(10)) };
        bool GoogleWaits(ChatSummary chat) => chat.Id == Google.Id;
        bool VoiceWaits(ChatSummary chat) => chat.Id == Voice.Id;

        // A pin holds whatever the person wrote; while its service waits on sign-in it is passed over, not forgotten,
        // and with nothing else it stays.
        Check(Choose(pinned, loaded: [Said(Google, "in", 30)]) is { Basis: MergedRouteBasis.Pinned, Chat.Id: "gvoice:pat", WaitingPin: null, Proven: true });
        Check(Choose(pinned, signIn: VoiceWaits, loaded: [Said(Google, "in", 30)]) is { Basis: MergedRouteBasis.Answered, Chat.Id: "google:pat", WaitingPin.Id: "gvoice:pat" });
        Check(Choose(pinned, routes: [Voice], signIn: VoiceWaits) is { Basis: MergedRouteBasis.PinnedOnly, Chat.Id: "gvoice:pat", Proven: true });
        Check(Choose(pinned with { PinnedRoute = new("gone", At) }, loaded: [Said(Google, "in", 30)]) is { Basis: MergedRouteBasis.Answered, WaitingPin: null });
        Console.WriteLine("PASS merged route: a pin holds, is passed over while its service waits on sign-in, and stays with nowhere else to send");

        // A Send using choice holds over what is on screen: the merge's copy is ended by a newer incoming text
        // (EndsChoice), not the route's answer, which a service's clock ahead of this PC's would end at once.
        Check(Choose(chosen, loaded: [Said(Google, "old", 5)]) is { Basis: MergedRouteBasis.Chosen, Chat.Id: "messenger:pat", Choice.ChatId: "messenger:pat" });
        Check(Choose(chosen, loaded: [Said(Google, "skewed", 11)], routes: [Google with { Preview = Said(Google, "p", 12) }, Messenger, Voice])
            is { Basis: MergedRouteBasis.Chosen, Chat.Id: "messenger:pat" });
        Check(Choose(chosen with { SendingRoute = null }, loaded: [Said(Google, "new", 11)]) is { Basis: MergedRouteBasis.Answered, Chat.Id: "google:pat", Choice: null });
        // Only a newer incoming text ends it: not an edit, a call, the user's own message or an older one.
        var choice = chosen.SendingRoute!;
        Check(MergedRoute.EndsChoice(Said(Google, "new", 11), choice) && !MergedRoute.EndsChoice(Said(Google, "same", 10), choice) &&
            !MergedRoute.EndsChoice(Said(Google, "edit", 11) with { EditedAt = At.AddMinutes(11) }, choice) &&
            !MergedRoute.EndsChoice(Said(Google, "call", 12) with { CallKind = "missed" }, choice) && !MergedRoute.EndsChoice(Sent(Google, "out", 13), choice));
        // A choice made now counts from past every text shown that would end it, a service's clock ahead of this PC's
        // included, and from now when nothing shown is newer.
        var now = At.AddMinutes(10);
        Check(MergedRoute.ChoiceTime(now, [Said(Google, "ahead", 15), Said(Voice, "older", 5), Sent(Messenger, "own", 20), null]) == At.AddMinutes(15) &&
            MergedRoute.ChoiceTime(now, [Said(Google, "call", 15) with { CallKind = "missed" }, Said(Voice, "older", 5)]) == now);
        // Conversations added: a choice counts from past what they hold, but one a text on the merge's routes ended
        // already stays ended.
        var held = new ManualSendingRoute(Messenger.Id, At.AddMinutes(10));
        Check(MergedRoute.Carried(held, now, [Said(Google, "older", 5)], [Said(Voice, "added", 25)])?.ChosenAt == At.AddMinutes(25) &&
            MergedRoute.Carried(held, At.AddMinutes(12), [Said(Google, "ended", 15)], [Said(Voice, "added", 25)]) == held &&
            MergedRoute.Carried(null, now, [], [Said(Voice, "added", 25)]) is null);
        // A choice of a route whose service waits, with a pin waiting too, goes to the next rule.
        Check(Choose(chosen with { SendingRoute = new(Google.Id, At.AddMinutes(10)), PinnedRoute = new(Voice.Id, At) }, signIn: chat => chat.Id != Messenger.Id)
            is { Basis: MergedRouteBasis.Only, Chat.Id: "messenger:pat" });
        Console.WriteLine("PASS merged route: Send using holds until the merge ends it, which only a newer incoming text does");

        // Where the person last wrote, loaded, beats every preview; the only route needs no proof.
        Check(Choose(plain, routes: [Google with { Preview = Said(Google, "p", 40) }, Messenger, Voice], loaded: [Said(Messenger, "in", 20), Sent(Voice, "out", 30)])
            is { Basis: MergedRouteBasis.Answered, Chat.Id: "messenger:pat", Proven: true, FromPreviews: false });
        Check(Choose(plain, routes: [Messenger]) is { Basis: MergedRouteBasis.Only, Chat.Id: "messenger:pat" });
        // From the previews: theirs and newest of all, theirs behind something newer of the user's own, or nobody's:
        // the most recently active.
        Check(Choose(plain, routes: [Google with { Preview = Said(Google, "p", 40) }, Messenger with { Preview = Sent(Messenger, "o", 30) }, Voice])
            is { Basis: MergedRouteBasis.Previewed, Chat.Id: "google:pat", Proven: true, FromPreviews: true });
        Check(Choose(plain, routes: [Google with { Preview = Said(Google, "p", 20) }, Messenger with { Preview = Sent(Messenger, "o", 30) }, Voice])
            is { Basis: MergedRouteBasis.NewestPreview, Chat.Id: "google:pat", Proven: false });
        Check(Choose(plain) is { Basis: MergedRouteBasis.MostRecent, Chat.Id: "gvoice:pat", Proven: false });
        Check(Choose(plain, routes: []) is null);
        Console.WriteLine("PASS merged route: where they last wrote, then the only route, then the previews, then the most recently active");

        // Where the person last wrote is every route's, a service waiting on sign-in included: loaded, else their
        // newest preview.
        Check(Choose(pinned, signIn: GoogleWaits, loaded: [Said(Google, "in", 20), Said(Messenger, "older", 10)]) is { Basis: MergedRouteBasis.Pinned, Heard.Id: "in" });
        Check(Choose(plain, routes: [Google with { Preview = Said(Google, "p", 20) }, Messenger with { Preview = Said(Messenger, "q", 25) }, Voice]) is { Heard.Id: "q" });
        Check(Choose(plain, routes: [Google with { Preview = Said(Google, "p", 50) }, Messenger, Voice], loaded: [Said(Messenger, "in", 20)]) is { Heard.Id: "in" });
        Check(Choose(plain, loaded: [Sent(Google, "out", 20)]) is { Heard: null });
        // The last message sent: the newest that went, a send on its way counted at the moment it was made; not one
        // refused, failed or deleted.
        Check(Choose(plain, loaded: [Sent(Google, "a", 1), Sent(Messenger, "b", 2), Said(Voice, "in", 3)]) is { LastSent: { ChatId: "messenger:pat", Message.Id: "b" } });
        Check(Choose(plain, loaded: [Sent(Google, "a", 1)], sending: [Outgoing(Voice, 2, OutgoingState.Pending)]) is { LastSent: { ChatId: "gvoice:pat", Message: null } });
        Check(Choose(plain, loaded: [Sent(Google, "a", 1)], sending: [Outgoing(Voice, 2, OutgoingState.Rejected), Outgoing(Chat("instagram:pat", "Instagram", 0), 3, OutgoingState.Sending)])
            is { LastSent.ChatId: "google:pat" });
        Check(Choose(plain, loaded: [Sent(Google, "a", 1), Sent(Messenger, "f", 2) with { Delivery = Delivery("FAIL_PERMANENT") }, Sent(Voice, "d", 3) with { IsDeleted = true }])
            is { LastSent.ChatId: "google:pat" });
        Check(Choose(plain, loaded: [Said(Google, "in", 1)]) is { LastSent: null });
        Console.WriteLine("PASS merged route: where the person last wrote and the last message sent, a send on its way counted");

        // Further back: a route from the previews waits for the older pages, which settle it by the person's newest
        // incoming message there.
        var previewed = new[] { Google with { Preview = Said(Google, "p", 20) }, Messenger with { Preview = Sent(Messenger, "o", 30) }, Voice };
        var reads = 0;
        MergedPages Pages(params Page<ChatMessage>[] pages) => (cursor, _) =>
        {
            reads++;
            return Task.FromResult(pages[int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture)]);
        };
        Page<ChatMessage> Older(int next, params ChatMessage[] items) => new(items, true, next.ToString(System.Globalization.CultureInfo.InvariantCulture), null);
        Page<ChatMessage> Last(params ChatMessage[] items) => new(items, false, null, null);
        Task<MergedRoute?> Back(MergedConversation group, IReadOnlyList<ChatSummary> routes, MergedPages pages, IReadOnlyList<ChatMessage>? loaded = null,
            Func<ChatSummary, bool>? signIn = null, string? cursor = "0") =>
            MergedRoute.ChooseAsync(group, routes, signIn ?? Never, loaded ?? [Sent(Messenger, "o", 30)], null, cursor, pages, CancellationToken.None);
        Check(Choose(plain, routes: previewed, loaded: [Sent(Messenger, "o", 30)])!.LooksBack([Sent(Messenger, "o", 30)]));
        Check(await Back(plain, previewed, Pages(Older(1, Sent(Google, "x", 18)), Last(Said(Messenger, "m", 15), Said(Voice, "v", 12))))
            is { Basis: MergedRouteBasis.Answered, Chat.Id: "messenger:pat", OlderUnread: false } && reads == 2);
        Check(await Back(plain, previewed, Pages(Last(Sent(Google, "x", 18)))) is { Basis: MergedRouteBasis.MostRecent, Chat.Id: "gvoice:pat" });
        // A page that can't be read, or one still refreshing, leaves the guess, said to be unchecked; so does one that
        // throws.
        Check(await Back(plain, previewed, Pages(new Page<ChatMessage>([], true, "1", null, Warning: "partial"))) is { Basis: MergedRouteBasis.NewestPreview, OlderUnread: true });
        Check(await Back(plain, previewed, Pages(new Page<ChatMessage>([], true, "1", null, IsRefreshing: true))) is { OlderUnread: true });
        Check(await Back(plain, previewed, (_, _) => throw new IOException("offline")) is { Basis: MergedRouteBasis.NewestPreview, OlderUnread: true });
        // Nothing older, a proven route, or a pin waiting on sign-in reads nothing.
        reads = 0;
        Check(await Back(plain, previewed, Pages(), cursor: null) is { Basis: MergedRouteBasis.NewestPreview, OlderUnread: false } &&
            await Back(plain, previewed, Pages(), loaded: [Said(Google, "in", 20)]) is { Basis: MergedRouteBasis.Answered } &&
            await Back(pinned, previewed, Pages()) is { Basis: MergedRouteBasis.Pinned } &&
            await Back(pinned, previewed, Pages(), signIn: VoiceWaits) is { WaitingPin.Id: "gvoice:pat", OlderUnread: false } && reads == 0);
        // A choice older than everything loaded: an incoming text after it further back ends it; one before it, or the
        // page reaching it, keeps it.
        var newerThanChoice = new[] { Sent(Messenger, "o1", 40), Sent(Messenger, "o2", 41) };
        Check(await Back(chosen, Routes, Pages(Last(Said(Google, "after", 15))), loaded: newerThanChoice) is { Basis: MergedRouteBasis.Answered, Chat.Id: "google:pat" });
        Check(await Back(chosen, Routes, Pages(Last(Said(Google, "before", 5))), loaded: newerThanChoice) is { Basis: MergedRouteBasis.Chosen });
        Check(await Back(chosen, Routes, Pages(Older(1, Sent(Google, "x", 9)), Last(Said(Google, "after", 15))), loaded: newerThanChoice) is { Basis: MergedRouteBasis.Chosen });
        Check(await Back(chosen, Routes, Pages(Last(Said(Google, "edit", 15) with { EditedAt = At.AddMinutes(16) })), loaded: newerThanChoice) is { Basis: MergedRouteBasis.Chosen });
        reads = 0;
        Check(await Back(chosen, Routes, Pages(), loaded: [Sent(Messenger, "o0", 9), .. newerThanChoice]) is { Basis: MergedRouteBasis.Chosen } && reads == 0);
        Console.WriteLine("PASS merged route looks further back for a route from the previews or an older choice, and says when it couldn't");
    }

    private static MergedConversation Group() => new("merged:pat", "Pat", Routes);

    private static ChatSummary Chat(string id, string network, int minute) => new(id, "account", "Pat", network, "single", At.AddMinutes(minute), 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [], 2);

    private static MessageDelivery Delivery(string? state = null) => new(state, null, null, null, new Dictionary<string, bool?>());

    private static ChatMessage Said(ChatSummary route, string id, int minute) =>
        new(id, route.Id, "person", "Pat", At.AddMinutes(minute), minute.ToString("D6") + id, "hi", "text", false, false, false, null, null, [], [], Delivery());

    private static ChatMessage Sent(ChatSummary route, string id, int minute) => Said(route, id, minute) with { SenderId = "self", IsOutgoing = true };

    private static OutgoingMessage Outgoing(ChatSummary route, int minute, OutgoingState state) => new("local:" + minute, route.Id, "hi", At.AddMinutes(minute), state);

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Merged route assertion failed at MergedRouteChecks.cs:{line}"); }
}
