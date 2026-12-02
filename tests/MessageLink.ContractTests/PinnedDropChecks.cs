using MessageLink.Presentation.Services;

internal static class PinnedDropChecks
{
    public static void Run()
    {
        PinnedDropRow[] rows = [new("first", 0, 60), new("second", 60, 120), new("third", 120, 180)];
        // The dragged pin takes the slot under the pointer; the pins between its old slot and that one slide toward it.
        Check(PinnedSlide.Find(rows, "third", 1, 400) is { From: 2, To: 0, TargetId: "first", After: false });
        Check(PinnedSlide.Find(rows, "third", 61, 400) is { From: 2, To: 1, TargetId: "second", After: false });
        Check(PinnedSlide.Find(rows, "first", 179, 400) is { From: 0, To: 2, TargetId: "third", After: true });
        Check(PinnedSlide.Find(rows, "first", 119, 400) is { From: 0, To: 1, TargetId: "second", After: true });
        Console.WriteLine("PASS Pins: a dragged pin takes the first, middle and final slots under the pointer");

        var down = PinnedSlide.Find(rows, "first", 179, 400)!.Value;
        Check(down.Offset(0, 60) == 0 && down.Offset(1, 60) == -60 && down.Offset(2, 60) == -60);
        var up = PinnedSlide.Find(rows, "third", 1, 400)!.Value;
        Check(up.Offset(0, 60) == 60 && up.Offset(1, 60) == 60 && up.Offset(2, 60) == 0);
        var middle = PinnedSlide.Find(rows, "third", 61, 400)!.Value;
        Check(middle.Offset(0, 60) == 0 && middle.Offset(1, 60) == 60);
        Console.WriteLine("PASS Pins: the pins between the old and new slot slide one card toward the old slot, the rest stay");

        Check(PinnedSlide.Find(rows, "first", 15, 400) is { From: 0, To: 0, TargetId: null } home && home.Offset(1, 60) == 0);
        // Past the last pin, over the unpinned rows, the pin stays last; above the first, first.
        Check(PinnedSlide.Find(rows, "first", 240, 400) is { To: 2, TargetId: "third", After: true });
        PinnedDropRow[] lower = [new("first", 40, 100), new("second", 100, 160)];
        Check(PinnedSlide.Find(lower, "second", 10, 400) is { To: 0, TargetId: "first", After: false });
        foreach (var y in new[] { -1d, 401d, double.NaN, double.PositiveInfinity })
            Check(PinnedSlide.Find(rows, "first", y, 400) is null);
        Check(PinnedSlide.Find([], "first", 15, 400) is null && PinnedSlide.Find(rows, "unknown", 15, 400) is null);
        Console.WriteLine("PASS Pins: no slide outside the list or without the dragged row; past the pins it clamps to the ends");

        PinnedDropRow[] scrolled = [new("first", -35, 25), new("second", 25, 85), new("third", 85, 145)];
        Check(PinnedSlide.Find(scrolled, "third", 1, 100) is { To: 0, TargetId: "first", After: false });
        Check(PinnedSlide.Find(scrolled, "first", 99, 100) is { To: 2, TargetId: "third", After: true });
        Check(PinnedSlide.Find(scrolled, "first", 101, 100) is null);
        Console.WriteLine("PASS Pins: scrolled and clipped rows keep their slots, bounded by the list");
    }

    private static void Check(bool condition)
    { if (!condition) throw new InvalidOperationException("Pinned slide assertion failed."); }
}
