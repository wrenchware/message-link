using System.Runtime.CompilerServices;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

// Repeats: a repeating scheduled send, Hermes threads only, fired by the server in its own time zone. Daylight saving
// keeps the wall-clock time; after downtime one late send at most when only a little late, otherwise skipped; never a
// backlog. The clock and the zone are the check's own.
internal static class HermesRepeatChecks
{
    private const string LocalKey = "google-direct:synthetic-device";

    public static async Task RunAsync()
    {
        Rules();
        DaylightSaving();
        Downtime();
        await HostAsync();
        await HostDowntimeAsync();
        Console.WriteLine("PASS Repeats: weekdays and times, daylight saving both ways, one late send after a short outage, none after a long one, never a backlog, Hermes threads only");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesRepeatChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // A fixed zone with the US rules, made here so the check does not depend on the machine's zone database.
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.CreateCustomTimeZone("Test Eastern", TimeSpan.FromHours(-5), "Test Eastern", "Test Standard", "Test Daylight",
    [
        TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2000, 1, 1), DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday)),
    ]);

    private static DateTimeOffset Local(int y, int m, int d, int h, int min) => new(new DateTime(y, m, d, h, min, 0), Eastern.GetUtcOffset(new DateTime(y, m, d, h, min, 0)));

    private static void Rules()
    {
        var weekdays = new RepeatRule(RepeatRule.Weekdays, 7 * 60);
        Check(weekdays.Valid && !new RepeatRule(0, 60).Valid && !new RepeatRule(1, 24 * 60).Valid, "valid rules");
        // Friday 2026-11-13 08:00 local: the next weekday 7:00 is Monday.
        var next = weekdays.Next(Local(2026, 11, 13, 8, 0), Eastern);
        Check(TimeZoneInfo.ConvertTime(next, Eastern).DateTime == new DateTime(2026, 11, 16, 7, 0, 0), "weekdays skip the weekend");
        Check(weekdays.Next(Local(2026, 11, 16, 6, 59), Eastern) == Local(2026, 11, 16, 7, 0), "the same morning when still before");
        Check(weekdays.Next(Local(2026, 11, 16, 7, 0), Eastern) == Local(2026, 11, 17, 7, 0), "strictly after");
        Check(new RepeatRule(RepeatRule.Weekdays, 0).DaysText() == "Weekdays" && new RepeatRule(RepeatRule.Everyday, 0).DaysText() == "Every day", "said as people say it");
    }

    private static void DaylightSaving()
    {
        var seven = new RepeatRule(RepeatRule.Everyday, 7 * 60);
        // Spring forward, Sunday 2026-03-08: 7:00 is still 7:00 on the wall, an hour less after the day before's.
        var saturday = seven.Next(Local(2026, 3, 7, 6, 0), Eastern);
        var sunday = seven.Next(saturday, Eastern);
        Check(sunday - saturday == TimeSpan.FromHours(23) && TimeZoneInfo.ConvertTime(sunday, Eastern).Hour == 7, "7:00 stays 7:00 over spring forward");
        // Fall back, Sunday 2026-11-01: a 25-hour day.
        var before = seven.Next(Local(2026, 10, 31, 6, 0), Eastern);
        var after = seven.Next(before, Eastern);
        Check(after - before == TimeSpan.FromHours(25) && TimeZoneInfo.ConvertTime(after, Eastern).Hour == 7, "7:00 stays 7:00 over fall back");
        // A time the clocks skip (2:30 on spring-forward day) fires when they land, once.
        var skipped = new RepeatRule(RepeatRule.Everyday, 2 * 60 + 30).Next(Local(2026, 3, 8, 0, 0), Eastern);
        Check(skipped == new DateTimeOffset(2026, 3, 8, 3, 0, 0, TimeSpan.FromHours(-4)), "a skipped time fires as the clocks land");
        // A time that happens twice (1:30 on fall-back day) fires once, at the first.
        var twice = new RepeatRule(RepeatRule.Everyday, 90);
        var first = twice.Next(Local(2026, 11, 1, 0, 0), Eastern);
        Check(first == new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.FromHours(-4)), "the first of a doubled time");
        Check(twice.Next(first, Eastern) == new DateTimeOffset(2026, 11, 2, 1, 30, 0, TimeSpan.FromHours(-5)), "and not again an hour later");
    }

    private static void Downtime()
    {
        var seven = new RepeatRule(RepeatRule.Everyday, 7 * 60);
        var due = Local(2026, 11, 16, 7, 0);
        var (send, next) = seven.Settle(due, due.AddMinutes(5), Eastern);
        Check(send && next == Local(2026, 11, 17, 7, 0), "five minutes late: sent, and tomorrow next");
        (send, next) = seven.Settle(due, due.AddHours(2), Eastern);
        Check(!send && next == Local(2026, 11, 17, 7, 0), "two hours late: skipped");
        (send, next) = seven.Settle(due, Local(2026, 11, 20, 7, 5), Eastern);
        Check(send && next == Local(2026, 11, 21, 7, 0), "days down: at most the one, and only because this morning's is a few minutes late — never the days missed");
        (send, next) = seven.Settle(due, Local(2026, 11, 20, 12, 0), Eastern);
        Check(!send && next > Local(2026, 11, 20, 12, 0), "no backlog: the next time is in the future");
    }

    private sealed class Prompts : IHermesPrompts
    {
        public List<(string Chat, string Text)> Sent { get; } = [];
        public bool Accepts(string chatId) => chatId == "hermes:mltest";
        public Task<SendReceipt> SendScheduledAsync(string chatId, string text, CancellationToken cancellationToken = default)
        {
            lock (Sent) Sent.Add((chatId, text));
            return Task.FromResult(new SendReceipt(chatId, chatId + ":1"));
        }
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now = start;
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => Eastern;
    }

    private static (ServerRepeats Repeats, Prompts Prompts, Clock Clock, string Folder) Make(DateTimeOffset start, string? folder = null)
    {
        folder ??= Path.Combine(Path.GetTempPath(), "messages-repeats-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var clock = new Clock(start);
        var store = new SharedStateStore(Path.Combine(folder, SharedStateStore.FileName), new ProtocolTransportChecks.ClientProtector(), null, clock);
        store.Attach(null, _ => Task.FromResult(NotificationIdentity.ProfileOf(LocalKey)));
        var prompts = new Prompts();
        return (new ServerRepeats(store, prompts, clock), prompts, clock, folder);
    }

    private static async Task HostAsync()
    {
        var (repeats, prompts, clock, folder) = Make(Local(2026, 11, 16, 6, 0));
        try
        {
            Check((await repeats.CreateAsync(new("op1", "instagram:x:chat:y", "Morning brief", RepeatRule.Weekdays, 7 * 60))).Status == RepeatStatuses.Refused, "not for another service");
            Check((await repeats.CreateAsync(new("op2", "hermes:other", "Morning brief", RepeatRule.Weekdays, 7 * 60))).Status == RepeatStatuses.Refused, "not for a profile that isn't set up");
            Check((await repeats.CreateAsync(new("op3", "hermes:mltest", "  ", RepeatRule.Weekdays, 7 * 60))).Status == RepeatStatuses.Refused, "not empty");
            var made = await repeats.CreateAsync(new("op4", "hermes:mltest", "Morning brief", RepeatRule.Weekdays, 7 * 60));
            Check(made.Status == RepeatStatuses.Done && made.NextDue == Local(2026, 11, 16, 7, 0), "made, due this morning");
            await repeats.PassAsync();
            Check(prompts.Sent.Count == 0, "nothing before its time");
            clock.Now = Local(2026, 11, 16, 7, 0);
            await repeats.PassAsync();
            await repeats.PassAsync();
            Check(prompts.Sent.SequenceEqual([("hermes:mltest", "Morning brief")]), "sent once at its time");
            var row = (await repeats.AllAsync()).Single();
            Check(row.NextDue == Local(2026, 11, 17, 7, 0) && row.LastOutcome == "sent", "moved to tomorrow, its outcome kept");
            Check((await repeats.CancelAsync(new("op5", row.Id))).Status == RepeatStatuses.Done && (await repeats.AllAsync()).Count == 0, "cancelled");
            clock.Now = Local(2026, 11, 17, 7, 0);
            await repeats.PassAsync();
            Check(prompts.Sent.Count == 1, "a cancelled repeat does not fire");
        }
        finally { repeats.Dispose(); try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    private static async Task HostDowntimeAsync()
    {
        var (repeats, prompts, clock, folder) = Make(Local(2026, 11, 16, 6, 0));
        try
        {
            await repeats.CreateAsync(new("op1", "hermes:mltest", "Brief", RepeatRule.Everyday, 7 * 60));
            repeats.Dispose();
            // The server was down from 6:00 Monday until Thursday 12:00: four mornings missed, none sent, the next one
            // Friday.
            (repeats, prompts, clock, _) = Make(Local(2026, 11, 19, 12, 0), folder);
            await repeats.PassAsync();
            Check(prompts.Sent.Count == 0, "no backlog after a long outage");
            var row = (await repeats.AllAsync()).Single();
            Check(row.NextDue == Local(2026, 11, 20, 7, 0) && row.LastOutcome == "skipped", "skipped to the next time");
            repeats.Dispose();
            // Down again from 6:00 until 7:10 Friday: ten minutes late is sent once.
            (repeats, prompts, clock, _) = Make(Local(2026, 11, 20, 7, 10), folder);
            await repeats.PassAsync();
            await repeats.PassAsync();
            Check(prompts.Sent.Count == 1, "one late send after a short outage");
        }
        finally { repeats.Dispose(); try { Directory.Delete(folder, true); } catch (IOException) { } }
    }
}
