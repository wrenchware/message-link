using System.Text.RegularExpressions;
using System.Threading.Channels;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// The launch's still-loading sign: when the launch counts as settled (StartupProgress), what the dot's tooltip says and
// how far the taskbar's fill goes, the catch-up count the backends report into (CatchUpRuns), the sync coordinator's
// full-resync signal, and the wiring into the window. The dot and the taskbar themselves are drawn by the merged
// probe's "loading" part (StartupDotProbeChecks); the window's timing is checked here in its source.
internal static class StartupProgressChecks
{
    private static readonly TimeSpan S = TimeSpan.FromSeconds(1);

    public static async Task RunAsync()
    {
        NothingSetUp();
        Phases();
        ConnectionAndResyncInEitherOrder();
        await CatchUpAsync();
        Failures();
        Cap();
        Fraction();
        await CatchUpRunsAsync();
        await ResyncSignalAsync();
        Wiring();
    }

    // A first run with nothing set up has nothing to load: settled at once, never shown.
    private static void NothingSetUp()
    {
        var progress = new StartupProgress([]);
        Check(progress.Pending().Count == 0 && progress.Fraction() == 1);
        var settled = progress.Evaluate(TimeSpan.FromMilliseconds(40));
        Check(settled is { Reason: "all", Pending: 0, Services: 0 } && settled.At == TimeSpan.FromMilliseconds(40));
        Check(progress.Evaluate(S) is null && ReferenceEquals(progress.Settled, settled));
        Console.WriteLine("PASS Startup progress: with no service set up the launch settles at once, once");
    }

    // Each service goes Connecting, then Catching up where it has one, then Syncing until a full resync that began
    // after it connected; the tooltip groups them by phase in the app's service order, a name once a line.
    private static void Phases()
    {
        string[] scopes = ["instagram:", "gvoice:b:", "messenger:", "google-direct:", "gvoice:a:"];
        var running = new HashSet<string>();
        var progress = new StartupProgress(scopes, running.Contains);
        Check(Text(progress) == "Connecting · Google Messages, Messenger, Instagram, Google Voice");
        Check(progress.Pending().Count == 5);
        progress.Connected("messenger:", 2 * S);
        progress.Connected("google-direct:", 3 * S);
        running.Add("google-direct:");
        progress.Connected("gvoice:a:", 3 * S);
        Check(Text(progress) == "Connecting · Instagram, Google Voice\nCatching up · Google Messages\nSyncing · Messenger, Google Voice");
        progress.Resynced(4 * S);
        Check(Text(progress) == "Connecting · Instagram, Google Voice\nCatching up · Google Messages");
        progress.Connected("instagram:", 5 * S); progress.Connected("gvoice:b:", 5 * S);
        running.Remove("google-direct:");
        // Google's catch-up ended and it was resynced at 4 s, after its 3 s connection.
        Check(Text(progress) == "Syncing · Instagram, Google Voice");
        Check(progress.Evaluate(6 * S) is null);
        progress.Resynced(5.5 * S);
        Check(progress.Pending().Count == 0 && progress.Evaluate(7 * S) is { Reason: "all", Pending: 0, Services: 5 });
        // An event for a service not set up as the launch began is not the launch's.
        var other = new StartupProgress(["messenger:"]);
        other.Connected("instagram:", S);
        Check(other.Scopes.Count == 1 && Text(other) == "Connecting · Messenger");
        Check(StartupProgress.Describe([]).Count == 0 && StartupProgress.Word(StartupPhase.CatchingUp) == "Catching up");
        Console.WriteLine("PASS Startup progress: Connecting, Catching up and Syncing per service, grouped by phase in service order, each name once");
    }

    // The window hears of a connection through a queue, so a resync that began after it can be applied first; and a
    // service that connects again needs a resync after its new connection.
    private static void ConnectionAndResyncInEitherOrder()
    {
        var progress = new StartupProgress(["messenger:", "instagram:"]);
        progress.Resynced(5 * S);
        progress.Connected("messenger:", 4 * S);
        Check(!progress.Pending().Any(item => item.Service == "Messenger"));
        // One that began before the connection did not read it.
        progress.Connected("instagram:", 6 * S);
        progress.Resynced(5.5 * S);
        Check(Text(progress) == "Syncing · Instagram");
        progress.Resynced(6 * S);
        Check(progress.Pending().Count == 0);
        // Connected again later: read again after it. An older report of a connection changes nothing.
        progress.Connected("messenger:", 8 * S);
        Check(Text(progress) == "Syncing · Messenger");
        progress.Connected("messenger:", 7 * S);
        progress.Resynced(9 * S);
        Check(progress.Pending().Count == 0 && progress.IsConnected("messenger:"));
        Console.WriteLine("PASS Startup progress: a resync counts for a service only if it began after that service connected, whichever is heard first");
    }

    private static async Task CatchUpAsync()
    {
        var runs = new CatchUpRuns();
        var progress = new StartupProgress(["google-direct:", "instagram:"], runs.IsRunning);
        var google = new TaskCompletionSource();
        var instagram = new TaskCompletionSource();
        progress.Connected("google-direct:", S); progress.Connected("instagram:", S);
        // Without a catch-up reported (the backend's hook missing, or history indexing off), connected and resynced is
        // done.
        progress.Resynced(2 * S);
        Check(progress.Pending().Count == 0);
        _ = runs.Track("google-direct:", google.Task);
        _ = runs.Track("instagram:", instagram.Task);
        Check(Text(progress) == "Catching up · Google Messages, Instagram");
        google.SetResult();
        await Until(() => !runs.IsRunning("google-direct:"));
        Check(Text(progress) == "Catching up · Instagram" && progress.Evaluate(3 * S) is null);
        instagram.SetException(new InvalidOperationException("catch-up failed"));
        await Until(() => !runs.IsRunning("instagram:"));
        _ = instagram.Task.Exception;
        Check(progress.Evaluate(4 * S) is { Reason: "all" });
        Console.WriteLine("PASS Startup progress: a running catch-up holds its service at Catching up until it ends, however it ends");
    }

    // A service that could not connect, or waits on a sign-in, is not loading; connecting after all undoes that.
    private static void Failures()
    {
        var progress = new StartupProgress(["google-direct:", "messenger:", "instagram:"]);
        progress.Connected("google-direct:", S);
        progress.Resynced(2 * S);
        progress.Unavailable("messenger:");
        Check(Text(progress) == "Connecting · Instagram");
        progress.Unavailable("instagram:");
        progress.Connected("instagram:", 3 * S);
        Check(Text(progress) == "Syncing · Instagram");
        progress.Unavailable("instagram:");
        Check(progress.Evaluate(4 * S) is { Reason: "all", Pending: 0, Services: 3 });
        Console.WriteLine("PASS Startup progress: a service that failed or needs signing in counts as settled, and connecting later undoes it");
    }

    // Thirty seconds from process start ends the launch whatever is pending, said by phase; and it stays ended.
    private static void Cap()
    {
        var running = new HashSet<string> { "google-direct:" };
        var progress = new StartupProgress(["google-direct:", "messenger:", "gvoice:a:", "gvoice:b:"], running.Contains);
        progress.Connected("google-direct:", S); progress.Connected("messenger:", S);
        Check(progress.Evaluate(StartupProgress.Cap - TimeSpan.FromMilliseconds(1)) is null && progress.Settled is null);
        var settled = progress.Evaluate(StartupProgress.Cap);
        Check(settled is { Reason: "cap", Pending: 4, Services: 4, Connecting: 2, CatchingUp: 1, Syncing: 1 });
        running.Clear(); progress.Connected("gvoice:a:", 31 * S); progress.Connected("gvoice:b:", 31 * S); progress.Resynced(32 * S);
        Check(progress.Evaluate(33 * S) is null && ReferenceEquals(progress.Settled, settled) && progress.Fraction() == 1);
        Check(StartupProgress.Cap == TimeSpan.FromSeconds(30));
        Console.WriteLine("PASS Startup progress: the 30 s cap settles a launch still pending, counted by phase, and nothing later unsettles it");
    }

    // Connecting is half of each service's share, a catch-up (or none) three tenths and the resync a fifth; never
    // backwards.
    private static void Fraction()
    {
        var running = new HashSet<string>();
        var progress = new StartupProgress(["google-direct:", "messenger:"], running.Contains);
        Check(progress.Fraction() == 0);
        progress.Connected("messenger:", S);
        Check(Near(progress.Fraction(), .4));
        progress.Connected("google-direct:", S);
        Check(Near(progress.Fraction(), .8));
        // Google's catch-up starts after its connection counted it as done: the fill holds rather than going back.
        running.Add("google-direct:");
        Check(Near(progress.Fraction(), .8));
        progress.Resynced(2 * S);
        Check(Near(progress.Fraction(), .85));
        running.Clear();
        Check(Near(progress.Fraction(), 1));
        var failed = new StartupProgress(["messenger:", "instagram:"]);
        failed.Unavailable("instagram:");
        Check(Near(failed.Fraction(), .5));
        Console.WriteLine("PASS Startup progress: the taskbar fill weighs connecting, catching up and the resync, counts a failure as done and never goes back");
    }

    private static async Task CatchUpRunsAsync()
    {
        var runs = new CatchUpRuns();
        Check(!runs.IsRunning("instagram:"));
        var first = new TaskCompletionSource(); var second = new TaskCompletionSource();
        var tracked = runs.Track("instagram:", first.Task);
        Check(ReferenceEquals(tracked, first.Task) && runs.IsRunning("instagram:") && !runs.IsRunning("google-direct:"));
        _ = runs.Track("instagram:", second.Task);
        first.SetResult();
        // Fixed: a run that should still count as running has no event to wait for, only time for it to be wrongly dropped.
        await Task.Delay(20);
        Check(runs.IsRunning("instagram:"));
        second.SetCanceled();
        await Until(() => !runs.IsRunning("instagram:"));
        _ = runs.Track("google-direct:", Task.CompletedTask);
        await Until(() => !runs.IsRunning("google-direct:"));
        Check(ReferenceEquals(CatchUpRuns.Shared, CatchUpRuns.Shared));
        Console.WriteLine("PASS Catch-up runs: counted from Track until the task ends (done, failed or cancelled), overlapping ones counted apart");
    }

    // The coordinator says when the list has been applied as a full resync, with when that resync began: on connecting,
    // not for an ordinary batch, and also for the retry after a failed one, which carries no events and so has no tap.
    private static async Task ResyncSignalAsync()
    {
        foreach (var failFirst in new[] { false, true })
        {
            var feed = new Feed(); var backend = new Backend { FailFirst = failFirst };
            using var chats = new ChatListViewModel(new InboxState(backend));
            using var history = new ConversationViewModel(backend, new());
            using var outbox = new Outbox(backend);
            using var composer = new ComposerViewModel(backend, outbox);
            using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats.Inbox, history, composer, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
            var resyncs = new List<(TimeSpan Began, TimeSpan Heard)>();
            var taps = 0;
            sync.ListResynced += (_, began) => { lock (resyncs) resyncs.Add((began, ProgressIndicator.SinceLaunch)); };
            sync.BatchApplied += (_, _) => Interlocked.Increment(ref taps);
            (TimeSpan Began, TimeSpan Heard)[] Resyncs() { lock (resyncs) return [.. resyncs]; }
            var before = ProgressIndicator.SinceLaunch;
            sync.Start();
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected, Scope: "messenger:"));
            await Until(() => Resyncs().Length == 1 && chats.Chats.Count == 1);
            var first = Resyncs()[0];
            Check(first.Began >= before && first.Began <= first.Heard);
            // A failed first resync was tapped with nothing applied; the retry that succeeded carries no events and is
            // heard only here.
            Check(failFirst ? backend.Snapshots == 2 : backend.Snapshots == 1);
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.ChatChanged, "c"));
            await Until(() => Volatile.Read(ref taps) >= (failFirst ? 1 : 2));
            // Fixed: a second resync that should not happen has no event to wait for, only time for it to happen.
            await Task.Delay(300);
            Check(Resyncs().Length == 1);
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.ResyncRequired));
            await Until(() => Resyncs().Length == 2);
            Check(Resyncs()[1].Began > first.Began);
            await sync.StopAsync();
        }
        {
            // A throwing listener leaves the sync live and is reported by its type alone.
            var feed = new Feed(); var backend = new Backend();
            using var chats = new ChatListViewModel(new InboxState(backend));
            using var history = new ConversationViewModel(backend, new());
            using var outbox = new Outbox(backend);
            using var composer = new ComposerViewModel(backend, outbox);
            using var sync = new SyncViewModel(feed, backend, new Dispatcher(), chats.Inbox, history, composer, outbox) { ResyncDelay = Quick.Resync, HistoryRetry = Quick.HistoryRetry };
            var lines = new List<string>();
            sync.Allocated += (_, line) => { lock (lines) lines.Add(line); };
            sync.ListResynced += (_, _) => throw new InvalidOperationException("listener");
            sync.Start();
            await feed.Events.Writer.WriteAsync(new(RealtimeKind.Connected));
            await Until(() => composer.IsLive && sync.ConnectionState == SyncState.Live);
            lock (lines) Check(lines.Contains("resync listener failed error=InvalidOperationException"));
            await sync.StopAsync();
        }
        Console.WriteLine("PASS Sync: the list's full resync is announced with when it began, on connecting and on the retry after a failure, never for an ordinary batch");
    }

    private static void Wiring()
    {
        var xaml = Source("src/MessageLink.App/MainWindow.xaml");
        var header = xaml[xaml.IndexOf("x:Name=\"ScopePills\"", StringComparison.Ordinal)..];
        header = header[..header.IndexOf("x:Name=\"ChatNotices\"", StringComparison.Ordinal)];
        var dot = header.IndexOf("<views:StartupDot x:Name=\"StartupDot\" Grid.Column=\"1\"/>", StringComparison.Ordinal);
        Check(dot > header.IndexOf("x:Name=\"FilterGroupBorder\"", StringComparison.Ordinal) && dot < header.IndexOf("x:Name=\"ChatHeaderActions\"", StringComparison.Ordinal));
        Check(Source("src/MessageLink.App/MainWindow.ChatMenu.cs").Contains("Views.StartupDot.Place(StartupDot, wrap, ChatHeaderActions.DesiredSize.Width, ScopePills.ColumnSpacing)", StringComparison.Ordinal));
        var view = Source("src/MessageLink.App/Views/StartupDot.cs");
        Check(view.Contains("Low = .3f, High = .85f, Resting = .6f", StringComparison.Ordinal) && view.Contains("TimeSpan.FromMilliseconds(1800)", StringComparison.Ordinal) &&
            view.Contains("FadeInMs = 300, FadeOutMs = 400", StringComparison.Ordinal) && view.Contains("Width=\"6\" Height=\"6\"", StringComparison.Ordinal) &&
            view.Contains("{ThemeResource AccentFillColorDefaultBrush}", StringComparison.Ordinal) && view.Contains("AnimationIterationBehavior.Forever", StringComparison.Ordinal));
        Console.WriteLine("PASS Startup indicator: the dot sits in the list header's gap beside its buttons, on their row when they wrap, and breathes 0.3-0.85 over 1.8 s");

        var window = Source("src/MessageLink.App/MainWindow.xaml.cs");
        Check(Regex.IsMatch(window, @"InitializeStartupReveal\(\);\s*InitializeStartupIndicator\(\);"));
        // The phone's connect says when it has ended, connected or not. The other services are the server's to restore:
        // the server's first state settles what it already has (NoteServerConnected), and the window starts no restore
        // of its own.
        Check(Regex.IsMatch(window, @"phone = Connection\.ConnectCommand\.ExecuteAsync\(null\);(\s*//[^\n]*)*\s*NoteLaunchAttempt\(""google-direct:"", phone\);"));
        Check(Source("src/MessageLink.App/MainWindow.LocalServer.cs").Contains("NoteServerConnected();", StringComparison.Ordinal));
        foreach (var file in new[] { "MainWindow.GoogleVoice.cs", "MainWindow.Messenger.cs", "MainWindow.Instagram.cs" })
            Check(!Source("src/MessageLink.App/" + file).Contains("RestoreAsync(", StringComparison.Ordinal));
        var indicator = Source("src/MessageLink.App/MainWindow.StartupIndicator.cs");
        // Not before the avatar gate has opened and the window has been on screen for 1.5 s; Windows' animation setting
        // obeyed.
        Check(indicator.Contains("TimeSpan.FromSeconds(1.5)", StringComparison.Ordinal) && indicator.Contains("now - shown < IndicatorQuiet || Views.AvatarGate.IsClosed", StringComparison.Ordinal) &&
            indicator.Contains("AppWindow.IsVisible && !HeldForLaunch", StringComparison.Ordinal) && indicator.Contains("StartupDot.Show(Views.Motion.Enabled)", StringComparison.Ordinal) &&
            indicator.Contains("StartupDot.Hide(Views.Motion.Enabled", StringComparison.Ordinal));
        foreach (var line in new[] { "startup settled ms=", "reason={settled.Reason} pending={settled.Pending}", "startup indicator shown_after_ms=", "hidden_after_ms=",
            "startup indicator not_shown reason=", "startup taskbar outcome=" })
            Check(indicator.Contains(line, StringComparison.Ordinal));
        // Once settled nothing listens or ticks again: later reconnects and resyncs stay silent.
        var end = indicator[indicator.IndexOf("private void EndStartupWatch", StringComparison.Ordinal)..];
        Check(end.Contains("startupTimer?.Stop()", StringComparison.Ordinal) && end.Contains("Sync.ListResynced -= StartupResynced", StringComparison.Ordinal) &&
            end.Contains("ConnectionHealth.Connected -= startupConnected", StringComparison.Ordinal));
        Check(Source("src/MessageLink.Backends/Services/Instagram/InstagramBackend.CatchUp.cs").Contains("CatchUpRuns.Shared.Track(\"instagram:\", Task.Run(() => CatchUpAsync(started, candidates)))", StringComparison.Ordinal));
        var taskbar = Source("src/MessageLink.App/Services/TaskbarProgress.cs");
        Check(taskbar.Contains("56FDF344-FD6D-11D0-958A-006097C9A090", StringComparison.Ordinal) && taskbar.Contains("if (Failure is not null || window == 0) return;", StringComparison.Ordinal));
        var sync = Source("src/MessageLink.Presentation/Services/FeedBatcher.cs");
        Check(Regex.IsMatch(sync, @"var began = ProgressIndicator\.SinceLaunch;\s*if \(pass\.Events\.Count > 0 \|\| pass\.Full\) await chats\.ApplyEventsAsync"));
        Console.WriteLine("PASS Startup indicator: shown only after the avatars and 1.5 s on screen, fed by each launch attempt and catch-up, logged once, silent once settled");
    }

    private static string Text(StartupProgress progress) => string.Join("\n", StartupProgress.Describe(progress.Pending()));
    private static bool Near(double value, double expected) => Math.Abs(value - expected) < 1e-9;

    private static string Source(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Startup progress assertion failed at StartupProgressChecks.cs:{line}"); }

    private sealed class Dispatcher : IUiDispatcher { public Task InvokeAsync(Func<Task> action) => action(); }
    private sealed class Feed : IRealtimeFeed
    {
        public Channel<RealtimeEvent> Events { get; } = Channel.CreateUnbounded<RealtimeEvent>();
        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            await foreach (var change in Events.Reader.ReadAllAsync(cancellationToken)) await receive(change, cancellationToken);
        }
    }
    private sealed class Backend : IChatReader, IMessageSender
    {
        public bool FailFirst { get; init; }
        public int Snapshots;
        private static ChatSummary Chat(string id) => new(id, "a", id, "Network", "single", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref Snapshots) == 1 && FailFirst) throw new HttpRequestException("Fixture offline");
            return Task.FromResult(new Page<ChatSummary>([Chat("c")], false, null, null));
        }
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat(chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new Exception("Sync must never submit a message");
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new Exception("No pending messages in this fixture");
    }
}
