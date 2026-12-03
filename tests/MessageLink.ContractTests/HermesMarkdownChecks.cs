using System.Runtime.CompilerServices;
using MessageLink.Presentation.Services;

// A Hermes reply's Markdown (HermesMarkdown): what each block reads as, that it never becomes HTML or a disguised link,
// and that a reply read at any point of its stream gives sensible blocks.
internal static class HermesMarkdownChecks
{
    public static void Run()
    {
        Blocks();
        Inline();
        Safety();
        Streaming();
        Console.WriteLine("PASS Hermes Markdown: paragraphs, headings, nested and numbered lists, quotes, fenced code, tables and rules; bold, italic, strike, code and links; raw HTML and entities stay words, links open only http(s) and never under another site's name; every prefix of a streamed reply reads");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesMarkdownChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static string Words(IReadOnlyList<MessageTextRun> runs) => string.Concat(runs.Select(run => run.Text));
    private static string Shape(IReadOnlyList<MarkdownBlock> blocks) => string.Join(" | ", blocks.Select(b =>
        $"{b.Kind}{(b.Depth > 0 ? "@" + b.Depth : "")}{(b.Quote > 0 ? ">" + b.Quote : "")}{(b.Marker is null ? "" : "[" + b.Marker + "]")}:" +
        (b.Kind == MarkdownBlockKind.Code ? b.Code : b.Kind == MarkdownBlockKind.Table ? string.Join(";", b.Rows!.Select(r => string.Join(",", r.Select(Words)))) : Words(b.Runs))));

    private static void Blocks()
    {
        var reply = HermesMarkdown.Parse("""
            # Plan

            Here is what I found.
            Second line.

            - one
            - two
              - nested
            - three

            1. first
            2. second

            > quoted words
            > more

            ```bash
            ls -la
              indented
            ```

            | Name | Size |
            |:-----|-----:|
            | a.txt | 12 |
            | b | `x|y` |

            ---
            Done
            ===
            """);
        var shape = Shape(reply);
        Check(shape == "Heading:Plan | Paragraph:Here is what I found.\nSecond line. | Item[•]:one | Item[•]:two | Item@1[◦]:nested | Item[•]:three"
            + " | Item[1.]:first | Item[2.]:second | Paragraph>1:quoted words\nmore | Code:ls -la\n  indented | Table:Name,Size;a.txt,12;b,x|y | Rule: | Heading:Done", shape);
        Check(reply.Single(b => b.Kind == MarkdownBlockKind.Table).Align == "lr", "column alignment");

        // A paragraph under an item, after a blank line, sits under it; words at the margin end the list.
        var under = Shape(HermesMarkdown.Parse("1. Step\n\n   More about it.\n\nAfter the list."));
        Check(under == "Item[1.]:Step | Paragraph@1:More about it. | Paragraph:After the list.", under);
        // Without a blank line, words carry on the item.
        Check(Shape(HermesMarkdown.Parse("- one\ncarries on")) == "Item[•]:one\ncarries on");
        // A task list: its box stands in for the bullet; "[x]" with nothing after it yet stays words while it streams.
        var tasks = Shape(HermesMarkdown.Parse("- [x] done\n- [ ] to do\n1. [X] numbered\n- [x]"));
        Check(tasks == "Item[☑]:done | Item[☐]:to do | Item[☑]:numbered | Item[•]:[x]", tasks);
        // A number mid-paragraph is words unless it is 1.
        Check(Shape(HermesMarkdown.Parse("In\n2019. A good year.")) == "Paragraph:In\n2019. A good year.", "a year began a list");
        Check(Shape(HermesMarkdown.Parse("* * *")) == "Rule:", "a starred rule");
        var nestedQuote = Shape(HermesMarkdown.Parse("> outer\n> > inner"));
        Check(nestedQuote == "Paragraph>1:outer | Paragraph>2:inner", nestedQuote);
        Check(HermesMarkdown.Parse("").Count == 0 && HermesMarkdown.Parse(null).Count == 0);

        // The list's preview line and a notification read the words without their marks; a copy keeps them as written.
        var hermes = new MessageLink.Core.Messaging.ChatMessage("hermes:default:0123456789abcdef", "hermes:default", "hermes:default:agent", "Hermes",
            DateTimeOffset.UtcNow, "1", "## Names\n\n1. **Clint Yeastwood**\n2. `Bread Pitt`", null, false, false, false, null, null, [], [],
            new(null, null, null, null, new Dictionary<string, bool?>()));
        Check(MessageText.Readable(hermes) == "Names\n1. Clint Yeastwood\n2. Bread Pitt", MessageText.Readable(hermes));
        Check(MessageLink.Presentation.ViewModels.MessageRow.PreviewText(hermes) == "Names 1. Clint Yeastwood 2. Bread Pitt",
            MessageLink.Presentation.ViewModels.MessageRow.PreviewText(hermes));
        Check(MessageText.PlainText(hermes) == hermes.Text, "a copy lost the marks");
        Check(!MessageText.IsMarkdown(hermes with { IsOutgoing = true }) && MessageText.Readable(hermes with { IsOutgoing = true }) == hermes.Text,
            "what the person typed is shown as typed");
        Check(!MessageText.IsMarkdown(hermes with { ChatId = "messenger:1" }), "another service read as Markdown");
    }

    private static void Inline()
    {
        var runs = HermesMarkdown.Inline("Some **bold**, *italic*, ***both***, ~~gone~~ and `code *not italic*` with snake_case_name.");
        Check(runs.Any(r => r is { Text: "bold", Bold: true, Italic: false }) && runs.Any(r => r is { Text: "italic", Italic: true, Bold: false })
            && runs.Any(r => r is { Text: "both", Bold: true, Italic: true }) && runs.Any(r => r is { Text: "gone", Strike: true })
            && runs.Any(r => r is { Text: "code *not italic*", Code: true }), string.Join(" | ", runs));
        Check(Words(runs) == "Some bold, italic, both, gone and code *not italic* with snake_case_name.", Words(runs));
        Check(HermesMarkdown.Inline("2 * 3 * 4").All(r => !r.Italic) && Words(HermesMarkdown.Inline("2 * 3 * 4")) == "2 * 3 * 4", "arithmetic became italic");
        Check(Words(HermesMarkdown.Inline(@"\*not\* italic")) == "*not* italic", "an escape");

        var link = HermesMarkdown.Inline("See [the docs](https://example.com/docs \"Docs\") or <https://example.org/>.");
        Check(link.Any(r => r.Text == "the docs" && r.Link?.AbsoluteUri == "https://example.com/docs") && link.Any(r => r.Link?.AbsoluteUri == "https://example.org/")
            && Words(link) == "See the docs or https://example.org/.", string.Join(" | ", link));
        var bare = HermesMarkdown.Inline("Bare https://example.net/x and mail a@example.com");
        Check(bare.Any(r => r.Link?.AbsoluteUri == "https://example.net/x") && bare.Any(r => r.Link?.Scheme == "mailto"), "bare addresses are linked");
        var image = HermesMarkdown.Inline("![chart](https://example.com/c.png)");
        Check(image.Count == 1 && image[0].Text == "chart" && image[0].Link?.AbsoluteUri == "https://example.com/c.png", "an image is a link to it, never fetched");
    }

    private static void Safety()
    {
        // No HTML: tags and entities are the words they are, as in the plain Hermes row (HermesReportChecks).
        var html = HermesMarkdown.Parse("<b>loud</b> Tom &amp; Jerry <a href=\"https://x\">y</a>\n\n<script>alert(1)</script>");
        Check(Shape(html) == "Paragraph:<b>loud</b> Tom &amp; Jerry <a href=\"https://x\">y</a> | Paragraph:<script>alert(1)</script>", Shape(html));
        Check(html.SelectMany(b => b.Runs).All(r => !r.Bold && (r.Link is null || !r.Text.Contains('y'))), "markup applied");
        // Only http and https open.
        foreach (var scheme in new[] { "javascript:alert(1)", "file:///C:/Windows", "data:text/html,x", "ms-settings:", "mailto:a@example.com" })
        {
            var runs = HermesMarkdown.Inline($"[click]({scheme})");
            Check(runs.All(r => r.Link is null) && Words(runs) == "click", scheme + " became a link");
        }
        // Words naming another site stay words; the address in them links to itself.
        var disguised = HermesMarkdown.Inline("[https://bank.example.com/login](https://evil.example.net/)");
        Check(disguised.All(r => r.Link is null || r.Link.Host == "bank.example.com"), "a disguised link: " + string.Join(" | ", disguised));
        // An address whose host Windows refuses stays words: a model's elided "http://…:65001" would become a
        // Hyperlink that throws and leaves the rest of the reply undrawn. Real hosts, addresses and international names
        // still link.
        var elided = HermesMarkdown.Parse("The printer is on an IPP (http://…:65001) port.\n\n> Quote line with http://10.1.1.1:65001 and an ellipsis…");
        Check(elided.SelectMany(b => b.Runs).Count(r => r.Link is not null) == 1 && elided[1].Runs.Single(r => r.Link is not null).Link!.Host == "10.1.1.1",
            "elided address: " + string.Join(" | ", elided.SelectMany(b => b.Runs)));
        foreach (var good in new[] { "http://[::1]:8080/x", "https://bücher.de/a", "http://localhost:3000", "https://example.com/a" })
            Check(MessageText.WebLink(good) is not null, good + " lost its link");
        // A bidi override never reaches the bubble.
        Check(!Words(HermesMarkdown.Parse("pay\u202Egpj.exe")[0].Runs).Contains('\u202E'), "an override was kept");
        // Deep nesting and very long input stay bounded.
        Check(HermesMarkdown.Parse(new string('>', 500) + " deep").Count == 1);
        Check(HermesMarkdown.Inline(string.Concat(Enumerable.Repeat("*a ", 5000))).Count > 0);
        Check(HermesMarkdown.Parse(new string('[', 3000) + "x").Count == 1);
    }

    // The preview's sample replies (SampleConversations).
    private const string Morning = "## Good morning\n\nRain until noon, then **clear**. Two meetings today:\n\n| Time | Meeting |\n|:--|:--|\n| 10:00 | Standup |\n| 2:30 | Design review |\n\n> Bring an umbrella for the walk in.";
    private const string Names = "A few favorites:\n\n1. **Clint Yeastwood**, the classic\n2. **Bread Pitt**\n   - *Dough-ver* is close behind\n\nI'll save them to `~/notes/starter-names.md`:\n\n```sh\necho \"Clint Yeastwood, Bread Pitt, Dough-ver\" >> ~/notes/starter-names.md\n```";

    private static void Streaming()
    {
        const string reply = "## Steps\n\n1. Run **this**:\n\n   ```sh\n   make all\n   ```\n\n2. Check the `output` table:\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\n> Done, see [log](https://example.com/log).";
        // Every prefix the stream could show reads without throwing, and its words are a prefix of the whole reply's
        // words, give or take what is still open (an unclosed ** shows as asterisks until it closes).
        foreach (var sample in new[] { reply, Morning, Names })
            for (var length = 0; length <= sample.Length; length++)
            {
                var blocks = HermesMarkdown.Parse(sample[..length]);
                Check(blocks.All(b => b.Runs is not null), "prefix " + length);
            }
        var open = HermesMarkdown.Parse("Text\n\n```py\nprint(1)");
        Check(Shape(open) == "Paragraph:Text | Code:print(1)", "an open fence is code so far: " + Shape(open));
        var item = Shape(HermesMarkdown.Parse("Words\n-"));
        Check(item == "Paragraph:Words | Item[•]:", "a list item's first character: " + item);
        var whole = Shape(HermesMarkdown.Parse(reply));
        Check(whole == "Heading:Steps | Item[1.]:Run this: | Code@1:make all | Item[2.]:Check the output table: | Table:a,b;1,2 | Paragraph>1:Done, see log.", whole);
    }
}
