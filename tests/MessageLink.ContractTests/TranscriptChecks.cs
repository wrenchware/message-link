using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// Export conversation…'s formatter: what a transcript says, what it never says (an attachment's or an avatar's address,
// which can carry an access token), and that the web page is inert. Pure: no window, file or provider.
internal static class TranscriptChecks
{
    // Fixed, and far from UTC, so a day boundary is the zone's and not the machine's.
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Transcript test", TimeSpan.FromHours(-5), "Transcript test", "Transcript test");

    public static Task RunAsync()
    {
        Escaping();
        Addresses();
        Contents();
        Ordering();
        Days();
        Replies();
        Determinism();
        return Task.CompletedTask;
    }

    private static void Escaping()
    {
        // Message text is read the way the bubble reads it (MessageText: markup is formatting, never code), so a script
        // element in a message is dropped; a name, a title and plain comparison signs are written as characters.
        var messages = new[]
        {
            Message("1", At(12, 4), "if a < b && c > d say \"hi\""),
            Message("2", At(12, 5), "<script>alert(1)</script>after"),
        };
        var lines = ConversationTranscript.Lines(messages, _ => "Messenger", false, Zone, _ => "<script>alert(2)</script>");
        var html = ConversationTranscript.ToHtml("<b>Title</b>", "Header <i>x</i> & \"y\"", lines, Zone);
        Check(!html.Contains("<script", StringComparison.OrdinalIgnoreCase) && html.Contains("&lt;script&gt;alert(2)&lt;/script&gt;", StringComparison.Ordinal));
        Check(html.Contains("if a &lt; b &amp;&amp; c &gt; d say &quot;hi&quot;", StringComparison.Ordinal) && !html.Contains("alert(1)", StringComparison.Ordinal));
        Check(html.Contains("&lt;b&gt;Title&lt;/b&gt;", StringComparison.Ordinal) && html.Contains("Header &lt;i&gt;x&lt;/i&gt; &amp; &quot;y&quot;", StringComparison.Ordinal));
        Check(!html.Contains("<b>Title</b>", StringComparison.Ordinal) && !html.Contains("<i>x</i>", StringComparison.Ordinal));
        Check(html.Contains("<meta charset=\"utf-8\">", StringComparison.Ordinal));
        // Inert: nothing runs, nothing is fetched, no picture is drawn.
        foreach (var banned in new[] { "<img", "<script", "<iframe", "<link", "<object", "src=", "href=", "url(", "@import", "http" })
            Check(!html.Contains(banned, StringComparison.OrdinalIgnoreCase));
        var text = ConversationTranscript.ToText("Header", lines, Zone);
        // Plain text keeps the words as they read in the conversation.
        Check(text.Contains("<script>alert(2)</script>: if a < b && c > d say \"hi\"", StringComparison.Ordinal));
        Console.WriteLine("PASS An exported web page escapes every message, name, title and header, and carries no script, picture, link or address");
    }

    private static void Addresses()
    {
        var photo = new MessageAttachment("photo.jpg", "img", "image/jpeg", 1000, false, false, false, "a1", "https://cdn.example/x?token=SECRET");
        var file = new MessageAttachment("report.pdf", "file", "application/pdf", 2000, false, false, false, "a2", "https://cdn.example/y?token=SECRET");
        var named = new MessageAttachment("https://cdn.example/z?token=SECRET", "file", null, null, false, false, false, "a3");
        var messages = new[]
        {
            Message("1", At(9, 0), "look", attachments: [photo, file, named], sender: "p1"),
            Message("2", At(9, 1), null, attachments: [photo]),
        };
        var lines = ConversationTranscript.Lines(messages, _ => "Instagram", true, Zone);
        var html = ConversationTranscript.ToHtml("Alex", "Header", lines, Zone);
        var text = ConversationTranscript.ToText("Header", lines, Zone);
        foreach (var output in new[] { html, text })
        {
            Check(!output.Contains("SECRET", StringComparison.Ordinal) && !output.Contains("cdn.example", StringComparison.Ordinal));
            Check(!output.Contains("avatar", StringComparison.OrdinalIgnoreCase) && !output.Contains("http", StringComparison.OrdinalIgnoreCase));
        }
        Check(text.Contains("[Photo] [File: report.pdf] [File] look", StringComparison.Ordinal));
        Console.WriteLine("PASS An export never writes an attachment's address, an avatar's, or a file name that is really an address");
    }

    private static void Contents()
    {
        var voice = new MessageAttachment("a.ogg", "audio", "audio/ogg", 10, true, false, false, "v");
        var gif = new MessageAttachment("g.gif", "img", "image/gif", 10, false, true, false, "g");
        var sticker = new MessageAttachment("s.webp", "img", "image/webp", 10, false, false, true, "s");
        var video = new MessageAttachment("v.mp4", "video", "video/mp4", 10, false, false, false, "m");
        var messages = new[]
        {
            Message("hidden", At(8, 0), "never shown", hidden: true),
            Message("deleted", At(8, 1), "what it said", deleted: true),
            Message("edited", At(8, 2), "fixed", edited: true),
            Message("media", At(8, 3), null, attachments: [voice, gif, sticker, video]),
            Message("liked", At(8, 4), "nice", reactions: [new("❤", "a"), new("👍", "b"), new("❤", "c"), new("❤", "a")]),
            Message("mine", At(8, 5), "sent by me", outgoing: true),
            Message("call", At(8, 6), null, callKind: "missed"),
            Message("mail", At(8, 7), "Voicemail: call me back", callKind: "voicemail"),
        };
        var lines = ConversationTranscript.Lines(messages, _ => "Google Voice", false, Zone);
        var text = ConversationTranscript.ToText("Header", lines, Zone);
        Check(lines.Count == 7 && !text.Contains("never shown", StringComparison.Ordinal));
        Check(text.Contains("Alex: (message removed)", StringComparison.Ordinal) && !text.Contains("what it said", StringComparison.Ordinal));
        Check(text.Contains("Alex: fixed (edited)", StringComparison.Ordinal));
        Check(text.Contains("[Voice message] [GIF] [Sticker] [Video]", StringComparison.Ordinal));
        Check(text.Contains("Alex: nice (❤ 2, 👍 1)", StringComparison.Ordinal));
        Check(text.Contains("You: sent by me", StringComparison.Ordinal) && lines.Single(line => line.Who == "You").Outgoing);
        Check(text.Contains("Alex: Missed voice call", StringComparison.Ordinal) && text.Contains("Alex: Voicemail: call me back", StringComparison.Ordinal));
        // One service: no prefix on any line.
        Check(lines.All(line => line.Service is null) && !text.Contains("[Google Voice]", StringComparison.Ordinal));
        Console.WriteLine("PASS A transcript skips hidden messages and writes removed, edited, attachment, reaction and call lines in the app's own words");

        var merged = ConversationTranscript.Lines([Message("a", At(10, 0), "hi"), Message("b", At(10, 1), "hey", chat: "google-direct:1")],
            message => message.ChatId.StartsWith("messenger:", StringComparison.Ordinal) ? "Messenger" : "Google Messages", true, Zone);
        var mergedText = ConversationTranscript.ToText("Header", merged, Zone);
        Check(mergedText.Contains("[10:00] [Messenger] Alex: hi", StringComparison.Ordinal) && mergedText.Contains("[10:01] [Google Messages] Alex: hey", StringComparison.Ordinal));
        var mergedHtml = ConversationTranscript.ToHtml("Alex", "Header", merged, Zone);
        Check(mergedHtml.Contains("Messenger", StringComparison.Ordinal) && mergedHtml.Contains("Google Messages", StringComparison.Ordinal));
        // A name the conversation knows better than the message wins; outgoing is always You.
        var named = ConversationTranscript.Lines([Message("a", At(10, 0), "hi"), Message("b", At(10, 1), "yo", outgoing: true)], _ => "Messenger", false, Zone,
            message => "Alexandra");
        Check(named[0].Who == "Alexandra" && named[1].Who == "You");
        Console.WriteLine("PASS A merged conversation's transcript names each message's service, and a single service's never does");
    }

    private static void Ordering()
    {
        var same = At(11, 0);
        var lines = ConversationTranscript.Lines([Message("c", same, "third", sortKey: "003"), Message("a", same, "first", sortKey: "001"),
            Message("b", same, "second", sortKey: "002"), Message("z", At(10, 59), "zeroth", sortKey: "999")], _ => "Messenger", false, Zone);
        Check(lines.Select(line => line.Text).SequenceEqual(["zeroth", "first", "second", "third"]));
        Console.WriteLine("PASS A transcript is ordered by time and keeps the conversation's own order between messages sent in the same instant");
    }

    private static void Days()
    {
        // 23:59 and 00:01 in the zone, both 04:xx / 05:xx in UTC on the same UTC day: the zone's calendar decides.
        var late = new DateTimeOffset(2026, 3, 9, 23, 59, 0, TimeSpan.FromHours(-5));
        var early = new DateTimeOffset(2026, 3, 10, 0, 1, 0, TimeSpan.FromHours(-5));
        var lines = ConversationTranscript.Lines([Message("1", late.ToUniversalTime(), "night"), Message("2", early.ToUniversalTime(), "morning"),
            Message("3", early.AddMinutes(5).ToUniversalTime(), "again")], _ => "Messenger", false, Zone);
        var text = ConversationTranscript.ToText("Header", lines, Zone);
        var html = ConversationTranscript.ToHtml("Alex", "Header", lines, Zone);
        var first = late.ToString("dddd, MMMM d, yyyy", System.Globalization.CultureInfo.CurrentCulture);
        var second = early.ToString("dddd, MMMM d, yyyy", System.Globalization.CultureInfo.CurrentCulture);
        Check(Count(text, "— " + first + " —") == 1 && Count(text, "— " + second + " —") == 1);
        Check(text.IndexOf(first, StringComparison.Ordinal) < text.IndexOf("[23:59] Alex: night", StringComparison.Ordinal));
        Check(text.IndexOf("[23:59] Alex: night", StringComparison.Ordinal) < text.IndexOf(second, StringComparison.Ordinal));
        Check(text.IndexOf(second, StringComparison.Ordinal) < text.IndexOf("[00:01] Alex: morning", StringComparison.Ordinal));
        Check(Count(html, "<h2>") == 2);
        Console.WriteLine("PASS A transcript starts a new day where the chosen time zone's date changes, once per day");
    }

    private static void Replies()
    {
        var longText = new string('x', 70);
        var lines = ConversationTranscript.Lines([
            Message("orig", At(12, 0), longText),
            Message("r1", At(12, 1), "agreed", replyTo: "orig", outgoing: true),
            Message("r2", At(12, 2), "what?", replyTo: "not-loaded"),
            Message("hid", At(12, 3), "secret original", hidden: true),
            Message("r3", At(12, 4), "about that", replyTo: "hid")], _ => "Messenger", false, Zone);
        Check(lines[1].ReplyPrefix == $"↪ Alex: {new string('x', 60)}…");
        Check(lines[2].ReplyPrefix == "↪ (earlier message)" && lines[3].ReplyPrefix == "↪ (earlier message)");
        var text = ConversationTranscript.ToText("Header", lines, Zone);
        Check(!text.Contains("secret original", StringComparison.Ordinal));
        Check(text.IndexOf("↪ (earlier message)", StringComparison.Ordinal) < text.IndexOf("Alex: what?", StringComparison.Ordinal));
        Console.WriteLine("PASS A reply quotes its original only from the loaded messages, and otherwise says it answers an earlier message");
    }

    private static void Determinism()
    {
        IEnumerable<ChatMessage> Set() => [Message("1", At(9, 0), "plain words"), Message("2", At(9, 5), "more words", outgoing: true),
            Message("3", At(9, 6), "and a reply", replyTo: "1")];
        var one = ConversationTranscript.Lines(Set(), _ => "Messenger", false, Zone);
        var two = ConversationTranscript.Lines(Set().Reverse(), _ => "Messenger", false, Zone);
        Check(ConversationTranscript.ToText("H", one, Zone) == ConversationTranscript.ToText("H", two, Zone));
        Check(ConversationTranscript.ToHtml("T", "H", one, Zone) == ConversationTranscript.ToHtml("T", "H", two, Zone));
        foreach (var output in new[] { ConversationTranscript.ToText("H", one, Zone), ConversationTranscript.ToHtml("T", "H", one, Zone) })
            Check(!output.Contains("http", StringComparison.OrdinalIgnoreCase));
        Console.WriteLine("PASS The same loaded messages always export to the same bytes, and a set without links carries no address");
    }

    private static DateTimeOffset At(int hour, int minute) => new DateTimeOffset(2026, 3, 9, hour, minute, 0, TimeSpan.FromHours(-5)).ToUniversalTime();

    private static ChatMessage Message(string id, DateTimeOffset at, string? text, IReadOnlyList<MessageAttachment>? attachments = null,
        bool hidden = false, bool deleted = false, bool edited = false, bool outgoing = false, string? replyTo = null,
        IReadOnlyList<MessageReaction>? reactions = null, string? callKind = null, string? sortKey = null, string chat = "messenger:1", string sender = "p1") =>
        new(id, chat, outgoing ? "me" : sender, outgoing ? null : "Alex", at, sortKey ?? id, text, "text", outgoing, deleted, hidden,
            edited ? at.AddMinutes(1) : null, replyTo, attachments ?? [], reactions ?? [],
            new(null, null, null, null, new Dictionary<string, bool?>()), CallKind: callKind);

    private static int Count(string text, string part)
    {
        var count = 0;
        for (var index = text.IndexOf(part, StringComparison.Ordinal); index >= 0; index = text.IndexOf(part, index + part.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Transcript regression at line {line}"); }
}
