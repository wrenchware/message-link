using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MessageLink.App.Services.Hermes;
using MessageLink.Core.Services;

namespace MessageLink.SampleServer;

/// <summary>
/// A made-up Hermes Agent for the sample: the real Hermes backend, talking to a Hermes that lives in this process (<see cref="Handler"/>), so nothing
/// reaches a network. Two profiles, "default" (its thread is titled Hermes) and "research" (titled Research), with some scrollback: a repeat's
/// "Morning brief" and its answer, a picture, a "New conversation" line, and in Research a file Hermes sent. A message sent to either is answered as Hermes answers: a tool's line while
/// it works, then the reply streamed in a few pieces, saying what was asked.
/// </summary>
internal static class SampleHermes
{
    public const string Address = "http://hermes.sample:8642";
    public const string Research = "research";
    public const string RepeatText = "Morning brief";
    public const string TideTableName = "tide-table.pdf";
    /// <summary>A file Hermes sent to Research (its report code), read back byte for byte by the harness.</summary>
    public static byte[] TideTable { get; } = Encoding.ASCII.GetBytes("%PDF-1.4\n% A made-up tide table for the sample.\n%%EOF\n");
    public static readonly string DefaultChat = HermesIds.Chat(HermesClient.DefaultProfile), ResearchChat = HermesIds.Chat(Research);
    // Only the sample's: nothing behind them is anybody's.
    private static readonly Dictionary<string, string> Keys = new(StringComparer.Ordinal) { [HermesClient.DefaultProfile] = "sample-hermes-default", [Research] = "sample-hermes-research" };

    /// <summary>The backend over the made-up Hermes, its folder seeded the first time.</summary>
    public static async Task<HermesBackend> StartAsync(string dataFolder, IStateProtector protector, SampleProvider.Pace pace, Action<string> log)
    {
        var store = new HermesStore(Path.Combine(dataFolder, "Hermes"), protector);
        if ((await store.ReadSettingsAsync().ConfigureAwait(false)).Profiles.Count == 0) await SeedAsync(store).ConfigureAwait(false);
        var backend = new HermesBackend(protector, store, new HttpClient(new Handler(pace)) { Timeout = Timeout.InfiniteTimeSpan }, log: log);
        await backend.LoadAsync().ConfigureAwait(false);
        // Checked before the sample opens: a first check landing while a client reads made rows change under it (a phone's catch-up test saw them).
        await backend.CheckAllAsync().ConfigureAwait(false);
        return backend;
    }

    // Fixed ids, so the server's history keeps one copy of each across runs.
    private static string Id(string profile, int n) => $"{HermesIds.Chat(profile)}:{0x5a3c_0000_0000_0000L + n:x16}";

    private static async Task SeedAsync(HermesStore store)
    {
        var now = DateTimeOffset.UtcNow;
        var yesterday = now.AddDays(-1);
        var seven = new DateTimeOffset(yesterday.Year, yesterday.Month, yesterday.Day, 7, 0, 0, yesterday.Offset);
        const string picture = "5a3c0000000000000000000000000001";
        var png = SamplePictures.Png(7, 1200, 900);
        await store.SaveMediaAsync(picture, png).ConfigureAwait(false);
        HermesStoredMessage Out(int n, DateTimeOffset at, string? text, string kind = "message", IReadOnlyList<HermesStoredFile>? images = null) =>
            new(Id(HermesClient.DefaultProfile, n), at, true, text, kind, HermesMessageState.Sent, images);
        HermesStoredMessage In(int n, DateTimeOffset at, string text, string kind = "message") => new(Id(HermesClient.DefaultProfile, n), at, false, text, kind, HermesMessageState.Done);
        var start = now.AddDays(-3);
        HermesStoredMessage[] main =
        [
            Out(1, start, "Can you suggest a name for my new fern?"),
            In(2, start.AddSeconds(18), "How about Fernando? If you'd like something calmer, Juniper suits a fern too."),
            In(3, now.AddDays(-2), "New conversation", "note"),
            Out(4, seven, RepeatText, "scheduled"),
            In(5, seven.AddSeconds(25), "Good morning. Today looks dry and mild, with a light breeze after noon. Two things are on your list: water the plants, and call the bike shop about the brake pads."),
            Out(6, now.AddHours(-2), "What plant is this?", images: [new(picture, "image/png", png.Length, 1200, 900)]),
            In(7, now.AddHours(-2).AddSeconds(15), "That looks like a monstera. It likes bright, indirect light, and water when the top inch of soil is dry."),
        ];
        const string table = "5a3c0000000000000000000000000002";
        await store.SaveMediaAsync(table, TideTable).ConfigureAwait(false);
        var asked = now.AddHours(-5);
        HermesStoredMessage[] research =
        [
            new(Id(Research, 3), now.AddDays(-1), false, "Here's this week's tide table.", State: HermesMessageState.Done,
                Files: [new(table, "application/pdf", TideTable.Length, Name: TideTableName)], Origin: HermesBackend.ReportOrigin, ReportSeq: 1),
            new(Id(Research, 1), asked, true, "What are the main kinds of tide?", State: HermesMessageState.Sent),
            new(Id(Research, 2), asked.AddSeconds(30), false, "Tides follow three main patterns: diurnal, with one high and one low a day; semidiurnal, with two of each at about the same height; and mixed, with two of each at different heights.", State: HermesMessageState.Done),
        ];
        await store.SaveThreadAsync(new HermesThread(HermesClient.DefaultProfile, "20261101_070000_5a3c0001", main, ReadUpTo: main[^1].At)).ConfigureAwait(false);
        // Research's answer is left unread.
        await store.SaveThreadAsync(new HermesThread(Research, "20261101_070000_5a3c0002", research, ReadUpTo: research[1].At, NextReportSeq: 1, ReportsAckedThrough: 1)).ConfigureAwait(false);
        await store.SaveSettingsAsync(new HermesSettings(HermesClient.ParseBase(Address)!.ToString(), [.. Keys.Select(pair => new HermesProfileSetting(pair.Key, pair.Value))])).ConfigureAwait(false);
    }

    /// <summary>
    /// Hermes's API server as v0.23.5 answers (docs/PROVIDERS.md, Hermes): each profile at /p/&lt;name&gt;/v1 (the default at /v1) with its own key, /v1/models naming
    /// the model, and each turn a run (<see cref="FakeHermesRuns"/>): a tool's line, then the reply in a few pieces, then its end. About a second and a half a
    /// reply at the sample's own pace; the harness's shorter pace makes it quicker.
    /// </summary>
    internal sealed class Handler : HttpMessageHandler
    {
        private readonly TimeSpan step;
        private readonly FakeHermesRuns runs = new();
        /// <summary>How long a held command waits for an answer, as Hermes's approvals.timeout does by default.</summary>
        internal static readonly TimeSpan ApprovalWait = TimeSpan.FromMinutes(5);
        private int held;

        public Handler(SampleProvider.Pace pace)
        {
            step = TimeSpan.FromTicks(Math.Min(TimeSpan.FromMilliseconds(200).Ticks, Math.Max(TimeSpan.TicksPerMillisecond, pace.Reply.Ticks / 30)));
            runs.Produce = ReplyAsync;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var profile = path.StartsWith("/p/", StringComparison.Ordinal) ? path.Split('/')[2] : HermesClient.DefaultProfile;
            if (!Keys.TryGetValue(profile, out var key)) return Json(HttpStatusCode.NotFound, "{\"error\": \"Unknown or unconfigured profile\"}");
            if (request.Headers.Authorization?.Parameter != key)
                return Json(HttpStatusCode.Unauthorized, "{\"error\": {\"message\": \"Invalid gateway API key (API_SERVER_KEY)\", \"type\": \"gateway_auth_error\", \"code\": \"gateway_auth_failed\"}}");
            var at = path.IndexOf("/v1/", StringComparison.Ordinal);
            var route = at < 0 ? "" : path[(at + 4)..];
            if (route == "models")
                return Json(HttpStatusCode.OK, new JsonObject
                {
                    ["object"] = "list",
                    ["data"] = new JsonArray(new JsonObject { ["id"] = profile == HermesClient.DefaultProfile ? "hermes-agent" : "Research", ["object"] = "model" }),
                }.ToJsonString());
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return await runs.AnswerAsync(request, profile, route, body).ConfigureAwait(false) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        // A message that starts with "run " asks to run the rest, and the run holds it for approval until it is answered or the wait runs out; what it says
        // after depends on the answer.
        private async Task ReplyAsync(FakeHermesRuns.Run run)
        {
            var asked = run.Text;
            var reply = Reply(asked, run.Pictures);
            if (asked.StartsWith("run ", StringComparison.OrdinalIgnoreCase) && asked[4..].Trim() is { Length: > 0 } command)
            {
                run.Delta("I'll run that now.");
                var choice = await run.AskAsync("req-sample" + Interlocked.Increment(ref held).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    command, "a command the sample always asks about", ApprovalWait).ConfigureAwait(false);
                if (run.Stopping.IsCancellationRequested) return;
                reply = choice switch
                {
                    "once" => "Done. The sample's made-up Hermes ran nothing, so there's nothing to show.",
                    "deny" => "Understood. I didn't run it.",
                    _ => "Nobody answered in time, so I didn't run it.",
                };
                asked = command;
            }
            var label = asked.Length == 0 ? "a picture" : asked.Length <= 40 ? asked : asked[..39] + "…";
            run.Tool("search", label);
            await Task.Delay(step * 2).ConfigureAwait(false);
            run.ToolDone("search");
            // A long Markdown answer comes a token at a time, as a real model's does, for watching a long reply stream in.
            if (run.Pictures == 0 && asked.Contains("long answer", StringComparison.OrdinalIgnoreCase))
            {
                var streamed = new System.Text.StringBuilder();
                foreach (var token in Tokens(LongReply))
                {
                    await Task.Delay(step / 8, run.Stopping).ConfigureAwait(false);
                    streamed.Append(token);
                    run.Delta(token);
                }
                run.Complete(streamed.ToString());
                return;
            }
            var words = reply.Split(' ');
            var size = Math.Max(1, (words.Length + 5) / 6);
            var said = new System.Text.StringBuilder();
            for (var at = 0; at < words.Length; at += size)
            {
                await Task.Delay(step, run.Stopping).ConfigureAwait(false);
                var piece = (at == 0 ? "" : " ") + string.Join(' ', words.Skip(at).Take(size));
                said.Append(piece);
                run.Delta(piece);
            }
            run.Complete(said.ToString());
        }

        // Pieces of about a token: a word's first four characters, then the rest, each with the space or line break before it.
        private static IEnumerable<string> Tokens(string text)
        {
            var at = 0;
            while (at < text.Length)
            {
                var end = at;
                while (end < text.Length && char.IsWhiteSpace(text[end])) end++;
                var word = end;
                while (end < text.Length && !char.IsWhiteSpace(text[end]) && end - word < 4) end++;
                yield return text[at..end];
                at = end;
            }
        }

        private const string LongReply = "## Keeping a fern happy indoors\n\nFerns come from shady forest floors, so they want **steady moisture**, soft light and air " +
            "that isn't too dry. Most trouble indoors comes from one of those three being off for a few weeks.\n\n### Light\n\nBright, indirect light is best. " +
            "A north or east window works well; a south or west window is fine if a sheer curtain softens it. Direct afternoon sun scorches the fronds, which " +
            "turn pale and crisp at the tips.\n\n### Water\n\n- Keep the soil evenly damp, like a wrung-out sponge.\n- Water when the top half inch feels dry.\n" +
            "- Never let the pot sit in standing water: the roots rot.\n- Use room-temperature water; cold water shocks the roots.\n\n### Humidity\n\nThis is " +
            "where most indoor ferns struggle. Heated rooms in winter can drop below 30% humidity, and a fern wants 50% or more. A few ways to help:\n\n" +
            "1. Group plants together, so they share the moisture they give off.\n2. Set the pot on a tray of wet pebbles.\n3. Run a small humidifier nearby.\n" +
            "4. Keep it away from radiators and heating vents.\n\n> Misting feels helpful but only raises humidity for a few minutes. A pebble tray or a " +
            "humidifier does far more.\n\n### Feeding\n\nFeed once a month from spring to late summer with a balanced liquid fertilizer at half strength. " +
            "Skip feeding in winter, when growth slows.\n\n| Season | Water | Feed |\n|:--|:--|:--|\n| Spring | Often | Monthly |\n| Summer | Often | Monthly |\n" +
            "| Autumn | Less | None |\n| Winter | Sparingly | None |\n\nIf you'd like, I can set a monthly reminder to feed it, starting next spring.";

        private static string Reply(string asked, int pictures)
        {
            // The website's pictures ask about the lake trail hike, answered in Markdown as the Windows Store sample's Hermes thread is (SampleConversations).
            if (pictures == 0 && asked.Contains("lake trail", StringComparison.OrdinalIgnoreCase))
                return "## Saturday at the lake trail\n\nDry and **62°F** at the trailhead in the morning, with wind after 2:00, so start early.\n\n| Time | Plan |\n|:--|:--|\n| 6:00 | Jordan picks you up |\n| 7:15 | Start at the trailhead |\n| 11:00 | Lunch at the lake |\n\n**Bring:**\n\n- Water, 2 liters each\n- A warm layer for the top\n- Sunscreen and a hat\n\nI've added it to your calendar for 6:00.";
            var quoted = asked.Length <= 120 ? asked : asked[..119] + "…";
            var start = pictures > 0 ? quoted.Length == 0 ? "Thanks for the picture." : $"Thanks for the picture. You asked: “{quoted}”." : $"You asked: “{quoted}”.";
            return start + " This is the sample's made-up Hermes, so here is a made-up answer, with nothing looked up.";
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
