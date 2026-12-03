using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using MessageLink.App.Services;
using MessageLink.GoogleMessages.Spike;

// How helpers end: the kill-on-close job, the bounded close, the count of contact-visible calls shutdown waits for,
// and the crash record written before the process can end. The stand-in children are Windows' own ping and findstr,
// started with no window; no provider helper, session or account is involved.
internal static class HelperLifecycleChecks
{
    private static string Ping => Path.Combine(Environment.SystemDirectory, "PING.EXE");
    private static string FindText => Path.Combine(Environment.SystemDirectory, "findstr.exe");

    public static async Task RunAsync()
    {
        JobChecks();
        await JobEndsItsProcessAsync();
        await MutationChecksAsync();
        await ConnectionChecksAsync();
        await StartAsyncChecksAsync();
        await ProcessChecksAsync();
        LogChecks();
    }

    private static void JobChecks()
    {
        // The layout Windows reads: a wrong size makes SetInformationJobObject fail, and the job never kills anything.
        Check(Marshal.SizeOf<HelperJob.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() == 144);
        using var job = HelperJob.Create(out var error);
        Check(job is not null && error == 0);
        // Not inheritable: a helper holding a copy of its own job's handle would keep the job from ever closing.
        Check(GetHandleInformation(job!, out var flags) && (flags & HandleFlagInherit) == 0);
        Console.WriteLine("PASS Helper job has the layout Windows expects and a handle no helper inherits");
    }

    private static async Task JobEndsItsProcessAsync()
    {
        var job = HelperJob.Create(out _)!;
        using var child = StartQuietly(Ping, "-n 30 127.0.0.1");
        try
        {
            Check(HelperJob.Assign(job, child) == "ok");
            Check(HelperJob.Assign(null, child) == "unavailable");
            // Closing the last handle is what a crash, Task Manager or the installer does to the app's.
            job.Dispose();
            Check(await ExitsWithinAsync(child, TimeSpan.FromSeconds(3)));
        }
        finally { End(child); }
        Console.WriteLine("PASS A process in the kill-on-close job ends when the job's last handle closes");
    }

    private static async Task MutationChecksAsync()
    {
        Check(HelperMethods.IsMutation("ui.sendText") && HelperMethods.IsMutation("ui.markRead") && HelperMethods.IsMutation("ui.createGroup"));
        Check(!HelperMethods.IsMutation("ui.typing") && !HelperMethods.IsMutation("ui.mediaStage") && !HelperMethods.IsMutation("ui.messagePage"));
        var frames = Channel.CreateUnbounded<JsonElement>();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        var requests = new HelperRequests(async (frame, _) =>
        {
            // The first frame stalls on the wire, so the next call waits behind the write gate.
            if (Interlocked.Increment(ref writes) == 1) await hold.Task;
            frames.Writer.TryWrite(JsonSerializer.Deserialize<JsonElement>(frame));
        }, () => { });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;

        var read = requests.CallAsync("ui.messagePage", null, token);
        var send = requests.CallAsync("ui.sendText", null, token, priority: true);
        // Counted while still queued behind the stalled frame, before anything of it was written.
        Check(requests.MutationsInFlight == 1);
        Check(!await requests.WhenMutationsSettledAsync(TimeSpan.FromMilliseconds(100)));
        hold.SetResult();
        var readFrame = await frames.Reader.ReadAsync(token);
        var sendFrame = await frames.Reader.ReadAsync(token);
        var typing = requests.CallAsync("ui.typing", null, token);
        Reply(requests, await frames.Reader.ReadAsync(token));
        await typing;
        Check(requests.MutationsInFlight == 1);
        Reply(requests, readFrame);
        await read;
        Check(requests.MutationsInFlight == 1 && !await requests.WhenMutationsSettledAsync(TimeSpan.FromMilliseconds(100)));
        Reply(requests, sendFrame);
        await send;
        // Settles with the answer, a moment after the caller has it.
        Check(await requests.WhenMutationsSettledAsync(TimeSpan.FromMilliseconds(500)) && requests.MutationsInFlight == 0);

        // A caller that stops waiting does not settle a send already written; its answer, or the teardown, does.
        using var giveUp = new CancellationTokenSource();
        var abandoned = requests.CallAsync("ui.react", null, giveUp.Token, priority: true);
        _ = await frames.Reader.ReadAsync(token);
        giveUp.Cancel();
        try { await abandoned; throw new Exception("Cancellation ignored"); } catch (OperationCanceledException) { }
        Check(requests.MutationsInFlight == 1);
        requests.Close();
        Check(await requests.WhenMutationsSettledAsync(TimeSpan.FromMilliseconds(500)));

        // Refused before it was written: settled at once, nothing left for shutdown to wait on.
        var refused = requests.CallAsync("ui.sendText", null, token, priority: true);
        try { await refused; throw new Exception("Closed generation accepted a send"); } catch (Exception failure) when (failure is IOException or OperationCanceledException) { }
        Check(requests.MutationsInFlight == 0);
        Console.WriteLine("PASS Shutdown waits for contact-visible calls from the moment they are made until they are answered or torn down, and never for reads or typing");
    }

    // The process start leaves the caller's thread and the connection is still built on the caller's context; a
    // shutdown that begins while the process is starting kills it instead of leaving a helper nothing owns.
    private static async Task StartAsyncChecksAsync()
    {
        var lines = new ConcurrentQueue<string>();
        var previous = HelperConnection.Trace;
        HelperConnection.Trace = lines.Enqueue;
        try
        {
            var live = HelperConnection.LiveCount;
            var before = Process.GetProcessesByName("findstr").Length;
            using var context = new SingleThreadContext();
            await context.RunAsync(async () =>
            {
                var home = Environment.CurrentManagedThreadId;
                Check(!Thread.CurrentThread.IsThreadPoolThread);
                var connection = await HelperConnection.StartAsync(FindText, "x");
                Check(connection.SpawnedOnPool && connection.JobPlacement == "ok" && HelperConnection.LiveCount == live + 1);
                // Back where it was called from, so handlers attached next to the start see every event.
                Check(Environment.CurrentManagedThreadId == home);
                await connection.DisposeAsync();
                Check(HelperConnection.LiveCount == live);

                try
                {
                    HelperConnection.AfterSpawn = () => HelperConnection.RefuseStarts = true;
                    try { _ = await HelperConnection.StartAsync(FindText, "x"); throw new Exception("Helper started during shutdown"); }
                    catch (IOException) { }
                }
                finally { HelperConnection.AfterSpawn = null; HelperConnection.RefuseStarts = false; }
                Check(HelperConnection.LiveCount == live);

                using var giveUp = new CancellationTokenSource();
                HelperConnection.AfterSpawn = giveUp.Cancel;
                try
                {
                    try { _ = await HelperConnection.StartAsync(FindText, "x", giveUp.Token); throw new Exception("Helper kept after its caller gave up"); }
                    catch (OperationCanceledException) { }
                }
                finally { HelperConnection.AfterSpawn = null; }
                Check(HelperConnection.LiveCount == live);
            });
            // The two discarded processes are ended, not left running.
            var clock = Stopwatch.StartNew();
            while (Process.GetProcessesByName("findstr").Length > before && clock.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(50);
            Check(Process.GetProcessesByName("findstr").Length == before);
            Check(lines.Any(line => line.StartsWith("helper start name=findstr job=ok spawn_ms=", StringComparison.Ordinal) && line.EndsWith(" thread=pool", StringComparison.Ordinal)));
            Check(lines.Contains("helper start refused name=findstr reason=shutdown"));
            Check(lines.All(line => line.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '=' or '_' or '-')));
        }
        finally { HelperConnection.Trace = previous; }

        // Where it is wired: every service's launch start goes through the offloading factory.
        var root = RepositoryRoot();
        var backends = Directory.EnumerateFiles(Path.Combine(root, "src", "MessageLink.Backends"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)).ToArray();
        // Only the transport's own factory constructs a connection.
        Check(backends.Where(file => File.ReadAllText(file).Contains("new HelperConnection(", StringComparison.Ordinal)).Select(Path.GetFileName).SequenceEqual(["HelperConnection.cs"]));
        foreach (var file in new[] { "GoogleMessages/GoogleMessagesBackend.cs", "GoogleMessages/GoogleMessagesBackend.Authentication.cs", "GoogleVoice/GoogleVoiceAccounts.cs", "Messenger/MessengerBackend.cs", "Instagram/InstagramBackend.cs" })
        {
            var text = File.ReadAllText(Path.Combine(root, "src", "MessageLink.Backends", "Services", file.Replace('/', Path.DirectorySeparatorChar)));
            Check(text.Split("await Helpers.StartAsync(").Length + text.Split("await owner.Helpers.StartAsync(").Length - 2 == 1);
        }
        // ...and the supervisor's launcher alone starts one: nothing else in the backends asks for a process.
        Check(backends.Where(file => File.ReadAllText(file).Contains("HelperConnection.StartAsync(", StringComparison.Ordinal)).Select(Path.GetFileName).Order()
            .SequenceEqual(["HelperProcesses.cs"]));
        Console.WriteLine("PASS A helper's process starts off the calling thread, the connection is built back on it, and a shutdown during the start ends the process");
    }

    // A context that runs everything on one dedicated thread, as the UI thread does.
    private sealed class SingleThreadContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback, object?)> queue = new();
        public SingleThreadContext()
        {
            new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach (var (callback, state) in queue.GetConsumingEnumerable()) callback(state);
            }) { IsBackground = true }.Start();
        }
        public override void Post(SendOrPostCallback d, object? state) => queue.Add((d, state));
        public Task RunAsync(Func<Task> body)
        {
            var done = new TaskCompletionSource();
            Post(async _ =>
            {
                try { await body(); done.SetResult(); }
                catch (Exception failure) { done.SetException(failure); }
            }, null);
            return done.Task;
        }
        public void Dispose() => queue.CompleteAdding();
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static async Task ConnectionChecksAsync()
    {
        var lines = new ConcurrentQueue<string>();
        var previous = HelperConnection.Trace;
        HelperConnection.Trace = lines.Enqueue;
        try
        {
            var live = HelperConnection.LiveCount;
            var (ended, killed) = HelperConnection.Exits;

            // One that stops once its input ends, as every helper does between calls.
            var listening = new HelperConnection(FindText, "x");
            Check(listening.JobPlacement == "ok" && HelperConnection.LiveCount == live + 1);
            await listening.DisposeAsync();
            Check(HelperConnection.Exits == (ended + 1, killed) && HelperConnection.LiveCount == live);

            // One that ignores the end of its input, as a helper busy in a long inline call does: killed, and only
            // after the three seconds it is given.
            // Silent, as ping is not: a helper that writes something other than a frame is stopped at once.
            var busy = new HelperConnection(Path.Combine(Environment.SystemDirectory, "waitfor.exe"), $"/t 30 harness{Guid.NewGuid():N}");
            var clock = Stopwatch.StartNew();
            await busy.DisposeAsync();
            Check(clock.Elapsed >= TimeSpan.FromSeconds(2.5) && clock.Elapsed < TimeSpan.FromSeconds(6));
            Check(HelperConnection.Exits == (ended + 1, killed + 1) && HelperConnection.LiveCount == live);

            // What no backend closed, shutdown's sweep does.
            _ = new HelperConnection(FindText, "x");
            Check(HelperConnection.LiveCount == live + 1);
            Check(await HelperConnection.StopAllAsync(TimeSpan.FromSeconds(4)) && HelperConnection.LiveCount == live);

            // Once shutdown has begun, nothing starts another.
            HelperConnection.RefuseStarts = true;
            try
            {
                try { _ = new HelperConnection(FindText, "x"); throw new Exception("Helper started during shutdown"); }
                catch (IOException) { }
            }
            finally { HelperConnection.RefuseStarts = false; }
            Check(HelperConnection.LiveCount == live);

            // Fixed words, the executable's name, counts and exit codes: nothing a helper said.
            Check(lines.Any(line => line == "helper start name=findstr job=ok") && lines.Any(line => line.StartsWith("helper exit name=findstr how=eof ms=", StringComparison.Ordinal)));
            Check(lines.Any(line => line.StartsWith("helper exit name=waitfor how=killed ms=", StringComparison.Ordinal)) && lines.Contains("helper start refused name=findstr reason=shutdown"));
            Check(lines.All(line => line.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '=' or '_' or '-')));
        }
        finally { HelperConnection.Trace = previous; }

        // The bound holds whatever the closes do: one finishes, one fails, one never returns.
        var never = new TaskCompletionSource();
        var timer = Stopwatch.StartNew();
        var finished = await HelperConnection.WithinAsync([() => Task.CompletedTask, () => Task.FromException(new IOException()), () => never.Task], TimeSpan.FromMilliseconds(200));
        Check(finished == 2 && timer.Elapsed < TimeSpan.FromSeconds(2));
        Console.WriteLine("PASS Helper connections record how each helper ended, kill one that ignores its input after the bound, and start none once shutdown begins");
    }

    private static async Task ProcessChecksAsync()
    {
        using var stranger = StartQuietly(Ping, "-n 30 127.0.0.1");
        try
        {
            var started = stranger.StartTime;
            var found = HelperProcesses.Running(Environment.SystemDirectory, ["PING"], started.AddSeconds(1), out _).Where(helper => helper.Id == stranger.Id).ToArray();
            Check(found is [{ Name: 0, Before: true }] && found[0].Started == started);
            // Started after the cutoff: this launch's own, never a leftover.
            Check(HelperProcesses.Running(Environment.SystemDirectory, ["PING"], started.AddSeconds(-1), out _).Single(helper => helper.Id == stranger.Id) is { Before: false });
            // Another folder's helper (the development copy's) is never counted as this one's.
            Check(!HelperProcesses.Running(Path.GetTempPath(), ["PING"], DateTime.MaxValue, out _).Any(helper => helper.Id == stranger.Id));
            // An id whose process is no longer the one recorded is left alone.
            Check(HelperProcesses.WaitThenEnd([(stranger.Id, started.AddSeconds(-5))], TimeSpan.FromMilliseconds(100)) == 0 && !stranger.HasExited);
            Check(HelperProcesses.WaitThenEnd([(stranger.Id, started)], TimeSpan.FromMilliseconds(100)) == 1);
            Check(await ExitsWithinAsync(stranger, TimeSpan.FromSeconds(2)));
        }
        finally { End(stranger); }
        Console.WriteLine("PASS Launch counts helpers by install folder and start time, and exit ends only its own by id and start time");
    }

    private static void LogChecks()
    {
        foreach (var log in new[] { typeof(AppLog), typeof(MessageLink.App.Services.GoogleMessages.GoogleMessagesLog), typeof(MessageLink.App.Services.GoogleVoice.GoogleVoiceLog), typeof(MessageLink.App.Services.Instagram.InstagramLog) })
            Check(log.GetMethod("Flush", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static) is not null);
        var recording = Diagnostics.Recording;
        try
        {
            Diagnostics.Recording = false;
            var before = File.Exists(AppLog.FilePath) ? new FileInfo(AppLog.FilePath).Length : 0;
            AppLog.WriteNow("contract check crash line");
            AppLog.Flush();
            Check((File.Exists(AppLog.FilePath) ? new FileInfo(AppLog.FilePath).Length : 0) == before);
        }
        finally { Diagnostics.Recording = recording; }
        // Only against a scratch data folder: this writes to the app's own log.
        if (!AppPaths.IsIsolated) { Console.WriteLine("SKIP A crash line is on disk when WriteNow returns (set MESSAGELINK_DATA_ROOT)"); return; }
        var marker = "contract check crash line " + Guid.NewGuid().ToString("N");
        AppLog.WriteNow(marker);
        // No wait of any kind: the line is on disk when WriteNow returns, or the crash that called it left nothing.
        Check(File.ReadAllText(AppLog.FilePath).Contains(marker, StringComparison.Ordinal));
        Console.WriteLine("PASS Every log can be flushed on the spot, and a crash line is on disk when WriteNow returns");
    }

    private static Process StartQuietly(string executable, string arguments) =>
        Process.Start(new ProcessStartInfo(executable, arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;

    private static async Task<bool> ExitsWithinAsync(Process process, TimeSpan bound)
    {
        try { await process.WaitForExitAsync().WaitAsync(bound); return true; }
        catch (TimeoutException) { return false; }
    }

    private static void End(Process process) { try { if (!process.HasExited) process.Kill(); } catch (Exception) { } }

    private static void Reply(HelperRequests requests, JsonElement frame) =>
        requests.Accept(JsonSerializer.SerializeToElement(new { id = frame.GetProperty("id").GetInt32(), result = "ok" }));

    private const uint HandleFlagInherit = 1;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetHandleInformation(SafeHandle handle, out uint flags);

    private static void Check(bool condition) { if (!condition) throw new Exception("Helper lifecycle regression"); }
}
