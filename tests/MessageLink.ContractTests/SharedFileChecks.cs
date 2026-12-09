using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Files shared into Message Link from Explorer's Send to menu or dropped on MessageLink.exe (ShareRequest,
// ShareInspection, ShareHandOff). A command line is split as Windows splits it, so quoted paths with spaces survive a
// redirected launch; the program's own path and every other launch flag are never shared; folders, missing files,
// shortcuts, too many files and mixed kinds are refused before a conversation is picked; and the hand-off stages into
// the chosen conversation's composer only, never into another, and never sends. The files here are real ones in a
// scratch folder.
internal static class SharedFileChecks
{
    private const string Program = "MessageLink.exe";

    public static async Task RunAsync()
    {
        Splitting();
        Parsing();
        Links();
        FromSheet();
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-share-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Inspection(folder);
            SheetInspection(folder);
            Staging(folder);
            SendTo(folder);
            await HandOffAsync(folder);
        }
        finally { try { Directory.Delete(folder, recursive: true); } catch (Exception) { } }
    }

    private static void Splitting()
    {
        Check(ShareRequest.Split("""C:\a.jpg "D:\Photos from May\b c.png"  E:\d.pdf""").SequenceEqual([@"C:\a.jpg", @"D:\Photos from May\b c.png", @"E:\d.pdf"]));
        // Backslashes are literal except before a quote: 2n then a quote are n and the quote toggles, 2n+1 are n and a
        // quote.
        Check(ShareRequest.Split("""a\\\"b "c\\" d""").SequenceEqual([@"a\""b", @"c\", "d"]));
        Check(ShareRequest.Split("""C:\dir\ "x""y" "" """).SequenceEqual([@"C:\dir\", "x\"y", ""]));
        Check(ShareRequest.Split("   ").Count == 0 && ShareRequest.Split("\"a b\"\t\"c\"").SequenceEqual(["a b", "c"]));
        Console.WriteLine("PASS Share: a command line splits as Windows splits it; quoted paths with spaces stay whole");
    }

    private static void Parsing()
    {
        // Send to: the program, --share, then quoted paths. The program's path (quoted, with a space) is not a share.
        var sent = ShareRequest.ParseCommandLine("""
            "C:\Program Files\Message Link\MessageLink.exe" --share "C:\Users\me\My Pictures\one.jpg" C:\two.png
            """, Program)!;
        Check(sent.Paths.SequenceEqual([@"C:\Users\me\My Pictures\one.jpg", @"C:\two.png"]) && sent.Offered == 2);
        // Files dropped on the program or its shortcut arrive with no flag, and are shared too.
        var dropped = ShareRequest.Parse([@"C:\a b\photo.jpg"], Program)!;
        Check(dropped.Paths.SequenceEqual([@"C:\a b\photo.jpg"]));
        // Launch arguments are never shares: jump list, background, notification activation, the program alone, a
        // relaunch whose arguments start with the program's own path, and --share with nothing after it.
        foreach (var line in new[] { "--new-chat", "--open-chat=messenger:1", "--background", "----AppNotificationActivated:", "-Embedding",
            """ "C:\Program Files\Message Link\MessageLink.exe" """, """C:\x\MESSAGELINK.EXE --search""", "--share", "" })
            Check(ShareRequest.ParseCommandLine(line, Program) is null);
        Check(ShareRequest.ParseCommandLine(null, Program) is null);
        // Without the flag a relative path is ignored; after it, one is kept so that it is refused as not found.
        Check(ShareRequest.Parse(["photo.jpg"], Program) is null);
        Check(ShareRequest.Parse(["--share", "photo.jpg"], Program) is { Paths: ["photo.jpg"] });
        // Duplicates collapse; a huge selection keeps a bounded list but counts everything offered.
        Check(ShareRequest.Parse(["--share", @"C:\a.jpg", @"c:\A.JPG"], Program) is { Paths.Count: 1 });
        var many = ShareRequest.Parse(["--share", .. Enumerable.Range(0, 200).Select(i => $@"C:\p{i}.jpg")], Program)!;
        Check(many.Paths.Count == ShareRequest.KeptPaths && many.Offered == 200);
        Console.WriteLine("PASS Share: --share and dropped full paths are shared; the program's path, launch flags and a bare --share are not");
    }

    private static void Links()
    {
        Check(ShareInspection.LinkFromShortcut("[InternetShortcut]\r\nURL=https://example.com/a?b=1\r\nIconIndex=0\r\n") == "https://example.com/a?b=1");
        Check(ShareInspection.LinkFromShortcut("[{000214A0-0000-0000-C000-000000000046}]\nURL=https://wrong.example\n[InternetShortcut]\nurl=http://example.com/\n") == "http://example.com/");
        foreach (var content in new[] { "[InternetShortcut]\nURL=file:///C:/secret.txt", "[InternetShortcut]\nURL=javascript:alert(1)",
            "[InternetShortcut]\nURL=ms-settings:privacy", "URL=https://example.com", "[InternetShortcut]\nURL=", "" })
            Check(ShareInspection.LinkFromShortcut(content) is null);
        Console.WriteLine("PASS Share: an internet shortcut gives its web address; any other scheme, or a URL outside its section, gives nothing");
    }

    // What the Share sheet handed over, once the app read it, as the request the rest of a share reads.
    private static void FromSheet()
    {
        var copied = ShareRequest.FromSheet(new([new(@"C:\data\Shared\1\from an app.jpg"), new(@"D:\Photos\two.png")]));
        Check(copied.Paths.SequenceEqual([@"C:\data\Shared\1\from an app.jpg", @"D:\Photos\two.png"]) && copied.Offered == 2 &&
            copied.Links.Count == 0 && copied.Text is null && copied.Unreadable == 0);
        // An item with no path that couldn't be copied, or a read that failed or ran out of time, is unreadable.
        Check(ShareRequest.FromSheet(new([new(@"D:\a.png"), new(null)])) is { Paths: [@"D:\a.png"], Unreadable: 1, Offered: 2 });
        Check(ShareRequest.FromSheet(SheetContent.Unread) is { Paths.Count: 0, Unreadable: 1 });
        Check(ShareRequest.FromSheet(new([new(null, Oversized: true)])) is { Oversized: 1, Unreadable: 0 });
        // A web link alone, text alone.
        Check(ShareRequest.FromSheet(new([], WebLink: "https://example.com/a")) is { Paths.Count: 0, Links: ["https://example.com/a"], Text: null });
        Check(ShareRequest.FromSheet(new([], Text: "See you at 6")) is { Paths.Count: 0, Links.Count: 0, Text: "See you at 6" });
        // Text that only repeats the link is not added twice; text that is nothing but a web address is a link.
        Check(ShareRequest.FromSheet(new([], WebLink: "https://example.com/a", Text: " https://example.com/a\r\n")) is { Links: ["https://example.com/a"], Text: null });
        Check(ShareRequest.FromSheet(new([], Text: "https://example.com/b")) is { Links: ["https://example.com/b"], Text: null });
        Check(ShareRequest.FromSheet(new([], WebLink: "https://example.com/a", Text: "A good read")) is { Links: ["https://example.com/a"], Text: "A good read" });
        Check(ShareRequest.FromSheet(new([], Text: "  \r\n ")) is { Links.Count: 0, Text: null });
        // A picture with no file behind it is attached from where it was saved, unless files came with it (the same picture).
        Check(ShareRequest.FromSheet(new([], Picture: @"C:\data\Shared\2\Screenshot 2026-12-08 143005.png")) is { Paths: [@"C:\data\Shared\2\Screenshot 2026-12-08 143005.png"], Offered: 1 });
        Check(ShareRequest.FromSheet(new([new(@"D:\a.png")], Picture: @"C:\data\Shared\2\x.png")) is { Paths: [@"D:\a.png"], Offered: 1 });
        Check(SheetContent.PictureName(new DateTime(2026, 12, 8, 14, 30, 5)) == "Screenshot 2026-12-08 143005.png" &&
            SheetContent.PictureName(new DateTime(2026, 1, 2, 3, 4, 5)) == "Screenshot 2026-01-02 030405.png");
        Console.WriteLine("PASS Share: what the Share sheet hands over (files, a copied item, a web link, text, a picture) becomes one share request");
    }

    private static void SheetInspection(string folder)
    {
        var photo = Path.Combine(folder, "Screenshot 2026-12-08 143005.png");
        File.WriteAllBytes(photo, [1, 2, 3]);
        ShareCheck Inspect(SheetContent content) => ShareInspection.Inspect(ShareRequest.FromSheet(content));

        var linkAndText = Inspect(new([], WebLink: "https://example.com/a", Text: "A good read"));
        Check(linkAndText is { Refusal: null, Links: 1, Texts: 1, AttachmentPaths.Count: 0 } && linkAndText.Text == "https://example.com/a\rA good read");
        Check(linkAndText.Describe() == "1 link and the text" && linkAndText.LogFields == "photos=0 files=0 links=1 text=1");
        var textOnly = Inspect(new([], Text: "See you at 6"));
        Check(textOnly is { Refusal: null, Texts: 1, Links: 0 } && textOnly.Text == "See you at 6" && textOnly.Describe() == "The text");
        var picture = Inspect(new([], Text: "Look", Picture: photo));
        Check(picture is { Refusal: null, Photos: 1 } && picture.AttachmentPaths.SequenceEqual([photo]) && picture.Text == "Look" && picture.Describe() == "1 photo and the text");
        // Refused before a conversation is picked: a link that isn't a web address, nothing at all, anything unreadable,
        // something too large to copy, more than ten items.
        Check(Inspect(new([], WebLink: "ms-settings:privacy")) is { Reason: "link", Refusal: "Message Link can add web links only." });
        Check(Inspect(new([])) is { Reason: "empty", Refusal: "There was nothing Message Link can add." });
        Check(Inspect(SheetContent.Unread) is { Reason: "unreadable", Refusal: "Message Link couldn't read what was shared." });
        Check(Inspect(new([new(photo), new(null)])).Reason == "unreadable");
        Check(Inspect(new([new(null, Oversized: true)])) is { Reason: "too_large", Refusal: "Share files under 50 MB each." });
        Check(Inspect(new([.. Enumerable.Range(0, 11).Select(_ => new SheetItem(null))])).Reason == "too_many");
        Check(!Inspect(SheetContent.Unread).LogFields.Contains('\\') && Inspect(SheetContent.Unread).LogFields.EndsWith("refused=unreadable", StringComparison.Ordinal));
        Console.WriteLine("PASS Share: links and text from the Share sheet go to the message box after any files; anything unreadable or not a web link is refused plainly");
    }

    // Items without a path and pictures are copied to a folder of their own under the data root; folders older than a day go
    // at the next share, and nothing else there is touched.
    private static void Staging(string folder)
    {
        var root = Path.Combine(folder, "data");
        var now = new DateTime(2026, 12, 8, 19, 0, 0, DateTimeKind.Utc);
        var shared = Path.Combine(root, ShareStaging.FolderName);
        var old = Directory.CreateDirectory(Path.Combine(shared, "old")).FullName;
        File.WriteAllBytes(Path.Combine(old, "a.png"), [1]);
        Directory.SetCreationTimeUtc(old, now - TimeSpan.FromDays(2));
        var recent = Directory.CreateDirectory(Path.Combine(shared, "recent")).FullName;
        Directory.SetCreationTimeUtc(recent, now - TimeSpan.FromHours(3));
        ShareStaging.Sweep(root, now);
        Check(!Directory.Exists(old) && Directory.Exists(recent));
        var next = ShareStaging.Prepare(root);
        Check(Directory.Exists(next) && Path.GetDirectoryName(next) == shared && !Directory.EnumerateFileSystemEntries(next).Any());
        Check(ShareStaging.Prepare(root) != next && Directory.Exists(recent));
        // A data root that never staged anything: nothing is made.
        ShareStaging.Sweep(Path.Combine(folder, "empty root"), now);
        Check(!Directory.Exists(Path.Combine(folder, "empty root")));
        Console.WriteLine("PASS Share: a share's copies get a folder of their own under the data root, and copies older than a day go at the next share");
    }

    // Send to → Message Link: the shortcut in the user's SendTo folder, written at each start of the installed package.
    private static void SendTo(string folder)
    {
        var sendTo = Directory.CreateDirectory(Path.Combine(folder, "SendTo")).FullName;
        var link = Path.Combine(sendTo, SendToShortcut.FileName);
        var alias = Path.Combine(folder, "Microsoft", "WindowsApps", "MessageLink.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(alias)!);
        File.WriteAllBytes(alias, []);
        var wanted = SendToShortcut.For(alias, Path.Combine(folder, "Program"));
        Check(SendToShortcut.FileName == "Message Link.lnk" && wanted.Target == alias && wanted.Arguments == "--share" &&
            wanted.Icon == Path.Combine(folder, "Program", "MessageLink.exe"));

        Check(SendToShortcut.Ensure(sendTo, wanted, developmentCopy: true) == SendToShortcut.Outcome.Skipped && !File.Exists(link));
        Check(SendToShortcut.Ensure(sendTo, wanted, developmentCopy: false) == SendToShortcut.Outcome.Created && File.Exists(link));
        Check(SendToShortcut.Read(link) == wanted);
        var written = File.GetLastWriteTimeUtc(link);
        File.SetLastWriteTimeUtc(link, written - TimeSpan.FromMinutes(5));
        Check(SendToShortcut.Ensure(sendTo, wanted, developmentCopy: false) == SendToShortcut.Outcome.Current &&
            File.GetLastWriteTimeUtc(link) == written - TimeSpan.FromMinutes(5));
        // An update moves the program's folder, which holds the icon: the shortcut is written again.
        var updated = wanted with { Icon = Path.Combine(folder, "Program 2", "MessageLink.exe") };
        Check(SendToShortcut.Ensure(sendTo, updated, developmentCopy: false) == SendToShortcut.Outcome.Refreshed && SendToShortcut.Read(link) == updated);
        // A development copy leaves an existing shortcut alone too.
        Check(SendToShortcut.Ensure(sendTo, wanted, developmentCopy: true) == SendToShortcut.Outcome.Skipped && SendToShortcut.Read(link) == updated);
        // No SendTo folder: nothing is made.
        Check(SendToShortcut.Ensure(Path.Combine(folder, "no SendTo"), wanted, developmentCopy: false) == SendToShortcut.Outcome.Skipped &&
            !Directory.Exists(Path.Combine(folder, "no SendTo")));
        Console.WriteLine("PASS Share: the Send to shortcut is made, left alone when current, written again when stale, and never by a development copy");
    }

    private static void Inspection(string folder)
    {
        string Make(string name, long length = 3)
        {
            var path = Path.Combine(folder, name);
            using var stream = File.Create(path);
            stream.SetLength(length);
            return path;
        }
        var photos = Enumerable.Range(1, 11).Select(i => Make($"holiday photo {i}.JPG")).ToArray();
        var pdf = Make("the report.pdf");
        var other = Make("notes.docx");
        var big = Make("large video.mp4", AttachmentBatchRules.ServiceFileBytes + 1);
        var shortcut = Make("to a file.lnk");
        var link = Path.Combine(folder, "a page.url");
        File.WriteAllText(link, "[InternetShortcut]\r\nURL=https://example.com/page\r\n");
        var fileLink = Path.Combine(folder, "a file.url");
        File.WriteAllText(fileLink, "[InternetShortcut]\r\nURL=file:///C:/Windows/win.ini\r\n");
        var sub = Directory.CreateDirectory(Path.Combine(folder, "a folder")).FullName;
        ShareCheck Inspect(params string[] paths) => ShareInspection.Inspect(ShareRequest.Parse(["--share", .. paths], Program)!);

        var one = Inspect(photos[0]);
        Check(one.Refusal is null && one.Photos == 1 && one.AttachmentPaths.SequenceEqual([photos[0]]) && one.Text is null && one.Describe() == "1 photo");
        var ten = Inspect(photos[..10]);
        Check(ten.Refusal is null && ten.Photos == 10 && ten.AttachmentPaths.SequenceEqual(photos[..10]));
        Check(Inspect(photos).Reason == "too_many" && Inspect(photos).Refusal == "Share up to 10 photos at a time.");
        Check(Inspect(pdf) is { Refusal: null, Files: 1, Photos: 0 });
        Check(Inspect(pdf, photos[0]).Reason == "mixed" && Inspect(pdf, other).Reason == "mixed");
        Check(Inspect(photos[0], Path.Combine(folder, "gone.jpg")) is { Reason: "missing", Refusal: "Message Link couldn't find one of the shared files." });
        Check(Inspect(Path.Combine(folder, "gone.jpg")).Refusal == "Message Link couldn't find the shared file.");
        Check(ShareInspection.Inspect(ShareRequest.Parse(["--share", "relative.jpg"], Program)!).Reason == "missing");
        Check(Inspect(photos[0], sub).Reason == "folder" && Inspect(sub).Items.Count == 0);
        Check(Inspect(shortcut).Reason == "shortcut" && Inspect(fileLink).Reason == "link");
        Check(Inspect(big) is { Reason: "too_large", Refusal: "Share files under 50 MB each." });
        var mixed = Inspect(photos[0], link, photos[1]);
        Check(mixed.Refusal is null && mixed.Photos == 2 && mixed.Links == 1 && mixed.Text == "https://example.com/page");
        Check(mixed.AttachmentPaths.SequenceEqual([photos[0], photos[1]]) && mixed.Describe() == "2 photos and 1 link");
        Check(Inspect(link) is { Refusal: null, Links: 1, AttachmentPaths.Count: 0 } && Inspect(link).Describe() == "1 link");
        // The log line holds counts and a fixed word only: no name, no folder, no drive.
        foreach (var check in new[] { mixed, Inspect(pdf, photos[0]), Inspect(Path.Combine(folder, "gone.jpg")) })
            Check(!check.LogFields.Contains("holiday") && !check.LogFields.Contains("report") && !check.LogFields.Contains(':') && !check.LogFields.Contains('\\'));
        Check(mixed.LogFields == "photos=2 files=0 links=1 text=0" && Inspect(pdf, other).LogFields == "photos=0 files=0 links=0 text=0 refused=mixed");
        Console.WriteLine("PASS Share: up to ten photos, or one other file, or web links; folders, missing files, shortcuts, mixed kinds and oversize files are refused plainly");
    }

    private static async Task HandOffAsync(string folder)
    {
        var photo = Path.Combine(folder, "p.jpg");
        File.WriteAllBytes(photo, [1, 2, 3]);
        var link = Path.Combine(folder, "l.url");
        File.WriteAllText(link, "[InternetShortcut]\nURL=https://example.com/\n");
        var share = ShareInspection.Inspect(ShareRequest.Parse(["--share", photo, link], Program)!);
        Check(share.Refusal is null);

        // The composer shows another conversation and never the chosen one: after the first wait, nothing is staged.
        var clock = new SteppingClock();
        var elsewhere = new FakeComposer("messenger:other") { Shown = false };
        Check(await ShareHandOff.StageAsync(elsewhere, "messenger:chosen", share, clock) == ShareOutcome.NotReady);
        Check(elsewhere.Staged.Count == 0 && elsewhere.Appended.Count == 0 && clock.Elapsed > ComposerInsertion.ForwardFirstWait);

        // The chosen conversation arrives after a few polls: the files are staged there and the link follows on its
        // line.
        var sender = new CountingSender();
        using var outbox = new Outbox(sender, []);
        using var composer = new ComposerViewModel(sender, outbox) { IsLive = true };
        await composer.SelectAsync("messenger:chosen");
        composer.Text = "A draft";
        var chosen = new FakeComposer("messenger:chosen", composer) { ReadyAfter = 3 };
        Check(await ShareHandOff.StageAsync(chosen, "messenger:chosen", share, new SteppingClock()) == ShareOutcome.Staged);
        Check(chosen.Staged.Count == 1 && chosen.Staged[0].SequenceEqual([photo]) && composer.Text == "A draft\rhttps://example.com/");
        // Fixed: the hand-off gives no signal that it sent nothing; a stray send would show after a moment.
        await Task.Delay(50);
        Check(sender.Sends == 0 && !outbox.HasUnsettled && outbox.ForChat("messenger:chosen").Count == 0);

        // The person opens another conversation while the chosen one's attachment check is pending: nothing is staged or
        // said in either, whether or not the other one allows attachments.
        foreach (var otherAllows in new[] { true, false })
        {
            var switched = new SwitchingComposer("messenger:chosen", "messenger:other", SwitchingComposer.Moment.AttachPending, otherAllows);
            var waiting = new SteppingClock { OnFirstWait = switched.OpenOther };
            Check(await ShareHandOff.StageAsync(switched, "messenger:chosen", share, waiting) == ShareOutcome.NotReady);
            Check(switched.Staged.Count == 0 && switched.Appended.Count == 0 && switched.StatusText is null);
        }
        // Or while the files are being staged: they stay in the chosen conversation, and the link is not added to the other.
        var movedOn = new SwitchingComposer("messenger:chosen", "messenger:other", SwitchingComposer.Moment.Staging, otherAllows: true);
        Check(await ShareHandOff.StageAsync(movedOn, "messenger:chosen", share, new SteppingClock()) == ShareOutcome.NotReady);
        Check(movedOn.Staged.SequenceEqual(["messenger:chosen"]) && movedOn.Appended.Count == 0 && movedOn.StatusText is null);

        // Attachments the service does not allow: said in the composer after a bounded wait, and nothing added.
        var refused = new FakeComposer("messenger:chosen") { CanAttach = false };
        Check(await ShareHandOff.StageAsync(refused, "messenger:chosen", share, new SteppingClock()) == ShareOutcome.NoAttachments);
        Check(refused.StatusText == ShareHandOff.NoAttachments && refused.Staged.Count == 0 && refused.Appended.Count == 0);
        // A reply being written blocks attaching, as a drop is blocked.
        var replying = new FakeComposer("messenger:chosen") { HasReply = true };
        Check(await ShareHandOff.StageAsync(replying, "messenger:chosen", share, new SteppingClock()) == ShareOutcome.Reply);
        Check(replying.StatusText == ShareHandOff.ReplyBlocks && replying.Staged.Count == 0 && replying.Appended.Count == 0);
        // Files the transfer turns down leave the link out too: a share is staged whole or not at all.
        var turnedDown = new FakeComposer("messenger:chosen") { StageResult = false };
        Check(await ShareHandOff.StageAsync(turnedDown, "messenger:chosen", share, new SteppingClock()) == ShareOutcome.FilesRefused);
        Check(turnedDown.Staged.Count == 1 && turnedDown.Appended.Count == 0);
        // A link alone needs no attachment permission.
        var linkOnly = ShareInspection.Inspect(ShareRequest.Parse(["--share", link], Program)!);
        var textOnly = new FakeComposer("messenger:chosen") { CanAttach = false };
        Check(await ShareHandOff.StageAsync(textOnly, "messenger:chosen", linkOnly, new SteppingClock()) == ShareOutcome.Staged);
        Check(textOnly.Appended.SequenceEqual(["https://example.com/"]) && textOnly.Staged.Count == 0);

        // From the Share sheet: a photo, then the link and the text typed into the message box after it, link first.
        var sheet = ShareInspection.Inspect(ShareRequest.FromSheet(new([], WebLink: "https://example.com/", Text: "Dinner here?", Picture: photo)));
        using var sheetComposer = new ComposerViewModel(sender, outbox) { IsLive = true };
        await sheetComposer.SelectAsync("messenger:chosen");
        var fromSheet = new FakeComposer("messenger:chosen", sheetComposer);
        Check(await ShareHandOff.StageAsync(fromSheet, "messenger:chosen", sheet, new SteppingClock()) == ShareOutcome.Staged);
        Check(fromSheet.Staged.Count == 1 && fromSheet.Staged[0].SequenceEqual([photo]) && sheetComposer.Text == "https://example.com/\rDinner here?");
        // Text longer than the message box takes is the composer's refusal, as a paste's is; nothing else is sent either.
        var tooLong = ShareInspection.Inspect(ShareRequest.FromSheet(new([], Text: new string('a', 70_000))));
        Check(tooLong.Refusal is null);
        var full = new FakeComposer("messenger:chosen", sheetComposer);
        Check(await ShareHandOff.StageAsync(full, "messenger:chosen", tooLong, new SteppingClock()) == ShareOutcome.TooLong);
        await Task.Delay(50);
        Check(sender.Sends == 0 && !outbox.HasUnsettled);
        Console.WriteLine("PASS Share: staged only into the chosen conversation's composer, once it is ready; refusals said there; nothing is sent");
    }

    // A composer on one conversation. With a real ComposerViewModel, appending goes through ComposerInsertion.Stage as
    // the view's AppendText does.
    private sealed class FakeComposer(string chatId, ComposerViewModel? real = null) : IShareComposer
    {
        public int ReadyAfter;
        public bool Shown = true;
        public bool CanAttach { get; set; } = true;
        public bool HasReply { get; set; }
        public bool StageResult = true;
        public string? StatusText;
        public readonly List<IReadOnlyList<string>> Staged = [];
        public readonly List<string> Appended = [];
        private int polls;
        public bool IsReadyFor(string target) => target == chatId && ++polls > ReadyAfter;
        public bool IsShown(string target) => Shown && target == chatId;
        public string Status { set => StatusText = value; }
        public ComposerInsertion.Staged AppendText(string text)
        {
            Appended.Add(text);
            return real is null ? ComposerInsertion.Staged.Inserted : ComposerInsertion.Stage(real, text, 65536);
        }
        public Task<bool> StageFilesAsync(IReadOnlyList<string> paths) { Staged.Add(paths); return Task.FromResult(StageResult); }
    }

    // One view whose conversation changes under a share, as ConversationView's does when the person opens another: what
    // is staged or appended lands in whichever conversation the view shows at that moment, recorded by its id.
    private sealed class SwitchingComposer(string chosen, string other, SwitchingComposer.Moment switchAt, bool otherAllows) : IShareComposer
    {
        public enum Moment { AttachPending, Staging }
        public string? StatusText;
        public readonly List<string> Staged = [];
        public readonly List<string> Appended = [];
        private string? switchedTo;
        private string Current => switchedTo ?? chosen;
        public void OpenOther() => switchedTo = other;
        public bool IsReadyFor(string target) => target == Current;
        public bool IsShown(string target) => target == Current;
        public bool HasReply => false;
        // At AttachPending the chosen conversation's attachment check never finishes; the test opens the other one
        // during the hand-off's wait for it.
        public bool CanAttach => Current == chosen ? switchAt != Moment.AttachPending : otherAllows;
        public string Status { set => StatusText = value; }
        public ComposerInsertion.Staged AppendText(string text) { Appended.Add(Current); return ComposerInsertion.Staged.Inserted; }
        public Task<bool> StageFilesAsync(IReadOnlyList<string> paths)
        {
            Staged.Add(Current);
            if (switchAt == Moment.Staging) OpenOther();
            return Task.FromResult(true);
        }
    }

    // Each wait moves time on by exactly what it asked for and returns at once, so the hand-off's bounds cost nothing.
    private sealed class SteppingClock : TimeProvider
    {
        private long ticks;
        // Runs when the first wait starts, as something the person does while the hand-off waits.
        public Action? OnFirstWait;
        public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref ticks));
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 9, 28, 12, 0, 0, TimeSpan.Zero) + Elapsed;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan) Interlocked.Add(ref ticks, dueTime.Ticks);
            Interlocked.Exchange(ref OnFirstWait, null)?.Invoke();
            return System.CreateTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    private sealed class CountingSender : IMessageSender
    {
        public int Sends;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) { Sends++; throw new NotSupportedException(); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Shared file assertion failed at line {line}");
    }
}
