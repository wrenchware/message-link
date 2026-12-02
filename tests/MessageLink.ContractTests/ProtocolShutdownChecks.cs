using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using static ProtocolTransportChecks;

// host.shutdown: the owner's request that a server it started stop, and the dispatcher's closing (refuse what comes
// next, finish answering what was accepted) that a stopping server uses. A stand-in port answers on both sides of the
// conformance case; the server's real port and the stop that follows it are checked in ServerPipeChecks. Nothing here
// touches a provider or a store.
internal static class ProtocolShutdownChecks
{
    public static async Task RunAsync()
    {
        Catalogue();
        await ConformanceAsync();
        await ClosingAsync();
        Guards();
    }

    private static readonly string[] Methods = [ProtocolMethods.ServerShutdown];

    /// <summary>Whether a catalogue method is one of these: the other protocol suites leave it to this one.</summary>
    public static bool Owns(string method) => Methods.Contains(method);

    internal static ServerShutdownResult Sample() => new(ServerShutdownOutcomes.Stopping);

    private sealed class Port(Func<string> outcome) : IServerShutdown
    {
        public int Asked;
        public Task<ServerShutdownResult> RequestAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Asked);
            return Task.FromResult(new ServerShutdownResult(outcome()));
        }
    }

    // ---- The catalogue ----

    private static void Catalogue()
    {
        var entries = ProtocolMethods.Catalog.Where(entry => Owns(entry.Name)).ToList();
        Check(entries.Count == Methods.Length && ProtocolMethods.ServerShutdown == "host.shutdown", "host.shutdown is in the catalogue once");
        Check(ProtocolDispatcher.Mismatches().Count == 0, string.Join("; ", ProtocolDispatcher.Mismatches()));
        var entry = entries.Single();
        // It takes nothing and answers a word. Asking again only asks again, so it is not journaled: a repeat of "busy"
        // must be able to succeed.
        Check(!entry.Mutation && entry.Params is null && entry.Result == typeof(ServerShutdownResult) && entry.Member == "IServerShutdown.RequestAsync");
        Check(Json(Sample()) == "{\"outcome\":\"stopping\"}", Json(Sample()));
        Console.WriteLine("PASS host.shutdown is in the catalogue and the dispatcher's routes as a read with no params, not journaled, answering one word");
    }

    // ---- Conformance: the same word in one process and over the wire ----

    private static async Task ConformanceAsync()
    {
        foreach (var word in new[] { ServerShutdownOutcomes.Stopping, ServerShutdownOutcomes.Busy, ServerShutdownOutcomes.Refused })
        {
            var direct = new Port(() => word);
            using var protocol = LoopbackProtocol.Start(new ProtocolServices(Shutdown: direct), "0.0.0-test");
            var proxy = new ServerShutdownProxy(protocol.Client);
            var expected = Json(await Within(direct.RequestAsync()));
            var actual = Json(await Within(proxy.RequestAsync()));
            Check(expected == actual && actual == "{\"outcome\":\"" + word + "\"}", "host.shutdown differs through the transport: " + actual);
            Check(protocol.Served.Count(ProtocolMethods.ServerShutdown) == 1 && direct.Asked == 2, "the proxied request did not cross the transport exactly once");
            // Asked again, answered again: nothing is remembered between asks, so a client told busy can ask once the
            // send has finished.
            Check(Json(await Within(proxy.RequestAsync())) == actual && direct.Asked == 3);
        }

        // No port, no support: an in-process host and a headless one with no owner leave it out.
        using var without = LoopbackProtocol.Start(new ProtocolServices(), "0.0.0-test");
        Check(await Catch(() => new ServerShutdownProxy(without.Client).RequestAsync()) is NotSupportedException, "a host without the port answered");

        // A port that fails reaches the client as a fixed error, never the exception's words.
        var failing = new Port(() => throw new InvalidOperationException("SECRET detail"));
        using var failed = LoopbackProtocol.Start(new ProtocolServices(Shutdown: failing), "0.0.0-test");
        var caught = await Catch(() => new ServerShutdownProxy(failed.Client).RequestAsync());
        Check(caught is not null && !caught.ToString().Contains("SECRET", StringComparison.Ordinal), "a failure carried the exception's words");
        Console.WriteLine("PASS host.shutdown gives the same word over the wire as in one process, crosses once per ask, is not remembered between asks, a host without the port says so, and a failure carries no words");
    }

    // ---- A dispatcher that is closing ----

    private static async Task ClosingAsync()
    {
        var fake = new Fake();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Enter = async (method, _) =>
        {
            if (method != ProtocolMethods.ChatsGet) return;
            entered.TrySetResult();
            await release.Task;
        };
        using var protocol = LoopbackProtocol.Start(All(fake), "0.0.0-test");
        var dispatcher = protocol.Dispatcher;
        var chats = new MessagingProxy(protocol.Client, new ServerStateCache());
        await Within(protocol.Client.ConnectAsync());

        // Nothing accepted: nothing to wait for.
        Check(dispatcher.WhenAnsweredAsync().IsCompletedSuccessfully, "an idle dispatcher has something to wait for");

        var slow = Catch(() => chats.GetChatAsync("chat-1"));
        await Within(entered.Task);
        var waiting = dispatcher.WhenAnsweredAsync();
        Check(!waiting.IsCompleted, "a request in flight was not waited for");
        dispatcher.BeginDraining();
        // What comes next is refused before anything runs, and says it is transient: the next server takes it.
        var refused = await Catch(() => chats.GetChatAsync("chat-2"));
        Check(refused is BackendException { Failure: BackendFailure.Unavailable, Transient: true }, "a request after the drain began: " + refused?.GetType().Name);
        Check(fake.CallsOf(ProtocolMethods.ChatsGet) == 0 && !waiting.IsCompleted, "the refused request ran, or ended the wait");
        // The one that was accepted still gets its answer, and only then is the wait over.
        release.SetResult();
        Check(await Within(slow) is null, "the accepted request was not answered");
        await Within(waiting);
        // A refused mutation never reached the journal: it can be sent again, to this server or the next, and is done
        // once.
        Check(await Catch(() => chats.SendTextAsync("chat-3", "after")) is BackendException { Failure: BackendFailure.Unavailable } && fake.CallsOf(ProtocolMethods.MessagesSend) == 0);
        Console.WriteLine("PASS A closing dispatcher answers what it accepted, refuses what follows as unavailable before anything runs, and reports when the answers are written");
    }

    // ---- What may cross ----

    private static void Guards()
    {
        // The only string in the answer is a fixed word, and the three words are the whole vocabulary.
        var strings = typeof(ServerShutdownResult).GetProperties().Where(property => property.PropertyType == typeof(string)).Select(property => property.Name).ToArray();
        Check(strings.SequenceEqual(["Outcome"]));
        var words = typeof(ServerShutdownOutcomes).GetFields().Where(field => field.IsLiteral).Select(field => (string)field.GetRawConstantValue()!).Order().ToArray();
        Check(words.SequenceEqual(["busy", "refused", "stopping"]));

        var root = RepositoryRoot();
        string Read(string path) => File.ReadAllText(Path.Combine(root, path));
        // The new protocol code writes no log line of its own.
        foreach (var path in new[] { "src/MessageLink.Protocol/ServerShutdownProxy.cs", "src/MessageLink.Protocol/ProtocolDispatcher.Shutdown.cs", "src/MessageLink.Protocol/ProtocolMethods.Shutdown.cs",
            "src/MessageLink.Core/Services/IServerShutdown.cs" })
            Check(!Regex.IsMatch(Read(path), "(\\blog\\b|Log\\.Write|AppLog|Write\\()"), path + " writes to a log");
        // The server logs the outcome as a word, and only those words.
        var shutdown = Read("src/MessageLink.Server.Windows/ServerShutdown.cs");
        foreach (Match line in Regex.Matches(shutdown, "log\\(\\$?\"([^\"]*)\"\\)"))
            Check(Regex.IsMatch(line.Groups[1].Value, "^shutdown request (refused reason=(headless|\\{reason\\})|outcome=closing)$"), "an unexpected shutdown log line: " + line.Groups[1].Value);
        // The server's port is the one the services carry, and the stop it begins is the server's own (the same stop as
        // --quit).
        var run = Read("src/MessageLink.Server.Windows/ServerRun.cs");
        Check(run.Contains("new ServerShutdown(options.OwnerPid is not null, RefuseQuit, shell.Stop, AppLog.Write)", StringComparison.Ordinal)
            && run.Contains("composed.Host.Services with { Shutdown = shutdown }", StringComparison.Ordinal), "the server does not serve host.shutdown from its owner and its quit rule");
        Console.WriteLine("PASS Only a fixed word crosses for host.shutdown, the new protocol code logs nothing, and the server serves it from the same quit rule and stop as --quit");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolShutdownChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
