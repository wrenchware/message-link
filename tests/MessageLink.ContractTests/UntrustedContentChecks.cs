using System.Collections.Concurrent;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// What a sender controls, held to what it may do here: a link's words cannot stand for another site, entities cannot
// smuggle in controls or bidi overrides, a saved file carries the mark of the web and an honest name, a notification
// survives text XML cannot hold, and a spam conversation fetches no link preview as it opens. Each part reports on its
// own, so one that fails does not hide the others. Synthetic text and reserved hosts only (.example, example.com).
internal static class UntrustedContentChecks
{
    public static async Task RunAsync()
    {
        var failed = new List<string>();
        async Task Test(string name, Func<Task> test)
        {
            try { await test(); Console.WriteLine("PASS " + name); }
            catch (Exception ex) { failed.Add(name); Console.WriteLine($"FAIL {name}: {ex.Message}"); }
        }
        Task TestSync(string name, Action test) => Test(name, () => { test(); return Task.CompletedTask; });

        await TestSync("A link whose words read as another site's address shows as plain text and opens only what it says", () =>
        {
            var spoof = MessageText.Parse("<a href=\"https://evil.example/x\">https://www.usps.com/track</a>");
            Check(spoof.All(run => run.Link?.Host != "evil.example"), "the spoofed address opened the hidden site");
            Check(spoof.Single(run => run.Link is not null) is { Text: "https://www.usps.com/track" } shown && shown.Link!.Host == "www.usps.com",
                "the address in the words did not link to itself");
            foreach (var words in new[] { "www.usps.com", "USPS.com", "usps.com/track and more", "help@usps.com", "<b>https://www.usps</b>.com/track",
                "https://user:pass@usps.com/x" })
            {
                var runs = MessageText.Parse($"<a href='https://evil.example/x'>{words}</a>");
                Check(runs.All(run => run.Link?.Host != "evil.example"), "a link reading as an address opened another site: " + words);
            }
            Check(MessageText.PlainText("<a href='https://evil.example/x'>USPS.com</a>") == "USPS.com", "the words were not kept as text");
            // Words the bubble never shows (a reply quote, a frame, a template) cannot vouch for the link over the
            // words it does show.
            foreach (var hidden in new[] { "mx-reply", "iframe", "template", "object" })
            {
                var runs = MessageText.Parse($"<a href=\"https://evil.example/\"><{hidden}>https://evil.example/</{hidden}>www.usps.com/track</a>");
                Check(runs.All(run => run.Link?.Host != "evil.example"), "hidden words in a " + hidden + " vouched for another site's address");
                Check(runs.Any(run => run.Text == "www.usps.com/track" && run.Link?.Host == "www.usps.com"), "the shown address beside a " + hidden + " did not link to itself");
            }
            // The same site, written with www. or in capitals, keeps the link's own target.
            var same = MessageText.Parse("<a href='https://usps.com/track?id=1'>WWW.USPS.com/track</a>");
            Check(same.Single(run => run.Link is not null).Link!.Query == "?id=1", "a link to the site its words name lost its target");
            // Ordinary words stand for any link.
            Check(MessageText.Parse("<a href='https://evil.example/x'>Learn more</a>") is [{ Text: "Learn more", Link.Host: "evil.example" }],
                "a link of ordinary words stopped working");
        });

        await TestSync("Entities never produce control characters or bidi overrides in what is shown, searched or notified", () =>
        {
            Check(MessageText.PlainText("Invoice&#x202E;fdp.exe") == "Invoicefdp.exe", "an entity made a right-to-left override");
            Check(MessageText.PlainText("a&#7;b&#x85;c&#x2066;d&#x2069;e&#x202A;f&#0;g&#x1B;h") == "abcdefgh", "an entity made a control or isolate");
            Check(MessageText.PlainText("tab&#9;new&#10;line") == "tab\tnew\nline", "tab or new line from an entity was lost");
            Check(MessageText.PlainText("&lt;b&gt; &amp; &eacute;&#x1F600;") == "<b> & " + (char)0xE9 + char.ConvertFromUtf32(0x1F600), "ordinary entities changed");
            Check(MessageText.Parse("<a href='https://example.com/a'>Invoice&#x202E;fdp.exe</a>").Single().Text == "Invoicefdp.exe", "a link's words kept an override");
        });

        await TestSync("A file's kind is told by its name's extension, not by the type its sender declared", () =>
        {
            Check(AttachmentLabel.Kind("Invoice.exe", "application/pdf") == "EXE", "an .exe declared as a PDF said PDF");
            Check(AttachmentLabel.Category("statement.scr", "application/pdf") != FileCategory.Pdf, "an .scr declared as a PDF drew a PDF tile");
            Check(AttachmentLabel.Kind("song.mp3", "application/octet-stream") == "Audio" && AttachmentLabel.Kind("lease.PDF", null) == "PDF",
                "known extensions lost their words");
            Check(AttachmentLabel.Kind("recording", "audio/amr") == "Audio" && AttachmentLabel.Kind("attachment", "application/pdf") == "PDF" &&
                AttachmentLabel.Category("J. Smith", "text/vcard") == FileCategory.Contact, "a name with no extension no longer reads the type");
            // Every extension Windows runs, installs, mounts or follows is named by itself, never by the type, the long
            // ones and those with a dash among them.
            foreach (var runs in new[] { "exe", "scr", "com", "bat", "cmd", "ps1", "vbs", "vbe", "js", "jse", "wsf", "wsh", "hta", "msi", "msix", "appx",
                "appinstaller", "lnk", "url", "pif", "cpl", "reg", "jar", "iso", "img", "vhd", "vhdx", "dll", "sys", "chm", "scf", "application", "gadget",
                "msc", "ws", "psc1", "settingcontent-ms", "library-ms", "search-ms" })
            {
                var name = "Statement." + runs.ToUpperInvariant() + ". ";
                Check(AttachmentLabel.Category(name, "application/pdf") is not (FileCategory.Pdf or FileCategory.Image or FileCategory.Contact) &&
                    AttachmentLabel.Category(name, "image/jpeg") != FileCategory.Image && AttachmentLabel.Kind(name, "application/pdf") == runs.ToUpperInvariant(),
                    "a ." + runs + " was told by the type its sender declared");
            }
            // Any other extension leaves it to the type: a contact card named "Jane.Doe" is still one.
            Check(AttachmentLabel.Category("Jane.Doe", "text/x-vcard") == FileCategory.Contact && ContactCardFile.Handles("Jane.Doe", "text/x-vcard") &&
                AttachmentLabel.Category("scan.xyz", "application/pdf") == FileCategory.Pdf && AttachmentLabel.Kind("scan.xyz", "application/pdf") == "PDF",
                "an extension nobody runs stopped the type from naming the file");
            Check(AttachmentLabel.Category("photo.jfif", "image/jpeg") == FileCategory.Image && AttachmentLabel.Category("photo.JPE", null) == FileCategory.Image &&
                AttachmentLabel.Category("clip.m2ts", null) == FileCategory.Video, "a photo or clip extension was not known");
        });

        await TestSync("A received file's name is shown and suggested without format characters, and a saved file is marked as from the internet", () =>
        {
            var rlo = (char)0x202E; var zeroWidth = (char)0x200B; var isolate = (char)0x2066;
            Check(ReceivedFiles.Visible("Invoice_" + rlo + "fdp.exe") == "Invoice_fdp.exe" && ReceivedFiles.Visible("a" + zeroWidth + "b" + isolate + ".txt") == "ab.txt",
                "a format character was shown");
            Check(ReceivedFiles.SaveName("Invoice_" + rlo + "fdp.exe", "application/pdf", "attachment") == "Invoice_fdp.exe", "the suggested name kept an override");
            Check(ReceivedFiles.SaveName(@"..\..\evil" + rlo + ".pdf. ", null, "attachment") == "evil.pdf", "the suggested name kept a folder or trailing dots");
            Check(ReceivedFiles.SaveName(null, "image/jpeg", "attachment") == "attachment.jpg" && ReceivedFiles.SaveName("voice", "audio/amr", "attachment") == "voice.amr" &&
                ReceivedFiles.SaveName("re: what?.txt", null, "attachment") == "re_ what_.txt", "the suggested name changed for ordinary names");
            Check(AttachmentLabel.Kind(ReceivedFiles.Visible("Invoice_" + rlo + "fdp.exe"), "application/pdf") == "EXE", "the card's kind followed the override");
            Check(ReceivedFiles.PhotoName("Screenshot 2026.10.14", "image/png") == "Screenshot 2026.10.14.png" && ReceivedFiles.PhotoName("x.exe.lnk", "image/jpeg") == "x.exe.jpg" &&
                ReceivedFiles.PhotoName(".lnk", "image/gif") == "photo.gif" && ReceivedFiles.PhotoName("odd.lnk", "image/x-unknown") == "odd.bin", "a photo name was not made a picture's");
            // A set's clips and photos keep the extensions the cards know them by, and a clip's type names one when it
            // needs it.
            foreach (var kept in new[] { "clip.avi", "clip.mkv", "clip.wmv", "clip.mpg", "clip.mpeg", "clip.3g2", "clip.m2ts", "clip.MTS", "raw.dng", "IMG_1.jfif", "IMG_2.jpe" })
                Check(ReceivedFiles.PhotoName(kept, "application/octet-stream") == kept, "a photo set renamed " + kept);
            Check(ReceivedFiles.PhotoName("clip", "video/x-msvideo") == "clip.avi" && ReceivedFiles.PhotoName("clip.lnk", "video/mp4") == "clip.mp4" &&
                ReceivedFiles.PhotoName("clip.bin", "video/quicktime") == "clip.mov" && ReceivedFiles.PhotoName("c", "video/x-matroska") == "c.mkv" &&
                ReceivedFiles.PhotoName("c", "video/webm") == "c.webm" && ReceivedFiles.PhotoName("c", "video/3gpp") == "c.3gp" && ReceivedFiles.PhotoName("c", "video/mpeg") == "c.mpg" &&
                ReceivedFiles.SaveName("clip", "video/mp4", "attachment") == "clip.mp4", "a clip's type did not name its extension");
            Check(ReceivedFiles.PhotoName("drawing.svg", "image/svg+xml") == "drawing.bin", "a drawing that can carry script was saved as a photo");

            var folder = Path.Combine(Path.GetTempPath(), "messages-mark-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                var saved = Path.Combine(folder, "saved.partial");
                File.WriteAllBytes(saved, [1, 2, 3]);
                ReceivedFiles.MarkFromInternet(saved);
                var streams = StreamsWork(folder);
                if (streams) Check(File.ReadAllText(saved + ":Zone.Identifier") == "[ZoneTransfer]\r\nZoneId=3\r\n", "the mark of the web was not written");
                else Console.WriteLine("NOTE the temporary folder keeps no alternate data streams; the mark of the web was not checked");
                // The mark travels with the file through the rename that ends a save.
                File.Move(saved, Path.Combine(folder, "final.pdf"));
                if (streams) Check(File.ReadAllText(Path.Combine(folder, "final.pdf") + ":Zone.Identifier").Contains("ZoneId=3"), "the mark did not survive the move");
                // A path that cannot take a stream (no such folder) is ignored, never thrown.
                ReceivedFiles.MarkFromInternet(Path.Combine(folder, "missing", "file.bin"));
                Check(File.ReadAllBytes(Path.Combine(folder, "final.pdf")).SequenceEqual(new byte[] { 1, 2, 3 }), "the mark changed the file's own bytes");
            }
            finally { Directory.Delete(folder, true); }

            // The window's save and card are WinUI, out of the harness's reach: their source is held to the shared
            // helper.
            var root = RepositoryRoot();
            var transfers = File.ReadAllText(Path.Combine(root, "src", "MessageLink.App", "Services", "AttachmentTransfers.cs"));
            var save = transfers[transfers.IndexOf("public async Task SaveAsync(MessageAttachment attachment)", StringComparison.Ordinal)..];
            Check(save.Contains("ReceivedFiles.SaveName(attachment.Name, attachment.MimeType, ReceivedFiles.Unnamed)", StringComparison.Ordinal), "the save does not suggest the cleaned name");
            Check(!save.Contains("\".bin\"", StringComparison.Ordinal) && save.Contains("new List<string> { \"*\" }", StringComparison.Ordinal),
                "the save offers a made-up ending rather than all files for a name with none");
            var mark = save.IndexOf("ReceivedFiles.MarkFromInternet(temporary)", StringComparison.Ordinal);
            Check(mark > 0 && mark < save.IndexOf("File.Move(temporary, chosen.Path, true)", StringComparison.Ordinal), "the save does not mark the file before its move");
            var card = File.ReadAllText(Path.Combine(root, "src", "MessageLink.App", "Views", "AttachmentCard.cs"));
            Check(card.Contains("var name = ReceivedFiles.Shown(attachment.Name, attachment.MimeType);", StringComparison.Ordinal) && !card.Contains("? \"Attachment\" : attachment.Name", StringComparison.Ordinal),
                "the card shows the name as sent");
            Check(card.Contains("AttachmentLabel.Category(saved, attachment.MimeType)", StringComparison.Ordinal) && card.Contains("AttachmentLabel.CardStatus(attachment, saved,", StringComparison.Ordinal) &&
                card.Contains("Tile(category, saved,", StringComparison.Ordinal), "the card's kind is not told by the name the save suggests");
        });

        await TestSync("A received file is saved and shown under a real name and ending, never an identifier or a made-up .bin", () =>
        {
            // The rows the phone's ReceivedNamesTest holds its own rule to: each type's ending, identifiers, real names
            // with and without an ending, octet-stream with and without one.
            using var fixture = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "received-file-names.json")));
            var rows = 0;
            foreach (var row in fixture.RootElement.GetProperty("rows").EnumerateArray())
            {
                var name = row.GetProperty("name").GetString(); var mime = row.GetProperty("mime").GetString();
                var saved = ReceivedFiles.SaveName(name, mime, ReceivedFiles.Unnamed);
                // Row numbers only: the names are made up, but a failure line never carries a file name.
                Check(saved == row.GetProperty("saved").GetString(), $"row {rows} was suggested under another name");
                Check(ReceivedFiles.Shown(name, mime) == row.GetProperty("shown").GetString(), $"row {rows}'s card shows another name");
                rows++;
            }
            Check(rows > 60, "the shared file names fixture lost its rows");
            // An identifier's ending is the one Windows will run it by, and the card says so, whatever type it was sent
            // as.
            var guid = "3f2a9c1e-8b7d-4e6f-a0c1-d2e3f4a5b6c7";
            Check(ReceivedFiles.SaveName(guid + ".scr", "application/pdf", ReceivedFiles.Unnamed) == "Attachment.scr" && ReceivedFiles.Shown(guid + ".scr", "application/pdf") == "SCR file" &&
                AttachmentLabel.Category(ReceivedFiles.SaveName(guid + ".scr", "application/pdf", ReceivedFiles.Unnamed), "application/pdf") != FileCategory.Pdf,
                "an identifier named a program by its declared type");
            Check(ReceivedFiles.SaveName("x.settingcontent-ms", "application/pdf", ReceivedFiles.Unnamed) == "x.settingcontent-ms" && ReceivedFiles.Ending("x.settingcontent-ms") == "settingcontent-ms",
                "a dashed ending Windows runs was treated as none and given the type's");
            // A type never adds an ending Windows runs: none of the declared types of a program adds anything.
            foreach (var program in new[] { "application/x-msdownload", "application/x-msdos-program", "application/x-ms-shortcut", "application/javascript",
                "text/javascript", "application/hta", "application/x-msi", "application/java-archive", "application/x-bat", "application/octet-stream", "image/svg+xml" })
                Check(ReceivedFiles.SaveName("statement", program, ReceivedFiles.Unnamed) == "statement", "the type " + program + " added an ending");
            // The card's kind is told by the ending the save adds: a nameless zip draws an archive tile with ZIP on it.
            var zip = ReceivedFiles.SaveName(guid.Replace("-", ""), "application/zip", ReceivedFiles.Unnamed);
            Check(AttachmentLabel.Category(zip, "application/zip") == FileCategory.Archive && AttachmentLabel.Detail(zip, "application/zip", 2048) == "ZIP · 2 KB",
                "a nameless zip's card does not say ZIP");
            Check(ReceivedFiles.IsPlaceholder(guid) && ReceivedFiles.IsPlaceholder(guid + ".zip") && ReceivedFiles.IsPlaceholder(null) && ReceivedFiles.IsPlaceholder(".zip") &&
                !ReceivedFiles.IsPlaceholder("cafe.zip") && !ReceivedFiles.IsPlaceholder("IMG_20261119_123456.jpg") && !ReceivedFiles.IsPlaceholder("Alex Morgan.vcf"),
                "an identifier was taken for a name, or a name for an identifier");
            // Endings come from the saved name, so the save dialog offers that ending, or all files when there is none.
            Check(ReceivedFiles.Ending("Attachment.zip") == "zip" && ReceivedFiles.Ending("Attachment") is null && ReceivedFiles.Ending("J. Smith") is null &&
                ReceivedFiles.Ending("Screenshot 2026.10.14") is null, "a saved name's ending was misread");
        });

        await Test("A photo set saves with the mark of the web and an image extension", async () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "messages-received-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                var photos = new[]
                {
                    new MessageAttachment("IMG_2041.jpg.lnk", "img", "image/jpeg", 3, false, false, false, Id: "a"),
                    new MessageAttachment("Holiday_" + (char)0x202E + "gpj.exe", "img", "image/png", 3, false, false, false, Id: "b"),
                    new MessageAttachment("kept.webp", "img", "image/webp", 3, false, false, false, Id: "c"),
                };
                var result = await PhotoSetSaver.SaveAsync(photos, folder, async (_, stream, token) => await stream.WriteAsync(new byte[] { 1, 2, 3 }, token));
                Check(result == (3, 0), "not every photo saved");
                var names = Directory.EnumerateFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
                Check(names is ["01-IMG_2041.jpg", "02-Holiday_gpj.png", "03-kept.webp"], "saved as " + string.Join(", ", names));
                if (StreamsWork(folder))
                    foreach (var name in names)
                        Check(File.ReadAllText(Path.Combine(folder, name!) + ":Zone.Identifier") == "[ZoneTransfer]\r\nZoneId=3\r\n", "no mark of the web on " + name);
                else Console.WriteLine("NOTE the temporary folder keeps no alternate data streams; the mark of the web was not checked");
            }
            finally { Directory.Delete(folder, true); }
        });

        await Test("A notification's text is made fit for Windows, and one that fails does not stop the rest of its batch", async () =>
        {
            var source = new NoticeSource();
            var bad = "Hi" + (char)7 + " there" + (char)0xFFFE + (char)0xD800 + "!";
            source.Messages["m1"] = source.Message("m1") with { Text = bad, SenderName = "Sam" + (char)0xDC00 };
            source.Messages["m2"] = source.Message("m2") with { Text = "Second" };
            source.Chat = source.Chat with { Title = "Chat" + (char)0x1F };
            var presenter = new StrictPresenter();
            var observer = new NotificationObserver(source, source, source, new Tokens(), new Store(), presenter, new());
            await observer.ObserveAsync(new(RealtimeKind.Connected), default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m1", "m2"], IsNewMessage: true), default);
            Check(presenter.Shown.Count == 2, $"{presenter.Shown.Count} of 2 shown");
            Check(presenter.Shown[0] is { Title: "Chat", Preview: "Hi there!" }, "the text was not cleaned as expected");

            // Windows refusing the first notification of a batch for any other reason leaves the second to be shown.
            var refusing = new StrictPresenter { RefuseFirst = true };
            var again = new NotificationObserver(source, source, source, new Tokens(), new Store(), refusing, new());
            await again.ObserveAsync(new(RealtimeKind.Connected), default);
            Exception? thrown = null;
            try { await again.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m1", "m2"], IsNewMessage: true), default); }
            catch (Exception ex) { thrown = ex; }
            Check(refusing.Shown.Count == 1 && refusing.Shown[0].Record.MessageId == "m2", "a refused notification stopped the rest of its batch");
            Check(thrown is System.Runtime.InteropServices.COMException, "the refusal was not reported after the batch");

            Check(ToastText.XmlSafe("a" + (char)0 + "b" + (char)0xB + (char)0xFFFF + "c" + (char)0xDC00 + (char)0xD800) == "abc", "XML-illegal characters were kept");
            var pair = char.ConvertFromUtf32(0x1F600);
            Check(ToastText.XmlSafe("tab\tline\r\n" + pair + (char)0xE9) == "tab\tline\r\n" + pair + (char)0xE9 && ToastText.XmlSafe(null) == "", "legal text changed");
        });

        await Test("A notification that fails is logged in fixed words, and the others in its feed still come", async () =>
        {
            var source = new NoticeSource();
            source.Messages["m1"] = source.Message("m1") with { Text = "First" };
            source.Messages["m2"] = source.Message("m2") with { Text = "Second" };
            var presenter = new StrictPresenter { RefuseFirst = true };
            var observer = new NotificationObserver(source, source, source, new Tokens(), new Store(), presenter, new());
            var lines = new ConcurrentQueue<string>();
            var inner = new HeldFeed();
            var feed = new NotificationRealtimeFeed(inner, observer) { Log = lines.Enqueue };
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var running = feed.RunAsync((_, _) => Task.CompletedTask, stop.Token);
            await inner.Started.Task.WaitAsync(stop.Token);
            await inner.Receive!(new(RealtimeKind.MessageChanged, "c", ["m1", "m2"], true), stop.Token);
            while (lines.IsEmpty) { stop.Token.ThrowIfCancellationRequested(); await Task.Delay(5, stop.Token); }
            stop.Cancel();
            try { await running; } catch (OperationCanceledException) { }
            Check(lines.ToArray() is ["notification show failed type=COMException hresult=0x80070490 retry=no"], "logged " + string.Join(" | ", lines));
            Check(presenter.Shown is [{ Record.MessageId: "m2" }], "the second notification of the batch was not shown");

            var root = RepositoryRoot();
            var windows = File.ReadAllText(Path.Combine(root, "src", "MessageLink.App", "Services", "WindowsNotifications.cs"));
            Check(windows.Contains(".AddText(ToastText.XmlSafe(content.Title)).AddText(ToastText.XmlSafe(content.Preview))", StringComparison.Ordinal) &&
                windows.Contains("builder.SetAttributionText(ToastText.XmlSafe(", StringComparison.Ordinal), "Windows is handed text it may not load");
            var app = File.ReadAllText(Path.Combine(root, "src", "MessageLink.App", "App.xaml.cs"));
            Check(System.Text.RegularExpressions.Regex.IsMatch(app, @"new NotificationRealtimeFeed\([^;]*\{ Log = MessageLink\.App\.Services\.AppLog\.Write \}"),
                "the window's feed logs nothing");
        });

        await Test("A conversation the list files as spam fetches no link preview as it opens", async () =>
        {
            var spam = new PreviewSource(spam: true);
            using (var view = new ConversationViewModel(spam, new()))
            {
                await view.OpenAsync(spam.Chat);
                Check(view.Messages.Count > 0 && spam.Requests == 0, "a spam conversation asked for previews");
                Check(view.Messages.All(row => !row.PreviewHeld), "a spam conversation offered Load preview");
            }
            var ordinary = new PreviewSource(spam: false);
            using (var view = new ConversationViewModel(ordinary, new()))
            {
                await view.OpenAsync(ordinary.Chat);
                Check(ordinary.Requests == 1, "an ordinary conversation stopped asking for previews");
            }
            // Opened from a list that files it as spam while the conversation's own detail does not say so.
            var listed = new PreviewSource(spam: false);
            using (var view = new ConversationViewModel(listed, new()))
            {
                await view.OpenAsync(listed.Chat with { IsSpam = true });
                Check(listed.Requests == 0, "the list's spam flag was not honoured");
            }
        });

        if (failed.Count > 0) throw new Exception($"{failed.Count} untrusted content checks failed: " + string.Join("; ", failed));
    }

    private static void Check(bool value, string what) { if (!value) throw new Exception(what); }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    // A feed that says it is connected and then hands on whatever the check gives it.
    private sealed class HeldFeed : IRealtimeFeed
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<RealtimeEvent, CancellationToken, Task>? Receive;
        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            Receive = receive;
            await receive(new(RealtimeKind.Connected), cancellationToken);
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    // Whether this folder's volume keeps alternate data streams (NTFS does; FAT and exFAT do not).
    private static bool StreamsWork(string folder)
    {
        var probe = Path.Combine(folder, ".stream-probe");
        try { File.WriteAllText(probe, ""); File.WriteAllText(probe + ":probe", "x"); return File.ReadAllText(probe + ":probe") == "x"; }
        catch (Exception) { return false; }
        finally { try { File.Delete(probe); } catch (Exception) { } }
    }

    // Throws as Windows does when a notification's XML cannot be loaded: on any character XML 1.0 does not allow.
    private sealed class StrictPresenter : INotificationPresenter
    {
        public readonly List<NotificationContent> Shown = [];
        public bool RefuseFirst;
        public Task ShowMessageAsync(NotificationContent content)
        {
            foreach (var text in new[] { content.Title, content.Preview, content.Attribution ?? "", content.Network })
                for (var index = 0; index < text.Length; index++)
                {
                    if (char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1])) { index++; continue; }
                    if (!System.Xml.XmlConvert.IsXmlChar(text[index])) throw new System.Xml.XmlException("Synthetic: not XML");
                }
            if (RefuseFirst) { RefuseFirst = false; throw new System.Runtime.InteropServices.COMException("Synthetic refusal", unchecked((int)0x80070490)); }
            Shown.Add(content);
            return Task.CompletedTask;
        }
        public Task ShowResultAsync(NotificationRecord record, string status) => Task.CompletedTask;
        public Task RemoveAsync(string id) => Task.CompletedTask;
    }
    private sealed class NoticeSource : IChatReader, IMessageSender, IReadStateWriter
    {
        public ChatSummary Chat = new("c", "a", "Chat", "Network", "single", null, 2, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
        public readonly Dictionary<string, ChatMessage> Messages = [];
        public ChatMessage Message(string id) => new(id, "c", "s", "Sender", DateTimeOffset.UtcNow.AddSeconds(1), id, "Text", "text", false, false, false, null, null, [], [],
            new(null, null, null, null, new Dictionary<string, bool?>()));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.FromResult(Messages[messageId]);
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(false, ""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new Exception("A notification check must not send");
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new Exception("A notification check must not mark read");
    }
    private sealed class Store : INotificationStore
    {
        private readonly Dictionary<string, NotificationRecord> records = [];
        public Task<T> UpdateAsync<T>(string id, Func<NotificationRecord?, (NotificationRecord? Record, T Result)> mutation, CancellationToken cancellationToken = default)
        {
            lock (records)
            {
                var (record, result) = mutation(records.GetValueOrDefault(id));
                if (record is not null) records[id] = record;
                return Task.FromResult(result);
            }
        }
    }
    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-credential");
    }
    // The sender is a saved contact, so an ordinary conversation's link is fetched as it opens (LinkPreviewChecks holds
    // strangers).
    private sealed class PreviewSource(bool spam) : IChatReader, ILinkPreviewLoader
    {
        public ChatSummary Chat { get; } = new ChatSummary("c", "a", "Chat", "Network", "single", DateTimeOffset.UtcNow, 0, false, false, false, false, null, null, [], null, null,
            ChatCapabilities.Unknown, [new("sender", "Sender", IsContact: true)], 1) with { IsSpam = spam };
        private int requests;
        public int Requests => Volatile.Read(ref requests);
        private static readonly ChatMessage[] Rows = [new("link", "c", "sender", "Sender", new DateTimeOffset(2026, 9, 9, 12, 0, 0, TimeSpan.Zero), "link",
            "See https://example.com/offer", "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()))];
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([Chat], false, null, null));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(olderThan is null ? new Page<ChatMessage>(Rows, false, null, null) : new Page<ChatMessage>([], false, null, null));
        public Task LoadLinkPreviewsAsync(string chatId, IReadOnlyList<string> messageIds, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref requests); return Task.CompletedTask; }
    }
}
