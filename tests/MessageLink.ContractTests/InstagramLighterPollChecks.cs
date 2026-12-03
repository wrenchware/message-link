using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.Instagram;
using MessageLink.Presentation.Services;

// Instagram's lighter poll and the received media it draws. The poll's pace is decided by InstagramPollSchedule
// alone, so it is driven here with a clock that moves only when a check moves it: the first page every twenty seconds,
// a sweep every ten minutes, a minute apart while nobody could be looking, and one poll at once on return.
internal static class InstagramLighterPollChecks
{
    private const string Account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset Start = new(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await Cadence();
        await Away();
        await QuarterHour();
        Presence();
        Ledger();
        Media();
        Recordings();
    }

    private static async Task Cadence()
    {
        var clock = new ManualClock(Start);
        var schedule = new InstagramPollSchedule(clock);
        // Nothing read whole yet: the first poll sweeps.
        Check(schedule.Next() == InstagramPollRead.Sweep);
        schedule.Swept();
        Check(schedule.Next() == InstagramPollRead.FirstPage);

        var wait = schedule.WaitAsync(0, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(19));
        Check(!wait.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(!await Done(wait));
        // Ten minutes after the last whole read, the next poll is one; the ones after it read the first page again.
        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(21));
        Check(schedule.Next() == InstagramPollRead.FirstPage);
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(schedule.Next() == InstagramPollRead.Sweep);
        schedule.Swept();
        Check(schedule.Next() == InstagramPollRead.FirstPage);

        // Failures back off, and never below the usual pace.
        Check(schedule.Interval(0) == TimeSpan.FromSeconds(20) && schedule.Interval(2) == TimeSpan.FromSeconds(80));
        Check(schedule.Interval(9) == TimeSpan.FromMinutes(5));
        Console.WriteLine("PASS Instagram's poll reads the first page every 20 s and every page every 10 minutes");
    }

    private static async Task Away()
    {
        var clock = new ManualClock(Start);
        var schedule = new InstagramPollSchedule(clock);
        schedule.Swept();
        // Going away is not a return and wakes nothing.
        Check(!schedule.SetPresent(false) && !schedule.Present);
        Check(schedule.Interval(0) == TimeSpan.FromMinutes(1) && schedule.Interval(1) == TimeSpan.FromMinutes(1));
        var slow = schedule.WaitAsync(0, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(59));
        Check(!slow.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(!await Done(slow));

        // Somebody comes back half way through a minute: the poll asks at once, without the clock moving.
        var waiting = schedule.WaitAsync(0, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(30));
        Check(!waiting.IsCompleted);
        Check(schedule.SetPresent(true));
        Check(await Done(waiting));
        // Once only: after it, the usual twenty seconds.
        var next = schedule.WaitAsync(0, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(19));
        Check(!next.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(!await Done(next));

        // Back within twenty seconds of the last poll: the poll still waits out the twenty, so showing and hiding a
        // window over and over never asks more often than somebody sitting there.
        schedule.SetPresent(false);
        var early = schedule.WaitAsync(0, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(5));
        var timers = clock.Created;
        Check(schedule.SetPresent(true));
        // The return wakes the wait on the thread pool, which reads the clock and then sets its own timer for the rest
        // of the twenty. Moving the clock between the two leaves that timer due a second late, never fired (an
        // occasional timeout in the full run), so the clock waits for the timer first.
        Check(SpinWait.SpinUntil(() => clock.Created > timers, TimeSpan.FromSeconds(30)));
        Check(!early.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(14));
        Check(!early.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(await Done(early));
        // A return while the poll was reading, not waiting, is simply the next usual wait.
        schedule.SetPresent(false);
        Check(schedule.SetPresent(true));
        var after = schedule.WaitAsync(0, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(19));
        Check(!after.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(!await Done(after));
        // Present again already: another report of the same is not a second return.
        Check(!schedule.SetPresent(true));

        // A failing session keeps its back-off whoever comes back.
        schedule.SetPresent(false);
        var failing = schedule.WaitAsync(1, CancellationToken.None);
        schedule.SetPresent(true);
        clock.Advance(TimeSpan.FromSeconds(59));
        Check(!failing.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(!await Done(failing));

        // A wait ends when the poll is cancelled.
        using var stop = new CancellationTokenSource();
        var cancelled = schedule.WaitAsync(0, stop.Token);
        stop.Cancel();
        try { await cancelled.WaitAsync(TimeSpan.FromSeconds(5)); Check(false); }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS Instagram's poll asks every minute while nobody is looking and once at once on return");
    }

    // Fifteen minutes of the poll as the backend runs it, somebody present throughout: one sweep, 44 first-page polls,
    // one ledger line. At the measured ten pages a whole read, that is 10 pages where a whole read each poll is 450.
    private static async Task QuarterHour()
    {
        var clock = new ManualClock(Start);
        var schedule = new InstagramPollSchedule(clock);
        schedule.Swept();
        Check(!schedule.LedgerDue());
        int first = 0, sweeps = 0, lines = 0;
        for (var poll = 0; poll < 45; poll++)
        {
            var wait = schedule.WaitAsync(0, CancellationToken.None);
            clock.Advance(InstagramPollSchedule.PresentInterval);
            await Done(wait);
            if (schedule.LedgerDue()) lines++;
            if (schedule.Next() == InstagramPollRead.Sweep) { sweeps++; schedule.Swept(); }
            else first++;
        }
        Check(sweeps == 1 && first == 44 && lines == 1);
        // Away for the next quarter: fifteen polls a minute apart, one of them a sweep.
        schedule.SetPresent(false);
        int awayPolls = 0, awaySweeps = 0;
        for (var poll = 0; poll < 15; poll++)
        {
            var wait = schedule.WaitAsync(0, CancellationToken.None);
            clock.Advance(InstagramPollSchedule.AwayInterval);
            await Done(wait);
            awayPolls++;
            if (schedule.Next() == InstagramPollRead.Sweep) { awaySweeps++; schedule.Swept(); }
        }
        // The sweeps keep their ten minutes away as well: at 20 and 30 minutes from the one at 10.
        Check(awayPolls == 15 && awaySweeps == 2 && schedule.LedgerDue() && !schedule.LedgerDue());
        Console.WriteLine("PASS Instagram's poll makes one whole read and 44 first-page reads in fifteen minutes, 15 reads away");
    }

    private static void Presence()
    {
        var presence = new AppPresence();
        var changes = new List<bool>();
        presence.Changed += changes.Add;
        // Nothing shown yet, as a launch into the tray: away.
        Check(!presence.Present);
        object main = new(), popout = new();
        presence.Window(main, false);
        Check(!presence.Present && changes.Count == 0);
        presence.Window(popout, true);
        Check(presence.Present && changes.SequenceEqual([true]));
        // The main window hidden in the tray, a pop-out still showing: somebody may be looking.
        presence.Window(main, false);
        Check(presence.Present && changes.Count == 1);
        // The last shown one minimized: nobody.
        presence.Window(popout, false);
        Check(!presence.Present && changes.SequenceEqual([true, false]));
        presence.Window(main, true);
        Check(presence.Present);
        // Locked: nobody, whatever is showing; unlocked, back.
        presence.SessionLocked(true);
        Check(!presence.Present);
        presence.Window(popout, true);
        Check(!presence.Present);
        presence.SessionLocked(false);
        Check(presence.Present && changes.SequenceEqual([true, false, true, false, true]));
        // A closed window is forgotten.
        presence.Forget(main);
        presence.Forget(popout);
        Check(!presence.Present && changes.Count == 6);
        Console.WriteLine("PASS Presence is some Message Link window shown and not minimized, with the session unlocked");
    }

    private static void Ledger()
    {
        // The shape the helper's snapshot answer carries under "realtime".
        var deltas = JsonSerializer.Deserialize<InstagramDeltaCounts>(
            """{"total":9,"messages":3,"incoming":2,"reads":4,"reactions":1,"edits":0,"other":1}""", Web)!;
        Check(deltas.Since(null) == deltas);
        var later = deltas with { Total = 12, Messages = 5, Incoming = 3 };
        Check(later.Since(deltas) == new InstagramDeltaCounts(3, 2, 1, 0, 0, 0, 0));
        // A helper that started again counts from zero.
        var restarted = new InstagramDeltaCounts(1, 1, 1, 0, 0, 0, 0);
        Check(restarted.Since(later) == restarted);

        var requests = new InstagramRequestCounts(0, 45, 10, 0, 0, 0, 0, 0, 0);
        Check(requests.Describe(new InstagramPollTally(45, 1, 0, 2), later.Since(deltas)) ==
            "instagram requests polls=45 sweeps=1 away=0 pagesPerPoll=0.2 index=0 mailbox=45 pages=10 threads=0 messages=0 " +
            "mutations=0 directory=0 media=0 failures=0 cancelled=0 deltas=3 deltaMessages=2 deltaIncoming=1 deltaReads=0 " +
            "deltaReactions=0 deltaEdits=0 deltaOther=0 arrivals=2 threadsReused=0");
        // No polls, no division; an old helper with no delta counts leaves them out.
        Check(requests.Describe(InstagramPollTally.None) ==
            "instagram requests polls=0 sweeps=0 away=0 pagesPerPoll=0.0 index=0 mailbox=45 pages=10 threads=0 messages=0 " +
            "mutations=0 directory=0 media=0 failures=0 cancelled=0 arrivals=0 threadsReused=0");
        // Newest-page reads answered without a request (InstagramNewestReads) sit beside the ones that were requests.
        Check(requests.Describe(new InstagramPollTally(0, 0, 0, 0, 9)).EndsWith(" threads=0 messages=0 mutations=0 directory=0 media=0 failures=0 cancelled=0 arrivals=0 threadsReused=9", StringComparison.Ordinal));
        Console.WriteLine("PASS Instagram's ledger line shows pages per poll, sweeps, away polls, deltas and arrivals");
    }

    private static void Media()
    {
        var identity = new InstagramIdentity(Account);
        // The helper's own shapes (uiMedia): a recording, a GIF clip over its still, a GIF picture, a sticker.
        var wire = JsonSerializer.Deserialize<InstagramMessage[]>("""
            [{"id":"v","chatId":"c","sender":"456","at":1000,"kind":"voice","media":[{"id":"audio-1","audio":true,"duration":4200}]},
             {"id":"g","chatId":"c","sender":"456","at":1000,"kind":"gif","media":[{"id":"animated:g:0","preview":"animated-still:g:0","gif":true,"mime":"video/mp4","width":200,"height":150}]},
             {"id":"w","chatId":"c","sender":"456","at":1000,"kind":"gif","media":[{"id":"animated:w:0","gif":true,"mime":"image/webp"}]},
             {"id":"s","chatId":"c","sender":"456","at":1000,"kind":"sticker","media":[{"id":"sticker:s","sticker":true,"width":120,"height":110}]},
             {"id":"u","chatId":"c","sender":"456","at":1000,"kind":"voice","snippet":"Sent a voice message"},
             {"id":"x","chatId":"c","sender":"456","at":1000,"kind":"sticker"}]
            """, Web)!;
        var voice = identity.Map(wire[0]);
        Check(voice.Text is null && voice.Attachments.Count == 1 && voice.Attachments[0] is
            { Type: "audio", IsVoiceNote: false, IsGif: false, MimeType: null, Name: InstagramIdentity.RecordingName, DurationSeconds: 4.2, SourceUrl: null } &&
            voice.Attachments[0].Id == "instagram-media:audio-1");
        var clip = identity.Map(wire[1]).Attachments.Single();
        Check(clip is { Type: "video", IsGif: true, MimeType: "video/mp4", Width: 200, Height: 150, Play: false } &&
            clip.Id == "instagram-media:animated:g:0" && clip.SourceUrl == "instagram-media:animated-still:g:0");
        // The bubble draws a GIF clip with the looping player and a still behind it, which is how it tells them apart.
        Check(ProviderMedia.IsVideoStill(clip.SourceUrl));
        var picture = identity.Map(wire[2]).Attachments.Single();
        Check(picture is { Type: "img", IsGif: true, IsSticker: false, MimeType: "image/webp" });
        var sticker = identity.Map(wire[3]).Attachments.Single();
        Check(sticker is { Type: "img", IsSticker: true, IsGif: false, Width: 120, Height: 110 } && sticker.Id == "instagram-media:sticker:s");
        // A shape the helper could not map keeps the words: Instagram's own, then the kind's name.
        var fallback = identity.Map(wire[4]);
        Check(fallback.Attachments.Count == 0 && fallback.Text == "Sent a voice message");
        Check(identity.Map(wire[5]) is { Text: "Sticker", Attachments.Count: 0 });
        // A photograph: no media type, not a GIF, not a sticker.
        var photo = identity.Map(new InstagramMessage("p", "c", "456", null, null, 1000, false, Kind: "photo", Media: [new("fbid-1", "preview:fbid-1")]));
        Check(photo.Attachments.Single() is { Type: "img", MimeType: null, IsGif: false, IsSticker: false, DurationSeconds: null });
        Console.WriteLine("PASS Instagram voice messages, GIFs and stickers become a recording, a looping clip or a picture");
    }

    private static void Recordings()
    {
        // Instagram's recordings are downloaded only when played; no other service's waits.
        Check(ProviderMedia.RecordingWaitsForPlay("instagram-media:audio-1"));
        Check(!ProviderMedia.RecordingWaitsForPlay("gvoice-media:abc:1") && !ProviderMedia.RecordingWaitsForPlay("google-media:1")
            && !ProviderMedia.RecordingWaitsForPlay("messenger-media:1") && !ProviderMedia.RecordingWaitsForPlay(null));
        // The provider's word wins; with none, the bytes decide; with nothing recognisable, MP3.
        byte[] mp4 = [0, 0, 0, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'M', (byte)'4', (byte)'A', (byte)' '];
        Check(RecordingFormat.MimeType(mp4, null) == "audio/mp4");
        Check(RecordingFormat.MimeType(mp4, "audio/mpeg") == "audio/mpeg");
        Check(RecordingFormat.MimeType([.. "OggS"u8, 0, 2], null) == "audio/ogg");
        Check(RecordingFormat.MimeType([.. "RIFF"u8, 0, 0, 0, 0, .. "WAVE"u8], null) == "audio/wav");
        Check(RecordingFormat.MimeType([0xFF, 0xF1, 0x50, 0x80], null) == "audio/aac");
        Check(RecordingFormat.MimeType([0xFF, 0xFB, 0x90, 0x00], null) == "audio/mpeg");
        Check(RecordingFormat.MimeType([.. "ID3"u8, 4], null) == "audio/mpeg" && RecordingFormat.MimeType([], null) == "audio/mpeg");
        Console.WriteLine("PASS Instagram recordings wait for Play and are handed to the player as what their bytes are");
    }

    private static async Task<bool> Done(Task<bool> wait) => await wait.WaitAsync(TimeSpan.FromSeconds(5));

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Instagram lighter poll assertion failed at InstagramLighterPollChecks.cs:{line}");
    }

    // Time moves only when a check advances it; a timer fires when its moment is passed.
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private readonly object gate = new();
        private DateTimeOffset now = start;
        private readonly List<Timer> timers = [];
        public override DateTimeOffset GetUtcNow() { lock (gate) return now; }
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public void Advance(TimeSpan by)
        {
            Timer[] due;
            lock (gate)
            {
                now += by;
                due = [.. timers.Where(t => t.Due <= now)];
                foreach (var timer in due) timers.Remove(timer);
            }
            foreach (var timer in due) timer.Fire();
        }
        // How many timers have been made, so a check can wait for a continuation on another thread to set its timer.
        public int Created { get { lock (gate) return created; } }
        private int created;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (gate) created++;
            var timer = new Timer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }
        private sealed class Timer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset Due { get; private set; }
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock.gate)
                {
                    clock.timers.Remove(this);
                    if (dueTime == Timeout.InfiniteTimeSpan) return true;
                    Due = clock.now + dueTime;
                    clock.timers.Add(this);
                }
                return true;
            }
            public void Dispose() { lock (clock.gate) clock.timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
