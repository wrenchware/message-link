using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MessageLink.App.Services.Hermes;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server.Network;

// The server page's Hermes files: a place of its own under Hermes in the side list, a table of every Hermes file both
// ways, newest first, sortable by its columns and filtered by kind, assistant, sender and name, 50 at a time; Download
// (never rendered on the page's origin), Details, and Delete of one or several (the message stays and says the file was
// deleted, on every client); the space bar and its limit, all through the one file store.
internal static partial class HermesReportChecks
{
    private static async Task FileLibraryAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig, page: true);
        door.PageClock.Now += PairingCodes.LongestWait;
        var (signed, _) = await PostFormAsync(door, "/login", new() { ["password"] = Password }, null);
        var cookie = CookieOf(signed) ?? throw new Exception("No cookie: " + signed.StatusCode);
        var (_, home) = await GetAsync(door, "/", cookie);
        var form = Regex.Match(home, "name=\"form\" value=\"([^\"]+)\"").Groups[1].Value;
        var token = await rig.Backend.IssueReportTokenAsync("mltest");

        // Two files from Hermes, then a picture from the person, a second apart.
        Check((await door.PostAsync(token, Upload(Encoding.ASCII.GetBytes("%PDF-1.4 the weekly report"), "weekly.pdf", "application/pdf"), path: FilesPath)).Delivered);
        rig.Clock.Now += TimeSpan.FromSeconds(1);
        var html = Encoding.ASCII.GetBytes("<html><script>alert(1)</script></html>");
        Check((await door.PostAsync(token, Upload(html, "page.html", "text/html"), path: FilesPath)).Delivered);
        rig.Clock.Now += TimeSpan.FromSeconds(1);
        var png = new byte[] { 0x89, 0x50, 0x4e, 0x47, 1 };
        await rig.Backend.SendAsync(Chat, new AttachmentFile("mine.png", "image/png", png.Length, _ => Task.FromResult<Stream>(new MemoryStream(png))));
        await Until(() => rig.Hermes.Turns == 1, "the picture's turn");

        var files = rig.Backend.Threads.ListFiles();
        var (mineId, pageId, weeklyId) = (files.Single(f => f.Name == "mine.png").Id, files.Single(f => f.Name == "page.html").Id, files.Single(f => f.Name == "weekly.pdf").Id);
        async Task<string> FilesAsync(string query = "") => WebUtility.HtmlDecode((await GetAsync(door, ServerPage.FilesPath + query, cookie)).Body);
        // The files' ids in the order the table lists them.
        static string[] Listed(string html) => [.. Regex.Matches(html, "<div class=\"frow\" id=\"file-([0-9a-f]+)\"").Select(m => m.Groups[1].Value)];
        string[] Names(string html) => [.. Listed(html).Select(id => rig.Backend.Threads.ListFiles().Single(f => f.Id == id).Name)];

        // The Assistants page keeps one line about files, leading to their own place; the side list has Hermes's two
        // places, after Server and before Help.
        var assistants = WebUtility.HtmlDecode((await GetAsync(door, "/manage/hermes", cookie)).Body);
        Check(assistants.Contains("href=\"/manage/hermes/files\" aria-label=\"Hermes files\"><div class=\"g\">Files<small>3 files · 1 KB of 2.0 GB used</small>", StringComparison.Ordinal)
            && !assistants.Contains("Space for files", StringComparison.Ordinal) && !assistants.Contains(ServerPage.FilesDownloadPath, StringComparison.Ordinal), "the Assistants page's one line about files");
        Check(Regex.IsMatch(assistants, "<p class=\"grp\">Hermes</p><a href=\"/manage/hermes\" class=\"here\" aria-current=\"page\">.*?<span>Assistants</span></a>"
            + "<a href=\"/manage/hermes/files\">.*?<span>Files</span></a><p class=\"grp\">Help</p>") && assistants.Contains("<title>Message Link Server › Hermes assistants</title>", StringComparison.Ordinal),
            "the side list's Hermes group, Assistants lit there");

        var raw = (await GetAsync(door, ServerPage.FilesPath, cookie)).Body;
        // MESSAGELINK_PAGE_DUMP=<folder> keeps the page with its files, as a browser got it, to look at.
        if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dump) File.WriteAllText(Path.Combine(dump, "hermes-files.html"), raw);
        var card = WebUtility.HtmlDecode(raw);
        Check(card.Contains("<title>Message Link Server › Hermes files</title>", StringComparison.Ordinal) && card.Contains("<span class=\"here\">Hermes files</span>", StringComparison.Ordinal)
            && card.Contains("<a href=\"/manage/hermes/files\" class=\"here\" aria-current=\"page\">", StringComparison.Ordinal) && !card.Contains("http-equiv=\"refresh\"", StringComparison.Ordinal),
            "its own place, named in full, never reloading by itself");
        Check(Listed(card).SequenceEqual([mineId, pageId, weeklyId]), "every file, newest first: " + string.Join(",", Names(card)));
        Check(card.Contains("<span class=\"fc\">Mltest</span><span class=\"fc\">You</span>", StringComparison.Ordinal) && card.Contains("<span class=\"fc\">Mltest</span><span class=\"fc\">Hermes</span>", StringComparison.Ordinal)
            && card.Contains("mine.png<small>Mltest · You · ", StringComparison.Ordinal) && card.Contains("weekly.pdf<small>Mltest · Hermes · ", StringComparison.Ordinal),
            "each with its assistant and who sent it, in columns and folded under the name");
        Check(card.Contains("Space for files<small>3 files · 1 KB of 2.0 GB used</small>", StringComparison.Ordinal) && card.Contains(ServerPage.FilesLimitPath, StringComparison.Ordinal), "the space bar and its limit");
        Check(card.Contains("<script>" + ServerPage.FilesScript + "</script>", StringComparison.Ordinal) && card.Contains("data-count=\"3\"", StringComparison.Ordinal)
            && card.Contains("data-rest=\"\"", StringComparison.Ordinal) && !card.Contains("Show more", StringComparison.Ordinal), "its script, and every file on the page");

        // A column's name sorts by it, and again the other way; an address it doesn't know is the default.
        Check(card.Contains("href=\"/manage/hermes/files?sort=name-asc\" aria-label=\"Sort by Name\">Name</a>", StringComparison.Ordinal)
            && card.Contains("href=\"/manage/hermes/files?sort=date-asc\" aria-current=\"true\" aria-label=\"Sort by Date\">Date<span aria-hidden=\"true\"> ↓</span></a>", StringComparison.Ordinal),
            "the headers sort");
        var byName = await FilesAsync("?sort=name-desc");
        Check(Names(byName).SequenceEqual(["weekly.pdf", "page.html", "mine.png"]) && byName.Contains("href=\"/manage/hermes/files?sort=name-asc\" aria-current=\"true\"", StringComparison.Ordinal),
            "by name, Z to A, and its header reverses it");
        Check(Names(await FilesAsync("?sort=size-desc")).SequenceEqual(["page.html", "weekly.pdf", "mine.png"]) && Names(await FilesAsync("?sort=date-asc")).SequenceEqual(["weekly.pdf", "page.html", "mine.png"]),
            "by size and oldest first");
        Check(Listed(await FilesAsync("?sort=bogus&type=bogus&from=x&shown=-3")).SequenceEqual([mineId, pageId, weeklyId])
            && Listed(await FilesAsync("?sort=date-typo")).SequenceEqual([mineId, pageId, weeklyId]), "an unknown address is the default list");
        Check(HermesFileQuery.Parse(name => name == "shown" ? "100000" : "").CanShowMore == false && HermesFileQuery.Parse(name => name == "shown" ? "999999" : "").Shown == 100_000
            && HermesFileQuery.Default.CanShowMore, "Show more stops at its cap");

        // The filters: kinds from the stored type, the assistant, who sent it and words in the name.
        var pictures = await FilesAsync("?type=pictures");
        Check(Names(pictures).SequenceEqual(["mine.png"]) && pictures.Contains("<a href=\"/manage/hermes/files?type=pictures\" aria-current=\"true\">Pictures</a>", StringComparison.Ordinal)
            && pictures.Contains("<a href=\"/manage/hermes/files\">All</a>", StringComparison.Ordinal), "pictures, with All to go back");
        Check(Names(await FilesAsync("?type=documents")).SequenceEqual(["page.html", "weekly.pdf"]), "documents");
        Check(HermesFileQuery.KindOf("audio/mpeg") == HermesFileKind.Audio && HermesFileQuery.KindOf("IMAGE/PNG; q=1") == HermesFileKind.Picture
            && HermesFileQuery.KindOf("application/vnd.openxmlformats-officedocument.wordprocessingml.document") == HermesFileKind.Document
            && HermesFileQuery.KindOf("application/vnd.ms-excel") == HermesFileKind.Document && HermesFileQuery.KindOf("video/mp4") == HermesFileKind.Other
            && HermesFileQuery.KindOf("application/zip") == HermesFileKind.Other && HermesFileQuery.KindOf("") == HermesFileKind.Other, "each kind from its stored type");
        var audio = await FilesAsync("?type=audio&sort=size-asc");
        Check(Listed(audio).Length == 0 && audio.Contains("No matching files", StringComparison.Ordinal) && audio.Contains("<a href=\"/manage/hermes/files?sort=size-asc\">Clear filters</a>", StringComparison.Ordinal),
            "no audio, and Clear filters keeps the sort");
        // Its filters' lists still send themselves on an empty result, which carries the script too.
        Check(audio.Contains("<script>" + ServerPage.FilesScript + "</script>", StringComparison.Ordinal), "the script on an empty result");
        Check(Names(await FilesAsync("?from=hermes")).SequenceEqual(["page.html", "weekly.pdf"]) && Names(await FilesAsync("?from=you")).SequenceEqual(["mine.png"]), "who sent it");
        Check(Names(await FilesAsync("?q=WEEK")).SequenceEqual(["weekly.pdf"]) && Names(await FilesAsync("?assistant=mltest")).Length == 3, "words in the name, and the assistant");
        var someone = await FilesAsync("?assistant=someone");
        Check(Listed(someone).Length == 0 && someone.Contains("<option value=\"someone\" selected>", StringComparison.Ordinal), "another assistant's, still chosen");

        // A row's menu: Download, Select, Details, then Delete…; Details opens below the row.
        Check(card.Contains("<a class=\"item\" href=\"" + ServerPage.FilesDownloadPath + "?id=" + weeklyId + "\" download>Download</a><button type=\"button\" class=\"item\" data-files=\"select\" data-id=\"" + weeklyId
            + "\">Select</button><a class=\"item\" href=\"/manage/hermes/files?open=" + weeklyId + "#details-" + weeklyId + "\">Details</a><hr><a class=\"item danger\" href=\"" + ServerPage.FilesDeletePath + "?id=" + weeklyId + "\">Delete…</a>",
            StringComparison.Ordinal), "a row's menu");
        var details = await FilesAsync("?open=" + weeklyId);
        Check(details.Contains("<div class=\"fdet\" id=\"details-" + weeklyId + "\"><dl><dt>Name</dt><dd>weekly.pdf</dd><dt>Type</dt><dd>application/pdf</dd><dt>Date</dt><dd>", StringComparison.Ordinal)
            && details.Contains("<dt>Assistant</dt><dd>Mltest</dd><dt>Size</dt><dd>1 KB (26 bytes)</dd></dl>", StringComparison.Ordinal) && Regex.Matches(details, "class=\"fdet\"").Count == 1,
            "its details, below it alone");

        // Download: always as a file, whatever it is, so nothing Hermes sent runs on the page's origin.
        var pageFile = rig.Backend.Threads.ListFiles().Single(f => f.Name == "page.html");
        var (download, downloaded) = await GetAsync(door, ServerPage.FilesDownloadPath + "?id=" + pageFile.Id, cookie);
        Check(download.StatusCode == HttpStatusCode.OK && download.Content.Headers.ContentType?.MediaType == "application/octet-stream"
            && download.Content.Headers.ContentDisposition is { DispositionType: "attachment" } disposition && disposition.FileName?.Trim('"') == "page.html"
            && download.Headers.TryGetValues("X-Content-Type-Options", out var sniff) && sniff.Single() == "nosniff"
            && download.Headers.TryGetValues("Content-Security-Policy", out var csp) && csp.Single().StartsWith("sandbox", StringComparison.Ordinal)
            && downloaded == Encoding.ASCII.GetString(html), "a download, never rendered: " + download.Content.Headers);
        Check((await GetAsync(door, ServerPage.FilesDownloadPath + "?id=" + pageFile.Id, null)).Response.StatusCode == HttpStatusCode.SeeOther, "not without a sign-in");

        // Delete asks once, then the file goes and its message says so, on every client (a message update). Asking is
        // an address (a row's menu); only a form deletes.
        var weeklyFile = rig.Backend.Threads.ListFiles().Single(f => f.Name == "weekly.pdf");
        var (ask, askBody) = await GetAsync(door, ServerPage.FilesDeletePath + "?id=" + weeklyFile.Id + "&type=documents&sure=yes", cookie);
        Check(ask.StatusCode == HttpStatusCode.OK && askBody.Contains("Delete weekly.pdf?", StringComparison.Ordinal) && askBody.Contains("<input type=\"hidden\" name=\"type\" value=\"documents\">", StringComparison.Ordinal)
            && askBody.Contains("href=\"/manage/hermes/files?type=documents\">Cancel</a>", StringComparison.Ordinal) && rig.Backend.Threads.FindFile(weeklyFile.Id) is not null, "Delete asks first, even when an address says sure");
        rig.Events.Clear();
        var (deleted, _) = await PostFormAsync(door, ServerPage.FilesDeletePath, new() { ["form"] = form, ["id"] = weeklyFile.Id, ["sure"] = "yes", ["type"] = "documents" }, cookie);
        Check(deleted.StatusCode == HttpStatusCode.SeeOther && deleted.Headers.Location?.OriginalString == "/manage/hermes/files?type=documents&done=file_deleted", "deleted, back to the list as it was");
        Check(rig.Backend.Threads.FindFile(weeklyFile.Id) is null && !Kept(rig).Any(path => path.Contains(weeklyFile.Id, StringComparison.Ordinal))
            && rig.Backend.Threads.FilesUsage.Used == html.Length + png.Length, "its bytes gone and the space freed");
        var message = (await rig.MessagesAsync()).Single(m => m.Attachments.Any(a => a.Name == "weekly.pdf"));
        Check(message.Attachments.Single() is { Type: "file", Availability: AttachmentAvailability.Deleted, Id: null, SourceUrl: null, MimeType: null, Size: null } && message.Type == "file",
            "the message stays, its file's card saying deleted: " + System.Text.Json.JsonSerializer.Serialize(message.Attachments));
        Check(rig.Events.Any(e => e.Kind == RealtimeKind.MessageChanged && e.Ids!.Contains(message.Id)), "every client is told");
        // mlink: a caption keeps its words and still says the file under it was deleted.
        Check(MessageLink.Presentation.Services.ConsoleLineFormatter.Words(message with { Text = "the plan" }) == "the plan (File deleted)", "mlink with a caption");
        Check((await PostFormAsync(door, ServerPage.FilesDeletePath, new() { ["form"] = form, ["id"] = weeklyFile.Id, ["sure"] = "yes" }, cookie)).Response.Headers.Location?
            .ToString().Contains("done=file_gone", StringComparison.Ordinal) == true, "deleting it again says it's gone");
        Check((await PostFormAsync(door, ServerPage.FilesDeletePath, new() { ["form"] = form, ["id"] = pageFile.Id, ["sure"] = "yes" }, null)).Response.StatusCode == HttpStatusCode.Forbidden
            && rig.Backend.Threads.FindFile(pageFile.Id) is not null, "not without a sign-in");

        // Several at once (the selection, every file a filter matches): asked once naming exactly those, then deleted,
        // each message saying so.
        await using (var keeping = rig.Backend.Threads.Keep("mltest"))
        {
            var bulk = new List<HermesFile>();
            for (var i = 0; i < 52; i++) bulk.Add((await keeping.AddAsync($"bulk-{i:00}.txt", "text/plain", true, [(byte)i]))!);
            await rig.Backend.Threads.ChangeAsync("mltest", thread => thread with
            {
                Messages = [.. thread.Messages, .. bulk.Select((file, i) => new HermesStoredMessage("hermes:mltest:bulk" + i, rig.Clock.Now, false, null, State: HermesMessageState.Done,
                    Files: [new(file.Id, file.MimeType, file.Size, Name: file.Name)]))],
            });
            var firstRaw = (await GetAsync(door, ServerPage.FilesPath + "?q=bulk", cookie)).Body;
            if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dumpMany) File.WriteAllText(Path.Combine(dumpMany, "hermes-files-many.html"), firstRaw);
            var first = WebUtility.HtmlDecode(firstRaw);
            var rest = Regex.Match(first, "data-rest=\"([^\"]*)\"").Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Check(Listed(first).Length == HermesFileQuery.Page && rest.Length == 2 && first.Contains("data-count=\"52\"", StringComparison.Ordinal)
                && first.Contains("<a class=\"fmore\" href=\"/manage/hermes/files?q=bulk&shown=100#file-" + rest[0] + "\">Show more</a>", StringComparison.Ordinal),
                "50 at a time, the rest named for selecting them all");
            var more = await FilesAsync("?q=bulk&shown=100");
            Check(Listed(more).Length == 52 && !more.Contains("Show more", StringComparison.Ordinal) && Listed(more).Take(50).SequenceEqual(Listed(first)), "Show more adds the next ones after them");
            var ids = Listed(first).Concat(rest).ToArray();
            // The selection is one field of ids, so a selection past ASP.NET's 1,024 form values is still read: ids it
            // doesn't keep are left out.
            var unknown = Enumerable.Range(0, 1100).Select(i => i.ToString("x32", System.Globalization.CultureInfo.InvariantCulture));
            var (askAll, askAllBody) = await PostFieldsAsync(door, ServerPage.FilesDeletePath, [new("form", form), new("q", "bulk"), new("ids", string.Join(' ', unknown.Concat(ids)))], cookie);
            Check(askAll.StatusCode == HttpStatusCode.OK && askAllBody.Contains("<h2>Delete 52 files?</h2><p>Their messages stay and say the file was deleted.</p>", StringComparison.Ordinal)
                && Regex.Match(askAllBody, "name=\"ids\" value=\"([^\"]*)\"").Groups[1].Value.Split(' ').Order(StringComparer.Ordinal).SequenceEqual(ids.Order(StringComparer.Ordinal))
                && rig.Backend.Threads.ListFiles().Count == 54, "asked once for all of them, naming exactly those: " + askAll.StatusCode);
            var (allGone, _) = await PostFieldsAsync(door, ServerPage.FilesDeletePath,
                [new("form", form), new("q", "bulk"), new("sure", "yes"), new("ids", string.Join(' ', ids))], cookie);
            var bulkIds = bulk.Select(f => f.Id).ToHashSet();
            Check(allGone.Headers.Location?.OriginalString == "/manage/hermes/files?q=bulk&done=file_deleted" && rig.Backend.Threads.ListFiles().Count == 2, "every one deleted: " + allGone.Headers.Location);
            var bulkMessages = (await rig.MessagesAsync()).Where(m => m.Attachments.Any(a => a.Name?.StartsWith("bulk-", StringComparison.Ordinal) == true)).ToArray();
            // A page of the conversation holds the newest 50 of them.
            Check(bulkMessages.Length == 50 && bulkMessages.All(m => m.Attachments.Single().Availability == AttachmentAvailability.Deleted), "each message saying so: " + bulkMessages.Length);
            Check((await PostFieldsAsync(door, ServerPage.FilesDeletePath, [new("form", form), new("ids", ids[0] + " " + ids[1])], cookie)).Response.Headers.Location?.OriginalString
                == "/manage/hermes/files?done=files_gone", "those gone already are said to be gone");
            // Their messages go too, so the checks below find the earlier ones on the conversation's first page.
            await rig.Backend.Threads.ChangeAsync("mltest", thread => thread with { Messages = [.. thread.Messages.Where(m => !m.Id.StartsWith("hermes:mltest:bulk", StringComparison.Ordinal))] });
        }

        // The space limit, asked with the password again, saved with Hermes's settings; lower than what's used, it
        // refuses new files only.
        var (limitPage, limitBody) = await GetAsync(door, ServerPage.FilesLimitPath, cookie);
        Check(limitPage.StatusCode == HttpStatusCode.OK && limitBody.Contains("value=\"2\"", StringComparison.Ordinal), "the limit's form, at 2 GB");
        door.PageClock.Now += PairingCodes.LongestWait;
        var (wrong, _) = await PostFormAsync(door, ServerPage.FilesLimitPath, new() { ["form"] = form, ["limit"] = "0.5", ["password"] = "not it" }, cookie);
        Check(wrong.StatusCode == HttpStatusCode.Unauthorized && rig.Backend.Threads.FilesLimit == HermesThreadCommit.DefaultFilesLimit, "not without the password");
        door.PageClock.Now += PairingCodes.LongestWait;
        Check((await PostFormAsync(door, ServerPage.FilesLimitPath, new() { ["form"] = form, ["limit"] = "lots", ["password"] = Password }, cookie)).Response.StatusCode
            == HttpStatusCode.BadRequest, "a number of GB");
        door.PageClock.Now += PairingCodes.LongestWait;
        var (saved, _) = await PostFormAsync(door, ServerPage.FilesLimitPath, new() { ["form"] = form, ["limit"] = "0.5", ["password"] = Password }, cookie);
        Check(saved.StatusCode == HttpStatusCode.SeeOther && rig.Backend.Threads.FilesLimit == 1L << 29, "saved: " + saved.StatusCode);
        await rig.Backend.SetFilesLimitAsync(1);
        Check(rig.Backend.Threads.ListFiles().Count == 2, "lower than what's used, nothing is removed");
        Check((await door.PostAsync(token, Upload([1, 2], "more.bin", "application/octet-stream"), path: FilesPath)).Error(HttpStatusCode.InsufficientStorage, "space_full"), "new files are refused");
        await rig.Backend.SetFilesLimitAsync(1L << 29);

        Console.WriteLine("PASS Hermes files page: its own place under Hermes in the side list, named Hermes files, with one line on the Assistants page; a table of every file newest first with its assistant and who sent it, sorted by any column either way, filtered by kind, assistant, sender and name, 50 at a time; a row's menu and its details; Download is never rendered; Delete of one or several asks once, frees the space and leaves each message saying the file was deleted, told to every client; the limit takes the password and refuses new files only");

        // A limit that isn't a number is refused.
        door.PageClock.Now += PairingCodes.LongestWait;
        Check((await PostFormAsync(door, ServerPage.FilesLimitPath, new() { ["form"] = form, ["limit"] = "NaN", ["password"] = Password }, cookie)).Response.StatusCode
            == HttpStatusCode.BadRequest && rig.Backend.Threads.FilesLimit == 1L << 29, "NaN isn't a limit");

        // A file whose message isn't saved yet (a send or an upload under way) can't be listed or deleted from the
        // page; it counts in the space.
        var used = rig.Backend.Threads.FilesUsage.Used;
        await using (var keeping = rig.Backend.Threads.Keep("mltest"))
        {
            var staged = (await keeping.AddAsync("staged.bin", "application/octet-stream", true, [1, 2, 3]))!;
            Check(rig.Backend.Threads.ListFiles().All(f => f.Id != staged.Id) && (await rig.Backend.DeleteFilesAsync([staged.Id])).Gone == 1 && rig.Backend.Threads.FilesUsage.Used == used + 3,
                "a file in flight is counted, not listed or deletable");
            await rig.Backend.Threads.ChangeAsync("mltest", thread => thread with
            {
                Messages = [.. thread.Messages, new("hermes:mltest:staged", rig.Clock.Now, false, null, State: HermesMessageState.Done,
                    Files: [new(staged.Id, staged.MimeType, staged.Size, Name: staged.Name)])],
            });
            Check(rig.Backend.Threads.ListFiles().Any(f => f.Id == staged.Id), "listed once its message is saved");
            Check((await rig.Backend.DeleteFilesAsync([staged.Id])).Deleted == 1, "a listed file is deleted");
        }

        // A delete that can't remove the bytes (another process has them open) says so and keeps the file listed; once
        // they can go, it finishes.
        var held = rig.Backend.Threads.ListFiles().Single(f => f.Name == "page.html");
        var blob = Path.Combine(rig.Root, "media", held.Id + ".protected");
        var heldMessage = (await rig.MessagesAsync()).Single(m => m.Attachments.Any(a => a.Name == "page.html"));
        rig.Events.Clear();
        using (new FileStream(blob, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var (blocked, _) = await PostFormAsync(door, ServerPage.FilesDeletePath, new() { ["form"] = form, ["id"] = held.Id, ["sure"] = "yes" }, cookie);
            Check(blocked.Headers.Location?.ToString().Contains("done=file_delete_failed", StringComparison.Ordinal) == true && rig.Backend.Threads.FindFile(held.Id) is not null,
                "a delete that couldn't remove the bytes says so, the file still listed");
        }
        await Until(() => rig.Events.Any(e => e.Kind == RealtimeKind.MessageChanged && e.Ids!.Contains(heldMessage.Id)), "its message, already saved as deleted, told to every client");
        Check((await rig.Backend.DeleteFilesAsync([held.Id])).Deleted == 1 && !File.Exists(blob), "then it finishes");

        // A removed assistant's file deleted, then the assistant added again: the message it brings back says the file
        // was deleted.
        var mineFile = rig.Backend.Threads.ListFiles().Single(f => f.Name == "mine.png");
        await rig.Backend.ConfigureAsync(null, []);
        Check((await rig.Backend.DeleteFilesAsync([mineFile.Id])).Deleted == 1, "a removed assistant's file is deleted");
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one")]);
        Check((await rig.MessagesAsync()).Single(m => m.IsOutgoing && m.Attachments.Count == 1).Attachments.Single().Availability == AttachmentAvailability.Deleted,
            "added again, its message says the file was deleted");
        // A restart keeps all of it, after the assistants were edited too: the limit, the (now empty) list, and the
        // deleted files' cards. Last, as the page's door keeps the backend it started with.
        await rig.RestartAsync();
        Check(rig.Backend.Threads.FilesLimit == 1L << 29 && rig.Backend.Threads.ListFiles().Count == 0
            && (await rig.MessagesAsync()).Single(m => m.Id == message.Id).Attachments.Single().Availability == AttachmentAvailability.Deleted, "after editing the assistants and a restart");
        Console.WriteLine("PASS Hermes file library: a filter always offers All; a limit must be a number; a file in flight isn't listed or deletable; a delete that can't remove the bytes says so and can finish later; a removed assistant's deleted file stays deleted when it is added again");
    }
}
