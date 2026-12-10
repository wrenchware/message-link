using System.Text.Json;
using System.Threading.Channels;
using MessageLink.App.Services;
using MessageLink.App.Services.Backup;
using MessageLink.Server.Backup;

internal static partial class ServerBackupChecks
{
    private static async Task PartialScheduleAsync(string root)
    {
        foreach (var disconnected in new[] { true, false })
        {
            var made = await MakeServerAsync(root, "partial-schedule-" + disconnected);
            var registration = new ProviderAccounts.Registration(new string('a', 32), "messenger", ProviderAccounts.Identity("messenger", "synthetic-schedule"));
            var registry = ServerBackupAccounts.Registry(made.Paths);
            Directory.CreateDirectory(Path.GetDirectoryName(registry)!);
            await File.WriteAllBytesAsync(registry, await made.Protector.ProtectAsync(JsonSerializer.SerializeToUtf8Bytes(new[] { registration })));
            var exporter = new MultipleAccountBackupChecks.Exporter(registration.Identity![..32]);
            var messenger = new MultipleSmbMessenger(new Messenger(), new Dictionary<string, IServerBackupMessenger> { [registration.Key] = exporter });
            var start = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
            var clock = new ScheduleClock(start.AddDays(-4));
            ServerBackupService Open() => new(made.Paths, made.Protector, made.Folder, messenger, "test", _ => { }, clock)
            { FirstCheck = TimeSpan.Zero };
            var service = Open();
            await service.SetPasswordAsync(Password);
            var daily = new List<string>();
            for (var day = -4; day < 0; day++)
            {
                clock.Now = start.AddDays(day);
                Check((await service.BackUpNowAsync()).Succeeded);
                daily.Add(service.Settings.LastName!);
            }
            var lastGood = service.Settings.LastSuccess;
            clock.Now = start;
            exporter.Connected = !disconnected;
            exporter.FailAfterFirst = true;
            var writes = new List<DateTimeOffset>();
            var told = 0;
            var stop = new CancellationTokenSource();
            service = Open();
            service.StaleNotice = _ => Task.FromResult(++told > 0);
            var loop = service.RunScheduleAsync(stop.Token);
            try
            {
                for (var hour = 0; hour <= 96; hour++)
                {
                    // The next timer means all work for this simulated hour has completed.
                    var timer = await Within(clock.PollAsync());
                    if (hour == 50)
                    {
                        stop.Cancel(); await loop; stop.Dispose();
                        stop = new CancellationTokenSource();
                        service = Open();
                        service.StaleNotice = _ => Task.FromResult(++told > 0);
                        loop = service.RunScheduleAsync(stop.Token);
                        timer = await Within(clock.PollAsync());
                    }
                    if (service.Settings.LastWrittenAt is { } written && written >= start && (writes.Count == 0 || written != writes[^1])) writes.Add(written);
                    Check(service.Settings.LastSuccess == lastGood && service.Settings.LastCompleteName == daily[^1]);
                    if (hour < 24) Check(File.Exists(Path.Combine(made.Folder, daily[^2])), "hourly partials evicted a previous daily backup");
                    if (disconnected && hour < 12) Check(writes.Count == 0, "the added disconnected account was not given MessengerPatience");
                    if (writes.Count > 0)
                    {
                        Check(service.Settings.NextDue(clock.Now, true) >= writes[^1] + BackupSettings.Interval);
                        Check(BackupSettings.Load(made.Paths.BackupSettings).LastWrittenAt == writes[^1]);
                        Check(service.Settings is { LastFailed: true, LastFailure: "messenger" } settings && (settings.MessengerLeftOut == "not_connected") == disconnected);
                    }
                    if (hour == 96) break;
                    clock.Now = start.AddHours(hour + 1);
                    timer.Fire();
                }
            }
            finally { stop.Cancel(); await loop; stop.Dispose(); }
            Check(writes.Count >= 2 && writes.Zip(writes.Skip(1)).All(pair => pair.Second - pair.First >= BackupSettings.Interval));
            Check(told == 1 && service.Status().Stale, "partial writes suppressed the stale warning");
            Check(service.Status().Kept <= BackupFolder.Keep + 1 && File.Exists(Path.Combine(made.Folder, daily[^1])));
        }
        Console.WriteLine("PASS Four simulated days of added-account disconnection or repeated export failure write partial archives no more than daily across restart, preserve older dailies and complete anchors, and still warn when stale");
    }

    // Hands each timer the schedule sets to the check, which fires it whatever its due time once it has moved the time on
    // an hour: the next timer is how the check knows that hour's work is done. Not ManualClock, which fires a timer only
    // at its own moment.
    private sealed class ScheduleClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        private readonly Channel<ScheduleTimer> timers = Channel.CreateUnbounded<ScheduleTimer>();
        public override DateTimeOffset GetUtcNow() => Now;
        public Task<ScheduleTimer> PollAsync() => timers.Reader.ReadAsync().AsTask();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ScheduleTimer(callback, state);
            timers.Writer.TryWrite(timer);
            return timer;
        }
    }
    private sealed class ScheduleTimer(TimerCallback callback, object? state) : ITimer
    {
        private int disposed;
        public void Fire() { if (Volatile.Read(ref disposed) == 0) callback(state); }
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Interlocked.Exchange(ref disposed, 1);
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
