using System.Text;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// File cards: which colour family a file belongs to, and what a shared contact card says. Synthetic cards only; the
// 555-01xx numbers are reserved for fiction.
internal static class FileCardChecks
{
    public static void Run()
    {
        Check(AttachmentLabel.Category("Lease.PDF", null) == FileCategory.Pdf);
        Check(AttachmentLabel.Category("notes.docx", "application/octet-stream") == FileCategory.Document);
        Check(AttachmentLabel.Category("budget.csv", null) == FileCategory.Spreadsheet);
        Check(AttachmentLabel.Category("deck.pptx", null) == FileCategory.Presentation);
        Check(AttachmentLabel.Category("photos.zip", null) == FileCategory.Archive);
        Check(AttachmentLabel.Category("Alex Morgan.vcf", null) == FileCategory.Contact);
        Check(AttachmentLabel.Category("invite.ics", null) == FileCategory.Calendar);
        Check(AttachmentLabel.Category("attachment", "text/x-vcard") == FileCategory.Contact);
        Check(AttachmentLabel.Category("attachment", "application/pdf") == FileCategory.Pdf);
        Check(AttachmentLabel.Category("recording", "audio/amr") == FileCategory.Audio);
        Check(AttachmentLabel.Category(null, null) == FileCategory.Other && AttachmentLabel.Category("data.bin", "application/octet-stream") == FileCategory.Other);
        Console.WriteLine("PASS File categories read the extension first and fall back to the MIME type");

        var modern = ContactCardFile.Parse("BEGIN:VCARD\r\nVERSION:4.0\r\nFN:Alex Morgan\r\nN:Morgan;Alex;;;\r\n" +
            "TEL;VALUE=uri;TYPE=\"cell,voice\":tel:+1-555-010-0147\r\nEMAIL:alex@example.com\r\nORG:Example Garden Co.;Design\r\nEND:VCARD\r\n");
        Check(modern is { Name: "Alex Morgan", Organization: "Example Garden Co.", Count: 1 } &&
            modern.Phones.SequenceEqual(["+1-555-010-0147"]) && modern.Emails.SequenceEqual(["alex@example.com"]));
        Console.WriteLine("PASS vCard 4 names, tel: numbers, quoted parameters and organization");

        // Unfolding removes exactly one leading space, so the second space here is part of the number.
        var folded = ContactCardFile.Parse("BEGIN:VCARD\nVERSION:3.0\nN:Rivera;Sam;;Dr.;\nTEL;TYPE=CELL:555 010\n  0199\n" +
            "item1.TEL:555 010 0198\nTEL;TYPE=HOME:555 010 0199\nNOTE:Line one\\nline two\\, with a comma\nEND:VCARD\n");
        Check(folded is { Name: "Dr. Sam Rivera", Organization: null, Photo: null } && folded.Phones.SequenceEqual(["555 010 0199", "555 010 0198"]));
        Console.WriteLine("PASS vCard 3 folded lines, grouped properties, duplicate numbers and a name built from N");

        var legacy = ContactCardFile.Parse(Encoding.UTF8.GetBytes((char)0xFEFF + "BEGIN:VCARD\r\nVERSION:2.1\r\n" +
            "N;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:Mart=C3=ADnez;Jos=C3=A9;;;\r\n" +
            "FN;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:Jos=C3=A9 Mart=C3=ADnez=20=\r\nJr.\r\n" +
            "TEL;CELL;PREF:+15550100147\r\nEND:VCARD\r\nBEGIN:VCARD\r\nVERSION:2.1\r\nFN:Second Person\r\nTEL:5550100111\r\nEND:VCARD\r\n"));
        Check(legacy is { Name: "José Martínez Jr.", Count: 2 } && legacy.Phones.SequenceEqual(["+15550100147"]));
        Console.WriteLine("PASS vCard 2.1 quoted-printable soft breaks, a byte order mark, and later cards counted not merged");

        var photo = Convert.ToBase64String([0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4]);
        var pictured = ContactCardFile.Parse($"BEGIN:VCARD\nVERSION:3.0\nFN:Jordan Lee\nPHOTO;ENCODING=b;TYPE=JPEG:{photo[..6]}\n {photo[6..]}\nEND:VCARD");
        var linked = ContactCardFile.Parse("BEGIN:VCARD\nVERSION:4.0\nFN:Jordan Lee\nPHOTO:https://example.com/face.jpg\nEND:VCARD");
        var inline = ContactCardFile.Parse($"BEGIN:VCARD\nVERSION:4.0\nFN:Jordan Lee\nPHOTO:data:image/jpeg;base64,{photo}\nEND:VCARD");
        Check(pictured?.Photo is { Length: 8 } && pictured.Photo[0] == 0xFF && linked is { Photo: null } && inline?.Photo is { Length: 8 });
        Console.WriteLine("PASS Embedded vCard photos decode; a photo at a web address is never fetched");

        Check(ContactCardFile.Parse("BEGIN:VCARD\nVERSION:3.0\nORG:Example Garden Co.\nEND:VCARD")?.Name == "Example Garden Co.");
        Check(ContactCardFile.Parse("BEGIN:VCARD\nVERSION:3.0\nTEL:555 010 0123\nEND:VCARD")?.Name == "555 010 0123");
        Check(ContactCardFile.Parse("BEGIN:VCARD\nVERSION:3.0\nEND:VCARD") is null && ContactCardFile.Parse("not a contact card") is null && ContactCardFile.Parse("") is null);
        Check(ContactCardFile.Handles("Alex Morgan.VCF", null) && ContactCardFile.Handles("contact", "text/vcard") && !ContactCardFile.Handles("notes.txt", "text/plain"));
        Console.WriteLine("PASS Nameless cards fall back to company or number, and non-cards read as nothing");

        ReusedBubbleMedia();
    }

    // A bubble reused for the same message hands each of its controls the attachment at its place in the list the
    // rebuild built it from: one kind per attachment, in message order, so a refreshed file or video reaches its own
    // control.
    private static void ReusedBubbleMedia()
    {
        static MessageAttachment A(string name, string type, string? mime, bool gif = false) => new(name, type, mime, 10, false, gif, false, Id: name);
        MessageAttachment[] message = [A("lease.pdf", "file", "application/pdf"), A("clip", "video", null), A("photo", "img", "image/jpeg"),
            A("loop", "video", "video/mp4", gif: true), A("memo", "audio", "audio/amr"), A("notes.txt", "file", "text/plain"),
            A("film", "file", "video/mp4"), A("still", "file", "image/png"), A("ring.m4a", "file", "audio/mp4")];
        Check(BubbleMedia.Videos(message).Select(a => a.Name).SequenceEqual(["clip", "film"]));
        Check(BubbleMedia.Clips(message).Select(a => a.Name).SequenceEqual(["loop"]));
        Check(BubbleMedia.Recordings(message).Select(a => a.Name).SequenceEqual(["memo"]));
        Check(BubbleMedia.Files(message).Select(a => a.Name).SequenceEqual(["lease.pdf", "notes.txt", "ring.m4a"]));
        var kinds = message.Select(a => new[] { PhotoPresentation.IsPhoto(a), BubbleMedia.Clips([a]).Length > 0, BubbleMedia.Videos([a]).Length > 0,
            BubbleMedia.Recordings([a]).Length > 0, BubbleMedia.Files([a]).Length > 0 }.Count(kind => kind));
        Check(kinds.All(count => count == 1));

        // The window's half is WinUI: its source is held to building from those lists and refreshing videos and files
        // in place.
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "MessageLink.slnx"))) root = Path.GetDirectoryName(root.TrimEnd(Path.DirectorySeparatorChar))!;
        var views = Path.Combine(root, "src", "MessageLink.App", "Views");
        var bubble = File.ReadAllText(Path.Combine(views, "MessageBubble.xaml.cs"));
        var reuse = bubble[bubble.IndexOf("var recordings = BubbleMedia.Recordings(message.Attachments);", StringComparison.Ordinal)..];
        reuse = reuse[..reuse.IndexOf("return;", StringComparison.Ordinal)];
        Check(reuse.Contains("BubbleMedia.Videos(message.Attachments)", StringComparison.Ordinal) && reuse.Contains("UpdateVideo(videoControls[i], videos[i])", StringComparison.Ordinal) &&
            reuse.Contains("BubbleMedia.Files(message.Attachments)", StringComparison.Ordinal) && reuse.Contains("cards[i].UpdateAttachment(files[i])", StringComparison.Ordinal));
        Check(bubble.Contains("foreach (var attachment in BubbleMedia.Videos(item.Message.Attachments))", StringComparison.Ordinal) &&
            bubble.Contains("foreach (var attachment in BubbleMedia.Files(item.Message.Attachments))", StringComparison.Ordinal) &&
            bubble.Contains("foreach (var attachment in BubbleMedia.Recordings(item.Message.Attachments))", StringComparison.Ordinal) &&
            bubble.Contains("sender is Button { Tag: MessageLink.Core.Messaging.MessageAttachment video }", StringComparison.Ordinal));
        Check(File.ReadAllText(Path.Combine(views, "VideoStillTile.cs")).Contains("play.Tag = updated;", StringComparison.Ordinal) &&
            File.ReadAllText(Path.Combine(views, "AttachmentCard.cs")).Contains("public void UpdateAttachment(MessageAttachment updated)", StringComparison.Ordinal));
        // An earlier player's failure, arriving after another started, leaves the one playing now alone.
        Check(File.ReadAllText(Path.Combine(views, "AudioAttachment.cs")).Contains("MediaFailed += (failed, _) => DispatcherQueue.TryEnqueue(() => { if (player != failed) return;", StringComparison.Ordinal));
        Console.WriteLine("PASS A reused bubble's videos, files and recordings take their refreshed attachments in the rebuild's order; only the current player's failure stops playback");
    }

    private static void Check(bool value) { if (!value) throw new Exception("File card assertion failed"); }
}
