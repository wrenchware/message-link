using System.Text.Json;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.ViewModels;

// Where a Google Messages group's readers come from: the "Read by" names Google gives a displayed message. Each case is
// built so that only the matching rule can produce its answer: a shared first name names nobody, a full name still
// names its one person, and a displayed group message with nobody named stays Delivered.
internal static class GoogleReceiptChecks
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset Now = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);

    public static Task RunAsync()
    {
        Names();
        Stages();
        UpdatesAndWire();
        LateCopies();
        return Task.CompletedTask;
    }

    private static readonly GooglePerson GoogleMe = new("+15550000", "Me", true, "p0");
    private static readonly GoogleChat GoogleGroup = new("g", "Team", [GoogleMe,
        new("+15550001", "Ann Lee", false, "p1", First: "Ann"),
        new("+15550002", "Bob Stone", false, "p2", First: "Bob"),
        new("+15550003", "Bob Marsh", false, "p3", First: "Bob"),
        new("+15550004", "(555) 000-4", false, "p4"),
        // The same person listed twice under one number is still one person.
        new("+15550005", "Cat Poe", false, "p5", First: "Cat"), new("+15550005", "Cat Poe", false, "p6", First: "Cat")],
        "", Now, false, true, false, Transport: "RCS");

    private static GoogleMessage Displayed(params string[] names) =>
        new("m", "g", "p0", "Synthetic", Now, "OUTGOING_DISPLAYED", ReadBy: names.Length == 0 ? null : names);

    private static string[] Named(GoogleMessage message, GoogleChat chat) =>
        [.. GoogleModels.Map(message, chat).Delivery.SeenBy.Where(reader => reader.Value == true).Select(reader => reader.Key).Order(StringComparer.Ordinal)];

    private static void Names()
    {
        // The name the conversation shows, exactly.
        Check(Named(Displayed("Ann Lee"), GoogleGroup).SequenceEqual(["+15550001"]));
        // A first name nobody else has.
        Check(Named(Displayed("Ann"), GoogleGroup).SequenceEqual(["+15550001"]));
        // A first name two people share names nobody, while either full name names that one person.
        Check(Named(Displayed("Bob"), GoogleGroup).Length == 0);
        Check(Named(Displayed("Bob Marsh"), GoogleGroup).SequenceEqual(["+15550003"]));
        // Somebody with no name is named by their number, which is what the conversation shows for them.
        Check(Named(Displayed("(555) 000-4"), GoogleGroup).SequenceEqual(["+15550004"]));
        Check(Named(Displayed("Cat"), GoogleGroup).SequenceEqual(["+15550005"]));
        // A name that matches nobody, a near miss, and this account are all dropped; the rest still count.
        Check(Named(Displayed("Zed", "ann lee", "Me", "Ann", "Bob"), GoogleGroup).SequenceEqual(["+15550001"]));
        // Two people who share a name and no number cannot be told apart.
        var numberless = GoogleGroup with { Participants = [GoogleMe, new("", "Dee", false, "p7"), new("", "Dee", false, "p8")] };
        Check(Named(Displayed("Dee"), numberless).Length == 0);
        Check(Named(Displayed("Dee"), numberless with { Participants = [GoogleMe, new("", "Dee", false, "p7")] }).Length == 0);
        // One person's whole name that is another's first name could mean either, so it names nobody; the other
        // person's whole name still names them. A shown-name-first rule would give "Ann" to the contact saved as Ann.
        var shared = GoogleGroup with { Participants = [GoogleMe, new("+15550008", "Ann", false, "p8", First: "Ann"), new("+15550009", "Ann Lee", false, "p9", First: "Ann")] };
        Check(Named(Displayed("Ann"), shared).Length == 0);
        Check(Named(Displayed("Ann Lee"), shared).SequenceEqual(["+15550009"]));
        Console.WriteLine("PASS Google's Read by names count only when they pick out exactly one participant");
    }

    private static void Stages()
    {
        var everyone = Displayed("Ann Lee", "Bob Stone", "Bob Marsh", "(555) 000-4", "Cat");
        var chat = GoogleModels.Map(GoogleGroup);
        Check(Row(chat, GoogleModels.Map(everyone, GoogleGroup)).ReceiptStage == "read");
        // Displayed with some of the group named is Delivered, and displayed with nobody named is only Delivered too:
        // in a group it says somebody has read, not that everyone has.
        Check(Row(chat, GoogleModels.Map(Displayed("Ann Lee"), GoogleGroup)).ReceiptStage == "delivered");
        Check(Row(chat, GoogleModels.Map(Displayed(), GoogleGroup)).ReceiptStage == "delivered");
        // Delivered in a group says Delivered, as the phone does, and counts one: Google gives no number.
        var groupDelivered = GoogleModels.Map(Displayed() with { Status = "OUTGOING_DELIVERED" }, GoogleGroup);
        Check(Row(chat, groupDelivered).ReceiptStage == "delivered" && groupDelivered.Delivery.DeliveredParticipantCount == 1);
        Check(Row(chat, GoogleModels.Map(Displayed() with { Status = "OUTGOING_COMPLETE" }, GoogleGroup)).ReceiptStage == "sent");
        // A direct conversation keeps its own rule: displayed is read, delivered is delivered, and names are not used.
        var direct = GoogleGroup with { Group = false, Participants = [GoogleMe, new("+15550001", "Ann Lee", false, "p1", First: "Ann")] };
        var directChat = GoogleModels.Map(direct);
        var displayed = GoogleModels.Map(Displayed("Ann Lee"), direct);
        Check(Row(directChat, displayed).ReceiptStage == "read" && displayed.Delivery.SeenBy.Count == 0);
        Check(Row(directChat, GoogleModels.Map(Displayed() with { Status = "OUTGOING_DELIVERED" }, direct)).ReceiptStage == "delivered");
        // Names on a message this account did not send are not receipts.
        Check(GoogleModels.Map(Displayed("Ann Lee") with { Status = "INCOMING_COMPLETE", Sender = "p1" }, GoogleGroup).Delivery.SeenBy.Count == 0);
        Console.WriteLine("PASS A Google group says Read only once every member is named and Delivered when the phone says so, and a direct chat reads its status by its own rule");
    }

    private static void UpdatesAndWire()
    {
        // Reading is not undone: a later update naming fewer readers keeps those already named.
        var first = Displayed("Ann Lee");
        var merged = GoogleModels.MergeUpdate(first, Displayed("Bob Stone"));
        Check(merged.ReadBy!.Order(StringComparer.Ordinal).SequenceEqual(["Ann Lee", "Bob Stone"]));
        Check(GoogleModels.MergeUpdate(first, Displayed()).ReadBy!.SequenceEqual(["Ann Lee"]));
        // A message that is no longer displayed (taken out of the conversation) has no readers to keep.
        Check(GoogleModels.MergeUpdate(first, Displayed() with { Status = "OUTGOING_DELETED" }).ReadBy is null);

        var message = JsonSerializer.Deserialize<GoogleMessage>("""
            {"id":"m","chatId":"g","sender":"p0","text":"","at":"2026-09-20T12:00:00Z","status":"OUTGOING_DISPLAYED","readBy":["Ann"]}
            """, Web)!;
        var chat = JsonSerializer.Deserialize<GoogleChat>("""
            {"id":"g","title":"Team","participants":[{"id":"+15550001","name":"Ann Lee","self":false,"nativeId":"p1","first":"Ann"}],
             "preview":"","at":"2026-09-20T12:00:00Z","unread":false,"group":true}
            """, Web)!;
        Check(message.ReadBy is ["Ann"] && chat.Participants[0].First == "Ann");
        Check(Named(message, chat).SequenceEqual(["+15550001"]));
        Console.WriteLine("PASS Google readers accumulate across updates and arrive from the helper under the names it sends");
    }

    // A send whose echo arrives sending, then the phone's delivered update, and then the status-page read the pending
    // echo started answers with its copy from before that update. Held as it arrived, the copy would leave the message
    // Sent with nothing coming to correct it.
    private static void LateCopies()
    {
        var direct = GoogleGroup with { Group = false, Participants = [GoogleMe, new("+15550001", "Ann Lee", false, "p1", First: "Ann")] };
        var chat = GoogleModels.Map(direct);
        var echo = new GoogleMessage("m", "g", "p0", "Synthetic", Now, "OUTGOING_SENDING", TmpId: "txn", Transport: "RCS");
        var delivered = GoogleModels.MergeUpdate(echo, echo with { Status = "OUTGOING_DELIVERED", TmpId = null });
        var held = GoogleModels.MergeUpdate(delivered, echo with { Status = "OUTGOING_COMPLETE", TmpId = null });
        Check(held.Status == "OUTGOING_DELIVERED" && held.TmpId == "txn");
        Check(Row(chat, GoogleModels.Map(held, direct)).ReceiptStage == "delivered");
        // Earlier still (the copy from before the phone sent it) is older too, and a read message keeps its readers.
        Check(GoogleModels.MergeUpdate(delivered, echo).Status == "OUTGOING_DELIVERED");
        var read = Displayed("Ann Lee");
        var stale = GoogleModels.MergeUpdate(read, read with { Status = "OUTGOING_DELIVERED", ReadBy = null });
        Check(stale.Status == "OUTGOING_DISPLAYED" && stale.ReadBy is ["Ann Lee"]);
        // Forward moves apply, and so does anything off the line: a failure, a deletion, a retry after a failure.
        Check(GoogleModels.MergeUpdate(echo, echo with { Status = "OUTGOING_COMPLETE" }).Status == "OUTGOING_COMPLETE");
        Check(GoogleModels.MergeUpdate(delivered, delivered with { Status = "OUTGOING_DISPLAYED" }).Status == "OUTGOING_DISPLAYED");
        Check(GoogleModels.MergeUpdate(held, held with { Status = "OUTGOING_FAILED_GENERIC" }).Status == "OUTGOING_FAILED_GENERIC");
        Check(GoogleModels.MergeUpdate(read, Displayed() with { Status = "OUTGOING_DELETED" }) is { Status: "OUTGOING_DELETED", ReadBy: null });
        var failed = echo with { Status = "OUTGOING_FAILED_GENERIC" };
        Check(GoogleModels.MergeUpdate(failed, echo with { Status = "OUTGOING_RESENDING" }).Status == "OUTGOING_RESENDING");
        // A different message is never held back by this one's status.
        Check(GoogleModels.MergeUpdate(delivered, echo with { Id = "other", Status = "OUTGOING_COMPLETE" }).Status == "OUTGOING_COMPLETE");
        // The status reaches the log as Google names it, and nothing shaped otherwise does.
        Check(GoogleMessagesLog.Status("OUTGOING_DELIVERED") == "OUTGOING_DELIVERED" && GoogleMessagesLog.Status("see you at 5") == "other" &&
            GoogleMessagesLog.Status(null) == "other");
        Console.WriteLine("PASS A Google message's status never moves back to an older copy's, so a page read that crosses an update keeps Delivered");
    }

    private static MessageItemViewModel Row(ChatSummary chat, ChatMessage message) =>
        new(message, null, chat, new Dictionary<string, ChatMessage> { [message.Id] = message });
    private static void Check(bool value) { if (!value) throw new Exception("Google receipt assertion failed"); }
}
