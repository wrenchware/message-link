using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.App.Services.Helpers;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static ProtocolTransportChecks;

// The Windows app as a client of a separate MessageLinkServer.exe (MESSAGELINK_PROTOCOL=local): who hosts which data
// root (the lease), the client half the window is built from, attach-or-start, a server of another version, the sends
// an earlier run left unknown, and that nothing in the `local` composition can start a provider. The window itself is
// WinUI and cannot be built here, so the composition is held two ways: the container the `local` mode registers is
// built and walked (its client half is plain C# and linked into the harness), and the files the window cannot be built
// from are read for the few lines that keep the backends out of it. The server here is a server over a real named pipe
// with a made-up name; the real MessageLink.Server.<user> pipe is never opened.
internal static class ProtocolLocalChecks
{
    public static async Task RunAsync()
    {
        Parsing();
        await SettleAsync();
        Locate();
        Launch();
        await QuitAsync();
        await ThroughTheClientHalfAsync();
        await AttachAsync();
        await StartAsync();
        await FailedStartAsync();
        await ExitedAsync();
        await HeadlessAsync();
        await RestartAsync();
        await VersionAsync();
        await ReadyAsync();
        await HoldStateAsync();
        await ReconcileAsync();
        await ContainerAsync();
        Sources();
    }

    private static readonly (TimeSpan, TimeSpan) QuickReconnect = (TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(40));

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolLocalChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static string Source(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path.Replace('/', Path.DirectorySeparatorChar)));

    private sealed class Folder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "messages-local-" + Guid.NewGuid().ToString("N"));
        public Folder() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
        public static implicit operator string(Folder folder) => folder.Path;
    }

    private sealed class Idle : IRealtimeFeed
    {
        public Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
    }

    private sealed class Lines
    {
        private readonly List<string> lines = [];
        public void Add(string line) { lock (lines) lines.Add(line); }
        public bool Has(string pattern) { lock (lines) return lines.Any(line => Regex.IsMatch(line, pattern)); }
        public int Count(string pattern) { lock (lines) return lines.Count(line => Regex.IsMatch(line, pattern)); }
        public IReadOnlyList<string> All { get { lock (lines) return [.. lines]; } }
    }

    // A host over a real pipe, as MessageLinkServer.exe is: a token it makes when it starts listening, a journal
    // and an event log of its own that outlive any connection, and the fake's ports behind a dispatcher for each
    // connection. Until ListenAsync there is nothing to connect to, which is a server that is not running.
    private sealed class Server : IAsyncDisposable
    {
        private readonly Folder folder = new();
        private int connections;

        public Server(string version = "0.0.0-test")
        {
            Version = version;
            PipeName = PipeEndpoint.PipeName("local-" + Guid.NewGuid().ToString("N"), ".harness");
            Token = new ClientToken(folder.Path, new ClientProtector());
            Log = new EventLog(new Idle());
            Publisher = new StatePublisher(Log, FakeState, TimeSpan.FromHours(1), Write);
            Publisher.Start();
            Served = new ProtocolCallStats("protocol served", Write);
            Connector = PipeEndpoint.Connector(PipeName, Token, null, TimeSpan.FromMilliseconds(100));
        }

        public string Version { get; }
        public string PipeName { get; }
        public ClientToken Token { get; }
        public Fake Fake { get; } = new();
        public EventLog Log { get; }
        public StatePublisher Publisher { get; }
        public OperationJournal Journal { get; } = new();
        public ProtocolCallStats Served { get; }
        public Lines Lines { get; } = new();
        public PipeServer? Host { get; private set; }
        public Func<CancellationToken, Task<IFrameChannel>> Connector { get; }
        public int Connections => Volatile.Read(ref connections);
        public bool Listening => Host is not null;

        private void Write(string line) => Lines.Add(line);

        public async Task ListenAsync()
        {
            var services = All(Fake) with { Events = Log, State = Publisher };
            Host = new PipeServer(PipeName, Token, channel =>
            {
                Interlocked.Increment(ref connections);
                // A bare dispatcher over the catalogue's fake: the app's client half and its pipe are checked.
                return new ProtocolDispatcher(channel, services, Version, Served, Write, Journal).Start();
            }, Write);
            await Host.StartAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (Host is not null) await Host.DisposeAsync();
            Publisher.Dispose();
            Log.Dispose();
            folder.Dispose();
        }
    }

    // A link to a server, with the lines it writes kept, and a server that starts when the link asks (or does not).
    private sealed class Linked : IDisposable
    {
        public Lines Lines { get; } = new();
        public LocalLink Link { get; }
        public int Starts;

        public Linked(Server server, Func<Linked, ServerLaunch>? start = null, string version = "0.0.0-test") =>
            Link = new LocalLink(server.Connector, version, Lines.Add, () => { Interlocked.Increment(ref Starts); return (start ?? (_ => new ServerLaunch(false, "missing")))(this); },
                () => TimeSpan.FromMilliseconds(1234), QuickReconnect);

        public void Dispose() => Link.Dispose();
    }

    // ---- Which setting asks for what ----

    private static void Parsing()
    {
        using var root = new Folder();
        // A scratch root, not the real data: `local` and `remote` are clients of the server they name, and anything
        // else runs this root's own server.
        Check(ProtocolMode.Choose("local", root, isRealData: _ => false, marker: _ => MoveMark.Absent) is { Mode: HostingMode.Local, Refused: false, Remote: false, OwnServer: false });
        Check(ProtocolMode.Choose(ProtocolMode.RemoteSetting, root, isRealData: _ => false, marker: _ => MoveMark.Absent) is { Mode: HostingMode.Local, Refused: false, Remote: true, OwnServer: false });
        foreach (var setting in new string?[] { null, "", "off", "loopback", "Local", " local" })
            Check(ProtocolMode.Choose(setting, root, isRealData: _ => false, marker: _ => MoveMark.Absent) is { Mode: HostingMode.Local, OwnServer: true, ClaimOwnServer: true }, (setting ?? "unset") + " did not run its own server");
        // Invented conversations have no server at all, whatever the setting.
        Check(ProtocolMode.Choose("local", root, sample: true) is { Mode: HostingMode.Sample, Refused: false, OwnServer: false, Remote: false });
        Console.WriteLine("PASS MESSAGELINK_PROTOCOL asks for the local or a remote server by exactly those words, anything else runs the root's own server, and the sample has none");
    }

    // What Program.Main does with the choice, for the life of the process.
    private static Task SettleAsync()
    {
        using var root = new Folder();
        var previous = Environment.GetEnvironmentVariable(ProtocolMode.Variable);
        var trace = HelperConnection.Trace;
        var traced = new Lines();
        try
        {
            HelperConnection.Trace = traced.Add;
            Check(!HelperConnection.RefuseStarts && HelperConnection.LiveCount == 0);
            // Local: every helper start is refused for the rest of the run, before one is made.
            Environment.SetEnvironmentVariable(ProtocolMode.Variable, "local");
            var settled = ProtocolMode.Settle(root, sample: false);
            Check(settled.Mode == HostingMode.Local && ProtocolMode.IsLocal && ProtocolMode.Current == settled && HelperConnection.RefuseStarts, "local did not refuse helpers");
            try { _ = new HelperConnection(Path.Combine(root, "gmessages-helper.exe")); Check(false, "a helper was started in local mode"); }
            catch (IOException) { }
            Check(traced.Has("^helper start refused name=gmessages-helper reason=shutdown$") && HelperConnection.LiveCount == 0, "the refusal was not the one before a spawn");
            Check(MoveMarker.Read(root).State == MoveState.Local, "local marked the root");

            // Unset: the root is marked as running its own server, and helpers are refused all the same.
            HelperConnection.RefuseStarts = false;
            Environment.SetEnvironmentVariable(ProtocolMode.Variable, null);
            var own = ProtocolMode.Settle(root, sample: false);
            Check(own is { Mode: HostingMode.Local, OwnServer: true, Refused: false } && MoveMarker.RunsOwnServer(MoveMarker.Read(root)) && HelperConnection.RefuseStarts, "the first launch did not run its own server");

            // The sample: no server, and no helper either.
            HelperConnection.RefuseStarts = false;
            Check(ProtocolMode.Settle(root, sample: true) is { Mode: HostingMode.Sample } && !ProtocolMode.IsLocal && HelperConnection.RefuseStarts, "the sample allowed a helper");
        }
        finally
        {
            Environment.SetEnvironmentVariable(ProtocolMode.Variable, previous);
            HelperConnection.Trace = trace;
            HelperConnection.RefuseStarts = false;
        }
        Console.WriteLine("PASS Settling any choice refuses every helper start before one is made; a first launch marks the root as running its own server, and local marks nothing");
        return Task.CompletedTask;
    }

    // ---- Where the server is, and how it is started ----

    private static void Locate()
    {
        var beside = Path.Combine(@"C:\Program Files\Messages", LocalServer.FileName);
        Check(LocalServer.Locate(@"C:\Program Files\Messages", null, path => path == beside) == beside);
        Check(LocalServer.Locate(@"C:\Program Files\Messages", "", path => path == beside) == beside && LocalServer.Locate(@"C:\Program Files\Messages", "  ", path => path == beside) == beside);
        Check(LocalServer.Locate(@"C:\Program Files\Messages", null, _ => false) is null, "a server that is not there was located");
        // The override is for a developer's build: it must be the server's file, and it must exist, or nothing is
        // started (never the installed one in its place).
        var dev = Path.Combine(@"D:\dev\build", LocalServer.FileName);
        Check(LocalServer.Locate(@"C:\Program Files\Messages", dev, path => path == dev) == dev);
        Check(LocalServer.Locate(@"C:\Program Files\Messages", dev.ToUpperInvariant(), path => path.Equals(dev, StringComparison.OrdinalIgnoreCase)) == dev.ToUpperInvariant());
        Check(LocalServer.Locate(@"C:\Program Files\Messages", dev, path => path == beside) is null, "a missing override fell back to the installed server");
        Check(LocalServer.Locate(@"C:\Program Files\Messages", @"C:\Windows\System32\cmd.exe", _ => true) is null, "an override named a program that is not the server");
        Check(LocalServer.Locate(@"C:\Program Files\Messages", "bad\0name\\MessageLinkServer.exe", _ => true) is null);

        var info = LocalServer.StartInfo(dev, 4242);
        Check(info.FileName == dev && info.ArgumentList.SequenceEqual(["--owner", "4242", "--restore"]), "the arguments (--restore is what makes the server host)");
        Check(!info.UseShellExecute && info.CreateNoWindow && info.WorkingDirectory == Path.GetDirectoryName(dev), "the server must start with no window and without the shell");
        Check(!info.RedirectStandardInput && !info.RedirectStandardOutput && !info.RedirectStandardError && info.Environment.Count > 0 && info.EnvironmentVariables.Count > 0, "the server inherits this process's environment");
        Check(info.Environment.Keys.All(key => key != "MESSAGELINK_DATA_ROOT") || info.Environment["MESSAGELINK_DATA_ROOT"] == Environment.GetEnvironmentVariable("MESSAGELINK_DATA_ROOT"), "the data root was changed on the way");

        // Start: what the starter said, as words.
        ProcessStartInfo? seen = null;
        var none = LocalServer.Start(dev, 7, start => { seen = start; return null; });
        Check(seen is not null && seen.ArgumentList.SequenceEqual(["--owner", "7", "--restore"]) && none is { Started: false, Error: "no_process", Exited: null });
        var failed = LocalServer.Start(dev, 7, _ => throw new System.ComponentModel.Win32Exception(5, "Access is denied: D:\\private\\path"));
        Check(failed is { Started: false, Error: "Win32Exception", Exited: null }, "a failure to start is one word");
        Check(failed.Error!.All(char.IsAsciiLetterOrDigit), "the failure word carried more than a type's name");
        Console.WriteLine("PASS The server is the one beside the app or a developer's own MessageLinkServer.exe, started with --owner and --restore, no window and the app's environment, and a failure to start is one word");
    }

    // ---- Starting the server outside any job, and finding what a server started ----

    private static void Launch()
    {
        // The command line is the Windows one: the path with a space is quoted, the arguments are not.
        Check(ServerProcess.CommandLine(@"C:\Program Files\Messages\MessageLinkServer.exe", ["--owner", "42", "--restore"]) == "\"C:\\Program Files\\Messages\\MessageLinkServer.exe\" --owner 42 --restore");
        Check(ServerProcess.CommandLine(@"C:\a\b.exe", ["", "x y", "q\"uote", @"trail\"]) == "C:\\a\\b.exe \"\" \"x y\" \"q\\\"uote\" trail\\", "argument quoting");
        // Really started, outside the job if it may be (and the harness may not be in one) or the ordinary way, and its
        // exit code comes back.
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var started = ServerProcess.Spawn(cmd, ["/c", "exit", "7"], Environment.SystemDirectory);
        Check(started.Id > 0 && started.Exited.Wait(Waits.Patience) && started.Exited.Result == 7, "the started process's exit code did not come back");
        // The flag is accepted, or refused and the start made the ordinary way; both leave a process, and nothing else
        // is known of the job here.
        Console.WriteLine($"INFO server start breakaway={(started.Breakaway ? "yes" : "no")}");
        Check(started.Terminate(), "ending a process that has exited was refused");
        // Packaged runs pass allowBreakaway=false so the server stays in Windows' package job.
        var inJob = ServerProcess.Spawn(cmd, ["/c", "exit", "0"], Environment.SystemDirectory, allowBreakaway: false);
        Check(!inJob.Breakaway && inJob.Exited.Wait(Waits.Patience) && inJob.Exited.Result == 0, "allowBreakaway=false broke away from the job");
        // Ended through the handle its start kept, not looked up by an id another program may have by then: it ends,
        // and ending it again after is no error.
        var running = ServerProcess.Spawn(cmd, ["/c", "ping", "-n", "30", "127.0.0.1"], Environment.SystemDirectory);
        Check(!running.Exited.IsCompleted && running.Terminate() && running.Exited.Wait(Waits.Patience) && running.Exited.Result == 1, "a running process was not ended");
        Check(running.Terminate(), "ending it again failed");
        var threw = false;
        try { ServerProcess.Spawn(Path.Combine(Path.GetTempPath(), "no-such-" + Guid.NewGuid().ToString("N") + ".exe"), [], null); }
        catch (System.ComponentModel.Win32Exception) { threw = true; }
        Check(threw, "a program that is not there was started");
        // And the one word a failed real start becomes, as the link logs it.
        var missing = LocalServer.Start(Path.Combine(Path.GetTempPath(), "no-such-" + Guid.NewGuid().ToString("N"), LocalServer.FileName), 7);
        Check(missing is { Started: false, Error: "Win32Exception", Exited: null }, "a server that is not there started");

        // A debug build may name another server to start; the Release rule is read from the source (Sources).
#if DEBUG
        var saved = Environment.GetEnvironmentVariable(LocalServer.OverrideVariable);
        try
        {
            Environment.SetEnvironmentVariable(LocalServer.OverrideVariable, @"D:\dev\MessageLinkServer.exe");
            Check(LocalServer.OverridePath() == @"D:\dev\MessageLinkServer.exe", "a Debug build ignored the override");
        }
        finally { Environment.SetEnvironmentVariable(LocalServer.OverrideVariable, saved); }
#endif

        // Whose helper is it: the parent says. A server's child is found, another process's is not, a parent that is
        // younger than the child is another process that has the same id by now, and a child whose parent is gone is
        // not found.
        var then = DateTime.UtcNow.AddHours(-1);
        (int Id, int Parent, string Exe)[] processes =
        [
            (5, 1, "MessageLinkServer.exe"), (6, 1, "MessageLink.exe"), (10, 5, "gmessages-helper.exe"), (11, 6, "messenger-helper.exe"), (12, 99, "gvoice-helper.exe"), (13, 5, "instagram-helper.exe"),
        ];
        var found = ProcessParents.ChildrenOf("MessageLinkServer.exe", [(10, then), (11, then), (12, then), (13, then), (14, then)], processes, id => id == 5 ? then.AddMinutes(-10) : then);
        Check(found.SetEquals([10, 13]), "the children of a server: " + string.Join(",", found.Order()));
        Check(ProcessParents.ChildrenOf("messagelinkserver.EXE", [(10, then)], processes, _ => then.AddMinutes(-1)).Contains(10), "the server's name is matched without regard to case");
        Check(ProcessParents.ChildrenOf("MessageLinkServer.exe", [(10, then)], processes, id => then.AddMinutes(5)).Count == 0, "a parent younger than its child was believed");
        // Really: this process started a child, and the snapshot says so.
        using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "PING.EXE"), "-n 30 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            var self = Path.GetFileName(Environment.ProcessPath)!;
            Check(ProcessParents.ChildrenOf(self, [(child.Id, child.StartTime)]).Contains(child.Id), "a child of this process was not found by its parent");
            Check(ProcessParents.ChildrenOf("MessageLinkServer.exe", [(child.Id, child.StartTime)]).Count == 0, "a child of this process was taken for a server's");
        }
        finally { try { child.Kill(); } catch (Exception) { } }
        Console.WriteLine("PASS The server is started with a Windows command line outside any job it may leave and with nothing inherited, a debug build alone reads the override, and a helper is found to be a server's by its parent");
    }

    // ---- Quit ----

    private sealed class Asked(params string[] answers) : IServerShutdown
    {
        private int asked;
        public int Count => Volatile.Read(ref asked);
        public Task<ServerShutdownResult> RequestAsync(CancellationToken cancellationToken = default)
        {
            var index = Interlocked.Increment(ref asked) - 1;
            var answer = answers[Math.Min(index, answers.Length - 1)];
            return answer == "throw" ? Task.FromException<ServerShutdownResult>(new BackendException(BackendFailure.Unavailable, $"gone")) : Task.FromResult(new ServerShutdownResult(answer));
        }
    }

    private static async Task QuitAsync()
    {
        var poll = TimeSpan.FromMilliseconds(5);
        var ample = TimeSpan.FromSeconds(10);

        // The window's own sends first: the server is not asked while one is still waiting for its answer, then it is
        // asked once, and the quit waits for it to be gone.
        {
            var open = 3;
            var host = new Asked("stopping");
            var gone = new TaskCompletionSource<int>();
            var lines = new Lines();
            var run = LocalQuit.RunAsync(() => Volatile.Read(ref open), host, true, gone.Task, ample, ample, poll, lines.Add);
            // Fixed: a stop request that should not be sent yet has no event to wait for, only time for it to go out.
            await Task.Delay(150);
            Check(host.Count == 0 && !run.IsCompleted, "the server was asked to stop with a send still in flight");
            Volatile.Write(ref open, 0);
            await Until(() => host.Count == 1, "the server being asked");
            // Fixed: the quit finishing early has no event to wait for, only time for it to happen.
            await Task.Delay(100);
            Check(!run.IsCompleted, "the quit did not wait for the server to go");
            gone.SetResult(0);
            Check(await Within(run) == "stopping" && host.Count == 1);
            Check(lines.Has("^shutdown sends before=3 after=0 settled=True ms=\\d+$") && lines.Has("^shutdown server action=stop outcome=stopping exited=True ms=\\d+$"), "the quit's lines");
        }
        // Busy (a send is on the server's wire) is waited out and asked again.
        {
            var host = new Asked("busy", "busy", "stopping");
            Check(await Within(LocalQuit.RunAsync(() => 0, host, true, Task.FromResult(0), ample, ample, poll, _ => { })) == "stopping" && host.Count == 3, "busy was not waited out");
        }
        // Busy for longer than the sends bound: the quit gives up rather than hold the window, and the server stays for
        // its grace period.
        {
            var host = new Asked("busy");
            var clock = Stopwatch.StartNew();
            var result = await Within(LocalQuit.RunAsync(() => 0, host, true, new TaskCompletionSource<int>().Task, TimeSpan.FromMilliseconds(150), ample, poll, _ => { }));
            Check(result == "busy" && host.Count >= 2 && clock.Elapsed < TimeSpan.FromSeconds(5), "a server that stayed busy held the quit");
        }
        // Sends that do not settle within the bound are not waited for any longer; the server is still asked, once.
        {
            var host = new Asked("stopping");
            var lines = new Lines();
            var clock = Stopwatch.StartNew();
            var result = await Within(LocalQuit.RunAsync(() => 1, host, true, Task.FromResult(0), TimeSpan.FromMilliseconds(120), ample, poll, lines.Add));
            Check(result == "stopping" && host.Count == 1 && clock.Elapsed >= TimeSpan.FromMilliseconds(100) && clock.Elapsed < TimeSpan.FromSeconds(5) && lines.Has("^shutdown sends before=1 after=1 settled=False ms=\\d+$"), "sends that never settle");
        }
        // A window that only attached never asks: it disconnects, and the server goes on for its owner. Nor does one
        // with no connection to ask on.
        {
            var host = new Asked("stopping");
            var lines = new Lines();
            Check(await Within(LocalQuit.RunAsync(() => 0, host, false, null, ample, ample, poll, lines.Add)) == "disconnected" && host.Count == 0, "a window that did not start the server stopped it");
            Check(lines.Has("^shutdown server action=disconnect owned=False$"));
            Check(await Within(LocalQuit.RunAsync(() => 0, null, true, null, ample, ample, poll, _ => { })) == "disconnected");
        }
        // A server that will not stop on a client's say is left alone, and asked only once. A lost answer is a word and
        // no failure.
        {
            var refused = new Asked("refused");
            Check(await Within(LocalQuit.RunAsync(() => 0, refused, true, new TaskCompletionSource<int>().Task, ample, ample, poll, _ => { })) == "refused" && refused.Count == 1);
            var lost = new Asked("throw");
            var lines = new Lines();
            Check(await Within(LocalQuit.RunAsync(() => 0, lost, true, new TaskCompletionSource<int>().Task, ample, ample, poll, lines.Add)) == "unavailable" && lost.Count == 1);
            Check(!lines.All.Any(line => line.Contains("gone", StringComparison.Ordinal)), "a failure's words were logged");
        }
        Console.WriteLine("PASS Quit with the local server waits for the window's own sends within the sends bound, asks the server it started to stop (busy waited out within the same bound, refused left alone), and a window that attached just disconnects");
    }

    // ---- The window's client half over a real pipe ----

    private static async Task ThroughTheClientHalfAsync()
    {
        await using var server = new Server();
        await server.ListenAsync();
        using var linked = new Linked(server);
        var reading = new PrivateReading();
        using var seams = ProtocolSeams.Over(linked.Link.Client, linked.Link.State, new ClientProtector(), reading, link: linked.Link);
        Check(ReferenceEquals(seams.Client, linked.Link.Client) && ReferenceEquals(seams.Link, linked.Link) && ReferenceEquals(seams.State, linked.Link.State));
        linked.Link.Begin();
        await Within(linked.Link.Ready);
        Check(linked.Link.State.HasState && linked.Link.Client.IsConnected);

        // Reads through the proxies equal the host's ports, which is the conformance run (ProtocolTransportChecks) from
        // the other side: here the host is a real server.
        var direct = await server.Fake.GetChatAsync("chat-9");
        var proxied = await Within(seams.Messaging.GetChatAsync("chat-9"));
        Check(Json(direct) == Json(proxied), "a chat read differs through the client half");
        Check(Json(await server.Fake.GetChatsAsync("c")) == Json(await Within(seams.Messaging.GetChatsAsync("c"))));
        Check(Json(await server.Fake.GetAccountsAsync()) == Json(await Within(seams.Ports.Accounts.GetAccountsAsync())));
        // The pushed state fills the account ports and the synchronous questions: Google is connected in the fake's
        // state, Messenger is saved but not connected.
        Check(seams.State.IsScopeConnected(ProviderScopes.Google) && !seams.State.IsScopeConnected(ProviderScopes.Messenger) && seams.Ports.MessengerAccount.State.Saved && !seams.Ports.MessengerAccount.State.Connected,
            "the account ports do not answer from the server's state");
        Check(seams.Ports.Typing.CanReceive && seams.Ports.Typing.CanSend, "the typing flags are not the server's");

        // A send is one request, made once, with a journaled id; its receipt comes back.
        var before = server.Fake.CallsOf(ProtocolMethods.MessagesSend);
        var receipt = await Within(seams.Messaging.SendTextAsync("chat-1", "hello"));
        Check(receipt.ChatId == "chat-1" && server.Fake.CallsOf(ProtocolMethods.MessagesSend) == before + 1 && server.Journal.Count == 1, "a send did not reach the server exactly once");
        // What this client tells the server about itself (client.state) is sent without the window asking for it.
        await Until(() => server.Served.Count(ProtocolMethods.ClientStateSet) >= 1, "the client's state reaching the server");
        Console.WriteLine("PASS The window's client half, built from a client and a cache alone over a real pipe, answers reads as the server's ports do, takes its account answers from the pushed state, and sends once");
    }

    // ---- Attach, or start ----

    private static async Task AttachAsync()
    {
        await using var server = new Server();
        await server.ListenAsync();
        using var linked = new Linked(server, _ => throw new InvalidOperationException("a server that answers was started"));
        linked.Link.Begin();
        linked.Link.Begin();
        await Within(linked.Link.Ready);
        Check(linked.Starts == 0 && linked.Link.Client.IsConnected, "an answering server was started anyway");
        await Until(() => linked.Lines.Has("^protocol connected ms=\\d+ since_launch=1234$"), "the connected line");
        Check(linked.Lines.Count("^server start ms=\\d+ outcome=attached$") == 1 && linked.Lines.Count("^protocol connected ms=") == 1, "the attach lines, once each");
        Check(server.Connections == 1, "attaching made more than one connection");
        Check(!linked.Link.OwnsServer && linked.Link.ServerExit is null && linked.Link.Failure is null, "a server this window found is its own");
        // Nothing here names the pipe, the token or the folder.
        Check(!linked.Lines.All.Any(line => line.Contains(server.PipeName, StringComparison.Ordinal) || line.Contains("Bearer", StringComparison.Ordinal)), "a line named the pipe or the token");
        Console.WriteLine("PASS A server that answers is attached to, once, without starting another, and the first state arrives before the window's own feed");
    }

    private static async Task StartAsync()
    {
        await using var server = new Server();
        var stillRunning = new TaskCompletionSource<int>();
        using var linked = new Linked(server, _ =>
        {
            // The server comes up when it is started, as MessageLinkServer.exe does, and then the client's own
            // reconnecting finds it.
            server.ListenAsync().GetAwaiter().GetResult();
            return new ServerLaunch(true, null, stillRunning.Task, Breakaway: true);
        });
        Check(!server.Listening && !linked.Link.OwnsServer && linked.Link.ServerExit is null);
        linked.Link.Begin();
        await Within(linked.Link.Ready);
        Check(linked.Starts == 1 && server.Listening && linked.Link.State.HasState, "the server was not started exactly once");
        await Until(() => linked.Lines.Has("^protocol connected ms=\\d+ since_launch=1234$"), "the connected line");
        Check(linked.Lines.Count("^server start ms=\\d+ outcome=started breakaway=yes$") == 1 && linked.Lines.Count("^server start ms=\\d+ outcome=attached$") == 0);
        Check(linked.Lines.Count("^protocol connected ms=") == 1 && linked.Link.Client.IsConnected && linked.Link.Failure is null);
        // This window started it, so this window's Quit is the one that stops it; once it has ended there is nothing to
        // stop.
        Check(linked.Link.OwnsServer && ReferenceEquals(linked.Link.ServerExit, stillRunning.Task), "a server this window started is not its own");
        stillRunning.SetResult(0);
        await Until(() => !linked.Link.OwnsServer, "the ended server being let go");
        // Starting the server did not make this process a server: no provider ran here.
        Check(HelperConnection.LiveCount == 0);
        Console.WriteLine("PASS With nothing answering the server is started once, and the client finds it by reconnecting");
    }

    private static async Task FailedStartAsync()
    {
        await using var server = new Server();
        using (var linked = new Linked(server, _ => new ServerLaunch(false, "missing")))
        {
            linked.Link.Begin();
            await Within(linked.Link.Ready);
            Check(linked.Lines.Count("^server start ms=\\d+ outcome=failed reason=missing$") == 1 && !linked.Lines.Has("^protocol connected") && !linked.Link.Client.IsConnected);
            Check(linked.Starts == 1 && linked.Link.Failure == LinkFailure.NotStarted && !linked.Link.OwnsServer);
        }
        using (var linked = new Linked(server, _ => throw new InvalidOperationException("boom")))
        {
            // Nothing a starter does may take the application down.
            linked.Link.Begin();
            await Within(linked.Link.Ready);
            Check(linked.Lines.Has("^server attach error type=InvalidOperationException$") && !linked.Lines.All.Any(line => line.Contains("boom", StringComparison.Ordinal)) && linked.Link.Failure == LinkFailure.Error);
        }
        Console.WriteLine("PASS A server that cannot be started is a logged outcome with a one-word reason, the window is told there is nothing to wait for, and a starter that throws takes nothing down");
    }

    // ---- The PC's own server: started headless, a race with the sign-in Run value, and a server that has gone ----

    private static async Task HeadlessAsync()
    {
        // The arguments: no owner is --background alone, the Run value's own start.
        Check(LocalServer.StartInfo(@"D:\dev\MessageLinkServer.exe", null).ArgumentList.SequenceEqual([LocalServer.BackgroundArgument]) && LocalServer.BackgroundArgument == "--background");

        // The window's start lost to the Run value's (it ended refused, 3) while that one runs: the client goes on to
        // reach it, and owns nothing.
        await using (var server = new Server())
        {
            var lines = new Lines();
            var running = false;
            using var link = new LocalLink(server.Connector, "0.0.0-test", lines.Add, () =>
            {
                running = true;
                _ = Task.Run(async () => { await Task.Delay(60); await server.ListenAsync(); });
                return new ServerLaunch(true, null, Task.FromResult(3));
            }, () => TimeSpan.Zero, QuickReconnect) { Headless = true, ServerRunning = () => running };
            link.Begin();
            await Within(link.Ready);
            Check(link.Failure is null && link.State.HasState && !link.OwnsServer && link.ServerExit is null, "a lost race with the Run value's start was taken for a failed start");
            Check(lines.Count("^server start ms=\\d+ outcome=attached reason=other_start$") == 1 && !lines.Has("^server exited before_connect"));
        }

        // A plain refusal (no server running at all) still ends the wait, headless or not.
        await using (var server = new Server())
        {
            var lines = new Lines();
            using var link = new LocalLink(server.Connector, "0.0.0-test", lines.Add, () => new ServerLaunch(true, null, Task.FromResult(3)), () => TimeSpan.Zero, QuickReconnect)
            {
                Headless = true, ServerRunning = () => false,
            };
            link.Begin();
            await Within(link.Ready);
            Check(link.Failure == LinkFailure.Exited && lines.Count("^server exited before_connect code=3$") == 1);
        }
        Console.WriteLine("PASS A root that runs its own server starts it with --background alone and never owns it, and a start that lost the race to the sign-in Run value reaches that server");
    }

    private static async Task RestartAsync()
    {
        // A server that goes (killed, crashed) is started again, at most twice in ten minutes, and never once the
        // window is quitting.
        var server = new Server();
        var lines = new Lines();
        var starts = 0;
        var running = false;
        var current = server;
        using var link = new LocalLink(_ => current.Connector(_), "0.0.0-test", lines.Add, () =>
        {
            Interlocked.Increment(ref starts);
            running = true;
            current.ListenAsync().GetAwaiter().GetResult();
            return new ServerLaunch(true, null, new TaskCompletionSource<int>().Task);
        }, () => TimeSpan.Zero, QuickReconnect) { Headless = true, ServerRunning = () => running, WatchEvery = TimeSpan.FromMilliseconds(20), RefusalPoll = TimeSpan.FromMilliseconds(2) };
        link.Begin();
        await Within(link.Ready);
        Check(starts == 1);
        for (var gone = 1; gone <= 3; gone++)
        {
            // Gone: the pipe closed and nothing holds the server's lock.
            running = false;
            var old = current;
            current = new Server();
            await old.DisposeAsync();
            if (gone <= LocalLink.MostRestarts)
            {
                await Until(() => Volatile.Read(ref starts) == gone + 1, "the gone server being started again");
                await Until(() => link.Client.IsConnected, "the client reaching the started server");
            }
        }
        await Until(() => lines.Has("^server restart outcome=held starts=2 window_min=10$"), "the restarts being held");
        Check(starts == 1 + LocalLink.MostRestarts && lines.Count("^server restart outcome=started$") == LocalLink.MostRestarts, "more restarts than allowed");
        await current.DisposeAsync();

        // Held during WM_QUERYENDSESSION: a server closed ahead of this window is not respawned or relaunched while held, and resumes if cancelled;
        // initial attach also skips spawning while held, and PackageClosing blocks respawn even without WM_QUERYENDSESSION.
        var heldServer = new Server();
        var heldRunning = false;
        var heldStarts = 0;
        var heldRelaunches = 0;
        var restoreWaiting = false;
        var packageClosing = false;
        var heldCurrent = heldServer;
        using (var held = new LocalLink(_ => heldCurrent.Connector(_), "0.0.0-test", lines.Add, () =>
        {
            Interlocked.Increment(ref heldStarts);
            heldRunning = true;
            heldCurrent.ListenAsync().GetAwaiter().GetResult();
            return new ServerLaunch(true, null, new TaskCompletionSource<int>().Task);
        }, () => TimeSpan.Zero, QuickReconnect)
        {
            Headless = true, ServerRunning = () => heldRunning, WatchEvery = TimeSpan.FromMilliseconds(20), RefusalPoll = TimeSpan.FromMilliseconds(2),
            RestoreWaiting = () => Volatile.Read(ref restoreWaiting), RelaunchForRestore = () => Interlocked.Increment(ref heldRelaunches),
            PackageClosing = () => Volatile.Read(ref packageClosing),
        })
        {
            held.Begin();
            await Within(held.Ready);
            held.HoldWatch(true);
            Volatile.Write(ref restoreWaiting, true);
            heldRunning = false;
            var old = heldCurrent;
            heldCurrent = new Server();
            await old.DisposeAsync();
            // Fixed: a restart that should not happen has no event to wait for, only time for the watch to make it.
            await Task.Delay(120);
            Check(Volatile.Read(ref heldStarts) == 1 && Volatile.Read(ref heldRelaunches) == 0, "a server closed while the watch was held was restarted or relaunched");
            Volatile.Write(ref restoreWaiting, false);
            Volatile.Write(ref packageClosing, true);
            held.HoldWatch(false);
            // Fixed: a restart that should not happen has no event to wait for, only time for the watch to make it.
            await Task.Delay(120);
            Check(Volatile.Read(ref heldStarts) == 1, "a server was restarted while the package was closing");
            Volatile.Write(ref packageClosing, false);
            await Until(() => Volatile.Read(ref heldStarts) == 2, "the watch resuming after package closing cleared");
            await heldCurrent.DisposeAsync();
        }
        // Initial attach waits while HoldWatch(true) is set, then resumes and connects once released (cancelled session
        // end).
        await using (var initial = new Server())
        {
            var initialStarts = 0;
            using var heldInitial = new LocalLink(initial.Connector, "0.0.0-test", lines.Add, () =>
            {
                Interlocked.Increment(ref initialStarts);
                initial.ListenAsync().GetAwaiter().GetResult();
                return new ServerLaunch(true, null, new TaskCompletionSource<int>().Task);
            }, () => TimeSpan.Zero, QuickReconnect) { Headless = true };
            heldInitial.HoldWatch(true);
            heldInitial.Begin();
            // Fixed: a server start that should not happen has no event to wait for, only time for it to begin.
            await Task.Delay(150);
            Check(Volatile.Read(ref initialStarts) == 0, "initial attach spawned a server while watch was held");
            heldInitial.HoldWatch(false);
            await Within(heldInitial.Ready);
            Check(Volatile.Read(ref initialStarts) == 1 && heldInitial.Client.IsConnected, "initial attach did not resume after cancelled session end");
        }
        // Initial attach while package is closing logs why it was held and completes Ready visibly rather than hanging.
        await using (var closingServer = new Server())
        {
            var closingLines = new Lines();
            var closingStarts = 0;
            using var closingLink = new LocalLink(closingServer.Connector, "0.0.0-test", closingLines.Add, () =>
            {
                Interlocked.Increment(ref closingStarts);
                return new ServerLaunch(true, null, new TaskCompletionSource<int>().Task);
            }, () => TimeSpan.Zero, QuickReconnect) { Headless = true, PackageClosing = () => true };
            closingLink.Begin();
            await Within(closingLink.Ready);
            Check(Volatile.Read(ref closingStarts) == 0 && closingLink.Failure == LinkFailure.NotStarted &&
                closingLines.Has("^server start ms=\\d+ outcome=held reason=package_closing$"), "package_closing did not log and fail Ready visibly");
        }
        var lifecycle = Source("src/MessageLink.App/App.Lifecycle.cs");
        Check(lifecycle.Contains("Link?.HoldWatch(true);", StringComparison.Ordinal) && lifecycle.Contains("Link?.HoldWatch(false);", StringComparison.Ordinal),
            "QuerySessionEnd/CancelSessionEnd do not hold and release the server watch");
        var localSeams = Source("src/MessageLink.App/Services/ProtocolSeams.Local.cs");
        Check(localSeams.Contains("packageClosing: WindowsStoreUpdates.PackageClosing", StringComparison.Ordinal),
            "ProtocolSeams.Local does not wire WindowsStoreUpdates.PackageClosing");

        // Quitting: a server the quit itself stops is not started again.
        var quitServer = new Server();
        var quitRunning = false;
        var quitStarts = 0;
        using (var quitting = new LocalLink(quitServer.Connector, "0.0.0-test", lines.Add, () =>
        {
            Interlocked.Increment(ref quitStarts);
            quitRunning = true;
            quitServer.ListenAsync().GetAwaiter().GetResult();
            return new ServerLaunch(true, null, new TaskCompletionSource<int>().Task);
        }, () => TimeSpan.Zero, QuickReconnect) { Headless = true, ServerRunning = () => quitRunning, WatchEvery = TimeSpan.FromMilliseconds(20), RefusalPoll = TimeSpan.FromMilliseconds(2) })
        {
            quitting.Begin();
            await Within(quitting.Ready);
            quitting.Quitting();
            quitRunning = false;
            await quitServer.DisposeAsync();
            // Fixed: a restart that should not happen has no event to wait for, only time for the watch to make it.
            await Task.Delay(200);
            Check(quitStarts == 1, "a server stopped by the quit was started again");
        }
        Console.WriteLine("PASS A server that goes is started again at most twice in ten minutes, then held with one line, and never once the window is quitting");
    }

    private static async Task ExitedAsync()
    {
        await using var server = new Server();
        using var linked = new Linked(server, _ => new ServerLaunch(true, null, Task.FromResult(3)));
        linked.Link.Begin();
        await Within(linked.Link.Ready);
        Check(linked.Lines.Has("^server start ms=\\d+ outcome=started$") && linked.Lines.Count("^server exited before_connect code=3$") == 1 && !linked.Link.Client.IsConnected,
            "a server that ended before anyone reached it was waited for");
        Check(linked.Link.Failure == LinkFailure.Exited && linked.Starts == 1, "the wait did not end with a failed outcome, or another server was started");
        Console.WriteLine("PASS A server that ends before the first connection (it refused to start) is logged with its exit code and the wait for its state ends");
    }

    // ---- A server that is not this build ----

    private static async Task VersionAsync()
    {
        await using var server = new Server(version: "9.9.9");
        await server.ListenAsync();
        using var linked = new Linked(server, _ => throw new InvalidOperationException("a server of another version was replaced by starting one"), version: "0.0.0-test");
        using var seams = ProtocolSeams.Over(linked.Link.Client, linked.Link.State, new ClientProtector(), new PrivateReading(), link: linked.Link);
        linked.Link.Begin();
        await Within(linked.Link.Ready);
        Check(linked.Link.Client.Refused && !linked.Link.Client.IsConnected && !linked.Link.State.HasState, "a server of another version was accepted");
        Check(linked.Lines.Count("^protocol refused reason=version$") == 1 && linked.Starts == 0, "refusal lines, or a server started in its place");
        Check(linked.Link.Failure == LinkFailure.Refused && linked.Lines.Count("^server start ms=\\d+ outcome=refused reason=version$") == 1, "a refused server did not end the wait with a failed outcome, once");
        // Degraded, not crashed: every call fails with the version sentence, none reaches the server, and nothing is
        // tried again.
        var connections = server.Connections;
        var failure = await Catch(() => seams.Messaging.GetChatAsync("chat-1"));
        Check(failure is BackendException { Failure: BackendFailure.InvalidResponse, Message: ProtocolClient.VersionSentence }, "a call to a refused server");
        Check(await Catch(() => seams.Messaging.SendTextAsync("chat-1", "hello")) is BackendException { Failure: BackendFailure.InvalidResponse } && server.Fake.CallsOf(ProtocolMethods.MessagesSend) == 0, "a send reached a refused server");
        Check(server.Connections == connections && server.Connections == 1, "a refused server was connected to again");
        // The ports answer conservatively: nothing connected, nothing saved.
        Check(!seams.Ports.MessengerAccount.State.Connected && !seams.Ports.MessengerAccount.State.Saved && !seams.State.AnyConnected && seams.Ports.GoogleAccount.State == new GoogleMessagesAccountState(false, false, false, false, null, null, false), "a refused server's ports are not conservative");
        Check(!linked.Lines.All.Any(line => line.Contains("9.9.9", StringComparison.Ordinal)), "the refused version was logged");

        // The same build is accepted.
        await using var same = new Server();
        await same.ListenAsync();
        using var friend = new Linked(same);
        friend.Link.Begin();
        await Within(friend.Link.Ready);
        Check(!friend.Link.Client.Refused && friend.Link.Client.IsConnected && !friend.Lines.Has("^protocol refused"));
        await RefusedAfterStartAsync();
        Console.WriteLine("PASS A server of another version is refused once with protocol refused reason=version, is not replaced or tried again, and the window runs on conservative answers");
    }

    // A server this window started that turns out to be another build (an old one left behind answers first, or the
    // installed one differs from this one): the wait ends at once with a failed outcome, not after the launch's bound,
    // and no second server is started.
    private static async Task RefusedAfterStartAsync()
    {
        await using var server = new Server(version: "9.9.9");
        using var linked = new Linked(server, _ =>
        {
            server.ListenAsync().GetAwaiter().GetResult();
            return new ServerLaunch(true, null, new TaskCompletionSource<int>().Task);
        });
        var clock = Stopwatch.StartNew();
        linked.Link.Begin();
        await Within(linked.Link.Ready);
        Check(clock.Elapsed < TimeSpan.FromSeconds(3) && linked.Link.Failure == LinkFailure.Refused && linked.Link.Client.Refused && !linked.Link.State.HasState, "the wait for a refused server did not end at once");
        // Fixed: a second start that should not happen has no event to wait for, only time for it to begin.
        await Task.Delay(300);
        Check(linked.Starts == 1 && linked.Lines.Count("^server start ms=\\d+ outcome=refused reason=version$") == 1 && linked.Lines.Count("^protocol refused reason=version$") == 1, "a refused server was started again, or the refusal was said twice");
    }

    private static async Task<Exception?> Catch(Func<Task> call)
    {
        try { await Within(call()); return null; }
        catch (Exception failure) { return failure; }
    }

    // ---- The wait for the first state ----

    private static async Task ReadyAsync()
    {
        await using var server = new Server();
        // The state is the server's to say; the cache has none until it does, and answers every question the
        // conservative way.
        using var linked = new Linked(server);
        using var seams = ProtocolSeams.Over(linked.Link.Client, linked.Link.State, new ClientProtector(), new PrivateReading(), link: linked.Link);
        Check(!linked.Link.Ready.IsCompleted && !linked.Link.State.HasState && !seams.State.AnyConnected && !seams.Ports.MessengerAccount.State.Saved);
        // A connection lost before any state is not a state.
        linked.Link.State.MarkLost();
        Check(!linked.Link.Ready.IsCompleted, "a loss completed the wait");
        linked.Link.State.Apply(FakeState());
        await Within(linked.Link.Ready);
        Check(seams.Ports.MessengerAccount.State.Saved && seams.State.IsScopeConnected(ProviderScopes.Google));
        Console.WriteLine("PASS The window's wait for the server's first state ends with the first state and not with a loss, and until then every port answers conservatively");
    }

    private static async Task HoldStateAsync()
    {
        // The state is fed before the window's sync loop subscribes, without taking the feed from it.
        await using (var server = new Server())
        {
            await server.ListenAsync();
            using var linked = new Linked(server);
            await Within(linked.Link.Client.ConnectAsync());
            var held = linked.Link.Client.HoldStateFeedAsync();
            await Until(() => linked.Link.State.HasState, "the held feed delivering the state");
            await Until(() => server.Served.Count(ProtocolMethods.EventsSubscribe) == 1, "the hold's subscription being counted");
            Check(!held.IsCompleted);
            // The consumer's own subscription replaces it, here and on the server, and the hold ends.
            var events = await Within(linked.Link.Client.SubscribeEventsAsync(null, null));
            await Within(held);
            Check(server.Served.Count(ProtocolMethods.EventsSubscribe) == 2);
            // A hold that finds a feed does not take it over.
            await Within(linked.Link.Client.HoldStateFeedAsync());
            Check(server.Served.Count(ProtocolMethods.EventsSubscribe) == 2, "a hold subscribed over a feed that was there");
            var item = await Within(events.ReadAsync());
            Check(item is not null, "the consumer's feed was ended by the hold");
        }
        // A client with no cache has nothing to feed.
        await using (var server = new Server())
        {
            await server.ListenAsync();
            using var plain = new ProtocolClient(server.Connector, "0.0.0-test");
            await Within(plain.HoldStateFeedAsync());
            Check(server.Served.Count(ProtocolMethods.EventsSubscribe) == 0);
        }
        Console.WriteLine("PASS A held state feed delivers the first state ahead of the window's own subscription, is replaced by it, and never takes a feed that exists");
    }

    // ---- Sends an earlier run left unknown ----

    // The interface thread as the checks have it: what is asked runs at once. Also what the window's container
    // registers for its client composition here.
    internal sealed class Dispatcher : IUiDispatcher { public Task InvokeAsync(Func<Task> action) => action(); }

    private sealed class Profile(string value) : IAccessTokenStore
    {
        public string Value { get; set; } = value;
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(Value);
    }

    private sealed class MemoryState : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) { lock (values) return Task.FromResult(values.GetValueOrDefault(key)); }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { lock (values) values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (values) values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (values) return Task.FromResult<IReadOnlyList<string>>(values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray()); }
    }

    // The provider knows every message it is asked about.
    private sealed class KnowsEverything : IMessageSender
    {
        public int Lookups;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new InvalidOperationException("a carried send was sent");
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Lookups);
            return Task.FromResult(ProtocolChecks.Message(true, messageId) with { ChatId = chatId });
        }
    }

    private static async Task ReconcileAsync()
    {
        await using var server = new Server();
        await server.ListenAsync();
        // What the server's journal knows from the earlier run: one send it completed, one it refused. A third was
        // never seen (it restarted, or pruned it).
        var doneId = Guid.NewGuid().ToString("N");
        var failedId = Guid.NewGuid().ToString("N");
        var lostId = Guid.NewGuid().ToString("N");
        await server.Journal.ExecuteAsync(doneId, "fingerprint-1", _ => Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(new SendReceipt("chat-1", "pending-1"), ProtocolJson.Options)), CancellationToken.None);
        try { await server.Journal.ExecuteAsync(failedId, "fingerprint-2", _ => Task.FromException<byte[]>(new SendException(false, $"Not sent.")), CancellationToken.None); } catch (ProtocolException) { }

        // The earlier run: three sends left unknown, kept on disk with their operation ids and nothing that names a
        // message.
        var store = new MemoryState();
        var profile = new Profile("synthetic-profile");
        var state = new PrivateState(store, profile);
        var thenSender = new KnowsEverything();
        using (var outbox = new Outbox(thenSender))
        using (var then = new InterruptedSends(outbox, thenSender, state))
        {
            await then.LoadAsync();
            foreach (var (chat, id) in new[] { ("chat-1", doneId), ("chat-2", failedId), ("chat-3", lostId) })
                await then.CarryAsync(new InterruptedSend("local:" + chat, chat, DateTimeOffset.UtcNow, null, null, null, id));
        }

        // This run: a client of the server, with the outbox given its outcomes and the interface thread as the
        // composition gives it, and the carried list and its reconcile made over that connection as the composed client
        // makes them (SendLater): a wrong wiring there fails this check.
        using var linked = new Linked(server);
        using var seams = ProtocolSeams.Over(linked.Link.Client, linked.Link.State, new ClientProtector(), new PrivateReading(), link: linked.Link);
        var sender = new KnowsEverything();
        using var nowOutbox = new Outbox(sender, outcomes: linked.Link.Client, dispatcher: new Dispatcher());
        using var sendLater = new SendLater(nowOutbox, sender, state: state, dispatcher: new Dispatcher(), connection: linked.Link.Client);
        var now = sendLater.Interrupted;
        linked.Link.Begin();
        await Within(linked.Link.Ready);
        Check(server.Served.Count(ProtocolMethods.OpsStatus) == 0, "the server was asked about operations nobody had read yet");

        await now.LoadAsync();
        await Until(() => server.Served.Count(ProtocolMethods.OpsStatus) == 3 && linked.Lines.Has("^ops reconcile asked=3 done=1 failed=1 unknown=1$"), "the three operations being asked about");
        // Done: it has the id a normal answer would have, the usual lookup settles it. Failed and unknown: the warning
        // stays, because its text was never kept.
        await Until(() => now.ForChat("chat-1").Count == 0, "the done send being settled through the lookups");
        Check(sender.Lookups >= 1 && now.ForChat("chat-2").Count == 1 && now.ForChat("chat-3").Count == 1, "a failed or unknown send lost its warning");
        Check(server.Fake.CallsOf(ProtocolMethods.MessagesSend) == 0 && server.Served.Count(ProtocolMethods.MessagesSend) == 0, "a carried send was sent again");

        // Read again (the account changed and came back): the ids the server already answered are not asked again.
        profile.Value = "another-profile";
        await now.LoadAsync();
        profile.Value = "synthetic-profile";
        await now.LoadAsync();
        Check(now.ForChat("chat-2").Count == 1 && now.ForChat("chat-3").Count == 1);
        Check(server.Served.Count(ProtocolMethods.OpsStatus) == 3, "an operation was asked about twice");
        Check(!linked.Lines.All.Any(line => line.Contains(doneId, StringComparison.Ordinal) || line.Contains(failedId, StringComparison.Ordinal) || line.Contains(lostId, StringComparison.Ordinal)), "an operation id was logged");

        // The wiring itself: each id once, whatever the list says, and nothing once it is disposed.
        var asked = new List<string>();
        using var carriedAgain = new InterruptedSends(nowOutbox, sender, state, linked.Link.Client, new Dispatcher());
        using (var wiring = new ReconcileWiring(carriedAgain, ids => { lock (asked) asked.AddRange(ids); }))
        {
            Check(asked.Count == 0);
            await carriedAgain.LoadAsync();
            Check(asked.Order().SequenceEqual(new[] { failedId, lostId }.Order()), "the wiring did not ask for the ids it was given");
        }
        profile.Value = "third-profile";
        await carriedAgain.LoadAsync();
        profile.Value = "synthetic-profile";
        await carriedAgain.LoadAsync();
        Check(asked.Count == 2, "a disposed wiring asked");
        Console.WriteLine("PASS Sends an earlier run left unknown are asked about once after connecting: done settles through the lookups, failed and unknown keep their warning, none is sent again, and no id is logged or asked twice");
    }

    // ---- Nothing in the local composition can start a provider ----

    private static async Task ContainerAsync()
    {
        await using var server = new Server();
        await server.ListenAsync();
        using var root = new Folder();
        var lines = new Lines();
        var collection = new ServiceCollection();
        // What the app registers for itself and the local composition leans on: the protector, the choice about private
        // reading, the interface thread and the media cache ProviderAvatarReader keeps pictures in. The conversation
        // reader is the client composition's own.
        collection.AddSingleton<IStateProtector, ClientProtector>();
        collection.AddSingleton<PrivateReading>();
        collection.AddSingleton<IUiDispatcher, Dispatcher>();
        collection.AddSingleton(sp => new MessageLink.Storage.MediaDiskCache(Path.Combine(root.Path, "media.db"), sp.GetRequiredService<IStateProtector>()));
        ClientPortRegistrations.AddLocal(collection, sp =>
        {
            var link = new LocalLink(server.Connector, "0.0.0-test", lines.Add, () => new ServerLaunch(false, "missing"), () => TimeSpan.Zero, QuickReconnect);
            return ProtocolSeams.Over(link.Client, link.State, sp.GetRequiredService<IStateProtector>(), sp.GetRequiredService<PrivateReading>(), link: link);
        });
        var backends = typeof(BackendServices).Assembly;
        // Not by what is asked for but by what is registered and what it makes: no service type, implementation type or
        // instance comes from the backends' library, but for the three stores of this PC's own that live there.
        foreach (var descriptor in collection)
        {
            Check(descriptor.ServiceType.Assembly != backends || ClientPortRegistrations.ClientOnlyBackendTypes.Contains(descriptor.ServiceType), "registered as a backends type: " + descriptor.ServiceType.Name);
            Check(descriptor.ImplementationType is null || descriptor.ImplementationType.Assembly != backends || ClientPortRegistrations.ClientOnlyBackendTypes.Contains(descriptor.ImplementationType),
                "implemented by a backends type: " + descriptor.ImplementationType?.Name);
        }
        await using var provider = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var made = new List<(Type Service, Type Instance)>();
        foreach (var service in collection.Select(descriptor => descriptor.ServiceType).Where(type => !type.IsGenericTypeDefinition).Distinct())
            made.Add((service, provider.GetRequiredService(service).GetType()));
        Check(made.Count >= 25, "the walk found too little: " + made.Count);
        foreach (var (service, instance) in made)
            Check(instance.Assembly != backends || ClientPortRegistrations.ClientOnlyBackendTypes.Contains(instance), $"{service.Name} resolves {instance.Name} from the backends");
        // Every port the window reads is a proxy over the one client, and the client is what reports the outcome of a
        // send whose answer was lost.
        var protocol = typeof(ProtocolClient).Assembly;
        foreach (var port in new[] { typeof(IMessageSender), typeof(IChatSettingsBackend), typeof(IChatDeletion), typeof(IMessageActions), typeof(IMessageMutations), typeof(IContactBackend), typeof(IGroupBackend),
            typeof(IGroupManagement), typeof(IMediaReader), typeof(IAttachmentBackend), typeof(IChatBackend), typeof(IMessengerAccount), typeof(IInstagramAccount), typeof(IGoogleMessagesAccount),
            typeof(IGoogleVoiceAccounts), typeof(IServerDiagnostics), typeof(IServerIdentity), typeof(IAccessTokenStore), typeof(IMediaPreparer), typeof(IIncomingCards), typeof(ICaughtUpFeed), typeof(IOperationOutcomes) })
            Check(provider.GetRequiredService(port).GetType().Assembly == protocol, port.Name + " is not a proxy in the local composition");
        var seams = provider.GetRequiredService<ProtocolSeams>();
        Check(ReferenceEquals(provider.GetRequiredService<IOperationOutcomes>(), seams.Client) && ReferenceEquals(provider.GetRequiredService<IMessageSender>(), seams.Messaging)
            && provider.GetRequiredService<IChatBackend>() is ChatBackendProxy, "the local ports are not the one client's proxies");
        // None of that started a provider here, or a server (the link only begins when the application says so).
        Check(HelperConnection.LiveCount == 0 && !lines.Has("^server start"), "composing the local container started something");
        // No file of the client half names a backend, the link it makes from this run's choice included.
        var client = Source("src/MessageLink.App/Services/ProtocolSeams.cs") + Source("src/MessageLink.App/Services/ProtocolSeams.Local.cs") + Source("src/MessageLink.App/Services/LocalLink.cs")
            + Source("src/MessageLink.App/Services/ClientPortRegistrations.cs");
        client = Regex.Replace(client, "//[^\\r\\n]*", "");
        foreach (var word in new[] { "MessengerBackend", "InstagramBackend", "GoogleMessagesBackend", "GoogleVoiceBackend", "GoogleVoiceAccounts", "ConversationOwners", "MessagingRouter", "DirectoryRouter", "TypingRouter", "MediaRouter", "AddBackends", "HelperConnection.Start", "BackendShutdown" })
            Check(!Regex.IsMatch(client, "\\b" + word + "\\b"), "the client half names " + word);
        // The client library names nothing of the backends' library but those stores (with the types nested in them),
        // and is not among its friends, so it reaches none of its internals: read from the library's own metadata, so a
        // type named only in a signature counts too.
        var library = typeof(ReplicatedStateStore).Assembly;
        Check(!backends.GetCustomAttributes(typeof(InternalsVisibleToAttribute), false).OfType<InternalsVisibleToAttribute>().Any(friend => friend.AssemblyName == library.GetName().Name),
            "the backends' internals are visible to the client library");
        var allowed = ClientPortRegistrations.ClientOnlyBackendTypes.Select(type => type.FullName!).ToHashSet(StringComparer.Ordinal);
        var named = new SortedSet<string>(StringComparer.Ordinal);
        using (var pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(library.Location)))
        {
            var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            foreach (var handle in metadata.TypeReferences)
            {
                // A nested type is scoped to the type around it; the outermost one names its assembly.
                var outer = metadata.GetTypeReference(handle);
                while (outer.ResolutionScope.Kind == System.Reflection.Metadata.HandleKind.TypeReference)
                    outer = metadata.GetTypeReference((System.Reflection.Metadata.TypeReferenceHandle)outer.ResolutionScope);
                if (outer.ResolutionScope.Kind == System.Reflection.Metadata.HandleKind.AssemblyReference
                    && metadata.GetString(metadata.GetAssemblyReference((System.Reflection.Metadata.AssemblyReferenceHandle)outer.ResolutionScope).Name) == backends.GetName().Name)
                    named.Add(metadata.GetString(outer.Namespace) + "." + metadata.GetString(outer.Name));
            }
        }
        Check(named.Count > 0 && named.IsSubsetOf(allowed), "the client library names a backends type: " + string.Join(", ", named.Except(allowed)));
        Console.WriteLine($"PASS The local composition registers and resolves {made.Count} services, none a provider, router or helper (only this PC's own stores come from the backends' library, the only backends types the client library names), every port a proxy over one client, and building it started nothing");
        await Task.CompletedTask;
    }

    // ---- The files the window cannot be built from ----


    private static void Sources()
    {
        var program = Source("src/MessageLink.App/Program.cs");
        var app = Source("src/MessageLink.App/App.xaml.cs");
        var protocol = Source("src/MessageLink.App/App.Protocol.cs");
        // The app makes no backup of its own: the server keeps them.

        // Program.Main: which server this run uses is settled after the folder is, with the data lock held and before
        // anything can start a helper or a store opens.
        var folderSettled = program.IndexOf("AppPaths.Settle(", StringComparison.Ordinal);
        var dataRoot = program.IndexOf("HelperConnection.DataRoot = AppPaths.DataRoot;", StringComparison.Ordinal);
        var settle = program.IndexOf("ProtocolMode.Settle(AppPaths.DataRoot", StringComparison.Ordinal);
        Check(folderSettled > 0 && dataRoot > folderSettled && settle > dataRoot && settle < program.IndexOf("RunMarker.Begin(", StringComparison.Ordinal) && settle < program.LastIndexOf("Application.Start(", StringComparison.Ordinal),
            "the server is not chosen after the folder settles and before the app starts");
        Check(program.IndexOf("new Mutex(false, MessageLink.App.Services.AppPaths.AppDataLockName)", StringComparison.Ordinal) is var mutex and > 0 && mutex < settle, "the server is chosen before the data lock is held");
        // Every run refuses helper starts for its whole life, whichever it is: there is no server in the app to take a
        // lease for.
        var mode = Regex.Replace(Source("src/MessageLink.App/Services/ProtocolMode.cs"), "//[^\\r\\n]*", "");
        Check(mode.Contains("HelperConnection.RefuseStarts = true;", StringComparison.Ordinal) && !mode.Contains("ServerLease", StringComparison.Ordinal), "the app still takes a host lease, or lets a helper start");
        // A relaunch has no helper of its own to wait for or end: it lets go of the key and the data lock, then starts
        // the next run.
        var again = program[program.IndexOf("private static void StartAgain", StringComparison.Ordinal)..];
        again = again[..again.IndexOf("[DllImport", StringComparison.Ordinal)];
        Check(!again.Contains("ReleaseLease", StringComparison.Ordinal)
            && again.IndexOf("dataLock.ReleaseMutex();", StringComparison.Ordinal) is var released and > 0 && released < again.IndexOf("Process.Start(", StringComparison.Ordinal),
            "the relaunch ends helpers or starts the next run before the data lock is let go");
        // The server's refusal of the real data folder stays: lifting it is never a step of the client.
        Check(Source("src/MessageLink.Server.Windows/Program.cs").Contains("if (!AppPaths.IsScratch && !MoveMarker.ServerMayOpen(AppPaths.DataRoot)) return 3;", StringComparison.Ordinal), "the server no longer refuses the real data folder");

        // App: the client half registers the ports with `local`, and nothing registers the providers
        // (SampleCompositionChecks holds every file to that).
        Check(app.Contains("AddProtocolLocal(collection);", StringComparison.Ordinal) && !Regex.IsMatch(Regex.Replace(app, "//[^\\r\\n]*", ""), "\\bAddBackends\\b"), "the app registers the backends");
        Check(!app.Contains("MessengerKeptHistory", StringComparison.Ordinal) && !app.Contains("new MessageLink.Storage.MessageArchive(", StringComparison.Ordinal)
            && !app.Contains("GoogleSignInKeeper", StringComparison.Ordinal), "the window builds a provider's store or keeps a sign-in of its own");
        Check(!File.Exists(Path.Combine(RepositoryRoot(), "src", "MessageLink.App", "App.Backup.cs")) && !app.Contains("Backup?.", StringComparison.Ordinal), "the app makes a backup of its own");
        Check(app.Contains("StartLocalProtocol(services);", StringComparison.Ordinal) && app.IndexOf("StartLocalProtocol(services);", StringComparison.Ordinal) > app.IndexOf("collection.BuildServiceProvider(", StringComparison.Ordinal)
            && app.IndexOf("LogProtocolChoice();", StringComparison.Ordinal) < app.IndexOf("var collection = new ServiceCollection();", StringComparison.Ordinal), "the protocol choice is logged first, and the link begins after the services");
        var lifecycle = Source("src/MessageLink.App/App.Lifecycle.cs");
        Check(lifecycle.Contains("if (services is not null && LocalRequested) await StopLocalAsync(budget);", StringComparison.Ordinal)
            && !lifecycle.Contains("BackendShutdown", StringComparison.Ordinal), "shutdown closes providers the app does not have");
        // A client's Quit waits for its own sends, within the sends bound, ahead of letting the connection go with the
        // services; the server is asked to stop only through LocalQuit.
        Check(protocol.Contains("outbox?.SendingCount ?? 0", StringComparison.Ordinal) && protocol.Contains("budget.Sends", StringComparison.Ordinal) && protocol.Contains("seams?.Link?.OwnsServer == true", StringComparison.Ordinal)
            && lifecycle.IndexOf("await StopLocalAsync(budget);", StringComparison.Ordinal) < lifecycle.IndexOf("services?.Dispose();", StringComparison.Ordinal), "a client's quit does not wait for its sends and stop only its own server before the connection is let go");
        // The override of the server to start is a Debug build's; a Release build always starts the one beside the
        // application.
        var local = Source("src/MessageLink.App/Services/LocalLink.cs");
        var overridePath = local.IndexOf("public static string? OverridePath()", StringComparison.Ordinal);
        Check(overridePath > 0 && local.IndexOf("#if DEBUG", overridePath, StringComparison.Ordinal) is var debug and > 0 && debug < local.IndexOf("Environment.GetEnvironmentVariable(OverrideVariable)", overridePath, StringComparison.Ordinal)
            && local.IndexOf("#else", debug, StringComparison.Ordinal) < local.IndexOf("return null;", debug, StringComparison.Ordinal)
            && Regex.Matches(local, "Environment\\.GetEnvironmentVariable\\(OverrideVariable\\)").Count == 1 && local.Contains("LocalServer.Locate(baseDirectory, LocalServer.OverridePath())", StringComparison.Ordinal), "the server override is read outside a Debug build");
        // At launch the window restores nothing itself: the server is started with --restore and does, and the window
        // waits for it and draws what it pushes.
        var window = Source("src/MessageLink.App/MainWindow.xaml.cs");
        var hosted = Source("src/MessageLink.App/MainWindow.LocalServer.cs");
        Check(window.Contains("await ConnectServedLaunchAsync();", StringComparison.Ordinal)
            && !Regex.IsMatch(window + Source("src/MessageLink.App/MainWindow.Messenger.cs") + Source("src/MessageLink.App/MainWindow.Instagram.cs") + Source("src/MessageLink.App/MainWindow.GoogleVoice.cs"), @"\bRestore\w*Async\(")
            && hosted.IndexOf("await WaitForServerGoogleAsync();", StringComparison.Ordinal) is > 0 and var waits && waits < hosted.IndexOf("await ConnectAndLoadAsync();", StringComparison.Ordinal),
            "the launch restores accounts the server restores");
        // A launch that met the server renewing Google's sign-in asks again once the server has Google up, rather than
        // staying not connected for the session.
        // The server card follows the client's own word on its connection (ProtocolClient.ConnectionChanged), not a timer; its one timer asks only for the
        // Tailscale path, which nothing announces.
        var serverCard = Source("src/MessageLink.App/MainWindow.Server.cs");
        Check(Regex.Matches(serverCard, "new DispatcherTimer").Count == 1 && serverCard.Contains("&& Standing.Route == RemoteServer.RouteTailnet) _ = RefreshPathAsync();", StringComparison.Ordinal)
            && serverCard.Contains("client.ConnectionChanged += Moved;", StringComparison.Ordinal), "the server card polls its connection");
        // Asked as the server's state changes (FollowAccountHealth), not by a poll.
        var health = Source("src/MessageLink.App/MainWindow.AccountHealth.cs");
        Check(hosted.IndexOf("ConnectOnceServerGoogleIsUp();", StringComparison.Ordinal) > hosted.IndexOf("await ConnectAndLoadAsync();", StringComparison.Ordinal)
            && health.Contains("ConnectOnceServerGoogleIsUp();", StringComparison.Ordinal) && !hosted.Contains("Task.Delay(", StringComparison.Ordinal)
            && hosted.Contains("if (closed || !launchConnectDone || Connection.IsConnected || Connection.IsBusy || connectingAndLoading || !HealthOf(GoogleScope).IsConnected) return;", StringComparison.Ordinal)
            && hosted.Contains("await Connection.ConnectCommand.ExecuteAsync(null);", StringComparison.Ordinal), "a launch that met Google renewing on the server never asks again");
        // The launch's connect always ends by starting the sync loop: the Google follow-up asks only after it, and a
        // Connect already running is waited out, not taken as the launch's own. Otherwise a follow-up started during
        // the launch's wait makes the launch return at "if (Connection.IsBusy) return;", and no event reaches the list
        // or an open conversation all session.
        var connectAndLoad = window.IndexOf("private async Task ConnectAndLoadAsync()", StringComparison.Ordinal);
        var connectAndLoadEnd = window.IndexOf("if (!closed) Sync.Start();", connectAndLoad, StringComparison.Ordinal);
        Check(connectAndLoad > 0 && connectAndLoadEnd > connectAndLoad
            && !window[connectAndLoad..connectAndLoadEnd].Contains("if (Connection.IsBusy) return;", StringComparison.Ordinal)
            && Regex.Matches(window[connectAndLoad..connectAndLoadEnd], @"await WaitForOtherConnectAsync\(\);").Count == 2
            && Regex.IsMatch(hosted, @"try \{ await ConnectAndLoadAsync\(\); \}\s+finally \{ launchConnectDone = true; \}"),
            "the launch's connect can end without starting the sync loop when another Connect is running");
        // A Google change while the follow-up's Connect runs starts no second one beside it, but is not dropped either: it
        // sends the follow-up round again. And the follow-up keeps out of the window's own Connect before that Connect
        // shows busy.
        Check(hosted.Contains("var again = stateChanges != changes;", StringComparison.Ordinal) && hosted.Contains("if (again) ConnectOnceServerGoogleIsUp();", StringComparison.Ordinal)
            && health.Contains("stateChanges++;", StringComparison.Ordinal)
            && hosted.Contains("|| Connection.IsBusy || connectingAndLoading ||", StringComparison.Ordinal)
            && window.Contains("connectingAndLoading = true;", StringComparison.Ordinal)
            && window.Contains("finally { connectingAndLoading = false; }", StringComparison.Ordinal), "a Google stop during the wait for the server's Google is dropped, or the wait races the window's own Connect");
        // The outbox is given the outcomes and the interface thread's dispatcher, in every mode, by the client
        // composition, from the replica's connection (none over state.db) and the host's dispatcher, which the window's
        // routine gives it. The carried sends are the composition's too (SendLater), held by ReconcileAsync.
        Check(Regex.Replace(Source("src/MessageLink.Client/ComposedClient.cs"), "//[^\\r\\n]*", "")
                .Contains("new Outbox(ports.Sender, outcomes: over?.Client, dispatcher: host.Dispatcher)", StringComparison.Ordinal)
            && Source("src/MessageLink.App/Services/ClientPortRegistrations.cs").Contains("Dispatcher = sp.GetRequiredService<MessageLink.Presentation.Services.IUiDispatcher>(),", StringComparison.Ordinal), "the outbox is not given the outcomes and the dispatcher");
        Check(Source("src/MessageLink.App/Services/ClientPortRegistrations.cs").Contains("AddSingleton<IOperationOutcomes>(sp => sp.GetRequiredService<ProtocolSeams>().Client)", StringComparison.Ordinal)
            && !protocol.Contains("IOperationOutcomes", StringComparison.Ordinal), "the outcomes are registered anywhere but with the client's ports");
        // The carried sends are made once the services are, only for local, so the reconcile the composition wires asks
        // at once; and the window's launch connect waits (bounded) for the first state only with a link.
        Check(protocol.Contains("provider.GetRequiredService<InterruptedSends>();", StringComparison.Ordinal) && protocol.Contains("if (!LocalRequested) return;", StringComparison.Ordinal)
            && Source("src/MessageLink.App/WindowPorts.cs").Contains("if (Seams?.Link is not { } link || link.Ready.IsCompleted) return;", StringComparison.Ordinal), "the reconcile or the wait for the first state");
        Check(Source("src/MessageLink.App/MainWindow.xaml.cs").Contains("await App.Ports.ServerReadyAsync();", StringComparison.Ordinal), "the launch connect does not wait for the server's state");

        // The one version the client and the server share is the application's, spelled the same where each makes it.
        var version = "typeof(ProtocolSeams).Assembly.GetName().Version?.ToString(3) ?? \"dev\"";
        Check(Source("src/MessageLink.App/Services/ProtocolSeams.Local.cs").Contains(version, StringComparison.Ordinal) && Source("src/MessageLink.Server.Windows/WindowsServerStartup.cs").Contains("typeof(WindowsServerStartup).Assembly.GetName().Version?.ToString(3) ?? \"dev\"", StringComparison.Ordinal)
            && Source("src/MessageLink.Server.Windows/MessageLink.Server.Windows.csproj").Contains("MessageLink.App/MessageLink.App.csproj", StringComparison.Ordinal), "the client and the server do not name their version the same way");
        // No file of the app hosts the protocol in process.
        Check(!File.Exists(Path.Combine(RepositoryRoot(), "src", "MessageLink.App", "Services", "ProtocolSeams.Loopback.cs")) && !protocol.Contains("AddProtocolLoopback", StringComparison.Ordinal)
            && !protocol.Contains("LoopbackRequested", StringComparison.Ordinal), "the app still hosts the protocol in process");
        Console.WriteLine("PASS Program.Main settles which server this run uses before the app starts, every run refuses helper starts, and the window registers the client's ports and never the backends or an in-process host");
    }
}
