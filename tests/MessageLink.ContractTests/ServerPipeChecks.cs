using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Protocol;
using MessageLink.Server.Windows;
using static ProtocolTransportChecks;

// MessageLinkServer.exe's door and its way out: the pipe the server serves, what its clients share, who may stop it and
// when. The server itself is a Windows program the harness cannot start, so what is checked is the plain C# it is made
// of (ServerPipe, ServerShutdown, OwnerWatch, linked here) with a host built the way the server builds its own: one
// event log behind the closed provider gate, one journal, one state publisher, one client-state view, shared by every
// connection. The pipes here carry names made up for the test; the real MessageLink.Server.<user> pipe is never opened.
internal static class ServerPipeChecks
{
    public static async Task RunAsync()
    {
        await SharedHostAsync();
        await PipeTakenAsync();
        await PendingCapAsync();
        await OwnerGoneAsync();
        await OwnerProcessAsync();
        await ShutdownAsync();
        await StopOrderAsync();
        Guards();
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerPipeChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task Until(Func<bool> condition, string what = "a condition the test waits for")
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Patience) throw new TimeoutException(what + " never held");
            await Task.Delay(2);
        }
    }

    // Whether the call fails, however it does: a connection that is not there fails as an IO error, a timeout or a
    // refusal, depending on the moment.
    private static async Task<bool> Fails(Func<Task> call)
    {
        try { await call(); return false; }
        catch (Exception) { return true; }
    }

    private sealed class Xor : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
    }

    // The provider feed the gate holds shut: counts how often anything ran it, and lets the test emit.
    private sealed class Inner : IRealtimeFeed
    {
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Func<RealtimeEvent, CancellationToken, Task>? receive;
        private int runs;
        public int Runs => Volatile.Read(ref runs);

        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref runs);
            this.receive = receive;
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public async Task EmitAsync(RealtimeEvent change)
        {
            await Within(started.Task);
            await receive!(change, CancellationToken.None);
        }
    }

    // A server as the composition builds it, minus the providers. Owned servers have an owner; headless ones do not.
    private sealed class Rig : IAsyncDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "messages-serverpipe-" + Guid.NewGuid().ToString("N"));
        public List<string> Lines { get; } = [];
        public List<string> Stops { get; } = [];
        public string Name { get; }
        public ClientToken Token { get; }
        public Fake Fake { get; } = new();
        public Inner Feed { get; } = new();
        public GatedRealtimeFeed Gate { get; }
        public EventLog Events { get; }
        public StatePublisher State { get; }
        public ServerClientState Clients { get; } = new();
        public OperationJournal Journal { get; }
        public ServerPipe Pipe { get; }
        public Func<string?> Refuse { get; set; } = () => null;
        public Task Stopping = Task.CompletedTask;
        public TimeSpan Drain { get; set; } = TimeSpan.FromSeconds(10);

        public Rig(bool owned = true, string? name = null, int maxPending = 8)
        {
            Name = name ?? PipeEndpoint.PipeName("test-user-" + Guid.NewGuid().ToString("N"), ".harness");
            Token = new ClientToken(Path.Combine(folder, "Server"), new Xor());
            Gate = new GatedRealtimeFeed(Feed);
            Events = new EventLog(Gate, log: Write);
            State = new StatePublisher(Events, FakeState, TimeSpan.FromHours(1), Write);
            State.Start();
            Journal = new OperationJournal(log: Write);
            var shutdown = new ServerShutdown(owned, () => Refuse(), reason =>
            {
                lock (Stops) Stops.Add(reason);
                Stopping = Task.Run(() => Pipe!.StopAsync(Drain));
            }, Write);
            Pipe = new ServerPipe(Name, Token, All(Fake) with { Events = Events, State = State, ClientState = Clients, Shutdown = shutdown }, Journal, "9.9.9", Write) { MaxPending = maxPending };
        }

        public void Write(string line)
        {
            lock (Lines) Lines.Add(line);
        }

        public bool Logged(string pattern) { lock (Lines) return Lines.Any(line => Regex.IsMatch(line, pattern)); }
        public int Count(string pattern) { lock (Lines) return Lines.Count(line => Regex.IsMatch(line, pattern)); }

        public ProtocolClient Client() => new(PipeEndpoint.Connector(Name, Token), "0.0.0-test")
        {
            ReconnectDelay = TimeSpan.FromMilliseconds(5),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(40),
            RunningCheckDelay = TimeSpan.FromMilliseconds(5),
            CallRetryInterval = TimeSpan.Zero,
        };

        public async ValueTask DisposeAsync()
        {
            await Pipe.DisposeAsync();
            State.Dispose();
            Events.Dispose();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    // ---- Serving: one server, every client ----

    private static async Task SharedHostAsync()
    {
        await using var rig = new Rig();
        Check(await rig.Pipe.StartAsync(), "the pipe was not taken");
        Check(rig.Logged("^server listening$") && !rig.Logged("pipe_taken"));
        using var one = rig.Client();
        using var two = rig.Client();
        await Within(one.ConnectAsync());
        await Within(two.ConnectAsync());
        await Until(() => rig.Pipe.Connections == 2, "both connections being counted");
        Check(rig.Count("^protocol connection accepted$") == 2 && rig.Pipe.Host.Refused == 0);

        // Authenticated calls work, for each client.
        Check((await Within(new MessagingProxy(one, new ServerStateCache()).GetChatAsync("chat-1"))).Id == "chat-1");
        Check((await Within(new MessagingProxy(two, new ServerStateCache()).GetChatAsync("chat-2"))).Id == "chat-2");

        // One journal: the second client asking for what the first started is answered, and the provider is reached
        // once.
        var send = new SendTextParams("op-shared", "chat-1", "hello");
        var firstReceipt = await Within(one.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, send));
        var secondReceipt = await Within(two.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, send));
        Check(Json(firstReceipt) == Json(secondReceipt) && rig.Fake.CallsOf(ProtocolMethods.MessagesSend) == 1, "a second client's repeat reached the provider");
        Check((await Within(two.OperationStatusAsync("op-shared"))).State == OpState.Done, "the journal is not the one host's");

        // One event log: both clients are handed the same epoch, the same state at the same position, and then the same
        // event.
        var a = await Within(one.SubscribeEventsAsync(null, null));
        var b = await Within(two.SubscribeEventsAsync(null, null));
        Check(a.Epoch == b.Epoch && a.Resync && b.Resync);
        var aFirst = await Within(a.ReadAsync()); var aState = await Within(a.ReadAsync());
        var bFirst = await Within(b.ReadAsync()); var bState = await Within(b.ReadAsync());
        Check(aFirst!.IsResync && bFirst!.IsResync && aState!.State is not null && bState!.State is not null && aState.Seq == bState.Seq, "the two clients were handed different states");
        Check(rig.State.Appended == 1, "the state was published once for both");

        // The gate: two clients subscribing made the log ask for the providers' feed, and the gate did not open. Only
        // opening it runs the feed.
        await Until(() => rig.Events.SourceRuns == 1 && rig.Events.SubscriberCount == 2, "the log asking for the providers' feed");
        Check(rig.Feed.Runs == 0, "a client subscribing opened the provider gate");
        rig.Gate.Open();
        await Until(() => rig.Feed.Runs == 1, "the opened gate running the feed");
        await rig.Feed.EmitAsync(new RealtimeEvent(RealtimeKind.ChatChanged, "chat-9"));
        var aEvent = await Within(a.ReadAsync()); var bEvent = await Within(b.ReadAsync());
        Check(aEvent!.Event is { ChatId: "chat-9" } && bEvent!.Event is { ChatId: "chat-9" } && aEvent.Seq == bEvent.Seq, "the clients were handed different events");

        // One view of the clients: presence from one, busy from the other, and the server's answer is both until one of
        // them goes.
        await Within(one.CallAsync<ClientStateParams, Done>(ProtocolMethods.ClientStateSet, new(true, false, [], true)));
        await Within(two.CallAsync<ClientStateParams, Done>(ProtocolMethods.ClientStateSet, new(false, true, ["messenger"], true)));
        Check(rig.Clients.Present && rig.Clients.Busy && rig.Clients.Clients == 2, "the host's view of its clients is not the two together");
        two.Dispose();
        await Until(() => rig.Clients.Clients == 1 && rig.Clients.Present && !rig.Clients.Busy && rig.Pipe.Connections == 1, "the second client's statement ending with it");
        one.Dispose();
        await Until(() => rig.Pipe.Connections == 0 && rig.Clients.Clients == 0 && !rig.Clients.Present, "the last client leaving");
        lock (rig.Lines) Check(rig.Lines.All(line => !line.Contains("op-shared", StringComparison.Ordinal)), "an operation id was logged");
        Console.WriteLine("PASS Two authenticated clients on the server's pipe share one journal, one event log with its state, and one view of the clients; a client subscribing leaves the provider gate shut until the host opens it");
    }

    // ---- Another process already has the name ----

    private static async Task PipeTakenAsync()
    {
        await using var first = new Rig();
        Check(await first.Pipe.StartAsync());
        await using var second = new Rig(name: first.Name);
        Check(!await second.Pipe.StartAsync(), "a second server took a pipe that was taken");
        Check(second.Logged("^server start refused reason=pipe_taken$") && !second.Logged("^server listening$"));
        lock (second.Lines) Check(second.Lines.All(line => !Regex.IsMatch(line, "MessageLink\\.Server\\.")), "the pipe's name was logged");
        // The one that has the name is untouched, and the loser left nothing listening.
        using var client = first.Client();
        await Within(client.ConnectAsync());
        Check((await Within(new MessagingProxy(client, new ServerStateCache()).GetChatAsync("chat-1"))).Id == "chat-1");
        Check(first.Pipe.Connections == 1 && second.Pipe.Connections == 0);
        await second.Pipe.StopAsync(TimeSpan.Zero);

        // Something that is not a server and holds the name first is the same.
        var name = PipeEndpoint.PipeName("test-user-" + Guid.NewGuid().ToString("N"), ".harness");
        using (var squatter = PipeEndpoint.CreateServer(name, first: true))
        {
            await using var third = new Rig(name: name);
            Check(!await third.Pipe.StartAsync() && third.Logged("^server start refused reason=pipe_taken$"));
        }
        Console.WriteLine("PASS A pipe whose name another server or a squatter holds is refused as server start refused reason=pipe_taken, logging no name, and the holder is undisturbed");
    }

    // ---- Connections that have not said who they are ----

    private static async Task PendingCapAsync()
    {
        await using var rig = new Rig(maxPending: 2);
        Check(await rig.Pipe.StartAsync());
        Check(rig.Pipe.Host.MaxPending == 2);
        async Task<NamedPipeClientStream> Hold()
        {
            var pipe = new NamedPipeClientStream(".", rig.Name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(3000);
            return pipe;
        }
        // Two connections that say nothing fill the door.
        var held = new List<NamedPipeClientStream> { await Hold(), await Hold() };
        await Until(() => rig.Pipe.Host.Pending == 2, "two connections being in the door");
        // A third is let go without being read: its end sees the pipe close, and the server counts and says so once.
        using (var extra = await Hold())
        {
            var closed = await Within(Task.Run(async () =>
            {
                try { return await extra.ReadAsync(new byte[16]) == 0; }
                catch (IOException) { return true; }
            }));
            Check(closed, "a connection past the cap was answered");
        }
        await Until(() => rig.Pipe.Host.Dropped == 1, "the drop being counted");
        Check(rig.Logged("^protocol connection dropped reason=pending count=1$") && rig.Pipe.Host.Pending == 2 && rig.Pipe.Host.Refused == 0);
        // A real client is let go the same way while the door is full; the server stays up.
        Check(await Fails(() => PipeEndpoint.Connector(rig.Name, rig.Token)(CancellationToken.None)), "a client was admitted past the cap");
        // When the silent ones leave, the door is open again and a real client is served.
        foreach (var pipe in held) pipe.Dispose();
        await Until(() => rig.Pipe.Host.Pending == 0, "the door emptying");
        using var client = rig.Client();
        await Within(client.ConnectAsync());
        Check((await Within(new MessagingProxy(client, new ServerStateCache()).GetChatAsync("chat-1"))).Id == "chat-1");
        Check(rig.Pipe.Host.Dropped >= 2 && rig.Count("^protocol connection dropped") == 1, "the drops were each logged, not counted once");
        Console.WriteLine("PASS Connections that have not finished the handshake are capped (past the cap they are dropped unread, counted and logged once), and a real client is served as soon as the door empties");
    }

    // ---- The owner is gone ----

    private static async Task OwnerGoneAsync()
    {
        var lines = new List<string>();
        void Write(string line) { lock (lines) lines.Add(line); }
        bool Logged(string pattern) { lock (lines) return lines.Any(line => Regex.IsMatch(line, pattern)); }
        (TimeSpan Span, TaskCompletionSource Done)[] waited = [];
        var stops = new List<string>();
        var clients = 0;
        Task Wait(TimeSpan span, CancellationToken cancellationToken)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => done.TrySetCanceled());
            lock (stops) waited = [.. waited, (span, done)];
            return done.Task;
        }
        int Waits() { lock (stops) return waited.Length; }

        Check(new OwnerWatch(Task.CompletedTask, () => 0, _ => { }, _ => { }).Grace == TimeSpan.FromSeconds(60), "the grace is not a minute");
        Check(Regex.IsMatch(File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.Server.Windows", "ServerRun.cs")),
            "public TimeSpan OwnerGrace \\{ get; set; \\} = TimeSpan\\.FromSeconds\\(60\\);") && File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.Server.Windows", "ServerRun.cs")).Contains("{ Grace = OwnerGrace }", StringComparison.Ordinal),
            "the server's owner grace is not a property of a minute handed to the watch");

        // While the owner lives, nothing: no grace is waited on and nothing is stopped.
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = new OwnerWatch(exited.Task, () => Volatile.Read(ref clients), reason => { lock (stops) stops.Add(reason); }, Write, Wait) { Grace = TimeSpan.FromSeconds(7) };
        watch.Start();
        for (var turn = 0; turn < 20; turn++) await Task.Yield();
        Check(Waits() == 0 && stops.Count == 0 && !watch.Completion.IsCompleted && !Logged("owner gone"), "the server moved while its owner lived");

        // The owner goes: the grace named by the property is waited for, and a client that is connected at its end
        // keeps the server.
        Volatile.Write(ref clients, 1);
        exited.SetResult();
        await Until(() => Waits() == 1, "the grace being waited for");
        Check(waited[0].Span == TimeSpan.FromSeconds(7) && Logged("^server owner gone$"));
        waited[0].Done.SetResult();
        await Until(() => Logged("^server owner gone client_connected=true$"), "the connected client being noticed");
        lock (stops) Check(stops.Count == 0, "a server with a client connected was stopped");

        // The client leaves: the grace starts again, and when it ends with nobody there the server stops as for --quit.
        Volatile.Write(ref clients, 0);
        watch.ConnectionsChanged();
        await Until(() => Waits() == 2, "the grace starting again");
        waited[1].Done.SetResult();
        await Within(watch.Completion);
        lock (stops) Check(stops.SequenceEqual(["owner_gone"]), "the stop's reason: " + string.Join(",", stops));

        // A client that came back during the grace is the same as one that stayed.
        stops.Clear();
        waited = [];
        Volatile.Write(ref clients, 0);
        var again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var returning = new OwnerWatch(again.Task, () => Volatile.Read(ref clients), reason => { lock (stops) stops.Add(reason); }, Write, Wait);
        returning.Start();
        again.SetResult();
        await Until(() => Waits() == 1);
        Check(waited[0].Span == TimeSpan.FromSeconds(60), "the default grace was not waited for");
        Volatile.Write(ref clients, 1);
        waited[0].Done.SetResult();
        await Until(() => Waits() == 1 && Logged("client_connected=true"));
        lock (stops) Check(stops.Count == 0);
        // Disposed while waiting, it ends without stopping anything.
        returning.Dispose();
        await Within(returning.Completion);
        lock (stops) Check(stops.Count == 0, "a disposed watch stopped the server");

        // Dispose in the middle of a grace too.
        var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        waited = [];
        using var cut = new OwnerWatch(third.Task, () => 0, reason => { lock (stops) stops.Add(reason); }, Write, Wait);
        cut.Start();
        third.SetResult();
        await Until(() => Waits() == 1);
        cut.Dispose();
        await Within(cut.Completion);
        lock (stops) Check(stops.Count == 0);
        lock (lines) Check(lines.All(line => Regex.IsMatch(line, "^server owner (gone( client_connected=true)?|not found|unwatchable)$")), "an unexpected owner line");
        Console.WriteLine("PASS A server whose owner has gone waits the grace for a client and stops as owner_gone only if none is connected at its end, starts the grace again when the last client leaves, and does nothing while the owner lives");
    }

    // The owner as a process: watched while it runs, found at once when it is gone, and never needing a sleep.
    private static async Task OwnerProcessAsync()
    {
        var lines = new List<string>();
        void Write(string line) { lock (lines) lines.Add(line); }
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "findstr.exe"), "x") { RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
        using var owner = Process.Start(start)!;
        try
        {
            // The stand-in is a plausible owner: it began before the "server" and its image is the one named (the real
            // one is MessageLink, checked in ServerLocalFixChecks).
            var watching = OwnerWatch.WatchProcess(owner.Id, Write, owner.StartTime.AddMinutes(1), "findstr");
            for (var turn = 0; turn < 20; turn++) await Task.Yield();
            Check(!watching.IsCompleted, "a running owner was taken for a gone one");
            owner.StandardInput.Close();
            await Within(watching);
            Check(owner.WaitForExit(10_000));
        }
        finally { if (!owner.HasExited) owner.Kill(); }
        // No such process (no Windows process id is odd and this large): gone at once, and logged as a fixed line.
        await Within(OwnerWatch.WatchProcess(0x7FFFFFF3, Write));
        lock (lines) Check(lines.SequenceEqual(["server owner not found"]), string.Join("|", lines));
        Console.WriteLine("PASS The owner process is watched until it exits, and a process that does not exist counts as gone");
    }

    // ---- host.shutdown, on a real pipe ----

    private static async Task ShutdownAsync()
    {
        // Owned: the answer is stopping, and the stop is begun with its own reason.
        await using (var owned = new Rig())
        {
            Check(await owned.Pipe.StartAsync());
            using var client = owned.Client();
            await Within(client.ConnectAsync());
            var busy = true;
            owned.Refuse = () => busy ? "busy" : null;
            var shutdown = new ServerShutdownProxy(client);
            // A send is still waiting for its answer: told so, and nothing stopped. Asking again, once it has finished,
            // stops.
            Check((await Within(shutdown.RequestAsync())).Outcome == ServerShutdownOutcomes.Busy);
            Check((await Within(shutdown.RequestAsync())).Outcome == ServerShutdownOutcomes.Busy);
            lock (owned.Stops) Check(owned.Stops.Count == 0, "a stop began while a send was in flight");
            Check(owned.Logged("^shutdown request refused reason=busy$"));
            busy = false;
            Check((await Within(shutdown.RequestAsync())).Outcome == ServerShutdownOutcomes.Stopping, "the answer to the request that began the stop");
            lock (owned.Stops) Check(owned.Stops.SequenceEqual(["host_shutdown"]));
            Check(owned.Logged("^shutdown request outcome=closing$"));
            await Within(owned.Stopping);
        }

        // Headless: no owner, so nothing a client says stops it, and it says so.
        await using (var headless = new Rig(owned: false))
        {
            Check(await headless.Pipe.StartAsync());
            using var client = headless.Client();
            await Within(client.ConnectAsync());
            Check((await Within(new ServerShutdownProxy(client).RequestAsync())).Outcome == ServerShutdownOutcomes.Refused);
            // Even with nothing in flight, which is the case a request would otherwise succeed in.
            Check((await Within(new ServerShutdownProxy(client).RequestAsync())).Outcome == ServerShutdownOutcomes.Refused);
            lock (headless.Stops) Check(headless.Stops.Count == 0, "a headless server was stopped by a client");
            Check(headless.Logged("^shutdown request refused reason=headless$") && headless.Pipe.Connections == 1);
            // And its pipe goes on serving.
            Check((await Within(new MessagingProxy(client, new ServerStateCache()).GetChatAsync("chat-1"))).Id == "chat-1");
        }

        // A client with the wrong token cannot ask at all.
        await using (var guarded = new Rig())
        {
            Check(await guarded.Pipe.StartAsync());
            var folder = Path.Combine(Path.GetTempPath(), "messages-serverpipe-" + Guid.NewGuid().ToString("N"));
            try
            {
                var impostor = new ClientToken(folder, new Xor());
                await impostor.GetOrCreateAsync();
                Check(await Catch(() => PipeEndpoint.Connector(guarded.Name, impostor)(CancellationToken.None)) is UnauthorizedAccessException);
            }
            finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
            await Until(() => guarded.Pipe.Host.Refused == 1, "the refusal being counted");
            lock (guarded.Stops) Check(guarded.Stops.Count == 0 && guarded.Pipe.Connections == 0 && guarded.Logged("^protocol connection refused reason=token$"));
        }
        Console.WriteLine("PASS host.shutdown answers busy while a send is in flight and stopping once it is not, a headless server refuses it, and a client without the token cannot ask");
    }

    // ---- Stopping: no new client, finish answering, then close ----

    private static async Task StopOrderAsync()
    {
        await using var rig = new Rig();
        Check(await rig.Pipe.StartAsync());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Fake.Enter = async (method, _) =>
        {
            if (method != ProtocolMethods.ChatsGet) return;
            entered.TrySetResult();
            await release.Task;
        };
        using var asker = rig.Client();
        using var stopper = rig.Client();
        await Within(asker.ConnectAsync());
        await Within(stopper.ConnectAsync());

        // A request accepted before the stop is under way.
        var slow = Catch(() => new MessagingProxy(asker, new ServerStateCache()).GetChatAsync("chat-1"));
        await Within(entered.Task);
        // The stopper asks the server to stop. Its own answer is written before its connection is closed.
        Check((await Within(new ServerShutdownProxy(stopper).RequestAsync())).Outcome == ServerShutdownOutcomes.Stopping, "the request that began the stop was cut off");
        // No new connection: the name is free again, so a client finds nothing there.
        var connect = PipeEndpoint.Connector(rig.Name, rig.Token, connectTimeout: TimeSpan.FromMilliseconds(50));
        var refused = false;
        for (var clock = Stopwatch.StartNew(); !refused && clock.Elapsed < Patience;)
            refused = await Fails(() => connect(CancellationToken.None));
        Check(refused, "a new client was admitted while the server was stopping");
        // No new request on a connection that is open: refused before anything runs, while the old one is still waited
        // for.
        BackendException? turnedAway = null;
        for (var clock = Stopwatch.StartNew(); turnedAway is null && clock.Elapsed < Patience;)
            turnedAway = await Catch(() => stopper.CallAsync<IReadOnlyList<ChatSnooze>>(ProtocolMethods.SnoozesList)) as BackendException;
        Check(turnedAway is { Failure: BackendFailure.Unavailable }, "a request was served while the server was stopping");
        Check(!slow.IsCompleted && !rig.Stopping.IsCompleted, "the stop did not wait for the answer it owed");
        release.SetResult();
        Check(await Within(slow) is null, "the request accepted before the stop was not answered");
        await Within(rig.Stopping);
        // Then everything is closed.
        await Until(() => !asker.IsConnected && rig.Pipe.Connections == 0, "the connections being closed");
        Check(rig.Pipe.Host.Refused == 0);

        // A client that does not stop asking is not waited for forever: the drain is bounded and the connection is
        // closed on it.
        await using var stubborn = new Rig { Drain = TimeSpan.FromMilliseconds(100) };
        Check(await stubborn.Pipe.StartAsync());
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stubborn.Fake.Enter = async (method, _) =>
        {
            if (method != ProtocolMethods.ChatsGet) return;
            inside.TrySetResult();
            await held.Task;
        };
        using var waiting = stubborn.Client();
        await Within(waiting.ConnectAsync());
        var never = Catch(() => new MessagingProxy(waiting, new ServerStateCache()).GetChatAsync("chat-1"));
        await Within(inside.Task);
        await Within(stubborn.Pipe.StopAsync(stubborn.Drain));
        Check(stubborn.Logged("^server stop clients_still_asking$"), "the bound on the drain was not reported");
        Check(await Within(never) is BackendException { Failure: BackendFailure.Unavailable }, "a request still running when the drain ran out was not ended");
        held.SetResult();
        // Stopping twice, or before starting, is harmless.
        await stubborn.Pipe.StopAsync(TimeSpan.Zero);
        await new ServerPipe("unused", rig.Token, new ProtocolServices(), new OperationJournal(), "9.9.9", _ => { }).StopAsync(TimeSpan.Zero);
        Console.WriteLine("PASS A stopping server takes no new client, refuses new requests as unavailable, finishes answering what it accepted (the stop's own request included) within a bound, and only then closes the connections");
    }

    // ---- Where the pieces are wired ----

    private static void Guards()
    {
        string Read(params string[] parts) => File.ReadAllText(Path.Combine([RepositoryRoot(), .. parts]));
        var run = Read("src", "MessageLink.Server.Windows", "ServerRun.cs");
        var stop = run[run.IndexOf("public async Task StopAsync", StringComparison.Ordinal)..];
        // The pipe closes after the start has ended and before the providers do: nothing a client sent is cut off by
        // the providers going first.
        var waited = stop.IndexOf("starting.WaitAsync", StringComparison.Ordinal);
        var pipe = stop.IndexOf("StopPipeAsync(served, budget.Sends)", StringComparison.Ordinal);
        var providers = stop.IndexOf("BackendShutdown.StopAsync", StringComparison.Ordinal);
        Check(waited > 0 && waited < pipe && pipe < providers, "the stop does not close the pipe between the start and the providers");
        // Only a server started with an owner watches one, and only one started with an owner honours host.shutdown.
        Check(run.Contains("if (options.OwnerPid is { } ownerPid)", StringComparison.Ordinal) && run.Contains("new ServerShutdown(options.OwnerPid is not null,", StringComparison.Ordinal));
        // The pipe is the user's, on the instance the data root names, with a token the server makes in its own folder.
        Check(run.Contains("PipeEndpoint.PipeNameForCurrentUser(AppPaths.InstanceSuffix)", StringComparison.Ordinal) && run.Contains("new ClientToken(AppPaths.Combine(\"Server\")", StringComparison.Ordinal));
        // It is opened before the restore, and a server that cannot take it ends with the refusal's exit code.
        Check(run.IndexOf("ServeAsync(composed, shell)", StringComparison.Ordinal) < run.IndexOf("composed.RestoreAsync", StringComparison.Ordinal) && run.Contains("Volatile.Write(ref exitCode, 3)", StringComparison.Ordinal));
        Check(Read("src", "MessageLink.Server.Windows", "Program.cs").Contains("run.ExitCode", StringComparison.Ordinal));
        // The provider gate is still the server's alone: only the restore opens it, and the pipe code never names it.
        Check(!Read("src", "MessageLink.Server.Windows", "ServerPipe.cs").Contains("Gated", StringComparison.Ordinal) && Read("src", "MessageLink.Server.Windows", "WindowsServerStartup.cs").Contains("if (!stop.IsCancellationRequested) server.OpenFeed();", StringComparison.Ordinal));
        // Nothing the pipe code logs carries a name, a token or an id: its lines are fixed words.
        foreach (var file in new[] { "ServerPipe.cs", "OwnerWatch.cs" })
            foreach (Match line in Regex.Matches(Read("src", "MessageLink.Server.Windows", file), "log\\(\\$?\"([^\"]*)\"\\)"))
                Check(Regex.IsMatch(line.Groups[1].Value, "^(server (listening|start refused reason=pipe_taken|stop clients_still_asking|owner gone( client_connected=true)?|owner not found|owner unwatchable|owner not trusted reason=\\{untrusted\\})|protocol connection accepted)$"),
                    "an unexpected log line in " + file + ": " + line.Groups[1].Value);
        Console.WriteLine("PASS The server closes its pipe between the end of the start and the providers, opens it before the restore, watches an owner only when it has one, and logs fixed words only");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
