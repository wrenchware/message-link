using MessageLink.Presentation.Services;

internal static class MessageTextChecks
{
    public static void Run()
    {
        var runs = MessageText.Parse("<p>See <a href=\"https://www.facebook.com/share/post?x=1&amp;y=2\"><strong>Facebook post</strong></a><br>Thanks &amp; enjoy</p>");
        Check(runs.Any(r => r.Text == "Facebook post" && r.Bold && r.Link?.Query == "?x=1&y=2"));
        Check(string.Concat(runs.Select(r => r.Text)) == "See Facebook post\nThanks & enjoy\n");
        Console.WriteLine("PASS HTML Facebook links retain decoded targets, labels and basic formatting");
        runs = MessageText.Parse("See https://facebook.com/example. Then (https://example.org/a(b)).");
        Check(runs.Count(r => r.Link is not null) == 2 && runs.Last(r => r.Link is not null).Text == "https://example.org/a(b)");
        Console.WriteLine("PASS Plain web URLs become links without trailing prose punctuation");
        foreach (var address in new[] { "cvs.co/synthetic", "i.cvs.com/synthetic", "www.example.com", "example.org/a(b)?x=1&y=2#top" })
        {
            var text = $"Details:{address}. Next";
            runs = MessageText.Parse(text);
            var linked = runs.Single(r => r.Link is not null);
            Check(linked.Text == address && linked.Link == new Uri("https://" + address));
            Check(string.Concat(runs.Select(r => r.Text)) == text);
        }
        runs = MessageText.Parse("[i.cvs.com/synthetic] (cvs.co/synthetic). https://example.org/next");
        Check(runs.Count(r => r.Link is not null) == 3 && runs.First(r => r.Link is not null).Text == "i.cvs.com/synthetic");
        Console.WriteLine("PASS Bare Voice-style web addresses retain text and open HTTPS after colons and punctuation");
        foreach (var plain in new[] { "report.pdf", "version 1.2.3", "person@example.com/path", "ftp://example.com/path",
            "file:///example.com/path", "javascript:example.com/path", "mailto:example.com/path", "tel:example.com/path",
            "<code>example.com/path</code>", "<a href='javascript:bad'>example.com/path</a>", "https://user:pass@example.com/path" })
            Check(MessageText.Parse(plain).All(r => r.Link is null));
        Console.WriteLine("PASS Bare-link detection excludes email addresses, other schemes, code and invalid explicit links");
        foreach (var (text, address) in new[] { ("Synthetic@example.com still valid?", "Synthetic@example.com"),
            ("write to first.last+tag@mail.example.org.", "first.last+tag@mail.example.org"), ("(a@b.example)", "a@b.example") })
        {
            runs = MessageText.Parse(text);
            var mail = runs.Single(r => r.Link is not null);
            Check(mail.Text == address && mail.Link!.Scheme == "mailto" && !MessageText.IsWeb(mail.Link) && string.Concat(runs.Select(r => r.Text)) == text);
        }
        Check(MessageText.Parse("<code>a@example.com</code>").All(r => r.Link is null) && MessageText.Parse("a@localhost").All(r => r.Link is null));
        Console.WriteLine("PASS Email addresses open a new mail, as Messages for Web links them, and are never web links");
        runs = MessageText.Parse("<script>alert(1)</script><a href='javascript:bad'>bad</a><a href='file:///c:/private'>file</a><a href='https://user:pass@example.org'>credentials</a><img src='https://tracker.example'>");
        Check(runs.All(r => r.Link is null) && string.Concat(runs.Select(r => r.Text)) == "badfilecredentials");
        Console.WriteLine("PASS Executable markup and non-web or credential-bearing navigation are excluded");
        Check(MessageText.PlainText("<p>Hello <b>there</b></p><p>&lt;not markup&gt;</p>") == "Hello there\n<not markup>");
        Check(MessageText.PlainText("2 < 3 and 5 > 4") == "2 < 3 and 5 > 4");
        Check(MessageText.Parse("<a href='https://facebook.com/post'>unfinished").Any(r => r.Link is not null && r.Text == "unfinished"));
        Console.WriteLine("PASS Preview text handles entities, ordinary comparisons and incomplete HTML");
    }
    private static void Check(bool value) { if (!value) throw new Exception("Message text assertion failed"); }
}
