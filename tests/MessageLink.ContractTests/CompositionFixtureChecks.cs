using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static ProtocolTransportChecks;
using static ProtocolSharedPreferenceChecks;
using static SharedRig;

// The client composition's safety nets for the window, recorded from the code (FixtureFiles):
// - the window's container in each mode, from the window itself: a development build started with
//   --composition-inventory builds its services as that mode's launch does, resolves every registration and writes
//   what each resolved to (App.CompositionInventory.cs), then ends before a window, a link or a notification starts.
//   Types are compared by name, so a move to another namespace changes nothing;
// - the files the window's client of a server opens under its data root, each shown by what the client does with it:
//   a file planted where the client should read it is read, and what the client writes lands where it should.
internal static class CompositionFixtureChecks
{

    public static async Task RunAsync()
    {
        var window = WindowProgram();
        // A client of a server, and every run with no server: the welcome's sample, the development preview, the Store
        // screenshots and the navigation probe.
        await InventoryAsync(window, "server", [], "a client of a server");
        await InventoryAsync(window, "welcome", ["--sample"], "the welcome's sample conversations");
        await InventoryAsync(window, "preview", ["--shell-preview"], "the development preview");
        await InventoryAsync(window, "store-shots", ["--store-shots"], "the Store screenshots");
        await InventoryAsync(window, "navigation-probe", ["--shell-navigation-probe"], "the navigation probe");
        await WindowPathsAsync();
        await DisposalAsync();
        await HostReaderAsync();
    }

    // The sample conversations put their own reader over the composition's (SampleConversations.Configure): the
    // composed list reads through it, so the invented rows' pins and merges show as the sample made them.
    private static async Task HostReaderAsync()
    {
        var collection = new ServiceCollection();
        collection.AddSingleton<IStateProtector>(new CopyingProtector());
        collection.AddSingleton<PrivateReading>();
        collection.AddSingleton<IUiDispatcher, AtOnceDispatcher>();
        collection.AddSingleton(sp => new MessageLink.Storage.MediaDiskCache(Path.Combine(AppPaths.DataRoot, "media.db"), sp.GetRequiredService<IStateProtector>()));
        var window = MessageLink.App.SampleConversations.Configure(collection);
        var counted = new CountedReader(MessageLink.App.SampleConversations.Backend);
        collection.AddSingleton<IChatReader>(counted);
        await using (var provider = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }))
            await provider.GetRequiredService<InboxState>().RefreshAsync(announce: false);
        window.Dispose();
        SqliteConnection.ClearAllPools();
        Check(counted.Lists > 0, "the composed list did not read through the reader its host registered");
        Console.WriteLine("PASS The window's composed list reads through the reader its host puts over the composition's (the sample conversations')");
    }

    private sealed class CountedReader(IChatReader inner) : IChatReader
    {
        private int lists;
        public int Lists => Volatile.Read(ref lists);
        public Task<MessageLink.Core.Messaging.ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => inner.GetChatAsync(chatId, cancellationToken);
        public Task<MessageLink.Core.Messaging.Page<MessageLink.Core.Messaging.ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref lists);
            return inner.GetChatsAsync(olderThan, cancellationToken);
        }
        public Task<MessageLink.Core.Messaging.Page<MessageLink.Core.Messaging.ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            inner.GetMessagesAsync(chatId, olderThan, cancellationToken);
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at CompositionFixtureChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // ---- The window's container ----

    // The development build of the window beside this harness's (MessageLink.slnx builds both), the newest of its Debug
    // outputs. A build with any of its projects older than that project's source would answer for code that is not
    // there any more: each project under src whose assembly is in the window's folder is held to its own source (the
    // window's own is MessageLink.dll), so a change the composition moves into another project is held too, and a
    // project the window is not built from (a server's) is not.
    private static string WindowProgram()
    {
        var src = Path.Combine(RepositoryRoot(), "src");
        var app = Path.Combine(src, "MessageLink.App");
        var built = Directory.Exists(Path.Combine(app, "bin"))
            ? Directory.EnumerateFiles(Path.Combine(app, "bin"), "MessageLink.exe", SearchOption.AllDirectories)
                .Where(path => path.Contains(Path.DirectorySeparatorChar + "Debug" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
        Check(built is not null, "the window is not built (dotnet build MessageLink.slnx -p:Platform=x64)");
        var output = Path.GetDirectoryName(built)!;
        var held = 0;
        foreach (var project in Directory.EnumerateDirectories(src))
        {
            var name = Path.GetFileName(project);
            var assembly = Path.Combine(output, (name == "MessageLink.App" ? "MessageLink" : name) + ".dll");
            if (!File.Exists(assembly)) continue;
            held++;
            var source = Directory.EnumerateFiles(project, "*.*", SearchOption.AllDirectories)
                .Where(path => path.EndsWith(".cs", StringComparison.Ordinal) || path.EndsWith(".xaml", StringComparison.Ordinal))
                .Where(path => !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    && !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                .Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(DateTime.MinValue).Max();
            Check(File.GetLastWriteTimeUtc(assembly) >= source, $"the window's {name} is older than its source: build MessageLink.slnx again");
        }
        Check(held >= 5, "the window's folder holds too few of the projects under src: " + held);
        return built!;
    }

    private static async Task InventoryAsync(string program, string mode, string[] arguments, string what)
    {
        var root = Path.Combine(HarnessIsolation.DataRoot, "composition-" + mode);
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "inventory.txt");
        var start = new ProcessStartInfo(program) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(program)! };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.ArgumentList.Add("--composition-inventory=" + file);
        // Nothing of this harness's own run reaches the window's: only the folder it is given, in which nothing is
        // signed in.
        foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("MESSAGELINK_", StringComparison.OrdinalIgnoreCase)).ToList()) start.Environment.Remove(name);
        start.Environment["MESSAGELINK_DATA_ROOT"] = root;
        using var process = Process.Start(start)!;
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try { await process.WaitForExitAsync(bound.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new Exception($"Assertion failed at CompositionFixtureChecks.cs the window's {mode} inventory did not end within 4 s");
        }
        Check(process.ExitCode == 0 && File.Exists(file), $"the window's {mode} inventory ended with {process.ExitCode} and no list");
        var lines = File.ReadAllLines(file).Where(line => line.Length > 0).ToList();
        Check(lines.All(line => !line.Contains(" = ! ", StringComparison.Ordinal)), "a registration did not resolve: " + string.Join(" ; ", lines.Where(line => line.Contains(" = ! ", StringComparison.Ordinal))));
        FixtureFiles.Same($"window-{mode}.txt", lines);
        Console.WriteLine($"PASS The window's container for {what} registers and resolves the {lines.Count} services recorded, each to the same type");
    }

    // ---- The files the window's client opens ----

    private sealed class Offline
    {
        public static Task<IFrameChannel> Connect(CancellationToken cancellationToken) => Task.FromException<IFrameChannel>(new IOException("Nothing is listening."));
    }

    private static async Task WindowPathsAsync()
    {
        var root = AppPaths.DataRoot;
        SqliteConnection.ClearAllPools();
        // The files are this harness's own root's, which an earlier suite may have used: each starts absent, as on a
        // first launch.
        foreach (var folder in new[] { ReplicatedStateStore.FolderName, "ChatPreferences-v1", "ContactNames-v1", "LastKnownHost-v1" })
            if (Directory.Exists(Path.Combine(root, folder))) Directory.Delete(Path.Combine(root, folder), recursive: true);
        foreach (var file in new[] { "state.db", "state.db-wal", "state.db-shm" })
            File.Delete(Path.Combine(root, file));
        var protector = new CopyingProtector();
        // Planted where the client reads them: a send of unknown outcome in the root's own state.db, which the replica
        // carries over once as it is made, and the identity this PC remembered, which the window draws its first frame
        // from.
        var carried = SharedCategories.Refused.KeyOf(Profile, "paths-carried");
        await new MessageLink.Storage.SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector).WriteAsync(carried,
            JsonSerializer.SerializeToUtf8Bytes(new SharedUnsettledSend("paths-carried", "messenger:paths", "words", UnsettledStates.Unknown, DateTimeOffset.UnixEpoch)));
        await new LastKnownIdentity(Path.Combine(root, "LastKnownHost-v1", "identity.protected"), protector).SaveAsync(new ServerIdentity(false, LocalKey, []));
        SqliteConnection.ClearAllPools();
        var before = Snapshot(root);

        // What the app registers for itself that the local composition leans on (as ProtocolLocalChecks builds it), and
        // the client of a server as AddLocal registers it. The window disposes its composed client after the container
        // (App.Lifecycle.cs), and so does this.
        Window Compose(ProtocolClient client, ServerStateCache cache, string? serverId)
        {
            var collection = new ServiceCollection();
            collection.AddSingleton<IStateProtector>(protector);
            collection.AddSingleton<PrivateReading>();
            collection.AddSingleton<IUiDispatcher, AtOnceDispatcher>();
            collection.AddSingleton(sp => new MessageLink.Storage.MediaDiskCache(Path.Combine(root, "media.db"), sp.GetRequiredService<IStateProtector>()));
            var composed = ClientPortRegistrations.AddLocal(collection, sp => ProtocolSeams.Over(client, cache, sp.GetRequiredService<IStateProtector>(), sp.GetRequiredService<PrivateReading>(),
                serverId: serverId));
            return new(composed, collection.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }));
        }
        var cache = new ServerStateCache();
        var client = new ProtocolClient(Offline.Connect, "0.0.0-test");
        var lines = new List<string>();
        // A server on the network: its replica is filed under the fingerprint this client pins
        // (ReplicatedStateStore.ServerIdOf), and carries from the same state.db.
        using (var elsewhere = new ProtocolClient(Offline.Connect, "0.0.0-test"))
        await using (var remote = Compose(elsewhere, new ServerStateCache(), ReplicatedStateStore.ServerIdOf([0x5e, 0x12, 0xa0])))
            Check(await remote.GetRequiredService<IPrivateStateStore>().ReadAsync(carried) is not null, "the root's unsettled send was not carried into a remote server's replica");
        await using (var provider = Compose(client, cache, null))
        {
            // Read: the remembered identity before any state, and the carried send in the replica.
            Check((await provider.GetRequiredService<IServerIdentity>().ReadAsync()).LocalKey == LocalKey, "the remembered identity was not read");
            Check(await provider.GetRequiredService<IPrivateStateStore>().ReadAsync(carried) is not null, "the root's unsettled send was not carried into the replica");
            // Written: the preferences and names are rows in the replica, never files, and the identity the
            // server states is remembered.
            await provider.GetRequiredService<ILocalChatPreferences>().SetAsync(Profile, "messenger:paths", ChatSetting.Pinned, true);
            await provider.GetRequiredService<ILocalContactNames>().SetAsync(Profile, "messenger:paths", "Paths");
            var identity = Path.Combine(root, "LastKnownHost-v1", "identity.protected");
            var remembered = Read(identity);
            cache.Apply(new ServerState([], new MessengerAccountState(false, false, false, MessengerEncryption.Unknown), new InstagramAccountState(false, false, null, null),
                new GoogleMessagesAccountState(false, false, false, false, null, null, false), [], [], new ServerLimits(false, 0, 0, 0, 0), new TypingState(false, false),
                new AccountRevisions(), new ServerIdentity(true, LocalKey, [])));
            // Read without holding the file against its replacement: the save moves a new file over it, which an open
            // handle without delete sharing refuses.
            await Until(async () => { await Task.Delay(20); return !Read(identity).SequenceEqual(remembered); }, "the stated identity being remembered");
        }
        client.Dispose();
        SqliteConnection.ClearAllPools();
        var after = Snapshot(root);
        foreach (var (path, digest) in after.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!before.TryGetValue(path, out var was)) lines.Add("window made " + path);
            else if (was != digest) lines.Add("window changed " + path);
        }
        foreach (var path in before.Keys.Where(path => !after.ContainsKey(path)).Order(StringComparer.Ordinal)) lines.Add("window removed " + path);
        lines.Add("window carried from state.db");
        lines.Add("window read LastKnownHost-v1/identity.protected");
        FixtureFiles.Same("paths-window.txt", lines);
        Console.WriteLine("PASS The window's client of a server opens the recorded files: its replica in Replica/local or under a pinned server's id, carried from the root's state.db, and the identity it remembers; the preferences and names are rows, never files");
    }

    // ---- Each part disposed once ----

    // The window's container for a client of a server and for the sample, built by the window's own routines, every
    // registration resolved, then ended as the window ends it (App.Lifecycle.cs): the container, then the composed
    // client. The container disposes what its factories returned (Microsoft's container cannot be told not to), so each
    // part is disposed by it first and must do nothing the second time: a part that threw would fail the container's
    // disposal here. The composed client then releases each disposable part it made exactly once, nothing else, and
    // nothing on a second dispose.
    private static async Task DisposalAsync()
    {
        var protector = new CopyingProtector();
        using var client = new ProtocolClient(Offline.Connect, "0.0.0-test");
        var server = Container(collection => ClientPortRegistrations.AddLocal(collection, sp => ProtocolSeams.Over(client, new ServerStateCache(), sp.GetRequiredService<IStateProtector>(),
            sp.GetRequiredService<PrivateReading>(), serverId: "disposal")));
        var replica = await ReleasedAsync(server.Client, server.Provider, server.Services, composed => [composed.Replica, composed.ReplicaChatPreferences, composed.ReplicaContactNames,
            composed.ReplicaChatSnoozes, composed.Followers, composed.Scheduled, composed.Repeats, composed.ListFollower, composed.SavedMessages, composed.Outbox, composed.SendLater,
            composed.Inbox, composed.Feed]);
        var sample = Container(MessageLink.App.SampleConversations.Configure);
        var stateFile = await ReleasedAsync(sample.Client, sample.Provider, sample.Services, composed => [composed.SavedMessages, composed.Outbox, composed.SendLater,
            composed.Inbox, composed.Feed]);
        SqliteConnection.ClearAllPools();
        Console.WriteLine($"PASS The window's composed client releases each of its parts once ({replica} over a replica, {stateFile} over state.db), after the container, whose disposal of the same parts each part takes as a no-op, and a second dispose releases nothing");

        (WindowClient Client, ServiceProvider Provider, Type[] Services) Container(Func<ServiceCollection, WindowClient> register)
        {
            var collection = new ServiceCollection();
            collection.AddSingleton<IStateProtector>(protector);
            collection.AddSingleton<PrivateReading>();
            collection.AddSingleton<IUiDispatcher, AtOnceDispatcher>();
            collection.AddSingleton(sp => new MessageLink.Storage.MediaDiskCache(Path.Combine(AppPaths.DataRoot, "media.db"), sp.GetRequiredService<IStateProtector>()));
            var window = register(collection);
            return (window, collection.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }),
                [.. collection.Select(descriptor => descriptor.ServiceType).Where(type => !type.IsGenericTypeDefinition).Distinct()]);
        }
    }

    private static async Task<int> ReleasedAsync(WindowClient window, ServiceProvider provider, Type[] services, Func<ComposedClient, object?[]> disposable)
    {
        foreach (var service in services) _ = provider.GetServices(service).ToList();
        var composed = window.Composed;
        Check(composed is not null, "resolving every registration composed no client");
        var parts = disposable(composed!);
        Check(parts.All(part => part is IDisposable), "a part listed as disposable is missing or is not");
        var released = new List<object>();
        composed!.Released += part => { lock (released) released.Add(part); };
        await provider.DisposeAsync();
        var byContainer = released.Count;
        window.Dispose();
        var byClient = released.Count;
        window.Dispose();
        composed.Dispose();
        Check(parts.All(part => released.Count(made => ReferenceEquals(made, part)) == 1), "a part was not released exactly once");
        Check(byContainer == 0 && byClient == parts.Length && released.Count == parts.Length,
            $"the composed client released {byContainer} with the container, {byClient} itself and {released.Count} in all, of {parts.Length}");
        return parts.Length;
    }

    // The window's container with the composed client its client parts come from, ended as the window ends them: the
    // container first.
    private sealed class Window(WindowClient client, ServiceProvider provider) : IAsyncDisposable
    {
        public T GetRequiredService<T>() where T : notnull => provider.GetRequiredService<T>();

        public async ValueTask DisposeAsync()
        {
            await provider.DisposeAsync();
            client.Dispose();
        }
    }

    // Every file under the root by its path from there and a digest of its bytes, but the logs and SQLite's own journal
    // files, which come and go with any run.
    private static Dictionary<string, string> Snapshot(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => (Path: Path.GetRelativePath(root, path).Replace('\\', '/'), Full: path))
            .Where(file => !file.Path.EndsWith(".log", StringComparison.OrdinalIgnoreCase) && !file.Path.Contains(".log.", StringComparison.OrdinalIgnoreCase)
                && !file.Path.EndsWith("-wal", StringComparison.Ordinal) && !file.Path.EndsWith("-shm", StringComparison.Ordinal)
                && !file.Path.StartsWith("composition-", StringComparison.Ordinal))
            .ToDictionary(file => file.Path, file => Digest(file.Full), StringComparer.Ordinal);

    private static byte[] Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        file.CopyTo(copy);
        return copy.ToArray();
    }

    private static string Digest(string path)
    {
        try { return Convert.ToHexString(SHA256.HashData(Read(path))); }
        catch (IOException) { return "busy"; }
    }
}
