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
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-share-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Inspection(folder);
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
        Check(mixed.LogFields == "photos=2 files=0 links=1" && Inspect(pdf, other).LogFields == "photos=0 files=0 links=0 refused=mixed");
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

    // Each wait moves time on by exactly what it asked for and returns at once, so the hand-off's bounds cost nothing.
    private sealed class SteppingClock : TimeProvider
    {
        private long ticks;
        public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref ticks));
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 9, 28, 12, 0, 0, TimeSpan.Zero) + Elapsed;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan) Interlocked.Add(ref ticks, dueTime.Ticks);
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
