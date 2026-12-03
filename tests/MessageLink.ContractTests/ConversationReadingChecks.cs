using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

internal static class ConversationReadingChecks
{
    public static Task RunAsync()
    {
        var first = new ChatMessage("1", "c", "sender", "Sender", new DateTimeOffset(2026, 9, 9, 12, 0, 0, TimeSpan.Zero), "1", "text", "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
        var second = first with { Id = "2", Timestamp = first.Timestamp.AddMinutes(1) };
        Check(ConversationReading.ContinuesGroup(second, first));
        Check(!ConversationReading.ContinuesGroup(second with { SenderId = "other" }, first));
        Check(!ConversationReading.ContinuesGroup(second with { Timestamp = first.Timestamp.AddMinutes(6) }, first));
        Check(!ConversationReading.ContinuesGroup(second with { ReplyToId = "1" }, first));
        Check(!ConversationReading.ContinuesGroup(second, first with { IsDeleted = true }));
        Check(!ConversationReading.ContinuesGroup(first, second));
        Console.WriteLine("PASS Reading groups respect sender, time, reply and deletion boundaries");

        var tracker = new NewMessageTracker();
        tracker.Update([first], false, false);
        tracker.Update([first, second], true, true); Check(tracker.Count == 1);
        tracker.Update([first, second with { Text = "edit", Reactions = [new("ok", "other")] }], true, true); Check(tracker.Count == 1);
        var older = first with { Id = "older", Timestamp = first.Timestamp.AddDays(-1) };
        tracker.Update([older, first, second], false, true); Check(tracker.Count == 1);
        var outgoing = second with { Id = "outgoing", IsOutgoing = true };
        tracker.Update([older, first, second, outgoing], true, true); Check(tracker.Count == 1);
        tracker.Update([older, first, second with { IsDeleted = true }, outgoing], true, true); Check(tracker.Count == 0);
        tracker.Update([older, first, outgoing, second with { Id = "3" }], true, true); Check(tracker.Count == 1);
        tracker.MarkViewed(); Check(tracker.Count == 0);
        tracker.Reset(); tracker.Update([first, second], true, true); Check(tracker.Count == 0);
        Console.WriteLine("PASS New-message counter ignores duplicates, edits, pagination, outgoing messages and resets on chat changes");

        Check(ConversationReading.ShowJumpToLatest(true, false, true));
        Check(!ConversationReading.ShowJumpToLatest(true, true, true));
        Check(!ConversationReading.ShowJumpToLatest(false, false, true));
        Check(!ConversationReading.ShowJumpToLatest(true, false, false));
        Console.WriteLine("PASS Jump-to-latest appears only after the reader leaves follow-latest mode");

        Check(ConversationReading.MediaSize(1600, 800) == (420, 210));
        Check(ConversationReading.MediaSize(800, 1600) == (160, 320));
        Check(ConversationReading.MediaSize(null, null) == (320, 240));
        Check(ConversationReading.MediaSize(double.NaN, 100) == (320, 240));
        Check(ConversationReading.MediaSize(100000, 100000) == (320, 240));
        Console.WriteLine("PASS Media reservation preserves aspect ratio and bounds invalid dimensions");

        var images = new DecodedImageCache<string, object>(1600, 3);
        var firstImage = new object();
        images.Put("first", firstImage, 10, 10);
        images.Put("second", new(), 10, 20);
        Check(images.TryGet("first", out var cachedImage) && ReferenceEquals(firstImage, cachedImage));
        images.Put("third", new(), 10, 20);
        Check(images.Count == 2 && images.Bytes == 1200 && !images.TryGet("second", out _));
        Check(images.TryGet("first", out _));
        images.Put("first", new(), 10, 10);
        Check(images.Count == 2 && images.Bytes == 1200);
        images.Put("oversized", new(), int.MaxValue, int.MaxValue);
        images.Put("invalid", new(), 0, 10);
        Check(images.Count == 2 && images.Bytes == 1200);
        var limited = new DecodedImageCache<string, object>(100000, 2);
        limited.Put("a", new(), 1, 1); limited.Put("b", new(), 1, 1); limited.Put("c", new(), 1, 1);
        Check(limited.Count == 2 && limited.Bytes == 8 && !limited.TryGet("a", out _));
        Console.WriteLine("PASS Decoded media cache reuses images, evicts least-recent entries and bounds decoded bytes and entry count");
        return Task.CompletedTask;
    }
    private static void Check(bool value) { if (!value) throw new Exception("Conversation reading check failed"); }
}
