using System.Net;
using System.Text.Json.Nodes;
using MessageLink.App.Services.Hermes;
using MessageLink.Core.Services;

// Files the person sends Hermes: any file up to 100 MB. A picture Hermes's model sees goes in the turn as a picture;
// every other file is kept on the server and the turn names it with the command that fetches it,
// GET /v1/reports/files/<id> with the profile's own report token.
internal static partial class HermesReportChecks
{
    private static AttachmentFile Attachment(string name, string type, byte[] bytes, bool voice = false, long? length = null) =>
        new(name, type, length ?? bytes.Length, _ => Task.FromResult<Stream>(new MemoryStream(bytes)), IsVoiceNote: voice);

    private static async Task SentFilesAsync()
    {
        await SentPermissionAsync();
        await SentTurnAsync();
        await SentFetchAsync();
        await SentFetchStallsAsync();
        await SentFetchSlowAsync();
    }

    // Any file, while reports are on: a file other than a picture reaches Hermes only through them.
    private static async Task SentPermissionAsync()
    {
        await using var rig = await Rig.StartAsync();
        var pdf = Attachment("a.pdf", "application/pdf", new byte[10]);
        var png = Attachment("p.png", "image/png", [0x89, 0x50, 0x4e, 0x47]);
        var off = await rig.Backend.GetFilePermissionAsync(Chat, pdf);
        Check(!off.Allowed && off.Reason == HermesBackend.NeedsReports, "a file other than a picture needs reports on: " + off.Reason);
        Check((await rig.Backend.GetFilePermissionAsync(Chat, png)).Allowed, "a picture goes without them");
        var big = Attachment("big.png", "image/png", [1], length: HermesBackend.MaxImageBytes + 1);
        Check((await rig.Backend.GetFilePermissionAsync(Chat, big)).Reason == HermesBackend.NeedsReports, "a picture over 20 MB goes as a file, so it needs them too");
        try { await rig.Backend.SendAsync(Chat, pdf); Check(false, "a file was sent without reports"); }
        catch (SendException refused) { Check(refused.Message == HermesBackend.NeedsReports, "and the send is refused the same way"); }
        // Stated small, read large: judged again by what was read.
        try { await rig.Backend.SendAsync(Chat, Attachment("p.png", "image/png", new byte[HermesBackend.MaxImageBytes + 1], length: 4)); Check(false, "a large picture went as one"); }
        catch (SendException refused) { Check(refused.Message == HermesBackend.NeedsReports, "a picture larger than it said is judged by its bytes"); }
        Check(rig.Backend.Threads.ListFiles().Count == 0 && rig.Hermes.Turns == 0, "nothing kept or sent");
        await rig.Backend.IssueReportTokenAsync("mltest");
        Check((await rig.Backend.GetFilePermissionAsync(Chat, pdf)).Allowed && (await rig.Backend.GetFilePermissionAsync(Chat, big)).Allowed, "with reports on, any file");
        var tooLarge = await rig.Backend.GetFilePermissionAsync(Chat, Attachment("x.bin", "application/octet-stream", [1], length: AgentReportRules.MaxFileBytes + 1));
        Check(!tooLarge.Allowed && tooLarge.Reason == "That file is too large for Hermes.", "up to 100 MB");
        var voice = await rig.Backend.GetFilePermissionAsync(Chat, Attachment("v.m4a", "audio/mp4", [1], voice: true));
        Check(!voice.Allowed && voice.Reason == "Hermes can't take voice messages.", "a voice message isn't a file to send");
        Console.WriteLine("PASS Hermes files to Hermes: any file up to 100 MB, a voice message aside; one that isn't a picture Hermes sees (another type, or over 20 MB) needs reports on, judged again by the bytes read");
    }

    // The turn: the caption, then a fixed line naming each file with its command; a picture beside it still goes as a
    // picture, and isn't named.
    private static async Task SentTurnAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Backend.IssueReportTokenAsync("mltest");
        var doc = "# Notes\n\nsecret words"u8.ToArray();
        await rig.Backend.SendAsync(Chat, Attachment("notes & draft.md", "text/markdown", doc), caption: "what does it say");
        await Until(() => rig.Hermes.Turns == 1, "the turn");
        var file = rig.Backend.Threads.ListFiles().Single();
        var input = JsonNode.Parse(rig.Hermes.Starts[^1].Body)!["input"]!;
        var lead = "what does it say\n\n" + HermesBackend.FilesLead + "\n";
        var prompt = input.GetValueKind() == System.Text.Json.JsonValueKind.String ? input.GetValue<string>() : "";
        Check(prompt.StartsWith(lead, StringComparison.Ordinal) && !prompt[lead.Length..].Contains('\n') && !prompt[lead.Length..].Contains('&'),
            "plain text: the caption, the lead, one JSON line escaped by the default encoder: " + input.ToJsonString());
        var item = JsonNode.Parse(prompt[lead.Length..])!.AsArray().Single()!.AsObject();
        Check(item.Count == 4 && item["name"]!.GetValue<string>() == "notes & draft.md" && item["type"]!.GetValue<string>() == "text/markdown"
            && item["bytes"]!.GetValue<long>() == doc.Length && item["command"]!.GetValue<string>() == "ml-report --get " + file.Id, "name, type, bytes and the command");
        Check(!input.GetValue<string>().Contains("secret words", StringComparison.Ordinal), "never the file's bytes");
        var sent = (await rig.MessagesAsync()).Last(m => m.IsOutgoing);
        Check(sent.Text == "what does it say" && sent.Attachments.Single() is { Type: "file" } card && card.Name == "notes & draft.md", "the thread keeps the caption, and the file's card");
        Check(file is { FromHermes: false, Name: "notes & draft.md", MimeType: "text/markdown" }, "listed as the person's");
        // With no words, the line alone.
        await rig.Backend.SendAsync(Chat, Attachment("data.csv", "text/csv", "a,b"u8.ToArray()));
        await Until(() => rig.Hermes.Turns == 2, "the second turn");
        Check(JsonNode.Parse(rig.Hermes.Starts[^1].Body)!["input"]!.GetValue<string>().StartsWith(HermesBackend.FilesLead + "\n", StringComparison.Ordinal), "a file with no caption: the line alone");
        // A picture goes as one, and isn't named.
        await rig.Backend.SendAsync(Chat, Attachment("p.png", "image/png", [0x89, 0x50, 0x4e, 0x47]), caption: "and this");
        await Until(() => rig.Hermes.Turns == 3, "the third turn");
        var parts = JsonNode.Parse(rig.Hermes.Starts[^1].Body)!["input"]![0]!["content"]!.AsArray();
        Check(parts.Count == 2 && parts[0]!["text"]!.GetValue<string>() == "and this" && parts[1]!["image_url"] is not null, "a picture: the caption and the picture, no line");
        Check(!rig.AllLogs().Contains("notes", StringComparison.Ordinal) && !rig.AllLogs().Contains("data.csv", StringComparison.Ordinal), "no file name in the log");
        Console.WriteLine("PASS Hermes files to Hermes: a file that isn't a picture goes as a fixed line after the caption, one JSON line of name, type, bytes and the ml-report --get command, never its bytes; a picture still goes as one");
    }

    // GET /v1/reports/files/<id>: the profile's own token, and only a file the person sent it; anything else is the
    // reports' bare 404.
    private static async Task SentFetchAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", null), new("default", "key-default")]);
        await using var door = await Door.StartAsync(rig);
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        var other = await rig.Backend.IssueReportTokenAsync("default");
        var bytes = new byte[300_000];
        Random.Shared.NextBytes(bytes);
        await rig.Backend.SendAsync(Chat, Attachment("résumé.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", bytes));
        await Until(() => rig.Hermes.Turns == 1, "the turn");
        var mine = rig.Backend.Threads.ListFiles().Single();
        using (var request = new HttpRequestMessage(HttpMethod.Get, FilesPath + "/" + mine.Id))
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            using var response = await door.Client.SendAsync(request);
            var got = await response.Content.ReadAsByteArrayAsync();
            Check(response.StatusCode == HttpStatusCode.OK && got.AsSpan().SequenceEqual(bytes) && response.Content.Headers.ContentLength == bytes.Length, "the file's bytes, with their length");
            Check(response.Content.Headers.ContentType?.MediaType == "application/octet-stream" && response.Content.Headers.ContentDisposition?.FileNameStar == "résumé.docx"
                && response.Headers.CacheControl?.NoStore == true && response.Headers.GetValues("X-Content-Type-Options").Single() == "nosniff", "named, as bytes, kept nowhere");
        }
        Check(rig.AllLogs().Contains($"hermes report fetch outcome=sent file={HermesBackend.Tag(mine.Id)} tag=", StringComparison.Ordinal) && !rig.AllLogs().Contains("résumé", StringComparison.Ordinal),
            "the fetch logged by tags");
        Task<Answer> Get(string? with, string path) => door.SendAsync(HttpMethod.Get, path, with);
        Check((await Get(other, FilesPath + "/" + mine.Id)).Refused, "another profile's token: 404");
        Check((await Get(null, FilesPath + "/" + mine.Id)).Refused && (await Get("mlr1_" + new string('A', 43), FilesPath + "/" + mine.Id)).Refused, "no token, or an unknown one: 404");
        Check((await door.SendAsync(HttpMethod.Post, FilesPath + "/" + mine.Id, token, Text("x"))).Refused, "only GET");
        Check((await Get(token, FilesPath + "/" + mine.Id.ToUpperInvariant())).Refused && (await Get(token, FilesPath + "/" + mine.Id[..31])).Refused
            && (await Get(token, FilesPath + "/" + mine.Id + "/x")).Refused && (await Get(token, FilesPath + "/" + new string('0', 32))).Refused, "an id it doesn't hold: 404");
        Check((await Get(token, FilesPath + "/" + mine.Id + "?x=1")).Refused, "a query: 404");
        // A file Hermes sent is already Hermes's, and isn't fetched back.
        Check((await door.PostAsync(token, Upload([1, 2, 3], "from-hermes.txt", "text/plain"), path: FilesPath)).Delivered);
        var theirs = rig.Backend.Threads.ListFiles().Single(f => f.FromHermes);
        Check((await Get(token, FilesPath + "/" + theirs.Id)).Refused, "a file Hermes sent: 404");
        // Deleted on the server's page: gone.
        Check((await rig.Backend.DeleteFilesAsync([mine.Id])).Deleted == 1);
        Check((await Get(token, FilesPath + "/" + mine.Id)).Refused, "a deleted file: 404");
        Check(rig.AllLogs().Contains($"hermes report fetch outcome=missing file={HermesBackend.Tag(mine.Id)}", StringComparison.Ordinal), "a refused fetch logged too");
        Console.WriteLine("PASS Hermes files to Hermes: GET /v1/reports/files/<id> answers a file the person sent with its bytes, length and name, to that profile's own token only; another profile's token, a file Hermes sent, a deleted file, any other id, method or query is the reports' bare 404; each fetch logged by tags");
    }

    // A reader that stops reading is cut off at the transfer limit, so the one place a file takes in memory is free
    // again.
    private static async Task SentFetchStallsAsync()
    {
        await using var rig = await Rig.StartAsync();
        await using var door = await Door.StartAsync(rig);
        door.Host.FileReadLimit = TimeSpan.FromMilliseconds(400);
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        var big = new byte[40 * 1024 * 1024];
        await rig.Backend.SendAsync(Chat, Attachment("big.bin", "application/octet-stream", big));
        await rig.Backend.SendAsync(Chat, Attachment("small.txt", "text/plain", [1, 2, 3]));
        await Until(() => rig.Hermes.Turns == 2, "the turns");
        var (large, small) = (rig.Backend.Threads.ListFiles().Single(f => f.Name == "big.bin"), rig.Backend.Threads.ListFiles().Single(f => f.Name == "small.txt"));
        using var stalled = new HttpRequestMessage(HttpMethod.Get, FilesPath + "/" + large.Id);
        stalled.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        using var reader = door.Pinned();
        reader.Timeout = TimeSpan.FromSeconds(10);
        using var response = await reader.SendAsync(stalled, HttpCompletionOption.ResponseHeadersRead);
        Check(response.StatusCode == HttpStatusCode.OK, "the download starts");
        Check((await Get()).Status == HttpStatusCode.ServiceUnavailable, "while it holds the place, another waits: 503");
        await Until(() => door.AllLogs().Contains("hermes report fetch outcome=too_slow", StringComparison.Ordinal), "the stalled download cut off");
        await Until(async () => (await Get()).Status == HttpStatusCode.OK, "the place free again");
        Console.WriteLine("PASS Hermes files to Hermes: a download that stops being read is cut off at the transfer limit, and the next one goes");

        Task<Answer> Get() => door.SendAsync(HttpMethod.Get, FilesPath + "/" + small.Id, token);
    }

    // A reader that keeps reading, but below the minimum rate, is cut off within the grace once the buffers between are
    // full, so the one place a file takes in memory is free for another profile's file.
    private static async Task SentFetchSlowAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", null), new("default", "key-default")]);
        await using var door = await Door.StartAsync(rig);
        door.Host.FilePace = SlowPace;
        var token = await rig.Backend.IssueReportTokenAsync("mltest");
        var other = await rig.Backend.IssueReportTokenAsync("default");
        var size = 40 * 1024 * 1024;
        await rig.Backend.SendAsync(Chat, Attachment("big.bin", "application/octet-stream", new byte[size]));
        await Until(() => rig.Hermes.Turns == 1, "the turn");
        var large = rig.Backend.Threads.ListFiles().Single();
        using var request = new HttpRequestMessage(HttpMethod.Get, FilesPath + "/" + large.Id);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        using var reader = door.Pinned();
        reader.Timeout = Timeout.InfiniteTimeSpan;
        using var response = await reader.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Check(response.StatusCode == HttpStatusCode.OK, "the download starts");
        await using var body = await response.Content.ReadAsStreamAsync();
        using var stop = new CancellationTokenSource();
        var reading = Task.Run(async () =>
        {
            var (buffer, got) = (new byte[1024], 0L);
            try
            {
                int read;
                while ((read = await body.ReadAsync(buffer, stop.Token)) > 0)
                {
                    got += read;
                    await Task.Delay(50, stop.Token);
                }
            }
            catch (Exception cut) when (cut is IOException or HttpRequestException or OperationCanceledException) { }
            return got;
        });
        Check((await Other()).Status == HttpStatusCode.ServiceUnavailable, "while it is read, another profile's file waits: 503");
        await Until(async () => (await Other()).Delivered, "another profile's file taken");
        Check(door.AllLogs().Contains("hermes report fetch outcome=too_slow", StringComparison.Ordinal), "the slow download cut off as too slow");
        // Ended by the server, not by the reader giving up.
        var got = await reading.WaitAsync(Patience);
        stop.Cancel();
        Check(got < size, "the reader got less than the length, so keeps nothing");
        Console.WriteLine("PASS Hermes files to Hermes: a download read below the minimum rate is cut off within the grace, and another profile's file is taken");

        Task<Answer> Other() => door.PostAsync(other, Upload([5, 6, 7], "other.bin", "application/octet-stream"), path: FilesPath);
    }
}
