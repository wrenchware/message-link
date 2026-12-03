using System.Diagnostics;
using System.Text.Json;
using MessageLink.App.Services.Helpers;

// A Messenger helper's lifecycle, run with every harness: a call cancelled mid-answer leaves its
// helper running and the next call its own answer, a dying helper's last words are kept as its reason, and a busy
// helper ends with its parent however the parent ends. The stand-ins are this harness started again with a child flag
// (a helper that answers slowly or dies noisily, and an app that starts one and is then killed): no provider helper,
// session, account or network is involved.
internal static class LifecycleProbeChecks
{
    private const string HelperFlag = "--lifecycle-helper", ParentFlag = "--lifecycle-parent";
    // How long the stand-in takes over its slow call. The cancellation it checks happens as soon as the call has
    // started, so a fraction of a second shows it.
    private static readonly TimeSpan Slow = TimeSpan.FromMilliseconds(300);

    // The children run nothing of the harness: the module initializer skips its data root for them, and Program returns
    // what this does before its first line.
    public static bool IsChild(string[] args) => args.Length > 0 && args[0] is HelperFlag or ParentFlag;

    public static Task<int> RunChildAsync(string[] args) => args[0] == HelperFlag ? HelperAsync() : ParentAsync();

    public static async Task RunAsync()
    {
        // Cancelling a call must not end the helper, and the next call must still get its own answer.
        await using (var helper = Start(HelperFlag))
        {
            using var cancelled = new CancellationTokenSource();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            helper.Received += (kind, _) => { if (kind == "started") started.TrySetResult(); };
            helper.Disconnected += () => disconnected.TrySetResult();
            var pending = helper.CallAsync("slow", null, cancelled.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancelled.Cancel();
            try { await pending; Check(false, "the cancelled call reports cancellation"); }
            catch (OperationCanceledException) { }
            // Past the end of the slow call and well beyond: a helper ended by the cancellation goes at once.
            var died = await Task.WhenAny(disconnected.Task, Task.Delay(Slow * 3)) == disconnected.Task;
            Check(!died, "the helper survives an ordinary cancellation");
            // The abandoned answer must have been consumed, not left for whoever calls next.
            var next = await helper.CallAsync("echo", null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            Check(next.TryGetProperty("echoed", out var echoed) && echoed.GetString() == "echo",
                "the next call receives its own answer, not the abandoned one");
        }
        Console.WriteLine("PASS Lifecycle: a cancelled helper call reports cancellation, leaves the helper running, and the next call gets its own answer");

        // What a dying helper says last is the reason it died; the startup chatter is not.
        await using (var helper = Start(HelperFlag))
        {
            await helper.CallAsync("diagnostics", null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            for (var wait = 0; wait < 100 && helper.LastError?.Contains("fatal error") != true; wait++) await Task.Delay(20);
            Check(helper.LastError?.Contains("fatal error") == true, "the fatal reason is kept");
        }
        Console.WriteLine("PASS Lifecycle: the fatal line a helper writes last is kept as its reason");

        // A helper whose output can no longer be read is stopped: its owner starts another on the same account. The
        // stand-in writes a line that isn't JSON and stays busy past the end of its input, so only that stop can end
        // it.
        await using (var helper = Start(HelperFlag))
        {
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            helper.Disconnected += () => disconnected.TrySetResult();
            var id = helper.ProcessId;
            _ = helper.CallAsync("garble", null, CancellationToken.None).ContinueWith(call => _ = call.Exception, TaskScheduler.Default);
            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Check(helper.LastError?.Contains("the connection to the helper failed (JsonReaderException)", StringComparison.Ordinal) == true, "the failure is named by its type");
            Check(await ExitsWithinAsync(id, TimeSpan.FromSeconds(2)), "a helper nobody can read is stopped");
        }
        Console.WriteLine("PASS Lifecycle: a helper whose output can no longer be read is stopped, not left running");

        // However the app ends, its helpers end with it: the stand-in helper is busy and ignores the end of its input,
        // so only the kill-on-close job can end it within the bound.
        using (var parent = Process.Start(new ProcessStartInfo(Executable, Arguments(ParentFlag))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!)
        {
            string[] said;
            try { said = (await parent.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))?.Split(' ') ?? []; }
            finally { parent.Kill(); }
            await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(said is ["ok", _], "the helper was placed in the kill-on-close job");
            Check(said is [_, var id] && await ExitsWithinAsync(int.Parse(id), TimeSpan.FromSeconds(2)), "the busy helper ends within 2 s of its parent being killed");
        }
        Console.WriteLine("PASS Lifecycle: a busy helper is placed in the kill-on-close job and ends within 2 s of its parent being killed");
    }

    // This harness, started again: its own executable, or dotnet with its assembly when it was run that way.
    private static string Executable => Environment.ProcessPath!;
    private static string Arguments(string flag) =>
        Path.GetFileNameWithoutExtension(Executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? $"\"{typeof(LifecycleProbeChecks).Assembly.Location}\" {flag}" : flag;
    private static HelperConnection Start(string flag) => new(Executable, Arguments(flag));

    // The stand-in helper: one JSON request a line, answered with what it asked; slow, hang and diagnostics as above.
    private static async Task<int> HelperAsync()
    {
        while (await Console.In.ReadLineAsync() is { } line)
        {
            using var request = JsonDocument.Parse(line);
            var root = request.RootElement;
            var method = root.GetProperty("method").GetString();
            if (method == "slow")
            {
                Console.WriteLine("{\"event\":\"started\",\"result\":{}}");
                await Task.Delay(Slow);
            }
            // Busy past the end of its input, as a helper in the middle of a long inline call is: only its job ends it.
            if (method == "hang") { await Task.Delay(TimeSpan.FromSeconds(30)); return 0; }
            if (method == "garble") { Console.WriteLine("not a helper frame"); await Console.Out.FlushAsync(); await Task.Delay(TimeSpan.FromSeconds(30)); return 0; }
            if (method == "diagnostics")
            {
                Console.Error.WriteLine("synthetic startup one");
                Console.Error.WriteLine("synthetic startup two");
                Console.Error.WriteLine("synthetic startup three");
                Console.Error.WriteLine("fatal error: synthetic failure");
                await Console.Error.FlushAsync();
                await Task.Delay(100);
            }
            Console.WriteLine(JsonSerializer.Serialize(new { id = root.GetProperty("id").GetInt32(), result = new { ok = true, echoed = method } }));
        }
        return 0;
    }

    // The app stand-in: starts a helper through the shared connection, sets it busy, says which process it is and where
    // it was placed, and then waits to be ended the way Task Manager ends an app, with nothing closed.
    private static async Task<int> ParentAsync()
    {
        var child = Start(HelperFlag);
        _ = child.CallAsync("hang", null, CancellationToken.None);
        await Task.Delay(300);
        Console.WriteLine($"{child.JobPlacement} {child.ProcessId}");
        Console.Out.Flush();
        await Task.Delay(TimeSpan.FromSeconds(30));
        return 0;
    }

    private static async Task<bool> ExitsWithinAsync(int id, TimeSpan bound)
    {
        try
        {
            using var child = Process.GetProcessById(id);
            await child.WaitForExitAsync().WaitAsync(bound);
            return true;
        }
        catch (ArgumentException) { return true; } // Already gone.
        catch (TimeoutException) { try { Process.GetProcessById(id).Kill(); } catch (Exception) { } return false; }
    }

    private static void Check(bool value, string what) { if (!value) throw new Exception("Lifecycle assertion failed: " + what); }
}
