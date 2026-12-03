using System.Globalization;
using MessageLink.Presentation.Services;

internal static class EmojiCatalogChecks
{
    public static Task RunAsync()
    {
        Check(EmojiCatalog.Groups.Count == 8 && EmojiCatalog.Groups.All(group => group.Emoji.Count > 0));
        Check(EmojiCatalog.All.Count > 600);
        // Every entry parsed into three usable parts. A line the parser could not read is silently dropped, so the
        // only way to notice a malformed one is to insist nothing is blank.
        foreach (var emoji in EmojiCatalog.All)
        {
            Check(emoji.Glyph.Length > 0 && !emoji.Glyph.Contains('|') && !emoji.Glyph.StartsWith('~'));
            Check(emoji.Name.Length > 1 && emoji.Keywords.Length > 0);
            Check(!emoji.Name.Contains('|') && !emoji.Keywords.Contains('|'));
            // A glyph is emoji, not stray text from a mis-split line: its first scalar is a symbol well above the
            // Latin range, except for the keycaps, which really are built from a digit or a hash.
            var first = char.ConvertToUtf32(emoji.Glyph, 0);
            Check(first >= 0x2000 || emoji.Name.StartsWith("keycap", StringComparison.Ordinal));
        }
        // Names are unique, so search results and recents never show two entries a person cannot tell apart.
        Check(EmojiCatalog.All.Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == EmojiCatalog.All.Count);
        Check(EmojiCatalog.All.Select(e => e.Glyph).Distinct(StringComparer.Ordinal).Count() == EmojiCatalog.All.Count);
        Console.WriteLine("PASS Every curated emoji has a glyph, a name and search terms, and none repeat");

        // Whole words come before anything merely containing the term: "car" is the car, not the carrot.
        var car = EmojiCatalog.Search("car");
        Check(car.Count > 0 && car[0].Name == "automobile");
        Check(EmojiCatalog.Search("thumbs up")[0].Glyph == "\U0001F44D");
        Check(EmojiCatalog.Search("lol")[0].Glyph is "😂" or "🤣");
        Check(EmojiCatalog.Search("PIZZA")[0].Name == "pizza");
        Check(EmojiCatalog.Search("  heart  ")[0].Name == "red heart");
        Check(EmojiCatalog.Search("").Count == 0 && EmojiCatalog.Search("   ").Count == 0);
        Check(EmojiCatalog.Search("zzzzzzq").Count == 0);
        Check(EmojiCatalog.Search("a").Count <= EmojiCatalog.SearchLimit);
        Console.WriteLine("PASS Emoji search prefers whole words, ignores case and surrounding space, and is bounded");

        // A skin tone goes after the base scalar and replaces a variation selector, so the sequence stays valid.
        var thumb = EmojiCatalog.All.First(e => e.Name == "thumbs up");
        Check(thumb.Tonable && EmojiCatalog.WithTone(thumb, 3) == "\U0001F44D\U0001F3FD");
        Check(EmojiCatalog.WithTone(thumb, 0) == thumb.Glyph);
        var pointing = EmojiCatalog.All.First(e => e.Name == "index pointing up");
        Check(pointing.Glyph == "☝️" && EmojiCatalog.WithTone(pointing, 5) == "☝\U0001F3FF");
        var raising = EmojiCatalog.All.First(e => e.Name == "person raising hand");
        Check(EmojiCatalog.WithTone(raising, 2) == "\U0001F64B\U0001F3FC");
        // An entry that takes no tone is left alone even when a tone is chosen.
        var pizza = EmojiCatalog.All.First(e => e.Name == "pizza");
        Check(!pizza.Tonable && EmojiCatalog.WithTone(pizza, 4) == pizza.Glyph);
        // Out-of-range tones change nothing rather than producing a broken sequence.
        Check(EmojiCatalog.WithTone(thumb.Glyph, -1) == thumb.Glyph && EmojiCatalog.WithTone(thumb.Glyph, 99) == thumb.Glyph);
        Check(EmojiCatalog.WithTone("", 3) == "");
        for (var tone = 0; tone < EmojiCatalog.ToneCount; tone++)
            Check(EmojiCatalog.ToneSample(tone).Length > 0);
        Console.WriteLine("PASS Skin tones apply after the base scalar and only to entries that accept them");

        // A remembered glyph finds its name back, whatever tone it was inserted with.
        Check(EmojiCatalog.Find("\U0001F44D\U0001F3FD")?.Name == "thumbs up");
        Check(EmojiCatalog.Find("\U0001F44D")?.Name == "thumbs up");
        Check(EmojiCatalog.Find("☝\U0001F3FF")?.Name == "index pointing up");
        Check(EmojiCatalog.Find("❤️")?.Name == "red heart");
        // The middle finger, found by name and with a tone.
        Check(EmojiCatalog.Search("middle finger")[0].Glyph == "\U0001F595" && EmojiCatalog.Find("\U0001F595\U0001F3FE")?.Name == "middle finger");
        Check(EmojiCatalog.Find("") is null && EmojiCatalog.Find("not an emoji") is null);
        Console.WriteLine("PASS A remembered emoji finds its catalog entry back, tone and variation selector aside");

        // Recents: newest first, no repeats, bounded, and a blank never enters the list.
        var recents = EmojiRecents.Add(null, "\U0001F600");
        recents = EmojiRecents.Add(recents, "\U0001F602");
        recents = EmojiRecents.Add(recents, "\U0001F600");
        Check(recents.SequenceEqual(["\U0001F600", "\U0001F602"]));
        Check(EmojiRecents.Add(recents, "  ").SequenceEqual(recents));
        Check(EmojiRecents.Add(null, "").Length == 0);
        var many = Enumerable.Range(0, EmojiRecents.Limit + 20).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();
        var capped = EmojiRecents.Add(many, "newest");
        Check(capped.Length == EmojiRecents.Limit && capped[0] == "newest" && capped[1] == "0");
        Check(EmojiRecents.Clean(["a", "a", null!, "  ", "b"]).SequenceEqual(["a", "b"]));
        Console.WriteLine("PASS Recent emoji stay newest-first, distinct and bounded");
        return Task.CompletedTask;
    }
    private static void Check(bool value) { if (!value) throw new Exception("Emoji catalog check failed"); }
}
