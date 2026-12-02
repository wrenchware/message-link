using MessageLink.Presentation.Services;

internal static class PhotoOpenChecks
{
    public static Task RunAsync()
    {
        // A picture fit in a box keeps its aspect and stays centred, whichever dimension binds.
        Check(PhotoOpenTransition.Fit(2, 400, 400) == new PhotoRect(0, 100, 400, 200));
        Check(PhotoOpenTransition.Fit(0.5, 400, 400) == new PhotoRect(100, 0, 200, 400));
        Check(PhotoOpenTransition.Fit(1, 300, 200) == new PhotoRect(50, 0, 200, 200));
        foreach (var degenerate in new[] { PhotoOpenTransition.Fit(0, 100, 100), PhotoOpenTransition.Fit(double.NaN, 100, 100),
            PhotoOpenTransition.Fit(1, 0, 100), PhotoOpenTransition.Fit(1, 100, double.PositiveInfinity) })
            Check(degenerate.IsEmpty);
        Console.WriteLine("PASS Photo fitting preserves aspect, centres the picture and rejects unusable boxes");

        // The viewer occupies 1000x800 screen pixels at 1.25x, so 800x640 of its own units, where a 2:1 photo lands
        // 800x400 centred at (400, 320). A 200x150 thumbnail at (300, 350) on screen is a 160x120 box at (160, 240)
        // in those units, holding the same photo letterboxed at 160x80 centred at (240, 300).
        var viewer = new PhotoRect(100, 50, 1000, 800);
        var thumbnail = new PhotoRect(300, 350, 200, 150);
        var plan = PhotoOpenTransition.Plan(thumbnail, viewer, 1.25, 2, cropsToFill: false);
        Check(plan is not null);
        var growth = plan!.Value;
        var landing = PhotoOpenTransition.Fit(2, 800, 640);
        // A tile that shows its whole photo starts as one rectangle: its outline and the picture in it are the same.
        Check(growth.Start == growth.StartPicture && growth.Landing == landing);
        Check(growth.Start == new PhotoRect(160, 260, 160, 80));
        Console.WriteLine("PASS Opening a photo grows from the thumbnail's own screen rectangle onto its final placement");

        // A tile that crops its photo to fill starts as what it actually shows: its own outline, with the photo
        // overflowing it, so the window taking over from the tile is not a differently framed copy landing on top.
        var cropped = PhotoOpenTransition.Plan(thumbnail, viewer, 1.25, 2, cropsToFill: true);
        Check(cropped is not null);
        var crop = cropped!.Value;
        Check(crop.Start == new PhotoRect(160, 240, 160, 120));
        Check(crop.StartPicture == new PhotoRect(120, 240, 240, 120));
        // Same photo, so both the overflowing start and the landing keep its aspect, and one uniform scale carries it.
        Check(Close(crop.StartPicture.Width / crop.StartPicture.Height, 2) && Close(landing.Width / landing.Height, 2));
        var opening = PhotoOpenTransition.Frame(crop, 0.5);
        Check(Close(opening.Shape.Width, (160 + 800) / 2.0) && Close(opening.Picture.Width, (240 + 800) / 2.0));
        Console.WriteLine("PASS A tile that crops its photo starts cropped, and its framing opens out over the movement");

        // Every frame of the movement, in both directions, comes from one eased position, because the transform on
        // the picture and the region the window is clipped to have to agree exactly.
        Check(PhotoOpenTransition.Frame(growth, 0).Shape == growth.Start && PhotoOpenTransition.Frame(growth, 1).Shape == growth.Landing);
        Check(PhotoOpenTransition.Frame(growth, -1).Shape == growth.Start && PhotoOpenTransition.Frame(growth, 2).Picture == growth.Landing);
        var midway = PhotoOpenTransition.Frame(growth, 0.5).Shape;
        Check(Close(midway.Width, (growth.Start.Width + landing.Width) / 2) && Close(midway.CenterY, (300 + 320) / 2.0));
        Check(Close(PhotoOpenTransition.Ease(0), 0) && Close(PhotoOpenTransition.Ease(1), 1) && Close(PhotoOpenTransition.Ease(0.5), 0.5));
        Check(PhotoOpenTransition.Ease(-5) == 0 && PhotoOpenTransition.Ease(5) == 1);
        // Eased on both sides: it leaves and arrives slower than the middle, so neither end reads as a jump.
        Check(PhotoOpenTransition.Ease(0.25) < 0.25 && PhotoOpenTransition.Ease(0.75) > 0.75);
        var previous = -1.0;
        for (var step = 0; step <= 20; step++)
        {
            var width = PhotoOpenTransition.Frame(growth, PhotoOpenTransition.Ease(step / 20.0)).Shape.Width;
            Check(width > previous); previous = width;
        }
        Console.WriteLine("PASS The movement's frames run monotonically between the thumbnail and the photo, eased at both ends");

        // The composition server spans both endpoints, so a far-right or high tile can still grow from its real place
        // into a narrow viewer instead of silently losing the transition.
        Check(PhotoOpenTransition.Plan(new PhotoRect(1200, 350, 200, 150), viewer, 1.25, 2, false) is not null);
        Check(PhotoOpenTransition.Plan(new PhotoRect(300, -400, 200, 150), viewer, 1.25, 2, false) is not null);
        // A tile already about the size of the landing, and one too small to read as a growth, both decline.
        Check(PhotoOpenTransition.Plan(new PhotoRect(200, 200, 950, 500), viewer, 1.25, 2, false) is null);
        Check(PhotoOpenTransition.Plan(new PhotoRect(300, 350, 40, 30), viewer, 1.25, 2, false) is null);
        // Nothing usable to measure: no thumbnail, no window, no scale, no aspect.
        Check(PhotoOpenTransition.Plan(default, viewer, 1.25, 2, false) is null);
        Check(PhotoOpenTransition.Plan(thumbnail, default, 1.25, 2, false) is null);
        Check(PhotoOpenTransition.Plan(thumbnail, viewer, 0, 2, false) is null);
        Check(PhotoOpenTransition.Plan(thumbnail, viewer, 1.25, double.NaN, false) is null);
        Console.WriteLine("PASS Off-window thumbnails retain growth while degenerate placements decline it");

        // The aspect the window opens at matches the tile's own reservation whenever the provider gave no dimensions,
        // so the thumbnail and the photo agree about their shape.
        Check(Close(PhotoOpenTransition.Aspect(1600, 800), 2));
        Check(Close(PhotoOpenTransition.Aspect(null, null), 320.0 / 240));
        Check(Close(PhotoOpenTransition.Aspect(0, 100), 320.0 / 240));
        Check(Close(PhotoOpenTransition.Aspect(double.NaN, 100), 320.0 / 240));
        var reserved = ConversationReading.MediaSize(800, 1600);
        Check(Close(PhotoOpenTransition.Aspect(800, 1600), reserved.Width / reserved.Height));
        Console.WriteLine("PASS The viewer opens at the aspect the inline tile reserved");
        return Task.CompletedTask;
    }
    private static bool Close(double left, double right) => Math.Abs(left - right) < 1e-9;
    private static void Check(bool value) { if (!value) throw new Exception("Photo open transition check failed"); }
}
