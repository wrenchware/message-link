using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using MessageLink.App.Services.Hermes;
using MessageLink.Core.Services;
using MessageLink.Server.Network;

// Files from Hermes: POST /v1/reports/files puts a file into the token's thread as a report with an attachment, kept
// sealed in Hermes's one file store (HermesFiles), counted against the reports' limits and the space kept for Hermes
// files, and named (never its bytes) in the next turn's wrapper.
internal static partial class HermesReportChecks
{
    private const string FilesPath = "/v1/reports/files";

    private static async Task FilesAsync()
    {
        await FileDeliveredAsync();
        await FileSavesOnClientAsync();
        await FileRefusalsAsync();
        await FileSpaceFullAsync();
        await FileLimitedAsync();
        await FilePartialAsync();
        await FileSlowAsync();
        await FileIdempotencyAsync();
        await FileIndexRebuiltAsync();
        await FileScriptAsync();
        await FileReconcileAsync();
        await FileRaceAsync();
        await FileNamesCarriedAsync();
        FileNames();
        await FileLibraryAsync();
        await SentFilesAsync();
    }

    private static void FileNames()
    {
        Check(AgentReportRules.FileName("C:\\Users\\someone\\report.pdf") == "report.pdf" && AgentReportRules.FileName("../../etc/passwd") == "passwd", "the last part of a path");
        Check(AgentReportRules.FileName("a\rb\nc\td.txt") == "a b c d.txt", "on one line, a lone carriage return too");
        Check(AgentReportRules.FileName("invoice\u202Efdp.exe") == "invoicefdp.exe" && AgentReportRules.FileName("x\u200Ey\u200Fz\u061C.txt") == "xyz.txt", "no direction marks");
        Check(AgentReportRules.FileName("what? <now>: \"yes\"|*.txt") == "what_ _now__ _yes___.txt", "characters Windows can't save a name with");
        Check(AgentReportRules.FileName("") == "file" && AgentReportRules.FileName("..") == "file" && AgentReportRules.FileName(" . ") == "file", "nothing left: file");
        var cut = AgentReportRules.FileName(new string('a', 300) + ".pdf");
        Check(cut.Length == AgentReportRules.MaxFileNameLength && cut.EndsWith(".pdf", StringComparison.Ordinal), "cut keeping its extension");
        Check(AgentReportRules.FileType("Application/PDF; charset=x") == "application/pdf" && AgentReportRules.FileType("pdf") == "application/octet-stream"
            && AgentReportRules.FileType("text/html\r\nX: y") == "application/octet-stream", "a type is type/subtype or octet-stream");
        Check(HermesBackend.AttachmentKind(new("a", "image/png", HermesBackend.MaxImageBytes)) == "img" && HermesBackend.AttachmentKind(new("a", "image/png", HermesBackend.MaxImageBytes + 1)) == "file"
            && HermesBackend.AttachmentKind(new("a", "image/svg+xml", 10)) == "file" && HermesBackend.AttachmentKind(new("a", "video/mp4", 10)) == "video", "a picture over 20 MB, or one the apps don't draw, is a file's card");
        Console.WriteLine("PASS Hermes files: a file's name is its last path part on one line, with no control or direction marks or characters Windows refuses, cut keeping its extension; its type is type/subtype or octet-stream; only a picture the apps draw, up to 20 MB, is a tile");
    }

    // Each start makes the index agree with the threads and the bytes: a crash between keeping a file and saving its
    // message, or between its bytes and the index, leaves nothing counted or kept for good; a thread that couldn't be
    // read leaves everything as it was.
    private static async Task FileReconcileAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        Check((await door.PostAsync(token, Upload([1, 2, 3], "kept.bin", "application/octet-stream"), path: FilesPath)).Delivered);
        var kept = rig.Backend.Threads.ListFiles().Single();
        // A file the index names with no message (its message never saved), and bytes nothing names (the index never
        // saved). A keeping never ended, as a crash leaves it.
        var lost = await rig.Backend.Threads.Keep("mltest").AddAsync("lost.bin", "application/octet-stream", true, [4, 4]);
        var stray = HermesStore.NewMediaId();
        var store = new HermesStore(rig.Root, rig.Sealer);
        await rig.RestartAsync(() => store.SaveMediaAsync(stray, [5]));
        await rig.Backend.LoadAsync();
        Check(rig.Backend.Threads.ListFiles().Select(f => f.Id).SequenceEqual([kept.Id]) && rig.Backend.Threads.FilesUsage.Used == 3, "the file no message names is forgotten");
        Check(Kept(rig).Select(Path.GetFileNameWithoutExtension).SequenceEqual([kept.Id]), "its bytes and the stray bytes are removed: " + string.Join(",", Kept(rig).Select(Path.GetFileName)));
        Check(rig.AllLogs().Contains("hermes files loaded files=1 bytes=3 built=0 adopted=0 forgotten=1 swept=2", StringComparison.Ordinal), rig.AllLogs());
        // A message whose file the index lost (an index restored from before it) is counted again.
        await rig.RestartAsync(async () => await store.SaveFileIndexAsync(new([])));
        await rig.Backend.LoadAsync();
        Check(rig.Backend.Threads.ListFiles().Single().Id == kept.Id && rig.AllLogs().Contains("adopted=1 forgotten=0 swept=0", StringComparison.Ordinal), "a named file is counted again");
        // A thread that can't be read: nothing is forgotten or removed for it.
        var thread = Path.Combine(rig.Root, "threads", "mltest.protected");
        var saved = File.ReadAllBytes(thread);
        Check(lost is not null);
        FileStream? locked = null;
        await rig.RestartAsync(async () =>
        {
            File.WriteAllBytes(thread, saved);
            await store.SaveFileIndexAsync(new([kept, lost!]));
            await File.WriteAllBytesAsync(Path.Combine(rig.Root, "media", lost!.Id + ".protected"), [9]);
            locked = new FileStream(thread, FileMode.Open, FileAccess.Read, FileShare.None);
        });
        using (locked)
            Check(rig.Backend.Threads.ListFiles().Count == 2 && Kept(rig).Length == 2 && rig.AllLogs().Contains("complete=0", StringComparison.Ordinal), "a thread not read keeps everything");
        // A thread set aside as unreadable (moved, so not there to read) keeps its files too; bytes a save never
        // finished are removed.
        var leftover = Path.Combine(rig.Root, "media", HermesStore.NewMediaId() + ".protected.tmp");
        await rig.RestartAsync(async () =>
        {
            File.Move(thread, thread + ".unreadable-20261130000000");
            await File.WriteAllBytesAsync(leftover, [7]);
        });
        Check(rig.Backend.Threads.ListFiles().Count == 2 && Kept(rig).Length == 2 && !File.Exists(leftover) && rig.AllLogs().Contains("leftovers=1 complete=0", StringComparison.Ordinal), "a thread set aside keeps its files; a save cut off leaves nothing: " + rig.AllLogs());
        Console.WriteLine("PASS Hermes files: each start forgets a kept file no message names and removes bytes nothing names, counts a named file the index lost, and changes nothing while a thread can't be read or was set aside, and removes what a cut-off save left");
    }

    // A text report while a file is being kept waits for it, so the two can't both take the last place in the minute's
    // limit.
    private static async Task FileRaceAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        var hash = AgentReportRules.Hash(token);
        for (var i = 0; i < 5; i++) Check((await rig.DeliverAsync(hash, $"report {i}")).Outcome == AgentReportOutcome.Delivered);
        var release = new TaskCompletionSource();
        rig.Sealer.Hold = release;
        var file = door.PostAsync(token, Upload([1, 2], "sixth.bin", "application/octet-stream"), path: FilesPath);
        await Within(rig.Sealer.Holding.Task);
        // A second file meanwhile is told at once that nothing was kept, never left waiting until its client can't
        // tell.
        var second = await door.PostAsync(token, Upload([3], "other.bin", "application/octet-stream"), path: FilesPath);
        Check(second.Status == HttpStatusCode.ServiceUnavailable && second.Body.Length == 0, "a second file while one is kept: " + second);
        var text = rig.DeliverAsync(hash, "also sixth");
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(100);
        Check(!text.IsCompleted, "the text report waits while the file is kept");
        release.SetResult();
        Check((await file).Delivered && (await text).Outcome == AgentReportOutcome.Limited, "the file is the sixth, the text the seventh");
        Console.WriteLine("PASS Hermes files: a text report sent while a file is being kept waits for it, and the limits count both; a second file meanwhile gets 503 at once");
    }

    // A file's name and size reach Hermes even when other reports' words fill the wrapper.
    private static async Task FileNamesCarriedAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        Check((await door.PostAsync(token, Upload([1], "chart.png", "image/png", new string('w', 3000)), path: FilesPath)).Delivered);
        rig.Clock.Now += TimeSpan.FromSeconds(1);
        Check((await rig.DeliverAsync(AgentReportRules.Hash(token), new string('x', 4000))).Outcome == AgentReportOutcome.Delivered);
        // Five more short reports, a minute on (the limits): the file is now past the newest five, and still named; the
        // long report's words aren't.
        rig.Clock.Now += TimeSpan.FromSeconds(61);
        for (var i = 0; i < 5; i++) Check((await rig.DeliverAsync(AgentReportRules.Hash(token), $"short {i}")).Outcome == AgentReportOutcome.Delivered);
        rig.Clock.Now += TimeSpan.FromSeconds(1);
        await rig.Backend.SendTextAsync(Chat, "what's new");
        await Until(() => rig.Hermes.Turns == 1, "the turn");
        var carried = JsonNode.Parse(JsonNode.Parse(rig.Hermes.Starts[0].Body)!["input"]!.GetValue<string>().Split('\n')[3])!.AsArray();
        Check(carried.Count == 6 && carried[0]!["text"]!.GetValue<string>() == "" && carried[0]!["files"]![0]!["name"]!.GetValue<string>() == "chart.png"
            && carried[1]!["text"]!.GetValue<string>() == "short 0" && carried[^1]!["text"]!.GetValue<string>() == "short 4", "the file is named past the newest five, its words not: " + carried.ToJsonString()[..Math.Min(300, carried.ToJsonString().Length)]);
        Console.WriteLine("PASS Hermes files: a file's name and size go to Hermes even when newer reports' words take the wrapper's room or it is older than the newest five");
    }

    // The real ml-report against the real route: the two sides agree on the form, the name (not plain ASCII) and the
    // answers.
    private static async Task FileScriptAsync()
    {
        var root = HermesReportScriptChecks.RepositoryRoot();
        if (HermesReportScriptChecks.FindPython(root) is not { } python)
        {
            if (Environment.GetEnvironmentVariable("MESSAGELINK_REQUIRE_PYTHON") == "1") throw new Exception("Python is required (MESSAGELINK_REQUIRE_PYTHON=1)");
            Console.WriteLine("SKIP Hermes files: ml-report --file against the server's route (no Python under .local\\toolchains\\python)");
            return;
        }
        var script = Path.Combine(root, HermesReportScriptChecks.Folder, "ml-report");
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var code = AgentReportCode.Build(new Uri($"https://127.0.0.1:{door.Host.Port}/v1/reports"), door.Host.Fingerprint, await rig.Backend.IssueReportTokenAsync("mltest"));
        var folder = Path.Combine(rig.Root, "outbox");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "Résumé – 2026.pdf");
        var bytes = Encoding.ASCII.GetBytes("%PDF-1.4 a made-up resume");
        await File.WriteAllBytesAsync(path, bytes);
        var sent = await HermesReportScriptChecks.MlReport(python, script, code, null, "--file", path, "Here", "it", "is");
        Check(sent.Exit == 0, $"ml-report --file: {sent.Exit} {sent.Err}");
        var message = (await rig.MessagesAsync()).Last();
        Check(message is { Text: "Here it is", Type: "file" } && message.Attachments.Single() is { Name: "Résumé – 2026.pdf", MimeType: "application/pdf" } file
            && (await rig.Backend.ReadImageAsync(file)).SequenceEqual(bytes), "arrives named, typed and whole: " + System.Text.Json.JsonSerializer.Serialize(message.Attachments));
        rig.Backend.Threads.FilesLimit = rig.Backend.Threads.FilesUsage.Used + 1;
        rig.Clock.Now += TimeSpan.FromSeconds(1);
        var full = await HermesReportScriptChecks.MlReport(python, script, code, null, "--file", path);
        Check(full.Exit == 1 && full.Err.Contains("full", StringComparison.Ordinal), $"space full is exit 1 and says so: {full.Exit} {full.Err}");
        Console.WriteLine("PASS Hermes files: ml-report --file delivers a file with a caption and a name beyond ASCII through the server's route, and says when the space is full");
        // The other way: the person sends a file, and the command the turn names saves it whole, under its name, where
        // Hermes can read it.
        rig.Backend.Threads.FilesLimit = HermesThreadCommit.DefaultFilesLimit;
        var doc = Encoding.UTF8.GetBytes("PK made-up minutes, " + new string('x', 200_000));
        await rig.Backend.SendAsync(Chat, new AttachmentFile("Minutes – Nov.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", doc.Length,
            _ => Task.FromResult<Stream>(new MemoryStream(doc))));
        await Until(() => rig.Hermes.Turns == 1, "the turn");
        var prompt = System.Text.Json.Nodes.JsonNode.Parse(rig.Hermes.Starts[^1].Body)!["input"]!.GetValue<string>();
        var command = System.Text.Json.Nodes.JsonNode.Parse(prompt[(prompt.LastIndexOf('\n') + 1)..])![0]!["command"]!.GetValue<string>().Split(' ');
        Check(command is ["ml-report", "--get", { Length: 32 }], "the turn names the command");
        var home = Path.Combine(rig.Root, "hermes-home");
        var got = await HermesReportScriptChecks.MlReportGet(python, script, code, home, command[1..]);
        var saved = Path.Combine(home, "downloads", "message-link", "Minutes – Nov.docx");
        Check(got.Exit == 0 && got.Out.TrimEnd('\r', '\n') == saved && File.ReadAllBytes(saved).AsSpan().SequenceEqual(doc), $"ml-report --get saves it whole and prints the path: {got.Exit} {got.Out} {got.Err}");
        await rig.Backend.DeleteFilesAsync([command[2]]);
        var gone = await HermesReportScriptChecks.MlReportGet(python, script, code, home, command[1..]);
        Check(gone.Exit == 1 && gone.Out.Length == 0 && Directory.GetFiles(Path.Combine(home, "downloads", "message-link")).Length == 1, $"a file deleted on the page: exit 1, nothing saved: {gone.Exit} {gone.Err}");
        Console.WriteLine("PASS Hermes files: the command a turn names for a file the person sent, run as ml-report --get against the server's route, saves it whole under its name and prints the path; once deleted, exit 1 and nothing saved");
    }

    // As Python's form or .NET's writes it: an optional caption, then the file named with filename and filename*.
    private static MultipartFormDataContent Upload(byte[] bytes, string name, string type, string? caption = null)
    {
        var form = new MultipartFormDataContent();
        if (caption is not null) form.Add(new StringContent(caption, Encoding.UTF8), "caption");
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        form.Add(file, "file", name);
        return form;
    }

    private static string[] Kept(Rig rig) => Directory.Exists(Path.Combine(rig.Root, "media")) ? Directory.GetFiles(Path.Combine(rig.Root, "media")) : [];

    // A client offers a file's download only when the server's state says its scope saves, which the server learns by
    // asking the real router about a made-up id in that scope (ServerStateBuilder). Without it, every Hermes file
    // reads "Unavailable" in the app while the backend itself saved it.
    private static async Task FileSavesOnClientAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        var answer = await door.PostAsync(token, Upload("hello world\n"u8.ToArray(), "hello-world.txt", "text/plain"), path: FilesPath);
        var attachment = (await StoredAsync(rig, answer.Field("id")!))!.Attachments.Single();
        await using var idle = new TestKit.IdleBackends();
        var media = new MessageLink.App.Services.Messenger.MediaRouter(idle.Owners(rig.Backend), null!, null!);
        var host = new ProtocolStateChecks.StateHost();
        var state = new MessageLink.Protocol.ServerStateBuilder(new(host, host, host, media, host, host, host, host, new ProtocolStateChecks.MessengerFake(),
            new ProtocolStateChecks.InstagramFake(), new ProtocolStateChecks.GoogleFake(), new ProtocolStateChecks.VoiceFake(), host, Hermes: rig.Backend), 10).Build();
        var cache = new MessageLink.Protocol.ServerStateCache();
        cache.Apply(state);
        Check(state.Scopes.Single(s => s.Scope == MessageLink.Protocol.ProviderScopes.Hermes).CanSave, "the server's state says Hermes's scope saves");
        Check(cache.CanSave(attachment), "a client offers the file's download");
        Console.WriteLine("PASS Hermes files: a file from Hermes is offered for download on a client, by the scope the server's state reports");
    }

    private static async Task FileDeliveredAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.4 a made-up weekly report");
        var answer = await door.PostAsync(token, Upload(pdf, "../notes/weekly report.pdf", "application/pdf", "Here's the summary"), path: FilesPath);
        Check(answer.Delivered, answer.ToString());
        var message = await StoredAsync(rig, answer.Field("id")!);
        Check(message is { IsOutgoing: false, Text: "Here's the summary", Type: "file" }, "a report with the caption as its text");
        var attachment = message!.Attachments.Single();
        Check(attachment is { Type: "file", Name: "weekly report.pdf", MimeType: "application/pdf", SourceUrl: null } && attachment.Size == pdf.Length && rig.Backend.CanSave(attachment),
            "drawn as a file's card, named without its path");
        Check((await rig.Backend.ReadImageAsync(attachment)).SequenceEqual(pdf), "and read back byte for byte");
        Check(Kept(rig).Length == 1 && File.ReadAllBytes(Kept(rig)[0]).AsSpan().IndexOf("weekly report"u8) < 0, "kept sealed");
        Check((await rig.Backend.GetChatAsync(Chat)).UnreadCount == 1
            && rig.Events.Any(e => e.Kind == RealtimeKind.MessageChanged && e.IsNewMessage == true && e.Ids!.Contains(message.Id)), "unread and notified");
        Check(door.AllLogs().Contains($"hermes report outcome=delivered kind=file bytes={pdf.Length} tag=", StringComparison.Ordinal), door.AllLogs());

        // A picture is drawn as one, and a name with no extension's worth of trouble keeps its words.
        rig.Clock.Now += TimeSpan.FromSeconds(1);
        var png = new byte[] { 0x89, 0x50, 0x4e, 0x47, 9, 9 };
        var pictured = await door.PostAsync(token, Upload(png, "chart ✓.png", "image/png"), path: FilesPath);
        var picture = (await StoredAsync(rig, pictured.Field("id")!))!;
        Check(picture is { Type: "img", Text: null } && picture.Attachments.Single() is { Type: "img", Name: "chart ✓.png" } shown && shown.SourceUrl == shown.Id, "a picture is a tile");
        var library = rig.Backend.Threads.ListFiles();
        Check(library.Count == 2 && library.All(f => f.FromHermes && f.Profile == "mltest") && library[0].Name == "chart ✓.png" && rig.Backend.Threads.FilesUsage.Used == pdf.Length + png.Length,
            "both in the file store, newest first, counted");

        // The person's next message tells Hermes each file's name and size, never its bytes; the one after carries
        // nothing.
        rig.Clock.Now += TimeSpan.FromSeconds(1);
        await rig.Backend.SendTextAsync(Chat, "thanks");
        await Until(() => rig.Hermes.Turns == 1, "the turn");
        var input = JsonNode.Parse(rig.Hermes.Starts[0].Body)!["input"]!.GetValue<string>();
        var carried = JsonNode.Parse(input.Split('\n')[3])!.AsArray();
        Check(carried.Count == 2 && carried[0]!["text"]!.GetValue<string>() == "Here's the summary"
            && carried[0]!["files"]![0]!["name"]!.GetValue<string>() == "weekly report.pdf" && carried[0]!["files"]![0]!["bytes"]!.GetValue<long>() == pdf.Length
            && carried[1]!["files"]![0]!["name"]!.GetValue<string>() == "chart ✓.png", "the wrapper names the files: " + input);
        Check(!input.Contains("made-up", StringComparison.Ordinal) && !input.Contains(Convert.ToBase64String(pdf)[..12], StringComparison.Ordinal), "never their bytes");
        await Until(async () => (await rig.MessagesAsync()).Any(m => !m.IsOutgoing && m.Type is null && m.Text?.Length > 0 && m.Timestamp >= rig.Clock.Now), "Hermes's reply");
        await rig.Backend.SendTextAsync(Chat, "and again");
        await Until(() => rig.Hermes.Turns == 2, "the second turn");
        Check(JsonNode.Parse(rig.Hermes.Starts[1].Body)!["input"]!.GetValue<string>() == "and again", "carried once");
        Console.WriteLine("PASS Hermes files: a file from Hermes arrives as an unread, notified report with its caption, drawn as a file's card (a picture as a tile), kept sealed, read back whole, and named with its size in the next turn once");
    }

    private static async Task FileRefusalsAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        var before = (await rig.MessagesAsync()).Count;
        var bytes = Encoding.ASCII.GetBytes("plain words");
        Check((await door.PostAsync(AgentReportRules.NewToken(), Upload(bytes, "a.txt", "text/plain"), path: FilesPath)).Refused, "an unknown token: the bare 404");
        Check((await door.PostAsync(token, Text("just words"), path: FilesPath)).Status == HttpStatusCode.UnsupportedMediaType, "not a form");
        Check((await door.PostAsync(token, new Unsized(Encoding.ASCII.GetBytes("--x--\r\n"), "multipart/form-data; boundary=x"), path: FilesPath)).Status == HttpStatusCode.LengthRequired,
            "no length given");
        // Refused from its length alone, before a byte of it is read (the client waits for that answer before sending
        // the body).
        var huge = await door.PostAsync(token, new Claimed(AgentReportRules.MaxFileBytes + 64 * 1024 + 1), request => request.Headers.ExpectContinue = true, path: FilesPath);
        Check(huge.Error(HttpStatusCode.RequestEntityTooLarge, "file_too_large"), "over 100 MB: " + huge);
        var captionOnly = new MultipartFormDataContent { { new StringContent("no file"), "caption" } };
        Check((await door.PostAsync(token, captionOnly, path: FilesPath)).Error(HttpStatusCode.BadRequest, "invalid_file"), "a caption with no file");
        Check((await door.PostAsync(token, Upload([], "empty.txt", "text/plain"), path: FilesPath)).Error(HttpStatusCode.BadRequest, "empty_file"), "an empty file");
        var other = new MultipartFormDataContent { { new ByteArrayContent(bytes), "attachment", "a.txt" } };
        Check((await door.PostAsync(token, other, path: FilesPath)).Error(HttpStatusCode.BadRequest, "invalid_file"), "a part with another name");
        Check((await door.PostAsync(token, Upload(bytes, "a.txt", "text/plain", new string('x', AgentReportRules.MaxChars + 1)), path: FilesPath))
            .Error(HttpStatusCode.BadRequest, "invalid_text"), "a caption too long");
        Check((await door.PostAsync(token, Upload(bytes, "a.txt", "text/plain"), Key("not a key!"), path: FilesPath)).Error(HttpStatusCode.BadRequest, "invalid_key"), "a key that isn't one");
        Check(Kept(rig).Length == 0 && rig.Backend.Threads.ListFiles().Count == 0 && (await rig.MessagesAsync()).Count == before, "nothing kept for any refusal");
        await using (var away = await Door.StartAsync(rig, home: _ => false))
            Check((await away.PostAsync(token, Upload(bytes, "a.txt", "text/plain"), path: FilesPath)).Refused, "not from the home network: the bare 404");
        Check(Kept(rig).Length == 0, "nothing kept from away");
        Console.WriteLine("PASS Hermes files: an unknown token or another network gets the bare 404; a body that isn't a form, has no length, is over 100 MB (from its length), has no file, an empty one or another part, a caption too long or a bad key is refused, keeping nothing");
    }

    private static async Task FileSpaceFullAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        rig.Backend.Threads.FilesLimit = 40;
        Check((await door.PostAsync(token, Upload(new byte[30], "first.bin", "application/octet-stream"), path: FilesPath)).Delivered, "the first fits");
        rig.Clock.Now += TimeSpan.FromSeconds(1);
        var full = await door.PostAsync(token, Upload(new byte[11], "second.bin", "application/octet-stream", "one more"), path: FilesPath);
        Check(full.Error(HttpStatusCode.InsufficientStorage, "space_full"), "the space can't hold the second: " + full);
        var messages = await rig.MessagesAsync();
        Check(messages[^1] is { Type: "system" } note && note.Text == HermesBackend.SpaceFullNote("second.bin") && !messages.Any(m => m.Text == "one more"),
            "a line names the file not kept, and nothing else arrives");
        Check((await rig.Backend.GetChatAsync(Chat)).UnreadCount == 1 && Kept(rig).Length == 1 && rig.Backend.Threads.ListFiles().Single().Name == "first.bin", "the old file stays, the new one isn't kept");
        // The person's pictures count against the same space.
        rig.Backend.Threads.FilesLimit = 32;
        var picture = new AttachmentFile("p.png", "image/png", 4, _ => Task.FromResult<Stream>(new MemoryStream(new byte[] { 0x89, 0x50, 0x4e, 0x47 })));
        try { await rig.Backend.SendAsync(Chat, picture); Check(false, "a picture was kept with no room"); }
        catch (SendException refused) { Check(refused.Message == HermesBackend.NoRoom && rig.Hermes.Turns == 0, "the person's picture is refused with no room: " + refused.Message); }
        Check(Kept(rig).Length == 1, "and not kept");
        rig.Backend.Threads.FilesLimit = 41;
        Check((await door.PostAsync(token, Upload(new byte[11], "second.bin", "application/octet-stream"), path: FilesPath)).Delivered, "room made, it fits");
        Console.WriteLine("PASS Hermes files: a file the space can't hold is refused with space_full and a line in the conversation naming it; nothing old is removed, the person's pictures are refused the same way, and once there is room it is taken");
    }

    private static async Task FileLimitedAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        var hash = AgentReportRules.Hash(token);
        for (var i = 0; i < 5; i++) Check((await rig.DeliverAsync(hash, $"report {i}")).Outcome == AgentReportOutcome.Delivered);
        Check((await door.PostAsync(token, Upload([1], "sixth.bin", "application/octet-stream"), path: FilesPath)).Delivered, "a file is the sixth report");
        var seventh = await door.PostAsync(token, Upload([2], "seventh.bin", "application/octet-stream"), path: FilesPath);
        Check(seventh.Error(HttpStatusCode.TooManyRequests, "rate_limited") && seventh.RetryAfter is not null && rig.Backend.Threads.ListFiles().Count == 1, "the seventh in a minute: " + seventh);
        // Files refused for want of space count too, so a command that keeps trying adds at most the reports' worth of
        // lines.
        rig.Clock.Now += TimeSpan.FromMinutes(2);
        rig.Backend.Threads.FilesLimit = 1;
        for (var i = 0; i < 6; i++)
            Check((await door.PostAsync(token, Upload([3, 4], $"big{i}.bin", "application/octet-stream"), path: FilesPath)).Error(HttpStatusCode.InsufficientStorage, "space_full"), $"refused {i}");
        Check((await door.PostAsync(token, Upload([3, 4], "big6.bin", "application/octet-stream"), path: FilesPath)).Error(HttpStatusCode.TooManyRequests, "rate_limited"),
            "the seventh refused file in a minute is limited");
        Check((await rig.MessagesAsync()).Count(m => m.Text?.StartsWith("The space for Hermes files is full", StringComparison.Ordinal) == true) == 6, "six lines, not seven");
        Console.WriteLine("PASS Hermes files: a file counts as one report against the reports' limits, and so does a file refused for want of space");
    }

    private static async Task FilePartialAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        var before = (await rig.MessagesAsync()).Count;
        try
        {
            await door.PostAsync(token, new Broken(), path: FilesPath);
            Check(false, "a body that broke off was answered");
        }
        catch (HttpRequestException) { }
        await Until(() => door.AllLogs().Contains("hermes report outcome=refused reason=", StringComparison.Ordinal), "the server giving up on the body");
        Check(Kept(rig).Length == 0 && rig.Backend.Threads.ListFiles().Count == 0 && (await rig.MessagesAsync()).Count == before, "a body that broke off keeps nothing");
        Check((await door.PostAsync(token, Upload([7, 7, 7], "after.bin", "application/octet-stream"), path: FilesPath)).Delivered, "and the next file is taken");
        Console.WriteLine("PASS Hermes files: an upload that breaks off keeps nothing, and the next is taken");
    }

    // The minimum rate, shortened: 64 KB a second over each second. Trickle and the slow reader move about 20 KB a
    // second.
    private static readonly TransferPace SlowPace = new(64 * 1024, TimeSpan.FromSeconds(1));

    // An upload that trickles in below the minimum rate is refused within the grace, however fast it started, so the
    // one place a file's bytes take is free for another profile's file.
    private static async Task FileSlowAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", null), new("default", "key-default")]);
        await using var door = await Door.StartAsync(rig);
        door.Host.FilePace = SlowPace;
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        var other = await rig.Backend.IssueReportTokenAsync("default");
        using var stop = new CancellationTokenSource();
        using var slow = door.Pinned();
        slow.Timeout = Timeout.InfiniteTimeSpan;
        var trickle = new Trickle(stop.Token);
        var sending = door.PostAsync(token, trickle, via: slow, path: FilesPath);
        await Within(trickle.Started.Task);
        Check((await Other()).Status == HttpStatusCode.ServiceUnavailable, "while it holds the place, another profile's file waits: 503");
        // A megabyte at once would buy 16 s of trickling if the rate were an average since the start.
        await Until(async () => (await Other()).Delivered, "another profile's file taken");
        Check(door.AllLogs().Contains("hermes report outcome=refused reason=too_slow", StringComparison.Ordinal), "the slow upload refused as too slow");
        // Ended by the server, before the sender gives up: with 400 too_slow, or, as this client still sending sees it
        // on Windows, the connection closed under it.
        try
        {
            var told = await Within(sending);
            Check(told.Error(HttpStatusCode.BadRequest, "too_slow"), "the slow upload told why: " + told);
        }
        catch (HttpRequestException) { }
        Check(!stop.IsCancellationRequested);
        stop.Cancel();
        Check(rig.Backend.Threads.ListFiles().Single().Name == "other.bin", "nothing kept of the slow one");
        Console.WriteLine("PASS Hermes files: an upload that falls below the minimum rate, even after a fast start, is refused 400 too_slow within the grace, and another profile's file is taken");

        Task<Answer> Other() => door.PostAsync(other, Upload([5, 6, 7], "other.bin", "application/octet-stream"), path: FilesPath);
    }

    // A file's body that sends a megabyte at once, then a kilobyte every 50 ms until stopped.
    private sealed class Trickle : HttpContent
    {
        private readonly CancellationToken stop;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Trickle(CancellationToken stop)
        {
            this.stop = stop;
            Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=slow");
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes("--slow\r\nContent-Disposition: form-data; name=\"file\"; filename=\"slow.bin\"\r\n\r\n"), stop);
            await stream.WriteAsync(new byte[1 << 20], stop);
            await stream.FlushAsync(stop);
            Started.TrySetResult();
            var piece = new byte[1024];
            while (true)
            {
                await Task.Delay(50, stop);
                await stream.WriteAsync(piece, stop);
                await stream.FlushAsync(stop);
            }
        }

        protected override bool TryComputeLength(out long length) { length = 50 << 20; return true; }
    }

    private static async Task FileIdempotencyAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        var first = await door.PostAsync(token, Upload([1, 2, 3], "same.bin", "application/octet-stream", "words"), Key("job-7"), path: FilesPath);
        var again = await door.PostAsync(token, Upload([1, 2, 3], "same.bin", "application/octet-stream", "words"), Key("job-7"), path: FilesPath);
        Check(first.Delivered && again.Status == HttpStatusCode.OK && again.Field("status") == "duplicate" && again.Field("id") == first.Field("id"), "the same file again with its key: " + again);
        var changed = await door.PostAsync(token, Upload([1, 2, 4], "same.bin", "application/octet-stream", "words"), Key("job-7"), path: FilesPath);
        Check(changed.Error(HttpStatusCode.Conflict, "key_reused"), "another file with the key: " + changed);
        Check(rig.Backend.Threads.ListFiles().Count == 1 && Kept(rig).Length == 1, "kept once");
        Console.WriteLine("PASS Hermes files: the same file with the same key is one report, another file with it is refused, and only one copy is kept");
    }

    // A server whose index is gone (or never was) and whose picture was sent without a file name: the start builds
    // the index from the threads, names the picture by when it was sent, and it still reads.
    private static async Task FileIndexRebuiltAsync()
    {
        await using var rig = await Rig.StartAsync();
        var png = new byte[] { 0x89, 0x50, 0x4e, 0x47, 5 };
        await rig.Backend.SendAsync(Chat, new AttachmentFile("p.png", "image/png", png.Length, _ => Task.FromResult<Stream>(new MemoryStream(png))), caption: "what is this");
        await Until(() => rig.Hermes.Turns == 1, "the turn");
        var id = rig.Backend.Threads.ListFiles().Single().Id;
        var thread = Path.Combine(rig.Root, "threads", "mltest.protected");
        static byte[] Xor(byte[] bytes) => [.. bytes.Select(b => (byte)(b ^ 0x5a))];
        await rig.RestartAsync(() =>
        {
            File.Delete(Path.Combine(rig.Root, "files.protected"));
            var old = Encoding.UTF8.GetString(Xor(File.ReadAllBytes(thread))).Replace(",\"name\":\"p.png\"", "", StringComparison.Ordinal);
            File.WriteAllBytes(thread, Xor(Encoding.UTF8.GetBytes(old)));
            return Task.CompletedTask;
        });
        var picture = (await rig.MessagesAsync()).Single(m => m.IsOutgoing && m.Type == "img").Attachments.Single();
        Check((await rig.Backend.ReadImageAsync(picture)).SequenceEqual(png), "the picture reads as before");
        var listed = rig.Backend.Threads.ListFiles().Single();
        Check(listed is { FromHermes: false, Profile: "mltest", MimeType: "image/png" } && listed.Id == id && listed.Size == png.Length && listed.Name.StartsWith("picture-", StringComparison.Ordinal)
            && listed.Name.EndsWith(".png", StringComparison.Ordinal), "listed, named by when it was sent: " + listed);
        Check(rig.AllLogs().Contains("hermes files loaded files=1 bytes=5 built=1 adopted=1 forgotten=0 swept=0", StringComparison.Ordinal), rig.AllLogs());
        Console.WriteLine("PASS Hermes files: with no index, a start lists and counts the threads' files, an unnamed picture named by when it was sent, and they still read back");
    }

    // A body that claims a length and sends none of it: the server must answer from the length alone.
    private sealed class Claimed : HttpContent
    {
        public Claimed(long length) { this.length = length; Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=x"); }
        private readonly long length;
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;
        protected override bool TryComputeLength(out long size) { size = length; return true; }
        protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken) { }
    }

    // A form whose file part breaks off part way: the connection fails under it.
    private sealed class Broken : HttpContent
    {
        public Broken() => Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=cut");
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes("--cut\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.bin\"\r\n\r\n" + new string('a', 4096)));
            await stream.FlushAsync();
            throw new IOException("broken off");
        }
        protected override bool TryComputeLength(out long length) { length = 1 << 20; return true; }
    }
}
