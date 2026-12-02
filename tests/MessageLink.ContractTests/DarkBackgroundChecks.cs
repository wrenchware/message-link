using MessageLink.Presentation.Services;

// Settings → Appearance → Background: every dark set keeps its text readable and its surfaces apart, an unknown or
// missing choice is the default, and "Gray" is exactly the original dark look.
internal static class DarkBackgroundChecks
{
    public static void Run()
    {
        var all = DarkBackgrounds.All;
        Check(all.Count >= 2 && all.Select(set => set.Id).Distinct().Count() == all.Count && all.Select(set => set.Name).Distinct().Count() == all.Count);
        Check(DarkBackgrounds.Default.Id == DarkBackgrounds.DefaultId && all[0] == DarkBackgrounds.Default);
        foreach (var unknown in new string?[] { null, "", "Dark", "purple", "gray " })
            Check(!DarkBackgrounds.Exists(unknown) && DarkBackgrounds.Find(unknown) == DarkBackgrounds.Default);
        foreach (var set in all) Check(DarkBackgrounds.Exists(set.Id) && DarkBackgrounds.Find(set.Id) == set);
        var gray = DarkBackgrounds.Find("gray");
        Check(gray.Id == "gray" && gray.Shell == BubbleColours.ConsoleDark && gray.History == new Rgba(0x19, 0x19, 0x19) &&
              gray.Incoming == BubbleColours.Incoming(true) && gray.Search == new Rgba(0x20, 0x20, 0x20) && gray.Outline == new Rgba(0x50, 0x50, 0x50));
        Console.WriteLine($"PASS Dark backgrounds: {all.Count} sets, unknown choices fall back to Dark, Gray keeps its palette");

        // The dimmest ordinary text is white at #87 (timestamps, badges, placeholders; App.xaml): it must read on both
        // panels and on an incoming bubble. Message text on the bubble follows the bubble rules.
        var dimmest = new Rgba(255, 255, 255, 0x87);
        foreach (var set in all)
        {
            Check(new[] { set.Shell, set.History, set.Incoming, set.Search, set.Outline }.All(colour => colour.A == 255));
            foreach (var surface in new[] { set.Shell, set.History, set.Incoming, set.Search })
                Check(BubbleColours.Contrast(CardTinting.Flatten(dimmest, surface), surface) >= BubbleColours.MinimumContrast);
            Check(BubbleColours.LightInk(set.Incoming) && BubbleColours.InkContrast(set.Incoming) >= BubbleColours.MinimumContrast);
            // The steps between surfaces stay: the conversation panel stands apart from the list (below it, or above it
            // in Charcoal), bubbles above the panel, the search box apart from the title bar it sits in, and its
            // outline above both.
            Check(Math.Abs(CardTinting.Lightness(set.History) - CardTinting.Lightness(set.Shell)) >= 8);
            Check(CardTinting.Lightness(set.Incoming) > CardTinting.Lightness(set.History));
            Check(set.Search != set.Shell);
            Check(CardTinting.Lightness(set.Outline) > Math.Max(CardTinting.Lightness(set.Shell), CardTinting.Lightness(set.Search)));
        }
        Console.WriteLine("PASS Every dark background keeps the dimmest text at 4.5:1 and its surfaces in the same order");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Dark background assertion failed at line {line}"); }
}
