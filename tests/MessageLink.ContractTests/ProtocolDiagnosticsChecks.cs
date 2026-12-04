using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.App.Services.Helpers;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

using static ProtocolTransportChecks;

// host.diagnostics: the host's helpers and cache sizes as one record, so the window, the console and Settings read the
// host's half through a port instead of the backends and the helper registry directly. A stand-in answers on both sides
// of the conformance case; the real source is read against Windows' own findstr and cmd as stand-in helpers (as
// HelperStatusChecks does), with no provider, session or account involved.
internal static class ProtocolDiagnosticsChecks
{
    public static async Task RunAsync()
    {
        Catalogue();
        await ConformanceAsync();
        await ReaderAsync();
        await SourceAsync();
        Guards();
    }

    private sealed class NoServices : IServiceProvider { public object? GetService(Type serviceType) => null; }

    private static readonly string[] Methods = [ProtocolMethods.ServerDiagnosticsRead];

    /// <summary>Whether a catalogue method is one of these: the other protocol suites leave it to this one.</summary>
    public static bool Owns(string method) => Methods.Contains(method);

    /// <summary>A fully populated answer: a stopped helper that ended on its own, a running one with its process
    /// numbers, and holdings with and without bytes.</summary>
    internal static ServerDiagnostics Sample() => new(
        [new ServerHelper("messenger:", new DateTimeOffset(2026, 10, 12, 8, 0, 0, TimeSpan.Zero), 3, new ServerHelperExit("gone", "2", new DateTimeOffset(2026, 10, 12, 9, 30, 0, TimeSpan.Zero)), false),
         new ServerHelper("gvoice:0123456789abcdef:", new DateTimeOffset(2026, 10, 12, 9, 0, 0, TimeSpan.Zero), 1, null, true, 4100, 48_000_000, 3_250)],
        [new ServerHolding("google_messages", 12), new ServerHolding("google_media", 3, 1_048_576)]);

    private sealed class Fake(Func<ServerDiagnostics>? answer = null) : IServerDiagnostics
    {
        public int Reads;
        public Func<CancellationToken, Task<ServerDiagnostics>>? Behaviour;
        public Task<ServerDiagnostics> ReadAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Reads);
            return Behaviour is { } custom ? custom(cancellationToken) : Task.FromResult((answer ?? Sample)());
        }
    }

    // ---- The catalogue ----

    private static void Catalogue()
    {
        var entries = ProtocolMethods.Catalog.Where(entry => Owns(entry.Name)).ToList();
        Check(entries.Count == Methods.Length && ProtocolMethods.ServerDiagnosticsRead == "host.diagnostics", "host.diagnostics is in the catalogue once");
        Check(ProtocolDispatcher.Mismatches().Count == 0, string.Join("; ", ProtocolDispatcher.Mismatches()));
        var entry = entries.Single();
        // A read of the server's own numbers: it takes nothing, changes nothing and so is not journaled.
        Check(!entry.Mutation && entry.Params is null && entry.Result == typeof(ServerDiagnostics) && entry.Member == "IServerDiagnostics.ReadAsync");
        Console.WriteLine("PASS host.diagnostics is in the catalogue and the dispatcher's routes as a read with no params");
    }

    // ---- Conformance: the same answer in one process and over the wire ----

    private static async Task ConformanceAsync()
    {
        foreach (var answer in new[] { Sample(), new ServerDiagnostics([], []) })
        {
            var direct = new Fake(() => answer);
            using var protocol = ProtocolRig.Start(new ProtocolServices(Diagnostics: direct), "0.0.0-test");
            var proxy = new ServerDiagnosticsProxy(protocol.Client);
            var expected = Json(await Within(direct.ReadAsync()));
            var actual = Json(await Within(proxy.ReadAsync()));
            Check(expected == actual, "host.diagnostics differs through the transport: " + actual);
            Check(protocol.Served.Count(ProtocolMethods.ServerDiagnosticsRead) == 1 && direct.Reads == 2, "the proxied read did not cross the transport exactly once");
            Check(answer.Helpers.Count == 0 || (expected.Length > 2 && Unset(await Within(proxy.ReadAsync())) is null), "a field was lost on the way");
        }

        // Camel case on the wire, a timestamp as text, and a process number a plain integer: nothing .NET-only.
        var text = Json(Sample());
        Check(!Regex.IsMatch(text, "\"[A-Z]\\w*\":") && text.Contains("\"startedAt\":\"2026-10-12T08:00:00+00:00\"", StringComparison.Ordinal)
            && text.Contains("\"cpuMilliseconds\":3250", StringComparison.Ordinal) && text.Contains("\"processId\":4100", StringComparison.Ordinal), text);

        // No port, no support.
        using var without = ProtocolRig.Start(new ProtocolServices(), "0.0.0-test");
        var refused = await Within(Task.Run(async () =>
        {
            try { await without.Client.CallAsync<ServerDiagnostics>(ProtocolMethods.ServerDiagnosticsRead); return "answered"; }
            catch (Exception ex) { return ex.GetType().Name; }
        }));
        Check(refused != "answered", "a host with no diagnostics port answered");

        // A port that fails reaches the client as a fixed error, never the exception's words.
        var failing = new Fake { Behaviour = _ => throw new InvalidOperationException("SECRET detail") };
        using var failed = ProtocolRig.Start(new ProtocolServices(Diagnostics: failing), "0.0.0-test");
        var message = await Within(Task.Run(async () =>
        {
            try { await new ServerDiagnosticsProxy(failed.Client).ReadAsync(); return "answered"; }
            catch (Exception ex) { return ex.ToString(); }
        }));
        Check(message != "answered" && !message.Contains("SECRET", StringComparison.Ordinal), "a failure carried the exception's words");
        Console.WriteLine("PASS host.diagnostics gives the same answer over the wire as in one process, every field survives, a host without the port says so, and a failure carries no words");
    }

    // The first field of an answer that is empty where the sample fills it.
    private static string? Unset(ServerDiagnostics read)
    {
        var running = read.Helpers.FirstOrDefault(helper => helper.Running);
        var stopped = read.Helpers.FirstOrDefault(helper => !helper.Running);
        if (running is not { ProcessId: not null, WorkingSetBytes: not null, CpuMilliseconds: not null }) return "running helper";
        if (stopped is not { LastExit: { } }) return "stopped helper";
        return read.Holdings.Any(holding => holding.Bytes is not null) ? null : "holding bytes";
    }

    // ---- The synchronous view ----

    private static async Task ReaderAsync()
    {
        // A port that answers at once is read afresh on every call, so a host in this process is never stale.
        var calls = 0;
        var immediate = new Fake(() => new([], [new("google_messages", ++calls)]));
        var reader = new ServerDiagnosticsReader(immediate);
        Check(reader.Latest().Holdings.Single().Count == 1 && reader.Latest().Holdings.Single().Count == 2 && immediate.Reads == 2);

        // A port that crosses a wire answers a call later: the caller gets the previous answer at once, one read is in
        // flight at a time, and the next call after it lands sees the new one.
        var release = new TaskCompletionSource<ServerDiagnostics>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new Fake { Behaviour = _ => release.Task };
        var remote = new ServerDiagnosticsReader(slow);
        Check(remote.Latest().Helpers.Count == 0 && remote.Latest().Holdings.Count == 0 && slow.Reads == 1, "a second call while a read was on its way started another");
        release.SetResult(Sample());
        ServerDiagnostics seen = remote.Latest();
        await Until(() => (seen = remote.Latest()).Holdings.Count != 0, "the diagnostics read arriving");
        Check(seen.Helpers.Count == 2 && seen.Holdings.Count == 2, "the answer never arrived");

        // A read that fails keeps the last answer, whether it throws at once or later, and nothing escapes.
        var answered = true;
        var flaky = new Fake { Behaviour = _ => answered ? Task.FromResult(Sample()) : Task.FromException<ServerDiagnostics>(new IOException("gone")) };
        var keeping = new ServerDiagnosticsReader(flaky);
        Check(keeping.Latest().Helpers.Count == 2);
        answered = false;
        Check(keeping.Latest().Helpers.Count == 2);
        flaky.Behaviour = _ => throw new InvalidOperationException("gone");
        Check(keeping.Latest().Helpers.Count == 2);
        // The wait-for-it form is for a caller that can wait; a failure there is that caller's.
        var threw = false;
        try { await keeping.ReadAsync(); } catch (InvalidOperationException) { threw = true; }
        Check(threw);
        flaky.Behaviour = _ => Task.FromResult(new ServerDiagnostics([], [new("google_archive", 7)]));
        Check((await keeping.ReadAsync()).Holdings.Single().Count == 7 && keeping.Latest().Holdings.Single().Name == "google_archive");
        Console.WriteLine("PASS The synchronous view reads a local host afresh each time, never starts a second read while one is on its way, and keeps the last answer when a read fails");
    }

    // ---- The real source ----

    private static string FindText => Path.Combine(Environment.SystemDirectory, "findstr.exe");
    private static string Shell => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static async Task SourceAsync()
    {
        // A server that registers none of the backends.
        var source = new ServerDiagnosticsSource(new NoServices());
        // A server with none of the backends holds nothing: a holder that is missing is left out.
        Check((await source.ReadAsync()).Holdings.Count == 0);

        var running = $"test-diag:{Guid.NewGuid():N}:";
        var talking = $"test-diag-words:{Guid.NewGuid():N}:";
        var findstr = new HelperConnection(FindText, "x") { Scope = running };
        // Says SECRET on standard error and exits with code 2 by itself: a helper that died and said why.
        var talker = new HelperConnection(Shell, "/d /c \"(echo SECRET words)1>&2 & exit 2\"") { Scope = talking };
        try
        {
            await Until(() => talker.LastError?.Contains("SECRET", StringComparison.Ordinal) == true, "the helper's error text");
            // Its error text can arrive before its exit is recorded, as it did under load in parallel shards.
            await Until(() => HelperConnection.Snapshot().Any(status => status.Scope == talking && status is { Running: false, LastExit: not null }), "the helper's recorded exit");
            var read = await source.ReadAsync();
            var snapshot = HelperConnection.Snapshot();
            Check(read.Helpers.Select(helper => helper.Scope).SequenceEqual(snapshot.Select(status => status.Scope)), "the helpers are the registry's, in its order");
            var live = read.Helpers.Single(helper => helper.Scope == running);
            // The server read the process it owns: its number, memory and processor time while it runs.
            Check(live is { Running: true, Starts: 1, LastExit: null, ProcessId: > 0, WorkingSetBytes: > 0, CpuMilliseconds: >= 0 } && live.StartedAt <= DateTimeOffset.UtcNow);
            var gone = read.Helpers.Single(helper => helper.Scope == talking);
            Check(gone is { Running: false, LastExit: { How: "gone", Code: "2" }, ProcessId: null, WorkingSetBytes: null, CpuMilliseconds: null }, "a helper that ended on its own is stopped with its code and no process numbers");

            // Over the wire, with the real source behind the port.
            using var protocol = ProtocolRig.Start(new ProtocolServices(Diagnostics: source), "0.0.0-test");
            var crossed = await Within(new ServerDiagnosticsProxy(protocol.Client).ReadAsync());
            Check(crossed.Helpers.Single(helper => helper.Scope == running).ProcessId == live.ProcessId && crossed.Helpers.Count == read.Helpers.Count);

            // Counts, times and fixed words: what a helper wrote is nowhere in the answer.
            var text = Json(crossed);
            Check(!text.Contains("SECRET", StringComparison.Ordinal) && !text.Contains("SECRET words", StringComparison.Ordinal), "a helper's words reached the answer");
        }
        finally
        {
            await findstr.DisposeAsync();
            await talker.DisposeAsync();
        }
        var after = (await source.ReadAsync()).Helpers.Single(helper => helper.Scope == running);
        Check(after is { Running: false, ProcessId: null, WorkingSetBytes: null, CpuMilliseconds: null, LastExit: { } exit } && exit.How is "eof" or "killed" or "gone" && int.TryParse(exit.Code, out _));
        Console.WriteLine("PASS The real source lists the registry's helpers with the numbers of the running ones' processes, says how a stopped one ended, and carries nothing a helper wrote");
    }

    // ---- What may cross, and who reads it ----

    private static void Guards()
    {
        // The record is shaped to carry counts, times and fixed words: the only strings in it are a scope, two exit
        // words and a holding's name.
        var strings = new[] { typeof(ServerDiagnostics), typeof(ServerHelper), typeof(ServerHelperExit), typeof(ServerHolding) }
            .SelectMany(type => type.GetProperties().Where(property => property.PropertyType == typeof(string)).Select(property => type.Name + "." + property.Name)).Order().ToArray();
        Check(strings.SequenceEqual(["ServerHelper.Scope", "ServerHelperExit.Code", "ServerHelperExit.How", "ServerHolding.Name"]), "the strings that can cross: " + string.Join(", ", strings));

        var root = RepositoryRoot();
        string Read(string path) => File.ReadAllText(Path.Combine(root, path));
        // The diagnostics code writes no log line of its own: nothing it handles can reach a log.
        foreach (var path in new[] { "src/MessageLink.Protocol/ServerDiagnosticsProxy.cs", "src/MessageLink.Protocol/ProtocolDispatcher.Diagnostics.cs", "src/MessageLink.Protocol/ProtocolMethods.Diagnostics.cs",
            "src/MessageLink.Backends/Services/ServerDiagnosticsSource.cs", "src/MessageLink.Presentation/Services/ServerDiagnosticsReader.cs" })
            Check(!Regex.IsMatch(Read(path), "(\\blog\\b|Log\\.Write|AppLog|Write\\()"), path + " writes to a log");
        // The source names no person: it never touches a chat, a message or a contact.
        Check(!Regex.IsMatch(Read("src/MessageLink.Backends/Services/ServerDiagnosticsSource.cs"), "\\b(?!MessageLink\\b)(Chat|Message|Contact|Person|Participant)\\w*\\b\\s*[.(]|LastError"), "the source reaches for something that names a person or a helper's words");

        // The window and Settings read the host's half through the port, and the memory line's holders name no
        // backend.
        foreach (var path in new[] { "src/MessageLink.App/MainWindow.ConnectionHealth.cs", "src/MessageLink.App/App.Memory.cs", "src/MessageLink.App/Services/HelperStatusWords.cs" })
            Check(!Regex.IsMatch(Read(path), "HelperConnection|HelperStatus\\b|GoogleMessages\\.Spike|GoogleArchive|MessengerKeptHistory|GoogleMediaBackend"), path + " still reads the host's objects directly");
        var health = Read("src/MessageLink.App/MainWindow.ConnectionHealth.cs");
        var memory = Read("src/MessageLink.App/App.Memory.cs");
        Check(health.Contains("reader.ReadAsync()", StringComparison.Ordinal)
            && memory.Contains("reader.ReadAsync()", StringComparison.Ordinal), "a surface does not read the host through the reader");
        // The process's own numbers stay with the process: the memory line is still this client's, and the server's
        // holdings are only appended to it.
        Check(memory.Contains("Process.GetCurrentProcess()", StringComparison.Ordinal) && memory.Contains("CacheCounts(provider, held)", StringComparison.Ordinal) && memory.Contains("search_catalog", StringComparison.Ordinal) && memory.Contains("history_snapshots", StringComparison.Ordinal));
        // Registered once as the real source on a server, which its server serves, and the proxy over it in a client.
        Check(Read("src/MessageLink.Backends/Services/BackendServices.cs").Contains("AddSingleton<IServerDiagnostics>(sp => sp.GetRequiredService<ServerDiagnosticsSource>())", StringComparison.Ordinal)
            && AppSource.Protocol(root).Contains("ServiceDescriptor.Singleton<IServerDiagnostics>(sp => Ports(sp).Diagnostics)", StringComparison.Ordinal)
            && AppSource.Seams(root).Contains("new ServerDiagnosticsProxy(client)", StringComparison.Ordinal)
            // The servers' servers are given that source (ServerCompositionChecks).
            && Read("src/MessageLink.Server/ProtocolServer.cs").Contains("Diagnostics: options.Diagnostics", StringComparison.Ordinal), "diagnostics do not go from the servers' source through the proxy");
        Console.WriteLine("PASS Only a scope, two exit words and a holding's name can cross, the new code logs nothing, and the window, console, Settings and memory line read the host's half through the port");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolDiagnosticsChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
