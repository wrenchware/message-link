using MessageLink.Core.Messaging;
using MessageLink.Presentation.ViewModels;

// Whose face sits under which message. The backend decides where each reader's face belongs, because that needs the
// whole conversation: a person never counts as reading their own message, so a rule that only compares a message with
// the one after it puts a face at the end of every run of somebody else's. These check what the row does with that
// answer — who is drawn, who is left out, and when the row knows to redraw.
internal static class ReadReceiptChecks
{
    public static Task RunAsync()
    {
        var group = Chat("group", [Person("me", "You", self: true), Person("ann", "Ann"), Person("bob", "Bob")]);
        // Both have read the first message; only Ann has read the second, so that is where her face belongs.
        var first = Message("1", "me", 100, seenBy: ["ann", "bob"], mark: ["bob"]);
        var second = Message("2", "me", 200, seenBy: ["ann"], mark: ["ann"]);
        var third = Message("3", "me", 300);

        var rows = Rows(group, [first, second, third]);
        Check(Names(rows[0]) == "Bob");
        Check(Names(rows[1]) == "Ann");
        Check(Names(rows[2]) == "");
        Console.WriteLine("PASS Each reader's face is drawn where the backend marked it");

        // Reading this far is not the same as being drawn here: only the mark puts a face on a row.
        Check(Names(Rows(group, [Message("9", "me", 900, seenBy: ["ann", "bob"])])[0]) == "");
        Console.WriteLine("PASS Having read a message does not by itself draw a face on it");

        // A read-position face can sit on its sender's message; this account is never shown.
        var fromAnn = Message("4", "ann", 400, seenBy: ["bob"], mark: ["ann", "me", "bob"]);
        Check(Names(Rows(group, [fromAnn])[0]) == "Ann, Bob");
        Console.WriteLine("PASS Read-position faces can include the sender, but never this account");

        // Somebody who has left the group, or whose participant row has not arrived, still read it.
        Check(Names(Rows(group, [Message("7", "me", 700, mark: ["gone"])])[0]) == "Someone");
        Console.WriteLine("PASS A reader who is no longer a participant is still drawn");

        // With one other person the receipt already says it in words, so a direct chat draws no face, whatever the
        // backend marked — but the words still say Read.
        var direct = Chat("single", [Person("me", "You", self: true), Person("ann", "Ann")]);
        var directRow = Rows(direct, [Message("5", "me", 500, seenBy: ["ann"], mark: ["ann"])])[0];
        Check(Names(directRow) == "" && directRow.ReceiptStage == "read" && directRow.Status == "Read");
        Console.WriteLine("PASS A one-to-one conversation says Read in words and draws no reader face");

        // A deleted message draws nothing at all, faces included.
        Check(Names(Rows(group, [Message("6", "me", 600, mark: ["ann"]) with { IsDeleted = true }])[0]) == "");
        Console.WriteLine("PASS A deleted message draws no reader faces");

        // A face moving from one message to another changes nothing else about either row, so the row has to compare
        // the faces themselves or the old one is left where it was.
        var before = Rows(group, [first, second])[1];
        var after = Rows(group, [first, second with { Delivery = Seen(["ann"], ["ann", "bob"]) }])[1];
        Check(!before.HasSameContent(after));
        Console.WriteLine("PASS A row is redrawn when the faces under it change");
        var stale = first with { Delivery = Seen(["ann"], ["ann", "ann"]) };
        var fresh = second with { Delivery = Seen(["ann"], ["ann", "ann"]) };
        var merged = Rows(group, [stale, fresh]);
        Check(Names(merged[0]) == "" && Names(merged[1]) == "Ann");
        Check(!Rows(group, [stale])[0].HasSameContent(merged[0]));
        var tied = fresh with { Id = "z", Timestamp = stale.Timestamp };
        Check(Rows(group, [stale, tied]).Sum(row => row.ReadBy.Count) == 1);
        // Faces follow the data, not the network: any service whose group messages carry marks draws them.
        Check(Names(Rows(group with { Network = "Google Messages" }, [fresh])[0]) == "Ann");
        Check(Names(Rows(group with { Network = "Instagram" }, [fresh])[0]) == "Ann");
        Console.WriteLine("PASS Stale page marks and duplicate reader ids draw one face, for any service");
        return Task.CompletedTask;
    }

    private static MessageItemViewModel[] Rows(ChatSummary chat, ChatMessage[] messages)
    {
        var loaded = messages.ToDictionary(m => m.Id);
        return [.. messages.Select((message, index) => new MessageItemViewModel(message,
            index > 0 ? messages[index - 1] : null, chat, loaded))];
    }
    private static string Names(MessageItemViewModel row) => string.Join(", ", row.ReadBy.Select(face => face.Name));
    private static ChatParticipant Person(string id, string name, bool self = false) => new(id, name, null, self ? true : null);
    private static ChatSummary Chat(string type, ChatParticipant[] people) => new("chat", "account", "Chat", "Messenger",
        type, null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, people, people.Length);
    // Reading reaches every message behind the watermark; the mark says which one carries the face.
    private static MessageDelivery Seen(string[] people, string[]? mark = null) =>
        new("SUCCESS", null, null, null, people.ToDictionary(id => id, _ => (bool?)true), mark);
    private static ChatMessage Message(string id, string sender, long at, string[]? seenBy = null, string[]? mark = null) =>
        new(id, "chat", sender, null, DateTimeOffset.FromUnixTimeMilliseconds(at), at.ToString("D19"), "text", "text",
            sender == "me", false, false, null, null, [], [], Seen(seenBy ?? [], mark));
    private static void Check(bool value) { if (!value) throw new Exception("Read receipt assertion failed"); }
}
