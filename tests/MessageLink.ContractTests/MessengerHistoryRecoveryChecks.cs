using System.Text.Json;
using System.Threading.Channels;
using MessageLink.App.Services.Messenger;
using MessageLink.App.Services.Helpers;

// Entirely synthetic: the production request tracker represents a send in flight, and the fake clock advances only
// when recovery waits. No helper process, saved session, account, or conversation is opened.
internal static class MessengerHistoryRecoveryChecks
{
    public static async Task RunAsync()
    {
        await PendingSendAsync();
        await SendWinsIdleRaceAsync();
        await DedupAndBudgetAsync();
        await ShutdownAndReplacementAsync();
        await FailedRestartAsync();
        BackendWiring();
    }

    private static async Task PendingSendAsync()
    {
        var frames = Channel.CreateUnbounded<JsonElement>();
        var written = 0;
        var requests = new HelperRequests((frame, _) =>
        {
            Interlocked.Increment(ref written);
            frames.Writer.TryWrite(JsonSerializer.Deserialize<JsonElement>(frame));
            return Task.CompletedTask;
        }, () => { });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var send = requests.CallAsync("ui.sendText", null, deadline.Token, priority: true);
        var frame = await frames.Reader.ReadAsync(deadline.Token);
        var clock = new Clock();
        var answered = false;
        clock.Waited = () =>
        {
            if (answered || clock.Elapsed < TimeSpan.FromSeconds(4)) return;
            answered = true;
            requests.Accept(JsonSerializer.SerializeToElement(new { id = frame.GetProperty("id").GetInt32(), result = new { id = "synthetic" } }));
        };
        var restarts = 0;
        var recovery = new MessengerHistoryRecovery(clock);
        var outcome = await recovery.RunAsync(new object(), () => true, () => requests.MutationsInFlight, () =>
        {
            Check(answered && requests.MutationsInFlight == 0 && requests.CloseIfIdle());
            restarts++;
            return Task.FromResult<string?>(null);
        }).WaitAsync(deadline.Token);
        await send;
        Check(outcome == "reconnected" && restarts == 1 && written == 1 && clock.Elapsed >= TimeSpan.FromSeconds(4));
        Check(requests.MutationsInFlight == 0);
        Console.WriteLine("PASS Messenger history recovery waits for the original send reply, seals only an idle helper, and never replays the send");
    }

    private static async Task SendWinsIdleRaceAsync()
    {
        var clock = new Clock();
        var recovery = new MessengerHistoryRecovery(clock);
        var sendingUntil = TimeSpan.Zero;
        var tries = 0;
        var stopped = 0;
        var outcome = await recovery.RunAsync(new object(), () => true,
            () => clock.Elapsed < sendingUntil ? 1 : 0, () =>
            {
                if (++tries == 1)
                {
                    // A send starts after the optimistic count but before the atomic SealIfIdle check.
                    sendingUntil = clock.Elapsed + TimeSpan.FromSeconds(3);
                    return Task.FromResult<string?>("busy");
                }
                Check(clock.Elapsed >= sendingUntil);
                stopped++;
                return Task.FromResult<string?>(null);
            });
        Check(outcome == "reconnected" && tries == 2 && stopped == 1 && clock.Elapsed == TimeSpan.FromSeconds(3));
        Console.WriteLine("PASS A send winning the idle-check race defers Messenger history recovery without stopping the helper or spending another attempt");
    }

    private static async Task DedupAndBudgetAsync()
    {
        var clock = new Clock();
        var recovery = new MessengerHistoryRecovery(clock);
        var generation = new object();
        var held = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<string?> Restart() { calls++; return Task.FromResult<string?>(null); }
        var first = recovery.RunAsync(generation, () => true, () => 0, () => { calls++; return held.Task; });
        Check(await recovery.RunAsync(generation, () => true, () => 0, Restart) == "already_recovering");
        held.SetResult(null);
        Check(await first == "reconnected" && calls == 1);
        Check(await recovery.RunAsync(generation, () => true, () => 0, Restart) == "already_attempted");
        Check(await recovery.RunAsync(new object(), () => true, () => 0, Restart) == "budget_spent");
        clock.Advance(MessengerHistoryRecovery.MinimumInterval);
        Check(await recovery.RunAsync(new object(), () => true, () => 0, Restart) == "reconnected" && calls == 2);
        clock.Advance(MessengerHistoryRecovery.MinimumInterval);
        Check(await recovery.RunAsync(new object(), () => true, () => 0, Restart) == "budget_spent" && calls == 2);
        clock.Advance(MessengerHistoryRecovery.Window - clock.Elapsed);
        Check(await recovery.RunAsync(new object(), () => true, () => 0, Restart) == "reconnected" && calls == 3);
        Console.WriteLine("PASS Messenger history recovery deduplicates each helper and allows at most one attempt per ten minutes and two per hour across replacements");
    }

    private static async Task ShutdownAndReplacementAsync()
    {
        foreach (var reason in new[] { "shutdown", "replacement" })
        {
            var clock = new Clock();
            var recovery = new MessengerHistoryRecovery(clock);
            var generation = new object();
            object? current = generation;
            var closing = false;
            clock.Waited = () =>
            {
                if (clock.Elapsed < TimeSpan.FromSeconds(2)) return;
                if (reason == "shutdown") closing = true;
                else current = new object();
            };
            var calls = 0;
            Task<string?> Restart() { calls++; return Task.FromResult<string?>(null); }
            var outcome = await recovery.RunAsync(generation, () => !closing && ReferenceEquals(current, generation), () => 1, Restart);
            Check(outcome == "superseded" && calls == 0 && clock.Elapsed == TimeSpan.FromSeconds(2));
            // A cancelled wait spent no account traffic or retry budget.
            Check(await recovery.RunAsync(new object(), () => true, () => 0, Restart) == "reconnected" && calls == 1);
        }
        Console.WriteLine("PASS Shutdown and helper replacement cancel a waiting history recovery without stopping anything or consuming its retry budget");
    }

    private static async Task FailedRestartAsync()
    {
        var clock = new Clock();
        var recovery = new MessengerHistoryRecovery(clock);
        var calls = 0;
        Task<string?> Fail() { calls++; throw new IOException("synthetic transport failure"); }
        Check(await recovery.RunAsync(new object(), () => true, () => 0, Fail) == "failed");
        Check(await recovery.RunAsync(new object(), () => true, () => 0, Fail) == "budget_spent" && calls == 1);
        var refused = new MessengerHistoryRecovery(clock);
        foreach (var code in new[] { "closing", "superseded", "not_signed_in", "reconnecting", "saved_session_unreadable", "helper_missing" })
            Check(await refused.RunAsync(new object(), () => true, () => 0, () => Task.FromResult<string?>(code)) == code);
        Check(await refused.RunAsync(new object(), () => true, () => 0, () => Task.FromResult<string?>(null)) == "reconnected");
        Console.WriteLine("PASS A failed history reconnect spends its bounded attempt and does not trigger an immediate login loop");
    }

    private static void BackendWiring()
    {
        var root = RepositoryRoot();
        var backend = File.ReadAllText(Path.Combine(root, "src/MessageLink.Backends/Services/Messenger/MessengerBackend.cs"));
        var restart = File.ReadAllText(Path.Combine(root, "src/MessageLink.Backends/Services/Messenger/MessengerBackend.Restart.cs"));
        var binding = backend.IndexOf("else if (kind == \"history_stalled\") HistoryStalled(started);", StringComparison.Ordinal);
        Check(binding > 0 && backend[..binding].LastIndexOf("Helper.Adopt(started, new(Received: (_, kind, data) =>", StringComparison.Ordinal) > 0);
        Check(restart.Contains("() => !Helper.IsClosing && !recovering && ReferenceEquals(helper, started)", StringComparison.Ordinal));
        Check(restart.Contains("RestartSavedAsync(force: false, expected: started)", StringComparison.Ordinal));
        var entered = restart.IndexOf("if (!Helper.TryEnter())", StringComparison.Ordinal);
        var sealedAt = restart.IndexOf("Helper.ReplaceAsync(force, through,", StringComparison.Ordinal);
        var connected = restart.IndexOf("await ConnectLockedAsync(cookies, adoptLegacy: true)", StringComparison.Ordinal);
        var released = restart.IndexOf("Helper.Leave()", StringComparison.Ordinal);
        var announced = restart.IndexOf("AnnounceConnected();", StringComparison.Ordinal);
        Check(entered >= 0 && entered < sealedAt && sealedAt < connected && connected < released && released < announced);
        // Both regular connect and recovery keep the same notifications which invalidate the open conversation page.
        var announceBody = backend[backend.IndexOf("private void AnnounceConnected()", StringComparison.Ordinal)..];
        Check(announceBody.Contains("RealtimeKind.Connected", StringComparison.Ordinal));
        Check(announceBody.Contains("RealtimeKind.ChatChanged", StringComparison.Ordinal));
        Check(announceBody.Contains("chats.Select(chat => Models.Qualify(chat.Id)).ToArray()", StringComparison.Ordinal));
        Check(backend.Contains("MediaNews.Forget(Models.Qualify(\"\"))", StringComparison.Ordinal));
        Check(backend.Contains("if (Helper.IsClosing || !Helper.IsCurrent(started)) throw new OperationCanceledException", StringComparison.Ordinal));
        Check(backend.Contains("if (!Helper.IsClosing && Helper.MarkReady(started))", StringComparison.Ordinal));
        Check(restart.Contains("reason=history_stalled forced=false", StringComparison.Ordinal));
        Console.WriteLine("PASS Messenger binds a stall to its exact helper, seals and reconnects under one gate, and refreshes media and conversation pages after recovery");
    }

    private sealed class Clock : TimeProvider
    {
        private long ticks;
        public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref ticks));
        public Action? Waited { get; set; }
        public void Advance(TimeSpan amount) => Interlocked.Add(ref ticks, amount.Ticks);
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + Elapsed;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                Advance(dueTime);
                Waited?.Invoke();
                ThreadPool.QueueUserWorkItem(_ => callback(state));
            }
            return new Fired();
        }
        private sealed class Fired : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Messenger history recovery regression at line {line}"); }
}
