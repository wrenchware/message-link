using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.WindowsPlatform;

using static ProtocolTransportChecks;

// Messenger's kept history behind search.query. The store is a synthetic messages.db, built by
// MessengerHistorySearchChecks with the helper's schema and its DPAPI cell format, under the harness's scratch data
// root. The conformance case reads it twice: one MessengerKeptHistory the test calls directly, and a second, over the
// same file, that is the server's behind the protocol. Nothing real is opened.
internal static class ProtocolKeptHistoryChecks
{
    private const string Self = "100001";
    private static readonly string[] Secrets = ["birthday", "Birthday", "beach", "anniversary", "Ana", "Ben", "Trip", "Synthetic", "cake", "filler", "guide"];

    public static async Task RunAsync()
    {
        Catalogue();
        await ConformanceAsync();
        await RefusalsAsync();
        Guards();
    }

    private static readonly string[] Methods = [ProtocolMethods.SearchWarmKept];

    /// <summary>Whether a catalogue method is one of these: the other protocol suites leave it to this one
    /// (search.query itself is theirs).</summary>
    public static bool Owns(string method) => Methods.Contains(method);

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("kept-profile");
    }

    private sealed class NoArchive : ISearchBackend
    {
        public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<SearchHit>([], false, null, null));
    }

    // The server's store behind a counter, so the test can see that a warm-up crossed.
    private sealed class Counting(IKeptHistorySearch inner) : IKeptHistorySearch
    {
        public int Warms;
        public string Covers => inner.Covers;
        public Task<IReadOnlyList<SearchHit>> SearchAsync(SearchRequest request, CancellationToken cancellationToken) => inner.SearchAsync(request, cancellationToken);
        public void Warm() { Interlocked.Increment(ref Warms); inner.Warm(); }
    }

    // ---- The catalogue ----

    private static void Catalogue()
    {
        var entries = ProtocolMethods.Catalog.Where(entry => Owns(entry.Name)).ToList();
        Check(entries.Count == Methods.Length && ProtocolMethods.SearchWarmKept == "search.warmKept", "search.warmKept is in the catalogue once");
        Check(ProtocolDispatcher.Mismatches().Count == 0, string.Join("; ", ProtocolDispatcher.Mismatches()));
        var warm = entries.Single();
        Check(!warm.Mutation && warm.Params is null && warm.Result == typeof(Done) && warm.Member == "IKeptHistorySearch.Warm", "a read of nothing, so not journaled");
        // The search itself is the existing method: same params record and result, one optional member added, and no
        // second search method.
        var query = ProtocolMethods.Catalog.Single(entry => entry.Name == ProtocolMethods.SearchQuery);
        Check(query.Params == typeof(SearchQueryParams) && query.Result == typeof(Page<SearchHit>) && !query.Mutation && query.Member.Contains("IKeptHistorySearch.SearchAsync", StringComparison.Ordinal));
        Check(ProtocolMethods.Catalog.Count(entry => entry.Name.StartsWith("search.", StringComparison.Ordinal)) == 3, "search.query, search.scopeDescription and search.warmKept");
        // A request that leaves the source out is the archive's, so an older client's request, which has none, still
        // searches the archive.
        var old = System.Text.Json.JsonSerializer.Deserialize<SearchQueryParams>("{\"request\":{\"query\":\"q\",\"kind\":\"messages\"},\"cursor\":\"7\"}", ProtocolJson.Options);
        Check(old is { Source: null, Cursor: "7" });
        Check(!System.Text.Json.JsonSerializer.Serialize(new SearchQueryParams(old!.Request), ProtocolJson.Options).Contains("source", StringComparison.Ordinal), "an archive search does not carry a source");
        Console.WriteLine("PASS search.query carries the kept source as one optional member and search.warmKept is in the catalogue and the dispatcher's routes as a read with no params");
    }

    // ---- Conformance: the same answers in one process and over the wire ----

    private static async Task ConformanceAsync()
    {
        var who = MessengerKeptAccount.For(Self);
        var folder = Path.Combine(HarnessIsolation.DataRoot, "protocol-kept-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var scratch = who with { DatabasePath = Path.Combine(folder, "messages.db") };
        MessengerHistorySearchChecks.CreateStore(scratch.DatabasePath, scratch.OwnerKey, 300);
        var before = Fingerprint(scratch.DatabasePath);

        var lines = new ConcurrentQueue<string>();
        var protocolLines = new ConcurrentQueue<string>();
        var live = new Dictionary<string, ChatSummary>();
        MessengerKeptHistory Make() => new(() => scratch, id => live.GetValueOrDefault(id), lines.Enqueue, new MessengerSealedCells());
        var direct = Make();
        var host = new Counting(Make());
        using var protocol = LoopbackProtocol.Start(new ProtocolServices(KeptHistory: host), "0.0.0-test", protocolLines.Enqueue);
        var proxy = new KeptHistoryProxy(protocol.Client);
        Check(proxy.Covers == direct.Covers && proxy.Covers == "Messenger");

        var day = DateOnly.FromDateTime(new DateTimeOffset(2025, 3, 11, 12, 0, 0, TimeSpan.Zero).LocalDateTime);
        SearchRequest[] requests =
        [
            new("birthday", SearchKind.Messages),
            new("Birthday gift", SearchKind.Messages),
            new("birthday", SearchKind.Messages, Filters: new(Service: "Messenger")),
            new("birthday", SearchKind.Messages, Filters: new(Service: "Google Messages")),
            new("birthday", SearchKind.Messages, "messenger:5002"),
            new("birthday", SearchKind.Messages, "instagram:5002"),
            new("birthday", SearchKind.Messages, Filters: new(From: day, Through: day)),
            new("birthday", SearchKind.Messages, Filters: new(Person: "ben")),
            new("", SearchKind.Messages, Filters: new(Content: SearchContent.Photos)),
            new("guide", SearchKind.Messages, Filters: new(Content: SearchContent.Links)),
            new("beach", SearchKind.Messages),
            // Every message of a conversation, a few hundred rows, in one answer.
            new("", SearchKind.Messages, "messenger:5001"),
            new("filler", SearchKind.Messages),
            new("nothing here at all", SearchKind.Messages),
            new("birthday", SearchKind.Conversations),
            new("", SearchKind.Messages),
        ];
        var nonEmpty = 0;
        foreach (var request in requests)
        {
            var expected = await Within(direct.SearchAsync(request, default));
            var served = protocol.Served.Count(ProtocolMethods.SearchQuery);
            var actual = await Within(proxy.SearchAsync(request, default));
            Check(Json(expected) == Json(actual), "the kept history differs through the transport for " + Json(request.Filters) + " / " + request.ChatId + " / " + request.Kind);
            Check(protocol.Served.Count(ProtocolMethods.SearchQuery) == served + 1, "a kept search did not cross the transport exactly once");
            Check(expected.Count == actual.Count && expected.Select(hit => hit.Message?.Id).SequenceEqual(actual.Select(hit => hit.Message?.Id)), "the order differs");
            if (expected.Count > 0) nonEmpty++;
        }
        Check(nonEmpty >= 11, "the cases found little to compare: " + nonEmpty);
        var wide = await Within(proxy.SearchAsync(new("", SearchKind.Messages, "messenger:5001"), default));
        Check(wide.Count > 100, "a whole conversation did not come back at once: " + wide.Count);
        Check(wide.Select(hit => hit.Message!.Timestamp).SequenceEqual(wide.Select(hit => hit.Message!.Timestamp).OrderDescending()), "newest first");

        // A conversation the list has shown this session is presented as the list shows it, on both sides of the
        // transport.
        live["messenger:5001"] = (await direct.SearchAsync(new("cake", SearchKind.Messages), default)).Single().Chat with { Title = "Ana (my name for her)" };
        var named = await Within(proxy.SearchAsync(new("cake", SearchKind.Messages), default));
        Check(named.Single().Chat.Title == "Ana (my name for her)" && Json(named) == Json(await direct.SearchAsync(new("cake", SearchKind.Messages), default)));
        live.Clear();

        // The universal search merges the kept answer the same either way: every page, from the first to the last.
        async Task<string> Pages(IKeptHistorySearch kept, SearchRequest request)
        {
            var backend = new UniversalSearchBackend(new NoArchive(), new LocalSearchCatalog(), new Tokens(), kept: kept);
            var all = new List<Page<SearchHit>>(); string? cursor = null;
            do { var page = await Within(backend.SearchAsync(request, cursor)); all.Add(page); cursor = page.OldestCursor; } while (cursor is not null);
            return Json(all) + "|" + backend.SearchScopeDescription;
        }
        foreach (var request in new SearchRequest[] { new("birthday", SearchKind.Messages), new("filler", SearchKind.Messages), new("", SearchKind.Messages, "messenger:5001") })
        {
            var expected = await Pages(direct, request);
            Check(expected == await Pages(proxy, request) && expected.Length > 300, "the merged pages differ through the transport");
        }

        // A warm-up crosses without anyone waiting for it.
        proxy.Warm();
        for (var attempt = 0; attempt < 400 && host.Warms == 0; attempt++) await Task.Delay(25);
        Check(host.Warms == 1 && protocol.Served.Count(ProtocolMethods.SearchWarmKept) == 1, "the warm-up did not reach the host once");

        // The store is the server's: read only, so byte for byte the file it was, and nothing beside it. Messages never
        // reach a log.
        Check(Fingerprint(scratch.DatabasePath) == before && Directory.GetFiles(folder).Select(Path.GetFileName).SequenceEqual(["messages.db"]), "the store was written to");
        protocol.Served.Flush();
        Check(lines.Count > 10 && protocolLines.Count > 0);
        Check(!lines.Concat(protocolLines).Any(line => Secrets.Any(secret => line.Contains(secret, StringComparison.OrdinalIgnoreCase))), "a name, word or message reached a log line");
        Console.WriteLine($"PASS Kept history gives the same hits, order and merged pages over the wire as in one process ({requests.Length} requests, {nonEmpty} with results, a whole conversation of {wide.Count} in one answer), the warm-up crosses, the store is untouched and no text reaches a log");
    }

    // ---- What a server or a client gets wrong ----

    private static async Task RefusalsAsync()
    {
        // A server that keeps no history: the kept source is not supported, the archive answers as usual, and the
        // universal search loses nothing else.
        var archive = new Page<SearchHit>([new SearchHit(ProtocolChecks.Chat(false), null)], false, null, null);
        using var without = LoopbackProtocol.Start(new ProtocolServices(Search: new Archive(archive)), "0.0.0-test");
        var proxy = new KeptHistoryProxy(without.Client);
        var refused = await Catch(() => proxy.SearchAsync(new("birthday", SearchKind.Messages), default));
        Check(refused is NotSupportedException, "a host without kept history answered: " + refused?.GetType().Name);
        Check((await Within(without.Client.CallAsync<SearchQueryParams, Page<SearchHit>>(ProtocolMethods.SearchQuery, new(new("q", SearchKind.Messages))))).Items.Count == 1, "the archive stopped answering");
        var catalog = new LocalSearchCatalog();
        var merged = new UniversalSearchBackend(new Archive(archive), catalog, new Tokens(), kept: proxy);
        Check((await Within(merged.SearchAsync(new("q", SearchKind.Messages)))).Items.Count == 1, "a refused kept source took the other results with it");
        proxy.Warm();

        // A kept source asked for something it does not do, or a source nobody knows, is a bad request, before anything
        // is read.
        using var served = LoopbackProtocol.Start(new ProtocolServices(KeptHistory: new Counting(new Throwing()), Search: new Archive(archive)), "0.0.0-test");
        foreach (var bad in new SearchQueryParams[]
        {
            new(new("q", SearchKind.Messages), "7", SearchQueryParams.KeptSource),
            new(new("q", SearchKind.Messages), null, "elsewhere"),
            new(new("q", SearchKind.Messages), null, ""),
        })
        {
            var failure = await Catch(() => served.Client.CallAsync<SearchQueryParams, Page<SearchHit>>(ProtocolMethods.SearchQuery, bad));
            Check(failure is BackendException { Failure: BackendFailure.InvalidResponse }, "a bad source was not refused: " + failure?.GetType().Name);
        }
        // A kept store that throws reaches the client as a fixed error, never the exception's words.
        var thrown = await Catch(() => new KeptHistoryProxy(served.Client).SearchAsync(new("q", SearchKind.Messages), default));
        Check(thrown is not null && !thrown.ToString().Contains("SECRET", StringComparison.Ordinal), "a failure carried the exception's words");
        Check(served.Served.Count(ProtocolMethods.SearchQuery) >= 4);

        // A search cancelled before it is sent is cancelled, and leaves the server as it was.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Check(await Catch(() => proxy.SearchAsync(new("q", SearchKind.Messages), cancelled.Token)) is OperationCanceledException);
        Console.WriteLine("PASS A host with no kept history says so without taking the other results with it, a bad source is refused before anything is read, a failing store carries no words, and a cancelled search is cancelled");
    }

    private sealed class Throwing : IKeptHistorySearch
    {
        public string Covers => "Messenger";
        public Task<IReadOnlyList<SearchHit>> SearchAsync(SearchRequest request, CancellationToken cancellationToken) => throw new InvalidOperationException("SECRET detail");
    }

    private sealed class Archive(Page<SearchHit> page) : ISearchBackend
    {
        public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default) => Task.FromResult(page);
    }

    // ---- Guards ----

    private static void Guards()
    {
        var root = RepositoryRoot();
        string Read(string path) => File.ReadAllText(Path.Combine(root, path));
        // The kept-history code writes no log line of its own: a result is message text, and none of it can reach a
        // log from here.
        foreach (var path in new[] { "src/MessageLink.Protocol/KeptHistoryProxy.cs", "src/MessageLink.Protocol/ProtocolDispatcher.KeptHistory.cs", "src/MessageLink.Protocol/ProtocolMethods.KeptHistory.cs" })
            Check(!Regex.IsMatch(Read(path), "(\\blog\\b|Log\\.Write|AppLog|Write\\()"), path + " writes to a log");
        // The port is in Core, so the proxy in the wire contract can stand in for it, and the wire contract still
        // reaches nothing above Core.
        Check(typeof(IKeptHistorySearch).Assembly == typeof(SearchRequest).Assembly && typeof(KeptHistoryProxy).Assembly.GetReferencedAssemblies().All(name => name.Name != "MessageLink.Presentation"));
        Check(typeof(KeptHistoryProxy).GetInterfaces().Contains(typeof(IKeptHistorySearch)));

        // The window asks for the port, never for the store: the store is built on the server, whose host serves it,
        // and the window searches it through the proxy (the sample's finds nothing).
        var app = Read("src/MessageLink.App/App.xaml.cs");
        var seams = AppSource.Seams(root);
        Check(app.Contains("AddSingleton<IKeptHistorySearch>(sp => PortSet(sp).KeptHistory)", StringComparison.Ordinal) && app.Contains("sp.GetRequiredService<IKeptHistorySearch>()", StringComparison.Ordinal)
            // The Linux server gives its own store (ServerCompositionChecks).
            && seams.Contains("KeptHistory = new KeptHistoryProxy(client),", StringComparison.Ordinal)
            && Read("src/MessageLink.Server/ProtocolServer.cs").Contains("new ProviderAccountKeptHistory(accounts, options.KeptHistory", StringComparison.Ordinal), "the kept history does not go from the server's store through the proxy");
        Check(!Regex.IsMatch(WithoutComments(Read("src/MessageLink.App/App.KeptHistory.cs")), "\\bMessengerKeptHistory\\b"), "App.KeptHistory.cs names the Messenger store");
        Console.WriteLine("PASS The kept-history port lives in Core, the proxy and dispatcher log nothing, and the window asks for the port while the host serves the store");
    }

    private static string WithoutComments(string source) => Regex.Replace(Regex.Replace(source, "/\\*.*?\\*/", "", RegexOptions.Singleline), "//[^\\r\\n]*", "");

    private static string Fingerprint(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(file)) + ":" + File.GetLastWriteTimeUtc(path).Ticks;
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolKeptHistoryChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
