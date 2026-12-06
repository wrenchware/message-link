using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MessageLink.Presentation.Help;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// The in-app guide and the first-run tour: the Markdown reader, and the guide shipped in the app held to the app itself
// — every shortcut on the Ctrl+/ sheet is documented, every link and tour stop lands, and no internal name reaches a
// page a person reads. The console's commands are held to mlink's own /help, which the guide's chapter points to.
internal static class HelpGuideChecks
{
    public static async Task RunAsync()
    {
        Reader();
        Shipped();
        await ConsoleHelpAsync();
        Tour();
    }

    private static void Reader()
    {
        var guide = HelpGuide.Parse("""
            # The book

            Intro **bold** words.

            ## 1. First chapter {#first}

            A paragraph that
            wraps, with <kbd>Ctrl+K</kbd>, `code`, *italic* and a [link](#second-part) and an [outside](https://example.com).

            <!-- a comment
            over lines -->
            ### A section {#second-part}

            - one
            - two
              continued
              - nested
            1. first
            2. second

            | Keys | What |
            |---|---|
            | <kbd>Ctrl+1</kbd> \| <kbd>Ctrl+2</kbd> | Pins |

            > **Tip:** Try **this**.

            ```
            /top | grep x
            ```

            ## Second chapter

            #### Minor
            Words.
            """);
        Check(guide.Title == "The book" && guide.Intro is [HelpBlock.Paragraph]);
        Check(guide.Chapters.Count == 2 && guide.Chapters[0] is { Id: "first", Title: "First chapter", Number: 1 } && guide.Chapters[1].Id == "second-chapter");
        Check(guide.Chapters[0].Sections is [("second-part", "A section")]);
        var blocks = guide.Chapters[0].Blocks;
        var paragraph = (HelpBlock.Paragraph)blocks[0];
        Check(paragraph.Inlines.Any(i => i is { Kind: HelpInlineKind.Key, Text: "Ctrl+K" }) && paragraph.Inlines.Any(i => i is { Kind: HelpInlineKind.Code, Text: "code" }) &&
            paragraph.Inlines.Any(i => i is { Kind: HelpInlineKind.Italic, Text: "italic" }) && paragraph.Inlines.Any(i => i is { Kind: HelpInlineKind.Link, Target: "second-part" }) &&
            paragraph.Inlines.Any(i => i is { Kind: HelpInlineKind.Text, Text: "outside" }) && HelpGuide.Plain(paragraph.Inlines).Contains("A paragraph that wraps"));
        Check(blocks.OfType<HelpBlock.List>().ToArray() is [{ Ordered: false, Items: [_, { Children: [_] } two] }, { Ordered: true, Items.Count: 2 }] &&
            HelpGuide.Plain(two.Inlines) == "two continued");
        Check(blocks.OfType<HelpBlock.Table>().Single() is { Header.Count: 2, Rows: [var row] } && row[0].Count(i => i.Kind == HelpInlineKind.Key) == 2 && HelpGuide.Plain(row[0]).Contains('|'));
        Check(blocks.OfType<HelpBlock.Callout>().Single() is { Kind: "Tip" } tip && HelpGuide.Plain(tip.Inlines) == "Try this.");
        Check(blocks.OfType<HelpBlock.Code>().Single().Text == "/top | grep x");
        Check(guide.Chapters[1].Blocks[0] is HelpBlock.Heading { Level: 4, Text: "Minor" } && guide.Chapters[1].Sections.Count == 0);
        Check(guide.ChapterOf("second-part") == guide.Chapters[0] && guide.ChapterOf("#first") == guide.Chapters[0] && guide.ChapterOf("nope") is null);
        Check(guide.Resolve("second") is { Chapter.Id: "second-chapter" } && guide.Resolve("A sec") is { SectionId: "second-part" } && guide.Resolve("") is null);
        Check(guide.Search("pins") is [{ SectionId: "second-part" }] && guide.Search("zzz").Count == 0);
        Check(HelpGuide.Slug("16. The chat console") == "the-chat-console");
        Console.WriteLine("PASS Help reader: chapters, sections and ids, lists with nesting and wraps, tables with escaped bars, asides, code, keys and guide-only links");
    }

    private static void Shipped()
    {
        var guide = HelpGuide.Load();
        var text = guide.AllText;
        Check(guide.Chapters.Count >= 18 && guide.Title.Contains("Message Link"));
        // Every link goes somewhere in the guide.
        var ids = guide.Ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var broken = guide.LinkTargets.Where(t => !ids.Contains(t)).Distinct().ToArray();
        Check(broken.Length == 0, "broken links: " + string.Join(", ", broken));
        // Every shortcut on the Ctrl+/ sheet, and the photo viewer's, is in the guide.
        var flat = Regex.Replace(text, @"\s+", " ");
        var missing = AppShortcuts.Main.Concat(AppShortcuts.Photo)
            .SelectMany(s => s.Keys.Split([" / ", " … "], StringSplitOptions.RemoveEmptyEntries))
            .Select(k => k.Trim()).Where(k => !flat.Contains(k, StringComparison.Ordinal)).Distinct().ToArray();
        Check(missing.Length == 0, "shortcuts not in the guide: " + string.Join(", ", missing));
        // The console's chapter is there, under its anchor, and says what mlink is.
        var console = guide.ChapterOf("the-chat-console");
        Check(console is not null && console.Title.Contains("The chat console", StringComparison.Ordinal) &&
            string.Join("\n", console.Blocks.Select(HelpGuide.PlainText)).Contains("mlink", StringComparison.Ordinal));
        // Marking everything read is a command a person looks for by name.
        Check(string.Join("\n", console!.Blocks.Select(HelpGuide.PlainText)).Contains("/read all", StringComparison.Ordinal), "the console chapter doesn't name /read all");
        // People read it: no internal names, no notes for the developer.
        foreach (var word in new[] { "Beeper", "UNCONFIRMED", "TODO", "helper.log", "mautrix", ".cs:", "ViewModel" })
            Check(!text.Contains(word, StringComparison.Ordinal), "the guide says " + word);
        // Search and topics land where a person would expect.
        Check(guide.Resolve("console")?.Chapter.Id == "the-chat-console");
        Check(guide.Search("send later").FirstOrDefault()?.Chapter.Id == "writing-and-sending");
        Check(guide.Search("pair again").Any(r => r.Chapter.Id is "services" or "troubleshooting" or "basics"));
        Check(guide.Chapters.Select(c => c.Id).Distinct().Count() == guide.Chapters.Count);
        Console.WriteLine($"PASS Help guide shipped: {guide.Chapters.Count} chapters, links land, every shortcut documented, the console chapter there, no internal names");
    }

    // mlink's /help names every console command, in its index and in its group; what the console left to the app is
    // gone.
    private static async Task ConsoleHelpAsync()
    {
        foreach (var gone in new[] { "open", "next", "tour", "pause", "resume", "latest" })
            Check(ConsoleCatalog.Find(gone) is null, "the console still has /" + gone);
        Check(ConsoleCatalog.Find("exit") is { Category: "system", Sends: false, Acts: false } exit && exit.Aliases?.Contains("quit") == true && ConsoleCatalog.Find("quit") == exit);
        var asked = new[] { "/help" }.Concat(ConsoleCatalog.Categories.Select(c => "/help " + c)).ToArray();
        var outputs = await ChatConsoleChecks.OutputAsync(asked);
        static HashSet<string> Words(IEnumerable<string> lines) =>
            lines.SelectMany(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToHashSet(StringComparer.Ordinal);
        var index = Words(outputs[0]);
        var unlisted = ConsoleCatalog.All.Where(c => !index.Contains(c.Name)).Select(c => c.Name).ToArray();
        Check(unlisted.Length == 0, "commands not in /help: " + string.Join(", ", unlisted));
        Check(outputs[0].Any(line => line.Contains("Ctrl+D or /exit quit", StringComparison.Ordinal)) &&
            !outputs[0].Any(line => line.Contains("PgUp", StringComparison.Ordinal) || line.Contains("zoom", StringComparison.Ordinal)) &&
            outputs[0].Contains(ConsoleSessionViewModel.ElsewhereText));
        for (var i = 0; i < ConsoleCatalog.Categories.Count; i++)
        {
            var category = ConsoleCatalog.Categories[i];
            var group = Words(outputs[i + 1]);
            var missing = ConsoleCatalog.All.Where(c => c.Category == category && !group.Contains("/" + c.Name)).Select(c => c.Name).ToArray();
            Check(missing.Length == 0, $"commands not in /help {category}: " + string.Join(", ", missing));
        }
        // The parser reads an acting command by its entry: bare, it asks for its arguments; whole, it is that command,
        // naming what was typed.
        foreach (var info in ConsoleCatalog.All.Where(c => c.Args is not null))
        {
            var args = info.Args!;
            var named = args.On == ConsoleActsOn.Message ? "m1" : "Lauren";
            var more = args.Rest switch { ConsoleArgRest.None => "", ConsoleArgRest.Yes => " yes", ConsoleArgRest.LastWord => " 1h", _ => " x" };
            var usage = args.Usage ?? (args.On == ConsoleActsOn.Message ? $"Say which message: /{info.Name} m3, /{info.Name} ^ or a /search number" : $"Say which conversation: /{info.Name} name, N or .");
            Check(ConsoleCommandParser.Parse("/" + info.Name) is ConsoleCommand.Invalid { Command: var bare, Message: var said } && bare == info.Name && said == usage,
                "/" + info.Name + " alone isn't its usage");
            Check(ConsoleCommandParser.Parse("/" + info.Name.ToUpperInvariant() + " " + named + more) is ConsoleCommand.Act act && act.Verb == info.Name && act.Ref == named &&
                act.Confirmed == (args.Rest == ConsoleArgRest.Yes) && act.Rest == (args.Rest == ConsoleArgRest.Yes ? "" : more.Trim()), "/" + info.Name + " isn't read by its catalogue entry");
            if (args.Rest == ConsoleArgRest.None && args.On == ConsoleActsOn.Message)
                Check(ConsoleCommandParser.Parse("/" + info.Name + " m1 x") is ConsoleCommand.Invalid { Command: var one } && one == info.Name, "/" + info.Name + " took a second word");

        }
        // The word only invariant casing folds to k still names /block.
        Check(ConsoleCommandParser.Parse("/blocK .") is ConsoleCommand.Act { Verb: "block", Ref: "." });
        Console.WriteLine($"PASS Console help: /help and /help <group> name all {ConsoleCatalog.All.Count} commands; no /open, /next, /tour, /pause, /resume or /latest; every acting command parses by its entry");
    }

    private static void Tour()
    {
        var guide = HelpGuide.Load();
        Check(TourSteps.All.Select(s => s.Id).Distinct().Count() == TourSteps.All.Count);
        Check(TourSteps.All.All(s => guide.ChapterOf(s.Topic) is not null), "tour topics: " + string.Join(", ", TourSteps.All.Where(s => guide.ChapterOf(s.Topic) is null).Select(s => s.Topic)));
        Check(TourSteps.All.All(s => s.Title.Length is > 0 and <= 40 && s.Body.Length is > 40 and < 330 && HelpGuide.Inlines(s.Body).Count > 0));
        Check(TourSteps.All[0].Id == "welcome" && TourSteps.All[^1].Id == "done");
        Check(TourSteps.For(hasAccount: true).All(s => !s.OnlyWithoutAccounts) && TourSteps.For(hasAccount: false).Any(s => s.Id == "accounts"));
        // A stop is words and an arrow: none names a person, and each target is a fixed window element.
        Check(TourSteps.All.All(s => s.Target is null or "EmptyAddAccount" or "TitleSearch" or "HeaderMoreButton" or "FilterSegments" or "ChatList" or "NewChatButton"));
        Console.WriteLine("PASS Tour: welcome to done, every stop's topic is in the guide, the account stop only before an account, targets are fixed window elements");
    }

    private static void Check(bool value, string? detail = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Help guide assertion failed at HelpGuideChecks.cs:{line}" + (detail is null ? "" : " " + detail));
    }
}
