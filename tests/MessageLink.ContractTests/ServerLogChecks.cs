using System.Runtime.CompilerServices;
using System.Text;
using MessageLink.App.Services;
using MessageLink.Core.Backend;
using MessageLink.Protocol;
using MessageLink.Server.Linux;
using static TestKit;
using static StateImportChecks;

// host.logs (protocol 18) and a PC's copies of the server's logs (ServerLogCopies): any paired device is served, only a
// name from the fixed list is ever read, the copies follow the server's files chunk by chunk, start over when a log
// does, stay within their cap, and the loop ends quietly on a server that will not give them. Scratch folders and a
// loopback or 127.0.0.1 host; the "logs" are synthetic lines, and nothing here reaches a provider.
internal static class ServerLogChecks
{
    public static async Task RunAsync()
    {
        Catalogue();
        await EveryDeviceAsync();
        await OnlyNamedLogsAsync();
        await ChunksAppendAsync();
        await RotationStartsOverAsync();
        await ShortLogRestartAsync();
        await CopyIsCappedAsync();
        await LoopStopsAsync();
        Wiring();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerLogChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    public static bool Owns(string method) => method == ProtocolMethods.ServerLogsRead;

    internal static IEnumerable<(Type Type, object Value)> Samples()
    {
        yield return (typeof(ServerLogReadParams), new ServerLogReadParams(ServerLogNames.Server, 4096));
        yield return (typeof(ServerLogChunk), new ServerLogChunk(true, 8192, 6000, "12:00:00.000 server step=one count=2\n", "0123456789abcdef"));
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    // A server's data folder with its logs, and the port over it that counts what reached it.
    private sealed class Logs : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-serverlogs-" + Guid.NewGuid().ToString("N"));
        public string Copies => Path.Combine(Root, "pc", ServerLogCopies.FolderName);
        public string Data => Path.Combine(Root, "data");
        public string Keys => Path.Combine(Root, "keys", LinuxServerKeys.MessengerFolder);
        public List<string> Reached { get; } = [];
        public IServerLogs Port { get; }

        public Logs()
        {
            Directory.CreateDirectory(Data);
            Directory.CreateDirectory(Keys);
            var files = new ServerLogFiles(LinuxServerLogs.Paths(Data, Keys));
            Port = new Counting(files, Reached);
        }

        public string ServerLog => Path.Combine(Data, "server.log");
        public string Copy(string name) => ServerLogCopies.PathOf(Copies, name);
        public void Dispose() { try { Directory.Delete(Root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    private sealed class Counting(IServerLogs inner, List<string> reached) : IServerLogs
    {
        public Task<ServerLogChunk> ReadAsync(string name, long offset, CancellationToken cancellationToken = default)
        {
            lock (reached) reached.Add(name);
            return inner.ReadAsync(name, offset, cancellationToken);
        }
    }

    private static string Lines(int from, int count, string word = "step") =>
        string.Concat(Enumerable.Range(from, count).Select(i => $"12:00:{i % 60:D2}.000 server {word}={i:D6} count={i % 7}\n"));

    private static string Text(string path) => File.Exists(path) ? File.ReadAllText(path) : "";

    // ---- The catalogue ----

    private static void Catalogue()
    {
        var entry = ProtocolMethods.Catalog.Single(entry => Owns(entry.Name));
        Check(entry is { Name: "host.logs", Mutation: false } && entry.Params == typeof(ServerLogReadParams) && entry.Result == typeof(ServerLogChunk) && ProtocolDispatcher.Mismatches().Count == 0,
            "host.logs is a read in the catalogue and the routes");
        Check(ProtocolVersion.ServerLogs == 18 && ProtocolVersion.Current >= ProtocolVersion.ServerLogs);
        Console.WriteLine("PASS host.logs is in the catalogue and the dispatcher's routes as a read (protocol 18)");
    }

    // ---- Every paired device ----

    private sealed class Refusing : IServerLogs
    {
        public Task<ServerLogChunk> ReadAsync(string name, long offset, CancellationToken cancellationToken = default) =>
            throw new BackendException(BackendFailure.Forbidden, "Only the device paired first with this server can read its logs.");
    }

    private static async Task EveryDeviceAsync()
    {
        using var logs = new Logs();
        await File.WriteAllTextAsync(logs.ServerLog, Lines(0, 20));
        await using var server = new NetworkRig.Server(extend: services => services with { Logs = logs.Port });
        await server.StartAsync();
        var lines = new StateImportChecks.Lines();
        using var firstPc = new Pc();
        using var first = NetworkRig.ClientOf(firstPc, server, lines);
        await first.ConnectAsync().WaitAsync(Patience);
        using var secondPc = new Pc();
        using var second = NetworkRig.ClientOf(secondPc, server, lines);
        await second.ConnectAsync().WaitAsync(Patience);

        foreach (var client in new[] { first, second })
        {
            var read = await new ServerLogsProxy(client).ReadAsync(ServerLogNames.Server, 0).WaitAsync(Patience);
            Check(read.Exists && read.Text == Lines(0, 20), "a paired device was not served");
        }
        Check(!server.Lines.All.Any(line => line.Contains("refused", StringComparison.Ordinal)), "a refusal line");

        // A later device's copies are made as the first's are.
        var said = new StateImportChecks.Lines();
        var folder = Path.Combine(secondPc.Root, ServerLogCopies.FolderName);
        var copies = new ServerLogCopies(new ServerLogsProxy(second), () => second.Version, folder, said.Add);
        Check(await copies.PassAsync(CancellationToken.None).WaitAsync(Patience) is null && Text(ServerLogCopies.PathOf(folder, ServerLogNames.Server)) == Lines(0, 20), string.Join(" | ", said.All));

        // A server from before protocol 28 refuses a device that was not paired first: the loop ends on that, in one
        // line, and writes nothing.
        var refusedSaid = new StateImportChecks.Lines();
        var refusedFolder = Path.Combine(firstPc.Root, "older-" + ServerLogCopies.FolderName);
        var refused = new ServerLogCopies(new Refusing(), () => ProtocolVersion.ServerLogs, refusedFolder, refusedSaid.Add);
        await refused.RunAsync(Task.CompletedTask, TimeSpan.FromMilliseconds(10), CancellationToken.None).WaitAsync(Patience);
        Check(refusedSaid.All.SequenceEqual(["server logs stopped reason=not_owner"]) && !Directory.Exists(refusedFolder), string.Join(" | ", refusedSaid.All));
        Console.WriteLine("PASS Every paired device reads the server's logs, whichever paired first, and keeps its copies; an older server's refusal ends the copy loop in one line");
    }

    // ---- Only the named logs ----

    private static async Task OnlyNamedLogsAsync()
    {
        using var logs = new Logs();
        await File.WriteAllTextAsync(logs.ServerLog, Lines(0, 3));
        const string secret = "SECRET-STATE-BYTES";
        await File.WriteAllTextAsync(Path.Combine(logs.Data, "state.db"), secret);
        await File.WriteAllTextAsync(Path.Combine(logs.Root, "x"), secret);
        using var protocol = LoopbackProtocol.Start(new ProtocolServices(Logs: logs.Port), "0.0.0-test");
        var proxy = new ServerLogsProxy(protocol.Client);
        foreach (var name in new[] { "../state.db", "server.log/../x", "server.log", "state.db", "../../x", "/etc/passwd", "C:\\Windows\\win.ini", "Server", "server ", "", "server.previous/../../state.db" })
        {
            var chunk = await proxy.ReadAsync(name, 0).WaitAsync(Patience);
            Check(chunk == ServerLogChunk.Missing, "a name off the list was answered: " + name);
        }
        Check(logs.Reached.Count == 0, "a name off the list reached the host's logs");
        // A negative offset is not a place in a file.
        Check(await proxy.ReadAsync(ServerLogNames.Server, -5).WaitAsync(Patience) == ServerLogChunk.Missing && logs.Reached.Count == 0);
        Check((await proxy.ReadAsync(ServerLogNames.Server, 0).WaitAsync(Patience)).Text == Lines(0, 3));

        // The server cannot widen the list either: a map with another name in it gives only the listed ones.
        var widened = new ServerLogFiles(new Dictionary<string, string> { ["state"] = Path.Combine(logs.Data, "state.db"), [ServerLogNames.Server] = logs.ServerLog });
        Check(await widened.ReadAsync("state", 0) == ServerLogChunk.Missing && widened.Names.SequenceEqual([ServerLogNames.Server]), "a host's map widened the list");
        // A listed log that is not written is "not there", and says nothing of where it would be.
        var absent = await proxy.ReadAsync(ServerLogNames.GoogleVoice, 0).WaitAsync(Patience);
        Check(absent == ServerLogChunk.Missing);

        // The Linux server names exactly the list, each a log file under its data folder or the Messenger helper's
        // private root.
        var paths = LinuxServerLogs.Paths(logs.Data, logs.Keys);
        Check(paths.Keys.Order(StringComparer.Ordinal).SequenceEqual(ServerLogNames.All.Order(StringComparer.Ordinal)), "the Linux host's logs are not the list");
        Check(paths.Values.All(path => (path.StartsWith(logs.Data + Path.DirectorySeparatorChar, StringComparison.Ordinal) || path.StartsWith(logs.Keys + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            && (path.EndsWith(".log", StringComparison.Ordinal) || path.EndsWith(".log.previous", StringComparison.Ordinal))), "a Linux log path is not a log");
        Check(ServerLogNames.All.All(name => System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z][a-z.-]*$")), "a log name is not a safe file name");
        Console.WriteLine("PASS host.logs reads only a name from its fixed list: a path-looking name, another file's name or a negative offset is answered as not there and never reaches the host's files");
    }

    // ---- Chunks and offsets ----

    private static async Task ChunksAppendAsync()
    {
        using var logs = new Logs();
        // More than two chunks of whole lines, and a last line still being written.
        var whole = Lines(0, 16_000);
        Check(Encoding.UTF8.GetByteCount(whole) > 2 * ServerLogChunk.MaxChunk + 10_000);
        await File.WriteAllTextAsync(logs.ServerLog, whole + "12:00:00.000 server half");
        using var protocol = LoopbackProtocol.Start(new ProtocolServices(Logs: logs.Port), "0.0.0-test");
        await protocol.Client.ConnectAsync().WaitAsync(Patience);
        var said = new StateImportChecks.Lines();
        var copies = new ServerLogCopies(new ServerLogsProxy(protocol.Client), () => protocol.Client.Version, logs.Copies, said.Add) { ChunksPerPass = 2 };

        Check(await copies.PassAsync(CancellationToken.None) is null);
        var first = Text(logs.Copy(ServerLogNames.Server));
        Check(first.Length > ServerLogChunk.MaxChunk && first.Length <= 2 * ServerLogChunk.MaxChunk && whole.StartsWith(first, StringComparison.Ordinal) && first.EndsWith('\n'),
            "a pass did not take two chunks of whole lines");
        Check(await copies.PassAsync(CancellationToken.None) is null);
        Check(Text(logs.Copy(ServerLogNames.Server)) == whole, "the copy is not the server's whole lines");
        // The line being written is finished and more follow: they are appended once, after what was there.
        await File.AppendAllTextAsync(logs.ServerLog, " step=done\n" + Lines(20_000, 5));
        Check(await copies.PassAsync(CancellationToken.None) is null);
        Check(Text(logs.Copy(ServerLogNames.Server)) == await File.ReadAllTextAsync(logs.ServerLog), "the copy differs from the server's log");
        // Nothing new: nothing written and nothing said.
        var lines = said.All.Count;
        Check(await copies.PassAsync(CancellationToken.None) is null && said.All.Count == lines);
        Check(said.All.All(line => System.Text.RegularExpressions.Regex.IsMatch(line, "^server logs pulled files=\\d+ kb=\\d+$")) && said.All.Count == 3, string.Join(" | ", said.All));
        Console.WriteLine("PASS The copies take the server's logs a chunk at a time from where they stopped: whole lines only, appended once each, and a pass with nothing new writes and says nothing");
    }

    // ---- Rotation ----

    private static async Task RotationStartsOverAsync()
    {
        using var logs = new Logs();
        var firstRun = Lines(0, 400);
        await File.WriteAllTextAsync(logs.ServerLog, firstRun);
        using var protocol = LoopbackProtocol.Start(new ProtocolServices(Logs: logs.Port), "0.0.0-test");
        await protocol.Client.ConnectAsync().WaitAsync(Patience);
        var copies = new ServerLogCopies(new ServerLogsProxy(protocol.Client), () => protocol.Client.Version, logs.Copies, _ => { });
        await copies.PassAsync(CancellationToken.None);
        Check(Text(logs.Copy(ServerLogNames.Server)) == firstRun);

        // The server restarts: its log goes to .previous and a new, shorter one begins.
        File.Move(logs.ServerLog, LogRotation.PreviousPath(logs.ServerLog));
        var secondRun = Lines(0, 3, "again");
        await File.WriteAllTextAsync(logs.ServerLog, secondRun);
        await copies.PassAsync(CancellationToken.None);
        Check(Text(logs.Copy(ServerLogNames.Server)) == secondRun && Text(logs.Copy(ServerLogNames.ServerPrevious)) == firstRun, "a shorter new log was not started over");

        // The server restarts again while nobody asks, and its new log is already longer than the copy: the first line
        // tells it apart.
        File.Move(logs.ServerLog, LogRotation.PreviousPath(logs.ServerLog), true);
        var thirdRun = Lines(500, 400, "third");
        await File.WriteAllTextAsync(logs.ServerLog, thirdRun);
        await copies.PassAsync(CancellationToken.None);
        Check(Text(logs.Copy(ServerLogNames.Server)) == thirdRun, "a longer new log was appended to the old copy");
        Check(Text(logs.Copy(ServerLogNames.ServerPrevious)) == secondRun, "the previous run's copy did not follow");
        // A log the server no longer has goes from here too.
        File.Delete(LogRotation.PreviousPath(logs.ServerLog));
        await copies.PassAsync(CancellationToken.None);
        Check(!File.Exists(logs.Copy(ServerLogNames.ServerPrevious)), "a copy outlived the server's log");
        Console.WriteLine("PASS A log the server started again starts its copy over, whether the new one is shorter than the copy or already longer, and a log the server no longer has goes here too");
    }

    // A log copied while shorter than the digested head: one that grows is still appended to, and one the server
    // started again, already longer than the copy, starts the copy over rather than landing after the old run's start.
    private static async Task ShortLogRestartAsync()
    {
        using var logs = new Logs();
        var shortRun = "12:00:00.000 begin1\n";
        Check(System.Text.Encoding.UTF8.GetByteCount(shortRun) == 20);
        await File.WriteAllTextAsync(logs.ServerLog, shortRun);
        using var protocol = LoopbackProtocol.Start(new ProtocolServices(Logs: logs.Port), "0.0.0-test");
        await protocol.Client.ConnectAsync().WaitAsync(Patience);
        var copies = new ServerLogCopies(new ServerLogsProxy(protocol.Client), () => protocol.Client.Version, logs.Copies, _ => { });
        await copies.PassAsync(CancellationToken.None);
        Check(Text(logs.Copy(ServerLogNames.Server)) == shortRun);
        // It grows: the copy follows it.
        var grown = shortRun + Lines(0, 5);
        await File.WriteAllTextAsync(logs.ServerLog, grown);
        await copies.PassAsync(CancellationToken.None);
        Check(Text(logs.Copy(ServerLogNames.Server)) == grown, "a short log that grew was not followed");

        using var restarted = new Logs();
        await File.WriteAllTextAsync(restarted.ServerLog, shortRun);
        using var protocol2 = LoopbackProtocol.Start(new ProtocolServices(Logs: restarted.Port), "0.0.0-test");
        await protocol2.Client.ConnectAsync().WaitAsync(Patience);
        var copies2 = new ServerLogCopies(new ServerLogsProxy(protocol2.Client), () => protocol2.Client.Version, restarted.Copies, _ => { });
        await copies2.PassAsync(CancellationToken.None);
        Check(Text(restarted.Copy(ServerLogNames.Server)) == shortRun);
        // The server starts again while nobody asks, and its new log is longer than the copy and starts differently.
        var newRun = Lines(100, 5, "again");
        await File.WriteAllTextAsync(restarted.ServerLog, newRun);
        await copies2.PassAsync(CancellationToken.None);
        Check(Text(restarted.Copy(ServerLogNames.Server)) == newRun, "a restarted log was appended after a short copy's old start");

        // A short log replaced by different bytes of the same length: the copy becomes the new bytes.
        using var rewritten = new Logs();
        await File.WriteAllTextAsync(rewritten.ServerLog, shortRun);
        using var protocol3 = LoopbackProtocol.Start(new ProtocolServices(Logs: rewritten.Port), "0.0.0-test");
        await protocol3.Client.ConnectAsync().WaitAsync(Patience);
        var copies3 = new ServerLogCopies(new ServerLogsProxy(protocol3.Client), () => protocol3.Client.Version, rewritten.Copies, _ => { });
        await copies3.PassAsync(CancellationToken.None);
        Check(Text(rewritten.Copy(ServerLogNames.Server)) == shortRun);
        var sameLength = "12:00:09.000 again2\n";
        Check(System.Text.Encoding.UTF8.GetByteCount(sameLength) == 20 && sameLength != shortRun);
        await File.WriteAllTextAsync(rewritten.ServerLog, sameLength);
        await copies3.PassAsync(CancellationToken.None);
        Check(Text(rewritten.Copy(ServerLogNames.Server)) == sameLength, "a short log rewritten at the same length kept its stale copy");
        Console.WriteLine("PASS A log copied while shorter than the digested head is still followed as it grows, and one the server started again, longer or the same length, starts its copy over");
    }

    // ---- The cap ----

    private static async Task CopyIsCappedAsync()
    {
        using var logs = new Logs();
        using var protocol = LoopbackProtocol.Start(new ProtocolServices(Logs: logs.Port), "0.0.0-test");
        await protocol.Client.ConnectAsync().WaitAsync(Patience);
        const int cap = 16 * 1024;
        var copies = new ServerLogCopies(new ServerLogsProxy(protocol.Client), () => protocol.Client.Version, logs.Copies, _ => { }) { Cap = cap };
        Check(new ServerLogCopies(new ServerLogsProxy(protocol.Client), () => 18, logs.Copies, _ => { }).Cap == 2 * 1024 * 1024, "the copies' cap is not 2 MB");
        await File.WriteAllTextAsync(logs.ServerLog, "");
        for (var round = 0; round < 16; round++)
        {
            await File.AppendAllTextAsync(logs.ServerLog, Lines(round * 100, 100));
            await copies.PassAsync(CancellationToken.None);
            var current = new FileInfo(logs.Copy(ServerLogNames.Server)).Length;
            var older = File.Exists(ServerLogCopies.OlderPathOf(logs.Copies, ServerLogNames.Server)) ? new FileInfo(ServerLogCopies.OlderPathOf(logs.Copies, ServerLogNames.Server)).Length : 0;
            Check(current <= cap && older <= cap, $"a copy grew past its cap: {current} and {older}");
        }
        var server = await File.ReadAllTextAsync(logs.ServerLog);
        var kept = Text(ServerLogCopies.OlderPathOf(logs.Copies, ServerLogNames.Server)) + Text(logs.Copy(ServerLogNames.Server));
        Check(server.Length > 3 * cap && server.EndsWith(kept, StringComparison.Ordinal) && kept.Length > cap / 2, "the copy and its older part are not the end of the server's log");
        Check(Directory.GetFiles(logs.Copies).Select(Path.GetFileName).Order(StringComparer.Ordinal).SequenceEqual(["server.log", "server.log.old"]), "more than one older part was kept");
        Console.WriteLine("PASS A copy stays within its cap and keeps one older part, the two together the end of the server's log");
    }

    // ---- When the server will not give them ----

    private static async Task LoopStopsAsync()
    {
        using var logs = new Logs();
        await File.WriteAllTextAsync(logs.ServerLog, Lines(0, 5));
        // A server without logs to give (the Windows server, the app's own) answers not supported.
        using (var protocol = LoopbackProtocol.Start(new ProtocolServices(), "0.0.0-test"))
        {
            await protocol.Client.ConnectAsync().WaitAsync(Patience);
            var said = new StateImportChecks.Lines();
            var copies = new ServerLogCopies(new ServerLogsProxy(protocol.Client), () => protocol.Client.Version, logs.Copies, said.Add);
            await copies.RunAsync(Task.CompletedTask, TimeSpan.FromMilliseconds(10), CancellationToken.None).WaitAsync(Patience);
            Check(said.All.SequenceEqual(["server logs stopped reason=not_supported"]) && !Directory.Exists(logs.Copies), string.Join(" | ", said.All));
        }
        // A server below 18 is never asked.
        using (var protocol = LoopbackProtocol.Start(new ProtocolServices(Logs: logs.Port), "0.0.0-test"))
        {
            await protocol.Client.ConnectAsync().WaitAsync(Patience);
            var said = new StateImportChecks.Lines();
            var copies = new ServerLogCopies(new ServerLogsProxy(protocol.Client), () => ProtocolVersion.ServerLogs - 1, logs.Copies, said.Add);
            await copies.RunAsync(Task.CompletedTask, TimeSpan.FromMilliseconds(10), CancellationToken.None).WaitAsync(Patience);
            Check(said.All.SequenceEqual(["server logs stopped reason=server_old"]) && logs.Reached.Count == 0 && !Directory.Exists(logs.Copies), string.Join(" | ", said.All));
        }
        // A connection that negotiated 17 is answered not supported by a server of 18, whatever the client says.
        await using (var server = new NetworkRig.Server(extend: services => services with { Logs = logs.Port }))
        {
            await server.StartAsync();
            using var pc = new Pc();
            var settings = new RemoteSettings(server.Socket, server.Pin, server.Code());
            var token = new ClientToken(Path.Combine(pc.Root, "Server"), new XorProtector(), RemoteServer.TokenFile);
            var binding = new ServerBinding(Path.Combine(pc.Root, "Server", RemoteServer.ServerFile), new XorProtector());
            using var old = new ProtocolClient(RemoteServer.Connector(settings, token, binding, "0.0.0-test", "Test PC", _ => { }), "0.0.0-test", protocol: ProtocolVersion.ServerLogs - 1);
            await old.ConnectAsync().WaitAsync(Patience);
            Check(old.Version == ProtocolVersion.ServerLogs - 1);
            var refused = false;
            try { await new ServerLogsProxy(old).ReadAsync(ServerLogNames.Server, 0).WaitAsync(Patience); }
            catch (NotSupportedException) { refused = true; }
            Check(refused && logs.Reached.Count == 0, "a connection at 17 was given the logs");
            var said = new StateImportChecks.Lines();
            await new ServerLogCopies(new ServerLogsProxy(old), () => old.Version, logs.Copies, said.Add).RunAsync(Task.CompletedTask, TimeSpan.FromMilliseconds(10), CancellationToken.None).WaitAsync(Patience);
            Check(said.All.SequenceEqual(["server logs stopped reason=server_old"]), string.Join(" | ", said.All));
        }
        Console.WriteLine("PASS The copies' loop ends quietly, in one line and with nothing written, on a server that keeps no logs to give or speaks below 18");
    }

    // ---- Wiring ----

    private static void Wiring()
    {
        var protocol = File.ReadAllText(Path.Combine(Root(), "src", "MessageLink.App", "App.Protocol.cs"));
        var start = protocol[protocol.IndexOf("private static void StartLocalProtocol(", StringComparison.Ordinal)..];
        start = start[..start.IndexOf("\n    }", StringComparison.Ordinal)];
        Check(start.Contains("if (!LocalRequested) return;", StringComparison.Ordinal)
            && start.Contains("if (ProtocolMode.Current.Remote) _ = CopyServerLogsAsync(seams);", StringComparison.Ordinal), "Messages does not keep the server's logs in remote mode only");
        Check(protocol.Contains("await copies.RunAsync(seams.Link!.Ready, ServerLogCopies.Interval, CancellationToken.None);", StringComparison.Ordinal)
            && protocol.Contains("AppPaths.Combine(ServerLogCopies.FolderName)", StringComparison.Ordinal), "the loop does not wait for the link or write under the data root");
        // Both servers give their server their own logs: asked of the composed servers (ServerCompositionChecks).

        // The viewer lists a server copy only once it exists, and reads it through the same bounded reader.
        var server = DiagnosticLogs.ServerSources;
        Check(server.Count == ServerLogNames.All.Count && server.All(source => source.Name.StartsWith("Server", StringComparison.Ordinal)
            && Path.GetDirectoryName(source.Path) == AppPaths.Combine(ServerLogCopies.FolderName)) && server.Select(source => source.Name).Distinct().Count() == server.Count);
        if (!AppPaths.IsIsolated) { Console.WriteLine("SKIP The log viewer lists the server's copies once they exist (set MESSAGELINK_DATA_ROOT)"); return; }
        var copy = server.Single(source => source.Name == "Server");
        var before = DiagnosticLogs.Listed.Count;
        Check(!DiagnosticLogs.Listed.Contains(copy) && DiagnosticLogs.Listed[0] == DiagnosticLogs.Sources[0], "a copy that does not exist is listed");
        // Only logs that exist are offered, Message Link's own always: an export has no "No log yet" sections.
        Check(DiagnosticLogs.Listed.Skip(1).All(source => File.Exists(source.Path)), "a log that does not exist is listed");
        Directory.CreateDirectory(Path.GetDirectoryName(copy.Path)!);
        File.WriteAllText(copy.Path!, "12:00:00.000 server log opened\n");
        var previous = server.Single(source => source.Name == "Server" + DiagnosticLogs.PreviousRun);
        File.WriteAllText(previous.Path!, "11:00:00.000 server log opened\n");
        try
        {
            Check(DiagnosticLogs.Listed.Contains(copy) && DiagnosticLogs.Listed.Count == before + 2, "a copy that exists is not listed");
            Check(DiagnosticLogs.ReadFromAsync(copy, 0, CancellationToken.None).GetAwaiter().GetResult().Lines.SequenceEqual(["12:00:00.000 server log opened"]));

            // The viewer lists each log once with its previous run beside it. On a server's client the server's logs
            // lead under their own names; on a PC running its own accounts they keep "Server ·".
            var remote = DiagnosticLogs.Views(remote: true);
            Check(remote[0].Current == DiagnosticLogs.Sources[0] && remote[1].Name == "Server" && remote[1].Current == copy && remote[1].Previous == previous,
                "the server's log is not listed second, with its previous run");
            Check(remote.All(view => !view.Name.EndsWith(DiagnosticLogs.PreviousRun, StringComparison.Ordinal) && !view.Name.StartsWith("Server ·", StringComparison.Ordinal))
                && remote.Skip(2).All(view => view.Name.EndsWith(" on this PC", StringComparison.Ordinal)) && remote.Select(view => view.Name).Distinct().Count() == remote.Count,
                "a remote client's viewer lists a previous run or a server prefix, or names a log twice");
            var own = DiagnosticLogs.Views(remote: false);
            Check(own[0].Current == DiagnosticLogs.Sources[0] && own[^1].Name == "Server" && own.All(view => !view.Name.EndsWith(" on this PC", StringComparison.Ordinal)),
                "a PC running its own accounts does not list its logs first");
            // Every previous run pairs with a log of its own name, so none is lost from the viewer.
            Check(DiagnosticLogs.Sources.Concat(server).Where(source => source.Name.EndsWith(DiagnosticLogs.PreviousRun, StringComparison.Ordinal))
                .All(previousRun => DiagnosticLogs.Sources.Concat(server).Any(source => source.Name + DiagnosticLogs.PreviousRun == previousRun.Name)), "a previous run has no log to pair with");
        }
        finally { Directory.Delete(Path.GetDirectoryName(copy.Path)!, true); }
        Console.WriteLine("PASS Message Link keeps the server's logs in remote mode only, once its link is ready, the Linux host gives them, and the log viewer lists each log that exists once, with its previous run beside it");
    }

    private static string Root()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "MessageLink.slnx"))) folder = Path.GetDirectoryName(folder) ?? throw new InvalidOperationException("No repository root.");
        return folder;
    }
}
