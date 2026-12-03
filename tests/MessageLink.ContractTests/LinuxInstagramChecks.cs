using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.App.Services.Instagram;
using MessageLink.Core.Services;
using MessageLink.App.Services.Helpers;
using MessageLink.Protocol;
using MessageLink.Server.Linux;
using MessageLink.Storage;

// Instagram on messages-server: the Linux server offers it as the Windows server does, with nothing of its pacing
// changed. Its helper is the second one the server may start, and the only other; Google Messages and Google Voice stay
// refused. Nothing here starts a helper or reaches Instagram: the composition has no saved session, so every Instagram
// route answers from this PC's (empty) stores.
internal static class LinuxInstagramChecks
{
    public static async Task RunAsync()
    {
        Rule();
        await OfferedAsync();
        await SealedAsync();
        Sources();
    }

    // The helper rule the server sets: Messenger's and Instagram's by file name, nothing else, and a refused start is
    // said and spawns nothing.
    private static void Rule()
    {
        Check(UnavailableProviders.Runs("messenger-helper") && UnavailableProviders.Runs("instagram-helper"), "a helper the host runs is refused");
        foreach (var name in new[] { "gmessages-helper", "gvoice-helper", "Instagram-helper", "instagram-helper.exe", "instagram", "" })
            Check(!UnavailableProviders.Runs(name), name + " may start");
        Check(UnavailableProviders.InstagramHelper == "instagram-helper"
            && File.ReadAllText(Path.Combine(Backends(), "Services", "Instagram", "InstagramBackend.cs")).Contains("new(\"instagram\", \"instagram-helper\", 2,", StringComparison.Ordinal),
            "the rule and the backend name the Instagram helper differently");
        Console.WriteLine("PASS messages-server may start Messenger's and Instagram's helpers and no other, by the exact file name the Instagram backend starts");
    }

    // Composed as messages-server composes itself, with its helper rule: Instagram's account routes reach the real
    // backend (no saved session here, so a resume finds none and a restore ends without a failure), its restart is the
    // backend's own budget rather than refused, its state is the real one, and Google Messages and Google Voice still
    // answer not_on_this_host. A disallowed helper never spawns; Instagram's passes the rule.
    private static async Task OfferedAsync()
    {
        var root = Temporary();
        var keysRoot = Temporary();
        var spawned = 0;
        var traces = new List<string>();
        var previousSpawn = HelperConnection.AfterSpawn;
        var previousAllowed = HelperConnection.Allowed;
        var previousTrace = HelperConnection.Trace;
        HelperConnection.AfterSpawn = () => Interlocked.Increment(ref spawned);
        HelperConnection.Allowed = UnavailableProviders.Runs;
        HelperConnection.Trace = line => { lock (traces) traces.Add(line); };
        var live = HelperConnection.LiveCount;
        LinuxServerStartup? composed = null;
        try
        {
            Check(!InstagramBackend.AnySavedSession, "the harness's data root holds an Instagram session");
            var (keys, _) = LinuxServerKeys.Prepare(root, keysRoot, _ => { });
            var lines = new List<string>();
            composed = LinuxServerStartup.Compose(root, keys!, line => { lock (lines) lines.Add(line); });
            var host = composed.Host;
            Check((host.Services.InstagramAccount as MessageLink.Server.LockedInstagramAccount)?.Inner is InstagramAccountLifecycle, "the host's Instagram port is not the real one behind the account lock: " + host.Services.InstagramAccount?.GetType().Name);
            var (clientEnd, serverEnd) = LoopbackChannel.CreatePair();
            var dispatcher = new ProtocolDispatcher(serverEnd, host.Services, host.Version, new ProtocolCallStats("protocol served", _ => { }), _ => { }, host.Journal);
            var serving = dispatcher.Start();
            var cache = new ServerStateCache();
            var client = new ProtocolClient(clientEnd, host.Version, cache: cache);
            var instagram = new InstagramAccountProxy(client, cache);
            // Not refused: answered by the backend, from stores that hold no session.
            Check(await instagram.ResumeAsync() == -1, "a resume with no saved session did not answer none");
            Check(await instagram.RestoreAsync(() => false) is { Conversations: null, Refusal: null }, "a restore with no saved session answered a failure");
            var restarts = new HelperRestartProxy(client);
            var restart = await restarts.RestartAsync(ProviderScopes.Instagram, false, false);
            Check(restart is { Outcome: "refused", Code: "not_signed_in" }, "Instagram's restart answered " + restart.Outcome + " " + restart.Code);
            foreach (var scope in new[] { ProviderScopes.Google, ProviderScopes.Voice("0123456789abcdef") })
                Check(await restarts.RestartAsync(scope, false, false) is { Outcome: "refused", Code: AccountFailureWords.NotOnThisServer }, "a restart of " + scope + " was not refused");
            var google = new GoogleMessagesAccountProxy(client, cache);
            var voice = new GoogleVoiceAccountsProxy(client, cache);
            foreach (var (name, call) in new (string, Func<Task>)[] { ("google indexing", () => google.SetHistoryIndexingAsync(true)), ("voice restore", () => voice.RestoreAsync()) })
                Check(await Catch(call) is InvalidOperationException { Message: AccountFailureWords.NotOnThisServer }, name + " was not refused");
            await Until(() => host.StatePublisher.Latest is not null);
            var state = host.StatePublisher.Latest!.Value.State;
            Check(state.Instagram is { Connected: false, Saved: false } && state.Scopes.Single(item => item.Scope == ProviderScopes.Google) is { Configured: false }, "the state");
            // Only the helpers the server runs pass the rule. A disallowed one is refused before anything spawns;
            // Instagram's gets past it to the start itself, here of a file that is not there (so nothing runs), where a
            // refused one would have been said and never tried.
            Check(await Catch(() => HelperConnection.StartAsync(HelperExecutables.PathFor("gmessages-helper"))) is IOException
                && await Catch(() => HelperConnection.StartAsync(HelperExecutables.PathFor("gvoice-helper"))) is IOException, "a helper the host does not run could start");
            var missing = Path.Combine(root, OperatingSystem.IsWindows() ? "instagram-helper.exe" : "instagram-helper");
            var instagramStart = await Catch(() => HelperConnection.StartAsync(missing));
            Check(instagramStart is not null && instagramStart is not IOException { Message: "Helper could not start." }, "Instagram's helper was refused by the rule: " + instagramStart?.GetType().Name);
            lock (traces)
                Check(traces.Contains("helper start refused name=gmessages-helper reason=not_on_this_host") && traces.Contains("helper start refused name=gvoice-helper reason=not_on_this_host")
                    && !traces.Any(line => line.Contains("name=instagram-helper reason=", StringComparison.Ordinal)), "the rule's lines: " + string.Join(" | ", traces));
            Check(Volatile.Read(ref spawned) == 0 && HelperConnection.LiveCount == live, "a helper was started");
            Check(host.Journal.RunningCount == 0);
            clientEnd.Close();
            await serving.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            HelperConnection.AfterSpawn = previousSpawn;
            HelperConnection.Allowed = previousAllowed;
            HelperConnection.Trace = previousTrace;
            if (composed is not null)
            {
                composed.Host.Dispose();
                await composed.Services.DisposeAsync();
            }
            Directory.Delete(root, true);
            Directory.Delete(keysRoot, true);
        }
        Console.WriteLine("PASS On the Linux host Instagram's account routes, restart and state are the real backend's (no saved session: none to resume, a restore without a failure, a restart refused not_signed_in), Google and Voice still answer not_on_this_host, and only Instagram's and Messenger's helpers pass the start rule");
    }

    // Instagram's saved session on the Linux server is sealed with the server's key (FileKeyStateProtector, "MSK" 1),
    // as the composition gives it, and none of its cookies is in any file in the clear. The session is the helper's
    // whole state: the helper keeps nothing on disk.
    private static async Task SealedAsync()
    {
        var root = Temporary();
        var keysRoot = Temporary();
        LinuxServerStartup? composed = null;
        InstagramSessionStore? store = null;
        const string AccountKey = "5a1b2c3d4e5f60718293a4b5c6d7e8f90123456789abcdef0123456789abcdef";
        try
        {
            Check(!InstagramBackend.AnySavedSession, "the harness's data root holds an Instagram session");
            var (keys, refusal) = LinuxServerKeys.Prepare(root, keysRoot, _ => { });
            Check(keys is not null, "keys: " + refusal);
            composed = LinuxServerStartup.Compose(root, keys!, _ => { });
            var instagram = composed.Services.GetRequiredService<InstagramBackend>();
            store = (InstagramSessionStore)typeof(InstagramBackend).GetField("store", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(instagram)!;
            const string Session = "sessionid-marker-93c1e7", Csrf = "csrftoken-marker-0d5b2a";
            await store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes($$$"""{"accountKey":"{{{AccountKey}}}","cookies":{"sessionid":"{{{Session}}}","csrftoken":"{{{Csrf}}}"}}"""));
            await store.SaveChatsAsync(AccountKey, System.Text.Encoding.UTF8.GetBytes($$$"""[{"id":"thread-marker-6e2f","title":"{{{Session}}}"}]"""));
            var folder = AppPaths.Combine("Instagram");
            var files = Directory.EnumerateFiles(folder, "*.protected", SearchOption.AllDirectories).ToList();
            Check(files.Count == 3, "the Instagram store wrote " + files.Count + " files");
            foreach (var file in files)
            {
                var bytes = File.ReadAllBytes(file);
                Check(bytes.AsSpan().StartsWith(new byte[] { (byte)'M', (byte)'S', (byte)'K', 1 }), Path.GetFileName(file) + " is not sealed with the host's key");
                foreach (var secret in new[] { Session, Csrf, "thread-marker-6e2f", AccountKey })
                    Check(bytes.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(secret)) < 0, Path.GetFileName(file) + " holds " + secret);
            }
            // And it reads back through the host's protector, which is what a restore after a restart of the container
            // does.
            Check(await store.ReadSessionAsync() is { Session: { Length: > 0 }, Problem: null } && InstagramBackend.AnySavedSession, "the sealed session does not read back");
        }
        finally
        {
            if (store is not null) await store.ForgetAsync(AccountKey);
            if (composed is not null)
            {
                composed.Host.Dispose();
                await composed.Services.DisposeAsync();
            }
            Directory.Delete(root, true);
            Directory.Delete(keysRoot, true);
        }
        Check(!InstagramBackend.AnySavedSession, "the test session was left behind");
        Console.WriteLine("PASS On the Linux host Instagram's saved session and conversation list are sealed with the host's key file and hold no cookie, id or title in the clear");
    }

    private static void Sources()
    {
        var folder = Path.Combine(RepositoryRoot(), "src", "MessageLink.Server.Linux");
        var program = File.ReadAllText(Path.Combine(folder, "Program.cs"));
        var startup = File.ReadAllText(Path.Combine(folder, "LinuxServerStartup.cs"));
        var run = File.ReadAllText(Path.Combine(folder, "LinuxServerRun.cs"));
        // The rule is in place before anything is composed.
        var allowed = program.IndexOf("HelperConnection.Allowed = UnavailableProviders.Runs;", StringComparison.Ordinal);
        Check(allowed > 0 && allowed < program.IndexOf("new LinuxServerRun(", StringComparison.Ordinal), "the helper rule comes after the composition");
        // Messenger's and Instagram's feeds, both restore slots and Instagram's restore its own (InstagramRestore,
        // through the account port) are asked of the composed server (ServerCompositionChecks); the Google keeper is
        // never started, and the start's restore is still the ledger's.
        Check(!startup.Contains(".Start(", StringComparison.Ordinal), "the Linux host starts the Google keeper");
        var record = run.IndexOf("await ledger.RecordAsync()", StringComparison.Ordinal);
        Check(record > 0 && record < run.IndexOf("await composed.RestoreAsync(stop)", StringComparison.Ordinal), "the restore is not paced by the ledger");
        // The backend starts its helper only through HelperConnection (so through the rule), and Instagram's pacing is
        // the backends' own, untouched here.
        var backend = Directory.EnumerateFiles(Path.Combine(Backends(), "Services", "Instagram"), "*.cs").Select(File.ReadAllText).ToList();
        Check(backend.All(text => !Regex.IsMatch(text, "Process\\.Start\\(|new Process\\(|ProcessStartInfo")) && backend.Any(text => text.Contains("new(\"instagram\", \"instagram-helper\", 2,", StringComparison.Ordinal)) && backend.Any(text => text.Contains("await Helper.LaunchAsync(", StringComparison.Ordinal)),
            "the Instagram backend starts a process another way");
        Check(Directory.EnumerateFiles(folder, "*.cs").Select(File.ReadAllText).All(text => !Regex.IsMatch(text, "InstagramRestore\\.RetryDelay|InstagramPollSchedule|RemoteContactSearch|IAppPresence\\s*\\{")),
            "the Linux host changes Instagram's pacing");
        // The helper's Linux piece: it dies with the server, as Messenger's does, and it is built and shipped beside
        // the server.
        var helper = Path.Combine(RepositoryRoot(), "helpers", "Instagram", "helper");
        var watch = File.ReadAllText(Path.Combine(helper, "parentwatch_linux.go"));
        Check(watch.StartsWith("//go:build linux", StringComparison.Ordinal) && watch.Contains("MESSAGES_HELPER_PARENT_PID", StringComparison.Ordinal)
            && watch.Contains("PR_SET_PDEATHSIG", StringComparison.Ordinal) && watch.Contains("os.Getppid() != parent", StringComparison.Ordinal), "the Instagram helper does not follow the server's death");
        // Nothing in the helper touches the disk, so it needs no key file or private root of its own.
        foreach (var file in Directory.EnumerateFiles(helper, "*.go").Where(file => !file.EndsWith("_test.go", StringComparison.Ordinal)))
            Check(!Regex.IsMatch(File.ReadAllText(file), "os\\.(Create|OpenFile|WriteFile|MkdirAll|Mkdir|ReadFile|Open)\\(|filepath\\."), Path.GetFileName(file) + " touches the disk");
        var project = File.ReadAllText(Path.Combine(folder, "MessageLink.Server.Linux.csproj"));
        var dockerfile = File.ReadAllText(Path.Combine(RepositoryRoot(), "docker", "messages-server", "Dockerfile"));
        Check(project.Contains("helpers/Instagram/helper/bin/linux-amd64/instagram-helper\" Link=\"instagram-helper\"", StringComparison.Ordinal)
            && dockerfile.Contains("go build -trimpath -o /out/instagram-helper .", StringComparison.Ordinal)
            && dockerfile.Contains("COPY --from=instagram-helper /out/instagram-helper /app/instagram-helper", StringComparison.Ordinal), "the Instagram helper is not shipped beside the server");
        Console.WriteLine("PASS messages-server sets its helper rule before it composes, feeds and restores Instagram through the ledger with its own restore unchanged, its Instagram helper keeps nothing on disk and dies with the server, and the image ships it");
    }

    private static string Backends() => Path.Combine(RepositoryRoot(), "src", "MessageLink.Backends");

    private static async Task<Exception?> Catch(Func<Task> call)
    {
        try { await call(); return null; }
        catch (Exception failure) { return failure; }
    }

    private static async Task Until(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("the host's first state never came");
            await Task.Delay(5);
        }
    }

    private static string Temporary()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-linux-instagram-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at LinuxInstagramChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
