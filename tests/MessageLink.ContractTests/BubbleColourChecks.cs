using MessageLink.Presentation.Services;

// Bubble colours: which family each outgoing message wears and why, and that every colour the app can draw carries
// readable text in both themes. The reason is asserted beside the family, because a linked conversation's neutral
// bubble and a Google message with no reported route are the same colour for different reasons.
internal static class BubbleColourChecks
{
    public static void Run()
    {
        BubbleResolution Resolve(string? network, string? transport, bool linked = false, bool serviceColours = true) =>
            BubbleColours.Resolve(network, transport, linked, serviceColours);
        var route = BubbleReason.GoogleRoute;
        Check(Resolve("Google Messages", "RCS") == new BubbleResolution(BubbleFamily.GoogleRcs, route));
        foreach (var sms in new[] { "SMS", "MMS", "SMS/MMS" })
            Check(Resolve("Google Messages", sms) == new BubbleResolution(BubbleFamily.GoogleSms, route));
        foreach (var unknown in new string?[] { null, "", "RCS?", "satellite" })
            Check(Resolve("Google Messages", unknown) == new BubbleResolution(BubbleFamily.GoogleUnknown, route));
        // A pending row carries its expected route, already reduced to a family name, until the phone reports the real
        // one; it must land on the same colour the confirmed message will have.
        foreach (var expected in new[] { "RCS", "SMS", "SMS/MMS" })
            Check(Resolve("Google Messages", ComposeTransport.BubbleFamily(expected)) == Resolve("Google Messages", expected));
        Console.WriteLine("PASS Google bubbles follow each message's route, and a pending one its expected route");

        foreach (var (network, family) in new[] { ("Messenger", BubbleFamily.Messenger), ("Instagram", BubbleFamily.Instagram), ("Google Voice", BubbleFamily.GoogleVoice) })
            foreach (var transport in new string?[] { null, "RCS", "SMS" })
                Check(Resolve(network, transport) == new BubbleResolution(family, BubbleReason.Service));
        // A service this table does not know claims nothing, not even the route it reports.
        foreach (var network in new string?[] { null, "", "Signal", "Merged", "messenger" })
            Check(Resolve(network, "RCS") == new BubbleResolution(BubbleFamily.Neutral, BubbleReason.UnknownService));
        Console.WriteLine("PASS Messenger, Instagram and Voice wear their own colour; an unknown service claims none");

        // Linked, with service colours on: every message keeps the colour it would have in its own conversation.
        foreach (var (network, transport) in new (string?, string?)[] { ("Google Messages", "RCS"), ("Google Messages", "SMS"), ("Google Messages", null),
                     ("Messenger", null), ("Instagram", null), ("Google Voice", null), ("Signal", null) })
        {
            Check(Resolve(network, transport, linked: true) == Resolve(network, transport));
            Check(Resolve(network, transport, linked: true, serviceColours: false) == new BubbleResolution(BubbleFamily.Neutral, BubbleReason.LinkedNeutral));
            // Turning the linked switch off touches linked conversations only.
            Check(Resolve(network, transport, linked: false, serviceColours: false) == Resolve(network, transport));
        }
        Console.WriteLine("PASS Linked conversations use each service's colour, or one neutral colour when that is off");

        // The send button: the member it sends through, else the conversation's own network. A linked conversation is
        // "Merged" until a route is chosen, which names no service; with a route chosen it wears that service's colour,
        // or the neutral one with service colours off.
        BubbleResolution Sending(string? send, string? conversation, string? route, bool linked, bool serviceColours = true) =>
            BubbleColours.Sending(send, conversation, route, linked, serviceColours);
        Check(Sending("Google Messages", "Google Messages", "SMS", linked: false) == new BubbleResolution(BubbleFamily.GoogleSms, route));
        Check(Sending("Google Messages", "Google Messages", null, linked: false, serviceColours: false) == new BubbleResolution(BubbleFamily.GoogleUnknown, route));
        Check(Sending(null, "Messenger", null, linked: false) == new BubbleResolution(BubbleFamily.Messenger, BubbleReason.Service));
        Check(Sending("Messenger", "Merged", null, linked: true) == new BubbleResolution(BubbleFamily.Messenger, BubbleReason.Service));
        Check(Sending("Google Voice", "Merged", "SMS", linked: true) == new BubbleResolution(BubbleFamily.GoogleVoice, BubbleReason.Service));
        Check(Sending("Google Messages", "Merged", "RCS", linked: true) == new BubbleResolution(BubbleFamily.GoogleRcs, route));
        Check(Sending("Messenger", "Merged", null, linked: true, serviceColours: false) == new BubbleResolution(BubbleFamily.Neutral, BubbleReason.LinkedNeutral));
        Check(Sending(null, "Merged", "RCS", linked: true) == new BubbleResolution(BubbleFamily.Neutral, BubbleReason.UnknownService));
        Check(Sending(null, "Merged", "RCS", linked: true, serviceColours: false) == new BubbleResolution(BubbleFamily.Neutral, BubbleReason.LinkedNeutral));
        Check(Sending(null, null, null, linked: false) == new BubbleResolution(BubbleFamily.Neutral, BubbleReason.UnknownService));
        Console.WriteLine("PASS The send button follows the member it sends through, and is neutral in a linked conversation until one is chosen");

        // Defaults: deeper in dark, between strong and pale in light. The phone's BubbleColours draws the
        // same values.
        Rgba Default(BubbleFamily family, bool dark) => BubbleColours.Fill(family, null, dark);
        Check(Default(BubbleFamily.GoogleRcs, true) == new Rgba(0x07, 0x35, 0x80) && Default(BubbleFamily.GoogleRcs, false) == new Rgba(0x2C, 0x5B, 0xB0));
        Check(Default(BubbleFamily.GoogleSms, true) == new Rgba(0x5A, 0x86, 0xCC) && Default(BubbleFamily.GoogleSms, false) == new Rgba(0xC4, 0xD4, 0xF7));
        Check(Default(BubbleFamily.GoogleUnknown, true) == new Rgba(0x25, 0x42, 0x6E) && Default(BubbleFamily.GoogleUnknown, false) == new Rgba(0xD9, 0xE2, 0xF0));
        Check(Default(BubbleFamily.Messenger, true) == new Rgba(0x0A, 0x72, 0xB8) && Default(BubbleFamily.Messenger, false) == new Rgba(0x7C, 0xCB, 0xF7));
        Check(Default(BubbleFamily.Instagram, true) == new Rgba(0x7A, 0x36, 0xAD) && Default(BubbleFamily.Instagram, false) == new Rgba(0xD3, 0xB3, 0xEE));
        Check(Default(BubbleFamily.GoogleVoice, true) == new Rgba(0x10, 0x6A, 0x2F) && Default(BubbleFamily.GoogleVoice, false) == new Rgba(0xA8, 0xDD, 0xB5));
        // In dark every default carries white, so none glows behind dark text on the dark thread.
        Check(BubbleColours.Families.All(family => BubbleColours.LightInk(Default(family, true))));
        // Every family looks different from every other in each theme, or choosing per service would mean nothing.
        foreach (var dark in new[] { false, true })
            Check(BubbleColours.Families.Select(family => Default(family, dark)).Distinct().Count() == BubbleColours.Families.Count);
        // Incoming stays a neutral grey.
        Check(BubbleColours.Incoming(true) == new Rgba(48, 48, 48) && BubbleColours.Incoming(false) == new Rgba(236, 236, 236));
        Console.WriteLine("PASS The RCS, SMS and Messenger colours; the unknown route, Instagram and Voice defaults; incoming stays grey");

        // The neutral colour is a muted blue and takes no choice: recolouring Google's unknown route leaves
        // linked conversations with service colours off, and unknown services, as they were. It is never offered or
        // saved.
        var neutralChecks = 0;
        Check(!BubbleColours.Families.Contains(BubbleFamily.Neutral) && BubbleColours.Families.Count == 7);
        foreach (var dark in new[] { false, true })
            foreach (var choice in new string?[] { null, "red", "lavender", "#123456", "muted-blue" })
            {
                Check(BubbleColours.Fill(BubbleFamily.Neutral, choice, dark) == Default(BubbleFamily.GoogleUnknown, dark));
                Check(BubbleColours.Normalize(BubbleFamily.Neutral, choice) is null);
                neutralChecks++;
            }
        Check(BubbleColours.Fill(BubbleFamily.GoogleUnknown, "red", false) != BubbleColours.Fill(BubbleFamily.Neutral, "red", false));
        Console.WriteLine($"PASS The neutral bubble stays muted blue whatever is chosen for any family ({neutralChecks} choices)");

        // Readability of everything the app can draw: every default and every swatch, in both themes.
        var fills = BubbleColours.Families.Append(BubbleFamily.Neutral).SelectMany(family => new[] { Default(family, false), Default(family, true) })
            .Concat(BubbleColours.Swatches.SelectMany(swatch => new[] { swatch.Light, swatch.Dark })).ToArray();
        Check(BubbleColours.Swatches.Count is >= 8 and <= 12 && BubbleColours.Swatches.Select(swatch => swatch.Id).Distinct().Count() == BubbleColours.Swatches.Count);
        Check(BubbleColours.Families.All(family => BubbleColours.Swatch(BubbleColours.DefaultSwatch(family)) is not null));
        // Incoming bubbles keep the theme's own text and selection; their links take the same ink as the text.
        foreach (var dark in new[] { false, true })
            Check(BubbleColours.Reads(BubbleColours.Incoming(dark)) && BubbleColours.LightInk(BubbleColours.Incoming(dark)) == dark);
        foreach (var fill in fills)
        {
            // Opaque, so the reply quote behind an overlapping bubble stays hidden.
            Check(fill.A == 255);
            Check(BubbleColours.Reads(fill));
            Check(BubbleColours.Contrast(fill, BubbleColours.Glyph(fill)) >= BubbleColours.RequiredContrast(fill));
            var highlight = BubbleColours.SelectionHighlight(fill);
            Check(highlight.A == 255 && BubbleColours.Contrast(highlight, BubbleColours.White) >= BubbleColours.MinimumContrast);
            // It has to show against the bubble it sits in, and dark ink stays legible on it too should the text keep
            // it.
            Check(BubbleColours.Contrast(highlight, fill) >= BubbleColours.HighlightShows);
            if (!BubbleColours.LightInk(fill)) Check(BubbleColours.Contrast(highlight, BubbleColours.DarkInk(highlight)) >= 3);
        }
        Console.WriteLine($"PASS {fills.Length} bubble fills carry text and send glyph (white at 3:1, the dark ink at 4.5:1) and selection at 4.5:1");

        // Every sent bubble fades from its own colour, never lighter, to about a twentieth darker in dark and a
        // thirtieth in light, at Messages for Web's angle and stops: defaults, every swatch, a custom colour and the
        // neutral bubble alike. Both ends carry the ink its solid colour chose.
        var rcs = BubbleColours.Gradient(BubbleFamily.GoogleRcs, null, true);
        Check(rcs == new BubbleGradient(new(0x07, 0x35, 0x80), .30, CardTinting.Mix(new(0, 0, 0), new(0x07, 0x35, 0x80), .05), .95, 130));
        Check(BubbleColours.Gradient(BubbleFamily.Messenger, "blue", true) == rcs);
        Check(BubbleColours.Gradient(BubbleFamily.Neutral, "blue", false).From == Default(BubbleFamily.GoogleUnknown, false));
        var custom = BubbleColours.Gradient(BubbleFamily.Instagram, "#123456", false);
        Check(custom.From == new Rgba(0x12, 0x34, 0x56) && custom.To == CardTinting.Mix(new(0, 0, 0), new(0x12, 0x34, 0x56), .03));
        var faded = 0;
        foreach (var dark in new[] { false, true })
            foreach (var fill in BubbleColours.Families.Append(BubbleFamily.Neutral).Select(family => Default(family, dark)).Concat(BubbleColours.Swatches.Select(swatch => swatch.For(dark))))
            {
                var fade = BubbleColours.Fade(fill, dark);
                Check(fade.From == fill && fade.FromStop == .30 && fade.ToStop == .95 && fade.Degrees == 130);
                Check(BubbleColours.Luminance(fade.To) < BubbleColours.Luminance(fade.From));
                foreach (var end in new[] { fade.From, fade.To })
                    Check(BubbleColours.Contrast(end, BubbleColours.Ink(fill)) >= BubbleColours.RequiredContrast(fill));
                faded++;
            }
        // As a browser draws it: the line runs through the centre at the angle, and its two ends' perpendiculars pass
        // through the top-left and bottom-right corners, whatever the bubble's shape.
        foreach (var (width, height) in new[] { (100.0, 100.0), (300.0, 40.0), (60.0, 220.0) })
        {
            var (x1, y1, x2, y2) = rcs!.Line(width, height);
            var (dx, dy) = (x2 - x1, y2 - y1);
            double Along(double x, double y) => ((x - x1) * dx + (y - y1) * dy) / (dx * dx + dy * dy);
            Check(Math.Abs((x1 + x2) / 2 - width / 2) < 1e-9 && Math.Abs((y1 + y2) / 2 - height / 2) < 1e-9);
            Check(Math.Abs(Math.Atan2(dx, -dy) * 180 / Math.PI - 130) < 1e-9);
            Check(Math.Abs(Along(0, 0)) < 1e-9 && Math.Abs(Along(width, height) - 1) < 1e-9);
        }
        Console.WriteLine($"PASS Every sent bubble fades darker from its own colour at Messages for Web's CSS angle on any bubble's shape, readable at both ends ({faded} fills)");

        // Ink follows the fill, never the family: the same family with a pale and a dark colour gets opposite inks.
        Check(!BubbleColours.LightInk(BubbleColours.Fill(BubbleFamily.Messenger, "lavender", false)));
        Check(BubbleColours.LightInk(BubbleColours.Fill(BubbleFamily.Messenger, "blue", false)));
        // Messenger's sky blue takes the dark ink in light and white in dark; SMS's periwinkle likewise.
        Check(!BubbleColours.LightInk(BubbleColours.Fill(BubbleFamily.Messenger, "bright-blue", false)));
        Check(BubbleColours.Ink(BubbleColours.Fill(BubbleFamily.Messenger, null, true)) == BubbleColours.White &&
              BubbleColours.Glyph(BubbleColours.Fill(BubbleFamily.Messenger, null, true)) == BubbleColours.White);
        Check(BubbleColours.LightInk(BubbleColours.Fill(BubbleFamily.GoogleSms, null, true)) && !BubbleColours.LightInk(BubbleColours.Fill(BubbleFamily.GoogleSms, null, false)));
        Check(BubbleColours.LightInk(BubbleColours.Fill(BubbleFamily.GoogleSms, "#202020", false)));
        Check(!BubbleColours.LightInk(BubbleColours.Fill(BubbleFamily.GoogleRcs, "#F0F0F0", true)));
        // The light theme's text is black at 89%, so on white it is this grey, not black.
        Check(BubbleColours.Ink(new Rgba(255, 255, 255)) == new Rgba(27, 27, 27) && BubbleColours.Ink(new Rgba(0, 0, 0)) == BubbleColours.White);
        // Google's navy stays on the send button of a pale fill; a middle tone takes white there, not the dark ink,
        // and any fill pale enough for the dark ink reads the navy too.
        Check(BubbleColours.Glyph(new Rgba(211, 227, 253)) == new Rgba(4, 30, 73));
        var middle = new Rgba(0x1E, 0x8E, 0x3E);
        Check(BubbleColours.LightInk(middle) && BubbleColours.Glyph(middle) == BubbleColours.White);
        Check(BubbleColours.Glyph(new Rgba(11, 87, 208)) == BubbleColours.White);
        Console.WriteLine("PASS Ink is chosen by the fill's luminance, not by which service it belongs to");

        // A reaction's badge: the incoming bubble a tenth of the way to its ink, the same rule the phone draws. On
        // every dark background and in light it stands farther from the conversation than the bubble does, shows where
        // it overlaps a bubble, and carries the count in the metadata ink (App.xaml's #A8 white; Fluent's secondary
        // text, black at #9E, in light) at 4.5:1.
        Check(BubbleColours.ReactionBadge(DarkBackgrounds.Default.Incoming) == new Rgba(0x3F, 0x3F, 0x3F));
        Check(BubbleColours.ReactionBadge(BubbleColours.Incoming(false)) == new Rgba(0xD7, 0xD7, 0xD7));
        var badges = 0;
        foreach (var (history, incoming, dark) in DarkBackgrounds.All.Select(set => (set.History, set.Incoming, true)).Append((new Rgba(0xFF, 0xFF, 0xFF), BubbleColours.Incoming(false), false)))
        {
            var badge = BubbleColours.ReactionBadge(incoming);
            Check(badge.A == 255 && (CardTinting.Lightness(badge) > CardTinting.Lightness(incoming)) == dark);
            Check(BubbleColours.Contrast(badge, history) > BubbleColours.Contrast(incoming, history));
            Check(BubbleColours.Contrast(badge, incoming) >= (dark ? 1.3 : 1.2));
            var count = CardTinting.Flatten(dark ? new Rgba(255, 255, 255, 0xA8) : new Rgba(0, 0, 0, 0x9E), badge);
            Check(BubbleColours.Contrast(count, badge) >= BubbleColours.MinimumContrast);
            badges++;
        }
        Console.WriteLine($"PASS A reaction's badge stands a step past the incoming bubble on {badges} backgrounds and carries its count");

        // What is saved: nothing for a default, the id for another swatch, a normalized hex for a custom colour.
        Check(BubbleColours.Normalize(BubbleFamily.Messenger, "bright-blue") is null && BubbleColours.Normalize(BubbleFamily.Messenger, null) is null);
        Check(BubbleColours.Normalize(BubbleFamily.Messenger, "purple") == "purple" && BubbleColours.Normalize(BubbleFamily.Instagram, "purple") is null);
        Check(BubbleColours.Normalize(BubbleFamily.GoogleVoice, "#a1b2c3") == "#A1B2C3");
        foreach (var junk in new[] { "", "not-a-swatch", "#12345", "#1234567", "#GGGGGG", "123456", "#-12345" })
            Check(BubbleColours.Normalize(BubbleFamily.GoogleRcs, junk) is null && BubbleColours.Fill(BubbleFamily.GoogleRcs, junk, true) == Default(BubbleFamily.GoogleRcs, true));
        // A saved swatch and a saved custom colour each draw what was chosen, in the theme's own variant for a swatch.
        var teal = BubbleColours.Swatch("teal")!;
        Check(BubbleColours.Fill(BubbleFamily.GoogleRcs, "teal", true) == teal.Dark && BubbleColours.Fill(BubbleFamily.GoogleRcs, "teal", false) == teal.Light);
        Check(BubbleColours.Fill(BubbleFamily.Instagram, "#123456", true) == new Rgba(0x12, 0x34, 0x56) &&
              BubbleColours.Fill(BubbleFamily.Instagram, "#123456", false) == new Rgba(0x12, 0x34, 0x56));
        Console.WriteLine("PASS A default saves nothing, a swatch saves its id, a custom colour its hex; junk falls back to the default");

        // A saved file is cleaned as it loads. JSON takes a null colour without an error, and a later change would
        // trip over it, so the null, an unknown family, the neutral one, a saved default and junk are all dropped;
        // a real choice survives, a custom colour normalized.
        var saved = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
            """{"Messenger":null,"Instagram":"teal","GoogleVoice":"green","GoogleRcs":"#787878","GoogleSms":"junk","Neutral":"red","Signal":"red"}""")!;
        Check(saved.Count == 7 && saved["Messenger"] is null);
        var cleaned = BubbleColours.Clean(saved)!;
        Check(cleaned.Count == 2 && cleaned["Instagram"] == "teal" && cleaned["GoogleRcs"] == BubbleColours.Hex(BubbleColours.Readable(new Rgba(0x78, 0x78, 0x78)).Colour));
        Check(cleaned.Values.All(value => value is not null) && BubbleColours.Clean(cleaned)!.SequenceEqual(cleaned));
        Check(BubbleColours.Clean(null) is null && BubbleColours.Clean(new Dictionary<string, string> { ["Messenger"] = "bright-blue" }) is null);
        Console.WriteLine($"PASS Saved colours are cleaned as they load: {saved.Count - cleaned.Count} of {saved.Count} entries dropped, including a null");

        // A custom colour is kept as picked when its text reads, and moved the smallest step when it would not. Since
        // white takes any fill where it holds 3:1 and the dark ink reads at 4.5:1 on everything paler, every colour
        // reads as picked; a saved colour loaded again stays put.
        var moved = 0;
        for (var r = 0; r < 256; r += 17)
        for (var g = 0; g < 256; g += 17)
        for (var b = 0; b < 256; b += 17)
        {
            var picked = new Rgba((byte)r, (byte)g, (byte)b);
            var (colour, adjusted) = BubbleColours.Readable(picked);
            Check(BubbleColours.Reads(colour));
            Check(adjusted == (colour != picked));
            Check(adjusted == !BubbleColours.Reads(picked));
            Check(BubbleColours.Readable(colour) == (colour, false));
            if (adjusted) moved++;
        }
        Check(moved == 0);
        Check(BubbleColours.Fill(BubbleFamily.Messenger, "#787878", false) == new Rgba(0x78, 0x78, 0x78) &&
              BubbleColours.Normalize(BubbleFamily.Messenger, "#787878") == "#787878" && BubbleColours.Ink(new Rgba(0x78, 0x78, 0x78)) == BubbleColours.White);
        Console.WriteLine("PASS Custom colours: all 4096 tones keep the colour picked, each with white or the dark ink readable on it");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Bubble colour assertion failed at line {line}"); }
}
