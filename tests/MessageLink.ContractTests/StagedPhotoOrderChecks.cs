using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// Staged photos put in another order before sending (StagedPhotoOrder). Moving one keeps the rest in order, a drag
// drops where the tile is more than half way over, the photos it passes step aside by one tile, and the order shown is
// the order the outbox and the provider are handed. Removing after a reorder and the caption rule are unchanged. Every
// send here goes to a counting fake.
internal static class StagedPhotoOrderChecks
{
    public static async Task RunAsync()
    {
        Moves();
        Drags();
        Gesture();
        Words();
        Shapes();
        RemoveAndCaption();
        await OrderReachesSenderAsync();
    }

    private static void Moves()
    {
        var items = new List<string> { "a", "b", "c", "d" };
        Check(StagedPhotoOrder.Move(items, 0, 2) && items.SequenceEqual(["b", "c", "a", "d"]));
        Check(StagedPhotoOrder.Move(items, 3, 0) && items.SequenceEqual(["d", "b", "c", "a"]));
        Check(StagedPhotoOrder.Move(items, 1, 2) && items.SequenceEqual(["d", "c", "b", "a"]));
        // A move to where it already is, off either end, or of a photo no longer there changes nothing.
        foreach (var (from, to) in new[] { (1, 1), (-1, 0), (0, 4), (4, 0), (0, -1) })
            Check(!StagedPhotoOrder.Move(items, from, to) && items.SequenceEqual(["d", "c", "b", "a"]));
        Check(!StagedPhotoOrder.Move(new List<string>(), 0, 0));
        Console.WriteLine("PASS Staged photo order: a move takes one photo to its new place and keeps the others in order; impossible moves change nothing");
    }

    private static void Drags()
    {
        const double pitch = 70;
        // Held within the strip: never before the first tile or past the last.
        Check(StagedPhotoOrder.Clamp(0, -50, pitch, 3) == 0 && StagedPhotoOrder.Clamp(0, 500, pitch, 3) == 140);
        Check(StagedPhotoOrder.Clamp(2, -500, pitch, 3) == -140 && StagedPhotoOrder.Clamp(1, 20, pitch, 3) == 20);
        Check(StagedPhotoOrder.Clamp(0, double.NaN, pitch, 3) == 0 && StagedPhotoOrder.Clamp(0, 10, 0, 3) == 0 && StagedPhotoOrder.Clamp(3, 10, pitch, 3) == 0);
        // Dropped on the tile it is more than half way over; exactly half way moves, in either direction alike.
        Check(StagedPhotoOrder.DropIndex(0, 34, pitch, 3) == 0 && StagedPhotoOrder.DropIndex(0, 35, pitch, 3) == 1);
        Check(StagedPhotoOrder.DropIndex(2, -34, pitch, 3) == 2 && StagedPhotoOrder.DropIndex(2, -35, pitch, 3) == 1);
        Check(StagedPhotoOrder.DropIndex(0, 145, pitch, 3) == 2 && StagedPhotoOrder.DropIndex(0, 9999, pitch, 3) == 2);
        Check(StagedPhotoOrder.DropIndex(1, -9999, pitch, 3) == 0 && StagedPhotoOrder.DropIndex(1, double.NaN, pitch, 3) == 1);
        Check(StagedPhotoOrder.DropIndex(5, 0, pitch, 3) == 2 && StagedPhotoOrder.DropIndex(0, 70, pitch, 0) == 0);
        // The photos passed step one tile back towards the gap; the rest, and the held one, stay.
        double[] Shifts(int from, int to, int count) => Enumerable.Range(0, count).Select(i => StagedPhotoOrder.Shift(i, from, to, pitch)).ToArray();
        Check(Shifts(0, 2, 4).SequenceEqual([0, -70, -70, 0]));
        Check(Shifts(3, 1, 4).SequenceEqual([0, 70, 70, 0]));
        Check(Shifts(2, 2, 4).All(shift => shift == 0));
        // What a drag shows is what the drop does: moving the held photo to its drop index gives the order the shifted
        // tiles drew.
        foreach (var (from, dx) in new[] { (0, 150.0), (3, -80.0), (1, 36.0), (2, -20.0) })
        {
            var order = new List<int> { 0, 1, 2, 3 };
            var to = StagedPhotoOrder.DropIndex(from, dx, pitch, order.Count);
            var drawn = Enumerable.Range(0, order.Count)
                .Select(i => (Photo: i, At: i * pitch + (i == from ? StagedPhotoOrder.Clamp(from, dx, pitch, order.Count) : StagedPhotoOrder.Shift(i, from, to, pitch))))
                .OrderBy(tile => tile.At).Select(tile => tile.Photo).ToArray();
            StagedPhotoOrder.Move(order, from, to);
            Check(order.SequenceEqual(drawn));
        }
        Console.WriteLine("PASS Staged photo order: a drag stays in the strip, drops more than half way over a tile, and the drop gives the order the drag drew");
    }

    // The pointer's events in the order Windows sends them for a drop on a staged photo: the picture's button lets go
    // of the pointer, and that loss bubbles to the tile, before the release does. Read as the drag being taken away, it
    // would cancel every drop: the photo goes back and the order never changes.
    private static void Gesture()
    {
        var drag = new StagedPhotoDrag(6);
        drag.Press(1, 100);
        Check(drag.Move(1, 103, true) == StagedDragStep.None && !drag.IsDragging);
        Check(drag.Move(2, 140, true) == StagedDragStep.None);
        Check(drag.Move(1, 107, true) == StagedDragStep.Begin);
        drag.Began();
        // The button giving the pointer up to the tile as the drag begins, and again around the release.
        Check(drag.Lost(1, byTile: false) == StagedDragStep.None && drag.IsDragging);
        Check(drag.Move(1, 250, true) == StagedDragStep.Drag && drag.Offset(250) == 150);
        Check(drag.Lost(1, byTile: false) == StagedDragStep.None && drag.IsDragging);
        Check(drag.Release(2) == StagedDragStep.None && drag.Release(1) == StagedDragStep.Drop && !drag.IsPressed);
        Check(drag.Lost(1, byTile: true) == StagedDragStep.None);
        // The tile itself losing the pointer mid-drag puts the photo back, once.
        drag.Press(1, 0); drag.Move(1, -20, true); drag.Began();
        Check(drag.Lost(1, byTile: true) == StagedDragStep.Cancel && !drag.IsPressed && drag.Release(1) == StagedDragStep.None);
        // A press that never moved far enough is the picture's click: its release and its loss are not the drag's.
        drag.Press(1, 0); drag.Move(1, 5, true);
        Check(drag.Lost(1, byTile: false) == StagedDragStep.None && drag.Release(1) == StagedDragStep.None && !drag.IsPressed);
        // The button let go before the threshold: no drag, and the press ends.
        drag.Press(1, 0);
        Check(drag.Move(1, 50, false) == StagedDragStep.None && !drag.IsPressed);
        Console.WriteLine("PASS Staged photo order: a drop lands although the picture's button lets go of the pointer before the release; only the tile losing it cancels");
    }

    private static void Words()
    {
        Check(StagedPhotoOrder.TileName("Photo", 1, 3) == "Photo, 2 of 3" && StagedPhotoOrder.TileName("Photo", 0, 1) == "Photo");
        Check(StagedPhotoOrder.TileName("Photo", 5, 3) == "Photo");
        Check(StagedPhotoOrder.TileHelp(true, true) == "Enter to view. Alt+Left or Alt+Right to move. Delete to remove.");
        Check(StagedPhotoOrder.TileHelp(false, false) == "Delete to remove.");
        Check(StagedPhotoOrder.MovedAnnouncement(0, 4) == "Moved to 1 of 4");
        Console.WriteLine("PASS Staged photo order: each tile is named with its place among several and says how the keyboard moves it");
    }

    private static void Shapes()
    {
        // A thumbnail grows into the viewer only in the photo's own shape.
        Check(StagedPhotoOrder.MatchesAspect(96, 160, 960, 1600) && StagedPhotoOrder.MatchesAspect(240, 136, 1920, 1080));
        Check(!StagedPhotoOrder.MatchesAspect(240, 160, 960, 1600) && !StagedPhotoOrder.MatchesAspect(96, 96, 1920, 1080));
        Check(!StagedPhotoOrder.MatchesAspect(96, 160, null, 1600) && !StagedPhotoOrder.MatchesAspect(0, 160, 96, 160) && !StagedPhotoOrder.MatchesAspect(96, 160, double.NaN, 160));
        // A pasted photo's thumbnail keeps its shape: the shorter side is decoded at 160, the other follows.
        Check(StagedPhotoOrder.PreviewDecode(1920, 1080) == (0, 160) && StagedPhotoOrder.PreviewDecode(1080, 1920) == (160, 0));
        Check(StagedPhotoOrder.PreviewDecode(500, 500) == (0, 160) && StagedPhotoOrder.PreviewDecode(null, null) == (240, 0) && StagedPhotoOrder.PreviewDecode(0, 10) == (240, 0));
        Console.WriteLine("PASS Staged photo order: only a thumbnail in the photo's own shape grows into the viewer, and a pasted photo's thumbnail keeps its shape");
    }

    private static void RemoveAndCaption()
    {
        // Removing after a reorder takes that photo and leaves the others in their new order.
        var draft = new List<string> { "a", "b", "c" };
        StagedPhotoOrder.Move(draft, 2, 0);
        draft.RemoveAll(id => id == "a");
        Check(draft.SequenceEqual(["c", "b"]));
        // The words go with one photo as its caption where the service takes one, and after several as their own
        // message, however they were ordered.
        Check(SendPlanChecks.Words(draft.Count, true, true) == (false, true));
        draft.RemoveAll(id => id == "b");
        Check(SendPlanChecks.Words(draft.Count, true, true) == (true, false));
        Check(SendPlanChecks.Words(draft.Count, true, false) == (false, true));
        Console.WriteLine("PASS Staged photo order: removing after a reorder takes only that photo, and the caption rule is unchanged");
    }

    private static async Task OrderReachesSenderAsync()
    {
        var sender = new CountingSender();
        using var outbox = new Outbox(sender, []);
        const string chat = "messenger:1";
        var draft = new List<string> { "first", "second", "third" };
        StagedPhotoOrder.Move(draft, 0, 2);
        StagedPhotoOrder.Move(draft, 2, 1);
        Check(draft.SequenceEqual(["second", "first", "third"]));
        // As AttachmentSend builds a photo set: files and pending pictures both read the draft front to back.
        var files = draft.Select(id => new AttachmentFile(id + ".png", "image/png", 1, _ => Task.FromResult<Stream>(new MemoryStream([1])))).ToArray();
        var pictures = draft.Select(id => new MessageAttachment(id, "image", "image/png", 1, false, false, false, id, "draft-media:" + id)).ToArray();
        IReadOnlyList<string>? handed = null;
        await outbox.SendOperationAsync(chat, $"{files.Length} Photos", _ =>
        {
            handed = files.Select(file => Path.GetFileNameWithoutExtension(file.Name)).ToArray();
            return Task.FromResult(new SendReceipt(chat, "pending-set", ["p1", "p2", "p3"]));
        }, waitForConfirmation: false, attachments: pictures);
        var pending = outbox.ForChat(chat).Single();
        Check(handed is not null && handed.SequenceEqual(draft));
        Check(pending.Attachments is { } drawn && drawn.Select(photo => photo.Id).SequenceEqual(draft));
        Check(sender.Sends == 0);
        Console.WriteLine("PASS Staged photo order: the reordered photo set reaches the provider and the pending row in the order shown, submitted once");
    }

    private sealed class CountingSender : IMessageSender
    {
        public int Sends;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        { Sends++; return Task.FromResult(new SendReceipt(chatId, "pending-" + Sends)); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            throw new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.NotReady, $"Generated send is not known yet.");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Staged photo order assertion failed at line {line}");
    }
}
