using MessageLink.Server;
using System.Runtime.CompilerServices;
using MessageLink.Core.Backend;
using MessageLink.Protocol;
using MessageLink.Server.Linux;
using static ProtocolTransportChecks;

// The limits a server puts on what one paired client, a compromised one included, can use up or get past: requests in
// flight on a connection, and the Instagram pacing and the checkpoint stop that must hold on the server as in the app.
// The network side (the receive queue, connections per device, upgraded connections) is in ProtocolNetworkChecks,
// where the real door is.
internal static class ServerLimitsChecks
{
    public static async Task RunAsync()
    {
        await RequestCeilingAsync();
        ContainerLimits();
        await LedgerNotSavedAsync();
        await PassiveFeedAsync();
        await ChromeSandboxAsync();
    }

    // ---- A restore skipped or held ----

    // Every feed but Google's goes whether the restore runs, is skipped or is held, so neither leaves Hermes and any
    // account a client connected silent for the run or the wait. Google's, which connects its saved pairing by being
    // run, waits for the restore.
    private static async Task PassiveFeedAsync()
    {
        var google = new CountingFeed(); var messenger = new CountingFeed();
        var connecting = new MessageLink.Server.GatedRealtimeFeed(google);
        var feed = new MessageLink.Server.GatedRealtimeFeed(new MessageLink.App.Services.Messenger.CompositeRealtimeFeed(() => true,
            ("google-direct:", connecting), ("messenger:", messenger)), connecting);
        var heard = new System.Collections.Concurrent.ConcurrentQueue<MessageLink.Core.Services.RealtimeEvent>();
        using var lifetime = new CancellationTokenSource();
        var pump = feed.RunAsync((change, _) => { heard.Enqueue(change); return Task.CompletedTask; }, lifetime.Token);
        await Task.Delay(50);
        Check(google.Runs == 0 && messenger.Runs == 0, "a feed ran before the gate opened");
        feed.OpenPassive();
        messenger.Emit(new(MessageLink.Core.Services.RealtimeKind.ChatChanged, "messenger:one"));
        for (var waited = 0; !heard.Any(change => change.ChatId == "messenger:one"); waited += 10)
        {
            Check(waited < 2000, "the passive feed was not heard");
            await Task.Delay(10);
        }
        Check(google.Runs == 0, "Google's feed ran before the restore let it go");
        feed.Open();
        for (var waited = 0; google.Runs == 0; waited += 10)
        {
            Check(waited < 2000, "Google's feed never ran after the restore");
            await Task.Delay(10);
        }
        lifetime.Cancel();
        try { await pump; } catch (OperationCanceledException) { }
        // Both servers let the others go on each way the restore is skipped and while it is held: the ledger
        // unreadable, not saved, the count not written, the wait.
        foreach (var file in new[] { Read("src", "MessageLink.Server.Windows", "ServerRun.cs"), Read("src", "MessageLink.Server.Linux", "LinuxServerRun.cs") })
        {
            var paced = file[file.IndexOf("private async Task PacedRestoreAsync", StringComparison.Ordinal)..];
            paced = paced[..paced.IndexOf("composed.RestoreAsync(", StringComparison.Ordinal)];
            Check(System.Text.RegularExpressions.Regex.Matches(paced, @"composed\.EndRestores\(\);\n(?:\s*//[^\n]*\n)*\s*composed\.OpenPassiveFeed\(\);").Count == 4,
                "a skipped or held restore leaves the feed shut");
        }
        // Whether Google runs is asked when its gate opens, not when the composite starts: a composite started during a
        // hold, before a pairing is there, would leave Google out for the whole run.
        var unpaired = new CountingFeed();
        var paired = false;
        var late = new MessageLink.Server.GatedRealtimeFeed(unpaired, runs: () => paired);
        var lateFeed = new MessageLink.Server.GatedRealtimeFeed(new MessageLink.App.Services.Messenger.CompositeRealtimeFeed(() => true,
            ("google-direct:", late), ("messenger:", new CountingFeed())), late);
        using (var lateLifetime = new CancellationTokenSource())
        {
            var latePump = lateFeed.RunAsync((_, _) => Task.CompletedTask, lateLifetime.Token);
            lateFeed.OpenPassive();
            await Task.Delay(50);
            paired = true;
            lateFeed.Open();
            for (var waited = 0; unpaired.Runs == 0; waited += 10)
            {
                Check(waited < 2000, "Google paired during a hold never ran after the restore");
                await Task.Delay(10);
            }
            lateLifetime.Cancel();
            try { await latePump; } catch (OperationCanceledException) { }
        }
        // A first pairing after the restore let the feed go: a gate that found no pairing when it opened and held
        // Google shut for the rest of the run would leave the pairing saved and never connected, and the app saying
        // Google Messages isn't set up.
        var first = new CountingFeed();
        var firstPaired = false;
        var firstGate = new MessageLink.Server.GatedRealtimeFeed(first, runs: () => firstPaired) { RunsRecheck = TimeSpan.FromMilliseconds(20) };
        var firstFeed = new MessageLink.Server.GatedRealtimeFeed(new MessageLink.App.Services.Messenger.CompositeRealtimeFeed(() => true,
            ("google-direct:", firstGate), ("messenger:", new CountingFeed())), firstGate);
        using (var firstLifetime = new CancellationTokenSource())
        {
            var firstPump = firstFeed.RunAsync((_, _) => Task.CompletedTask, firstLifetime.Token);
            firstFeed.Open();
            await Task.Delay(50);
            Check(first.Runs == 0, "Google's feed ran with nothing paired");
            firstPaired = true;
            for (var waited = 0; first.Runs == 0; waited += 10)
            {
                Check(waited < 2000, "Google paired after the restore never ran");
                await Task.Delay(10);
            }
            firstLifetime.Cancel();
            try { await firstPump; } catch (OperationCanceledException) { }
        }
        // Both servers' Google feed has a gate of its own and is not left out when the composite starts: asked of the
        // composed servers (ServerCompositionChecks).
        Console.WriteLine("PASS A restore skipped or held by the ledger lets every feed but Google's go, so Hermes and accounts connected meanwhile are heard; Google's waits for the restore");
    }

    private sealed class CountingFeed : MessageLink.Core.Services.IRealtimeFeed
    {
        private readonly System.Threading.Channels.Channel<MessageLink.Core.Services.RealtimeEvent> events =
            System.Threading.Channels.Channel.CreateUnbounded<MessageLink.Core.Services.RealtimeEvent>();
        private int runs;
        public int Runs => Volatile.Read(ref runs);
        public void Emit(MessageLink.Core.Services.RealtimeEvent change) => events.Writer.TryWrite(change);
        public async Task RunAsync(Func<MessageLink.Core.Services.RealtimeEvent, CancellationToken, Task> receive, CancellationToken token)
        {
            Interlocked.Increment(ref runs);
            await foreach (var change in events.Reader.ReadAllAsync(token)) await receive(change, token);
        }
    }

    private sealed class FakeRunning(int? group) : IChromeRunning
    {
        public Task<int?> DisplayAsync(CancellationToken cancellationToken) => Task.FromResult<int?>(1);
        public string AuthorityFile => "";
        public Task Exited { get; } = new TaskCompletionSource().Task;
        public int? ProcessGroup { get; } = group;
        public void Close() { }
        public void Kill() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // ---- Chrome's own sandbox ----

    private static async Task ChromeSandboxAsync()
    {
        // The container is asked whether it can make a user namespace before Chrome is started with its sandbox on, and
        // each way of no is a fixed word.
        string? Ask(string? max, string? clone, string? apparmor, bool unshare) =>
            ChromeSandbox.Preflight(path => path switch
            {
                "/proc/sys/user/max_user_namespaces" => max,
                "/proc/sys/kernel/unprivileged_userns_clone" => clone,
                "/proc/sys/kernel/apparmor_restrict_unprivileged_userns" => apparmor,
                _ => null,
            }, () => unshare);
        Check(Ask("63000\n", null, null, true) is null && Ask("63000", "1", "0", true) is null, "a kernel that allows user namespaces was refused");
        Check(Ask(null, null, null, true) == "userns_disabled" && Ask("0", null, null, true) == "userns_disabled" && Ask("x", null, null, true) == "userns_disabled", "no limit file or none allowed");
        Check(Ask("63000", "0", null, true) == "userns_disabled" && Ask("63000", null, "1", true) == "userns_restricted" && Ask("63000", null, null, false) == "userns_denied", "the other ways to no");
        // Chrome is not started where it cannot be sandboxed, said with a fixed word; with the switch that turns the
        // sandbox off the probe is not made at all.
        var folder = Path.Combine(Path.GetTempPath(), "messages-sandbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "chrome"), "");
            var policy = Path.Combine(Root(), "docker", "messages-server", "chrome-policy.json");
            var keys = new LinuxServerKeys(Path.Combine(folder, "keys"), Path.Combine(folder, "state.key"), Path.Combine(folder, "helper.key"));
            var options = new LinuxServerOptions(folder, true, Google: true, GoogleChrome: true, ChromeGiven: Path.Combine(folder, "chrome"), ChromePolicyGiven: policy);
            var lines = new List<string>();
            Check(LinuxGoogle.PrepareChrome(options, keys, lines.Add, () => "/usr/bin/Xvfb", () => [], null, null, sandboxProbe: () => "userns_denied") is null
                && lines.SequenceEqual(["server google refused reason=sandbox_unavailable detail=userns_denied"]), string.Join("|", lines));
            lines.Clear();
            var probed = false;
            LinuxGoogle.PrepareChrome(options with { ChromiumNoSandbox = true }, keys, lines.Add, () => "/usr/bin/Xvfb", () => [], null, null, sandboxProbe: () => { probed = true; return "userns_denied"; });
            Check(!probed && !lines.Any(line => line.Contains("sandbox_unavailable", StringComparison.Ordinal)), "the sandbox was probed although the server's owner switched it off");
        }
        finally { Directory.Delete(folder, true); }

        // What Chrome's processes show: a renderer with a seccomp filter is sandboxed; none is not proof.
        Check(ChromeSandbox.GroupOf("1234 (chrome (renderer) x) S 1200 1199 1199 0 -1") == 1199 && ChromeSandbox.GroupOf("garbage") is null);
        Check(ChromeSandbox.SeccompOf("Name:\tchrome\nSeccomp:\t2\nSeccomp_filters:\t1\n") == 2 && ChromeSandbox.SeccompOf("Seccomp:\t0\n") == 0 && ChromeSandbox.SeccompOf("Name: x") is null);
        ChromeSandbox.Sample Renderer(int mode) => new("/opt/google/chrome/chrome\0--type=renderer\0--lang=en-US\0", $"Name:\tchrome\nSeccomp:\t{mode}\n");
        var browser = new ChromeSandbox.Sample("/opt/google/chrome/chrome\0--app=https://example.invalid\0", "Seccomp:\t0\n");
        Check(ChromeSandbox.Describe([browser, Renderer(2), Renderer(2)]) == "google chrome sandbox=active renderers=2 filtered=2");
        Check(ChromeSandbox.Describe([browser, Renderer(2), Renderer(0)]) == "google chrome sandbox=inactive renderers=2 filtered=1");
        Check(ChromeSandbox.Describe([browser]) == "google chrome sandbox=unknown renderers=0 filtered=0");
        // With no renderer found, a count of what was found by kind says where they went; fixed words and counts only.
        Check(ChromeSandbox.Census([browser, Renderer(2), new("/opt/google/chrome/chrome\0--type=zygote\0", "Seccomp:\t0\n"), new("x\0--type=private-thing\0", "Seccomp:\t2\n")])
            == "google chrome processes total=4 filtered=2 filters=none kinds=none:1,other:1,renderer:1,zygote:1" && ChromeSandbox.Census([]) == "google chrome processes total=0 filtered=0 filters=none kinds=none");
        // What the server showed: every process filtered by the container (Seccomp: 2), titles separated by spaces. A
        // renderer with one filter more than the browser is sandboxed; one with the same count is not.
        ChromeSandbox.Sample Titled(string type, int filters) => new(type.Length == 0 ? "/opt/google/chrome/chrome --app=https://example.invalid" : "/opt/google/chrome/chrome --type=" + type + " --lang=en-US", $"Seccomp:\t2\nSeccomp_filters:\t{filters}\n");
        Check(ChromeSandbox.Describe([Titled("", 1), Titled("zygote", 2), Titled("renderer", 2), Titled("renderer", 2)]) == "google chrome sandbox=active renderers=2 filtered=2", "a sandboxed renderer in a container");
        Check(ChromeSandbox.Describe([Titled("", 1), Titled("renderer", 1)]) == "google chrome sandbox=inactive renderers=1 filtered=0", "a renderer with only the container's filter");
        Check(ChromeSandbox.Census([Titled("", 1), Titled("renderer", 2)]) == "google chrome processes total=2 filtered=2 filters=1-2 kinds=none:1,renderer:1");
        // A sandboxed Chrome's zygote starts a session of its own, so its renderers are in another group (a look in
        // Chrome's own group finds renderers=0): they are found by descent from the group. A renderer of some other
        // program in the container is not Chrome's.
        var proc = Path.Combine(Path.GetTempPath(), "messages-proc-" + Guid.NewGuid().ToString("N"));
        try
        {
            void Process(int pid, int parent, int group, string command, int seccomp)
            {
                var folder = Path.Combine(proc, pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "stat"), $"{pid} (chrome) S {parent} {group} {group} 0 -1");
                File.WriteAllText(Path.Combine(folder, "cmdline"), command);
                File.WriteAllText(Path.Combine(folder, "status"), $"Name:\tchrome\nSeccomp:\t{seccomp}\n");
            }
            Process(100, 1, 100, "sh\0", 0);
            Process(101, 100, 100, "/opt/google/chrome/chrome\0--app=https://example.invalid\0", 0);
            Process(102, 101, 102, "/opt/google/chrome/chrome\0--type=zygote\0", 2);
            Process(103, 102, 102, "/opt/google/chrome/chrome\0--type=renderer\0", 2);
            Process(200, 1, 200, "/opt/other/chrome\0--type=renderer\0", 0);
            Check(ChromeSandbox.Describe(ChromeSandbox.SampleGroup(100, proc)) == "google chrome sandbox=active renderers=1 filtered=1", "a sandboxed Chrome's renderers were not found");
        }
        finally { Directory.Delete(proc, true); }
        // Said once, after waiting for a page: the first look finds no renderer, the second finds them; a Chrome with
        // no group to read says nothing.
        var said = new List<string>();
        var looks = 0;
        await ChromeSandbox.InspectAsync(new FakeRunning(77), said.Add, CancellationToken.None, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5),
            group => ++looks == 1 ? [browser] : [browser, Renderer(2)]);
        Check(said.SequenceEqual(["google chrome sandbox=active renderers=1 filtered=1"]) && looks == 2, string.Join("|", said));
        said.Clear();
        await ChromeSandbox.InspectAsync(new FakeRunning(null), said.Add, CancellationToken.None, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5), _ => [Renderer(2)]);
        Check(said.Count == 0, "a Chrome with no group was inspected");

        // The profile: Docker's own default with the one added rule, still denying by default.
        using var profile = System.Text.Json.JsonDocument.Parse(Read("docker", "messages-server", "chrome-seccomp.json"));
        var root = profile.RootElement;
        Check(root.GetProperty("defaultAction").GetString() == "SCMP_ACT_ERRNO" && root.GetProperty("syscalls").GetArrayLength() > 50, "the profile is not Docker's deny-by-default profile");
        var added = root.GetProperty("syscalls")[0];
        Check(added.GetProperty("names").EnumerateArray().Select(name => name.GetString()).Order().SequenceEqual(["chroot", "clone", "setns", "unshare"])
            && added.GetProperty("action").GetString() == "SCMP_ACT_ALLOW" && !added.TryGetProperty("includes", out _) && !added.TryGetProperty("args", out _), "the added rule changed");
        var allowed = root.GetProperty("syscalls").EnumerateArray().Where(rule => rule.GetProperty("action").GetString() == "SCMP_ACT_ALLOW" && !rule.TryGetProperty("includes", out _) && !rule.TryGetProperty("excludes", out _)
            && !rule.TryGetProperty("args", out _)).SelectMany(rule => rule.GetProperty("names").EnumerateArray().Select(name => name.GetString())).ToHashSet();
        foreach (var never in new[] { "mount", "ptrace", "bpf", "keyctl", "reboot", "init_module", "perf_event_open", "pivot_root", "process_vm_readv" })
            Check(!allowed.Contains(never), never + " is allowed to every container by the profile");
        // The script: the sandbox is the default, given Docker no capability or privilege; --no-chrome-sandbox turns it
        // off.
        var script = Read("docker", "messages-server", "install-unraid.sh");
        var code = string.Join("\n", script.Split('\n').Where(line => !line.TrimStart().StartsWith('#')));
        Check(code.Contains("chrome_sandbox=1\nghcr=0", StringComparison.Ordinal) && script.Contains("--no-chrome-sandbox) chrome_sandbox=0 ;;", StringComparison.Ordinal)
            && code.Contains("seccomp=$src/docker/messages-server/chrome-seccomp.json", StringComparison.Ordinal)
            && code.Contains("max_user_namespaces", StringComparison.Ordinal), "the install doesn't keep Chrome's sandbox by default");
        Check(!code.Contains("--privileged", StringComparison.Ordinal) && !code.Contains("SYS_ADMIN", StringComparison.Ordinal) && !code.Contains("seccomp=unconfined", StringComparison.Ordinal) && code.Contains("--cap-drop ALL", StringComparison.Ordinal),
            "the install gives the container a privilege");
        Check(code.Contains("extra_env=(-e MESSAGES_GOOGLE=1 -e MESSAGES_GOOGLE_CHROME=1 -e MESSAGES_CHROMIUM_NO_SANDBOX=1", StringComparison.Ordinal), "--no-chrome-sandbox no longer keeps Chrome as it was");
        // Compose too (checked on Docker Desktop: Compose reads the profile from beside the file, and the container can
        // then make a user namespace that Docker's default profile refuses it): the same profile, no privilege, and the
        // sandbox off only when .env says so.
        var compose = string.Join("\n", Read("docker", "messages-server", "compose.yaml").Split('\n').Where(line => !line.TrimStart().StartsWith('#')));
        Check(compose.Contains("      - no-new-privileges:true\n      - seccomp=chrome-seccomp.json\n", StringComparison.Ordinal)
            && compose.Contains("MESSAGES_CHROMIUM_NO_SANDBOX: \"${MESSAGES_CHROMIUM_NO_SANDBOX:-0}\"", StringComparison.Ordinal)
            && !compose.Contains("seccomp=unconfined", StringComparison.Ordinal) && !compose.Contains("privileged", StringComparison.Ordinal) && !compose.Contains("cap_add", StringComparison.Ordinal),
            "compose doesn't keep Chrome's sandbox by default");
        Console.WriteLine("PASS Chrome's sandbox is the install's and compose's default (--no-chrome-sandbox, or MESSAGES_CHROMIUM_NO_SANDBOX=1 in compose's .env, turns it off): a seccomp profile with four syscalls added to Docker's default and no capability; the server refuses to start a sandboxed Chrome where a user namespace cannot be made, and logs whether its renderers carry a seccomp filter");
    }

    private sealed class Xor : MessageLink.Core.Services.IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
    }

    // ---- A restore ledger that cannot be written ----

    private static async Task LedgerNotSavedAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-ledger-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var lines = new List<string>();
            // A folder that is there and writable: the count is kept, and the restore may go on.
            var good = RestoreLedger.For(root, new Xor(), TimeProvider.System, lines.Add);
            var decision = await good.StartAsync("clean");
            Check(decision.Saved && decision.Wait == TimeSpan.Zero && await good.RecordAsync(), "a writable ledger was not saved");
            // The ledger's folder cannot be made (a file is in its place, as a full or read-only disk would also refuse
            // it): not saved, and said.
            var blocked = Path.Combine(root, "blocked");
            Directory.CreateDirectory(blocked);
            File.WriteAllText(Path.Combine(blocked, "Server"), "x");
            var broken = RestoreLedger.For(blocked, new Xor(), TimeProvider.System, lines.Add);
            var refused = await broken.StartAsync("clean");
            Check(!refused.Saved && lines.Any(line => line.StartsWith("server restore ledger save failed", StringComparison.Ordinal)), "a ledger that could not be written was reported saved");
            Check(!await broken.RecordAsync(), "a restore was counted that was not written down");
            // The server does not restore on its own in either place it could, and says so with one fixed line.
            var run = Read("src", "MessageLink.Server.Linux", "LinuxServerRun.cs");
            var paced = run[run.IndexOf("private async Task PacedRestoreAsync", StringComparison.Ordinal)..];
            Check(System.Text.RegularExpressions.Regex.Matches(paced, "server restore skipped reason=ledger_not_saved").Count == 2
                && paced.IndexOf("if (!decision.Saved)", StringComparison.Ordinal) is var first and > 0 && first < paced.IndexOf("composed.RestoreAsync(stop)", StringComparison.Ordinal)
                && paced.IndexOf("if (!await ledger.RecordAsync()", StringComparison.Ordinal) < paced.IndexOf("composed.RestoreAsync(stop)", StringComparison.Ordinal), "the host restores although the ledger was not saved");
            Console.WriteLine("PASS A restore ledger that cannot be written fails closed: it reports not saved, no restore is counted or made that run, and the host logs reason=ledger_not_saved");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MessageLink.slnx"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Root(), .. parts])).ReplaceLineEndings("\n");

    // ---- The container's own limits ----

    private static void ContainerLimits()
    {
        var script = Read("docker", "messages-server", "install-unraid.sh");
        // The limits are given to docker run itself, memory with no swap beyond it, with room for Chrome.
        var run = script[script.IndexOf("docker run -d --name", StringComparison.Ordinal)..];
        Check(run.Contains("--memory \"$memory\" --memory-swap \"$memory\" --pids-limit \"$pids\"", StringComparison.Ordinal), "docker run carries no memory and process limits");
        Check(script.Contains("default_memory=\"4g\"; default_pids=2048", StringComparison.Ordinal), "the default limits changed");
        Check(script.Contains("MESSAGES_MEMORY", StringComparison.Ordinal) && script.Contains("MESSAGES_PIDS_LIMIT", StringComparison.Ordinal) && script.Contains("MESSAGES_CPUS", StringComparison.Ordinal));
        Check(Read("docker", "messages-server", "compose.yaml").Contains("pids_limit: 2048", StringComparison.Ordinal)
            && Read("docker", "messages-server", "unraid", "messages-server.xml").Contains("--pids-limit=2048", StringComparison.Ordinal), "the compose file or the template carries no limit");
        Check(Read("docker", "messages-server", "README.md").Contains("## Limits", StringComparison.Ordinal));
        // The network server's own limits are set where Kestrel is configured.
        Check(Read("src", "MessageLink.Server.Network", "NetworkServer.cs").Contains("MaxConcurrentUpgradedConnections = options.MaxUpgradedConnections", StringComparison.Ordinal));
        Console.WriteLine("PASS The container starts with a memory limit (no swap beyond it) and a process limit, larger for the Chrome image, changeable by environment, and the compose file and the Unraid template carry them too");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerLimitsChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // ---- Requests in flight on one connection ----

    private static async Task RequestCeilingAsync()
    {
        var fake = new Fake();
        var entered = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Enter = async (method, _) =>
        {
            if (method != ProtocolMethods.ChatsGet) return;
            Interlocked.Increment(ref entered);
            await release.Task;
        };
        var (clientEnd, serverEnd) = LoopbackChannel.CreateInProcessPair();
        var dispatcher = new ProtocolDispatcher(serverEnd, All(fake), "0.0.0-test", log: null) { MaxRequestsInFlight = 3 };
        _ = dispatcher.Start();
        using var client = new ProtocolClient(clientEnd, "0.0.0-test");
        var chats = new MessagingProxy(client, new ServerStateCache());
        await Within(client.ConnectAsync());

        var held = Enumerable.Range(0, 3).Select(i => Catch(() => chats.GetChatAsync("chat-" + i))).ToArray();
        while (Volatile.Read(ref entered) < 3) await Task.Delay(2);
        // Over the ceiling: refused before anything runs, as a transient unavailable. A mutation refused this way did
        // not happen, and is not in the journal.
        var refused = await Catch(() => chats.GetChatAsync("chat-over"));
        Check(refused is BackendException { Failure: BackendFailure.Unavailable, Transient: true }, "a request over the ceiling: " + refused?.GetType().Name);
        var mutation = await Catch(() => chats.SendTextAsync("chat-over", "never sent"));
        Check(mutation is BackendException { Failure: BackendFailure.Unavailable } && fake.CallsOf(ProtocolMethods.MessagesSend) == 0, "a mutation over the ceiling ran or was not a plain refusal");
        Check(Volatile.Read(ref entered) == 3, "a refused request ran");
        // What was accepted is answered; and once it is, the connection takes requests again.
        release.SetResult();
        foreach (var request in held) Check(await Within(request) is null, "an accepted request was not answered");
        Check(await Catch(() => chats.GetChatAsync("chat-after")) is null, "the ceiling stayed after the requests were answered");
        Check(await Catch(() => chats.SendTextAsync("chat-after", "sent")) is null && fake.CallsOf(ProtocolMethods.MessagesSend) == 1, "a mutation under the ceiling did not run");
        Check(new ProtocolDispatcher(serverEnd, All(fake), "0.0.0-test").MaxRequestsInFlight == ProtocolDispatcher.DefaultMaxRequestsInFlight && ProtocolDispatcher.DefaultMaxRequestsInFlight >= 64);
        Console.WriteLine("PASS A connection with its ceiling of requests in flight refuses the next as a transient unavailable before anything runs (a mutation included), answers all it accepted, and takes requests again");
    }
}
