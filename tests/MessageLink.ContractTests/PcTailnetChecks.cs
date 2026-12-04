using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.App.Services.Move;
using MessageLink.App.Services.Tailnet;
using MessageLink.Core.Services;
using MessageLink.Protocol;

// Tailscale in the Windows app: the saved server's Tailscale route (remote.settings v2, v1 still read), a pasted link
// keeping both the home address and the Tailscale name, the supervisor of tailnet-helper.exe (what it is started with,
// its lines, what is never logged, its restarts, sign-out and an unreadable state), the finder's order and its pin-only
// probe through a stand-in door, the routes the dialer factory gives, the card's words, and the packaging. Nothing here
// reaches Tailscale: the helper is cmd.exe, the door a TcpListener in this process and the server a TLS listener on
// 127.0.0.1.
internal static class PcTailnetChecks
{
    public static async Task RunAsync()
    {
        await SavedRouteAsync();
        Pasted();
        await ChangeAddressKeepsRouteAsync();
        Names();
        await NodeAsync();
        await RestartsAsync();
        await SignOutAsync();
        await UnreadableAsync();
        await FinderAsync();
        await DialerAsync();
        Card();
        Packaging();
        FirewallRules();
    }

    private const string Pin = "4f3c2b1a00112233445566778899aabbccddeeff00112233445566778899aabb";

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at PcTailnetChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task<Exception?> Catch(Func<Task> action)
    {
        try { await Within(action()); return null; }
        catch (Exception ex) { return ex; }
    }

    private sealed class Lines
    {
        private readonly List<string> lines = [];
        public void Add(string line) { lock (lines) lines.Add(line); }
        public string[] All() { lock (lines) return [.. lines]; }
        public int Count(string pattern) => All().Count(line => Regex.IsMatch(line, pattern));
        public override string ToString() => string.Join(" | ", All());
    }

    private sealed class Xor : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
    }

    private sealed class Scratch : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-pc-tailnet-" + Guid.NewGuid().ToString("N"));
        public Scratch() => Directory.CreateDirectory(Root);
        public void Dispose()
        {
            try { Directory.Delete(Root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // ---- remote.settings ----

    private static async Task SavedRouteAsync()
    {
        using var scratch = new Scratch();
        var protector = new Xor();
        var store = new SavedServerStore(scratch.Root, protector);
        var socket = NetworkEndpoint.SocketUri("wss://home.example:8787")!;
        var pin = NetworkEndpoint.ParseFingerprint(Pin)!;
        // A laptop with a v1 file: it is read as a server with no route.
        await File.WriteAllBytesAsync(store.Path, await protector.ProtectAsync(Encoding.UTF8.GetBytes($"v1\n{socket.AbsoluteUri}\n{Pin}")));
        Check(await store.ReadAsync() is { Tailnet: null } v1 && v1.Socket == socket && v1.Fingerprint.SequenceEqual(pin), "a v1 file was not read");
        // Every write is v2; without a route its three lines are blank.
        await store.StoreAsync(new SavedServer(socket, pin));
        var plain = Encoding.UTF8.GetString(await protector.UnprotectAsync(await File.ReadAllBytesAsync(store.Path)));
        Check(plain == $"v2\n{socket.AbsoluteUri}\n{Pin}\n\n\n", plain);
        Check(await store.ReadAsync() is { Tailnet: null }, "a v2 file without a route");
        var route = new TailnetRoute("messagelink-server", "nAbC123CNTRL", 9876);
        await store.StoreAsync(new SavedServer(socket, pin, route));
        Check(await store.ReadAsync() is { Tailnet: { } read } && read == route && read.Target == "messagelink-server/nAbC123CNTRL:9876", "the route did not round-trip");
        Check(SavedServerStore.Parse($"v2\n{socket.AbsoluteUri}\n{Pin}\nmessagelink-server\n\n8787") is { Tailnet: { NodeId: null, Port: 8787 } }, "a route with no node id");
        // A route the door could not be asked for is dropped, never the server.
        foreach (var bad in new[] { "a/b\n\n8787", "server\nx/y\n8787", "server\n\n0", "server\n\nport" })
            Check(SavedServerStore.Parse($"v2\n{socket.AbsoluteUri}\n{Pin}\n{bad}") is { Tailnet: null }, "kept a bad route: " + bad.Replace('\n', '|'));
        foreach (var damaged in new[] { $"v2\n{socket.AbsoluteUri}\n{Pin}", $"v1\n{socket.AbsoluteUri}\n{Pin}\nserver\n\n8787", $"v3\n{socket.AbsoluteUri}\n{Pin}\n\n\n" })
            Check(SavedServerStore.Parse(damaged) is null, "read a damaged file");
        // The finder keeps a route only for the server still saved.
        var found = new TailnetRoute("office-nas", "nOther1", 8787);
        Check(!await store.StoreRouteAsync(RandomNumberGenerator.GetBytes(32), found) && (await store.ReadAsync())!.Tailnet == route, "a route was kept for another server");
        Check(await store.StoreRouteAsync(pin, found) && (await store.ReadAsync())!.Tailnet == found, "the found route was not kept");
        // Forget removes everything.
        foreach (var file in new[] { RemoteServer.TokenFile, RemoteServer.ServerFile }) await File.WriteAllTextAsync(Path.Combine(scratch.Root, file), "x");
        store.Forget();
        Check(Directory.GetFiles(scratch.Root).Length == 0, "Forget left a file");
        // The settings of a run carry the saved route, never the environment's.
        var settings = RemoteSettings.Resolve(_ => null, () => new SavedServer(socket, pin, route));
        Check(settings.Tailnet == route, "the run's settings lost the route");
        Check(RemoteSettings.Resolve(name => name == RemoteSettings.UrlVariable ? "wss://dev.example:8787" : name == RemoteSettings.FingerprintVariable ? Pin : null,
            () => new SavedServer(socket, pin, route)).Tailnet is null, "a server the environment names took the saved route");
        Console.WriteLine("PASS remote.settings is written as v2 with the server's Tailscale route (blank lines without one), a v1 file is still read, a route the door can't take is dropped but never the server, the finder keeps a route only for the server still saved, and Forget removes everything");
    }

    private static void Pasted()
    {
        const string Code = "ABCDE-FGHJK";
        var both = ServerSetup.Pasted(JoinLink.Build("messagelink-server", "192.168.1.20:8787", Pin, Code, "owner@example.com", 9876));
        Check(both is { Address: "192.168.1.20:8787", Code: Code, Tailnet: { Name: "messagelink-server", NodeId: null, Port: 9876 }, TailscaleUser: "owner@example.com" }
            && both.Fingerprint == Pin, "a link with both lost one: " + both);
        Check(ServerSetup.Pasted(JoinLink.Build("messagelink-server", null, Pin, Code, null)) is { Address: "messagelink-server", Tailnet: { Port: 8787 }, TailscaleUser: null },
            "a link with the Tailscale name alone");
        Check(ServerSetup.Pasted(JoinLink.Build(null, "192.168.1.20:8787", Pin, Code, null)) is { Tailnet: null }, "a link with no Tailscale name has a route");
        Check(ServerSetup.Pasted(JoinLink.Line("192.168.1.20:8787", Pin, Code)) is { Address: "192.168.1.20:8787", Tailnet: null, TailscaleUser: null }, "the PC's line");
        Console.WriteLine("PASS A pasted join link keeps the home address and the server's Tailscale name, port and account side by side; a line or a link without a name has no route");
    }

    private static async Task ChangeAddressKeepsRouteAsync()
    {
        using var scratch = new Scratch();
        var protector = new Xor();
        var store = new SavedServerStore(scratch.Root, protector);
        var token = new ClientToken(scratch.Root, protector, RemoteServer.TokenFile);
        await token.StoreAsync(RandomNumberGenerator.GetBytes(32));
        var binding = new ServerBinding(Path.Combine(scratch.Root, RemoteServer.ServerFile), protector);
        var pin = NetworkEndpoint.ParseFingerprint(Pin)!;
        var route = new TailnetRoute("messagelink-server", "nAbC123CNTRL", 8787);
        await store.StoreAsync(new SavedServer(NetworkEndpoint.SocketUri("wss://old.example:8787")!, pin, route));
        // The new address alone must answer: the dialer is never given the saved Tailscale route, which would reach the
        // real server whatever was typed. With this PC's node up and a route saved, a typed address that doesn't answer
        // is not reached, and nothing is saved.
        var given = new List<TailnetRoute?>();
        var lines = new Lines();
        var up = new FakeNode(true, 1, RandomNumberGenerator.GetBytes(32));
        var vouched = false;
        var outcome = await ServerSetup.ChangeAddressAsync("new.example:8787", store, token, binding, lines.Add, limit: TimeSpan.FromSeconds(2), dial: (target, offered) =>
        {
            given.Add(offered);
            // What the saved route would have done: home refused, Tailscale answering.
            if (RemoteServer.DialerFor(target, offered, up, null) is not null) vouched = true;
            return new ServerDialer([new ServerRoute("home", _ => Task.FromException<Stream>(new SocketException((int)SocketError.ConnectionRefused))),
                new ServerRoute("tailnet", _ => Task.FromException<Stream>(new TailnetDoorException(TailnetAnswer.SignedOut)))]);
        });
        Check(outcome == AddressOutcome.NotReached && given is [null] && !vouched, $"{outcome} {given.Count} {vouched}");
        Check(await store.ReadAsync() is { } unchanged && unchanged.Socket.Host == "old.example" && unchanged.Tailnet == route, "an address that did not answer was saved");
        // A typed Tailscale name still goes through this PC's node, as its own address.
        Check(RemoteServer.DialerFor(new Uri("wss://messagelink-server.example.ts.net:8787/v1/socket"), null, up, null) is { Routes: [{ Kind: RemoteServer.RouteTailscaleApp }, { Kind: RemoteServer.RouteTailnet }] },
            "a typed Tailscale name lost its routes");
        Check(await ServerSetup.ChangeAddressAsync("new.example:8787", store, token, binding, lines.Add, probe: (_, _, _, _) => Task.CompletedTask) == AddressOutcome.Changed);
        Check(await store.ReadAsync() is { Tailnet: { } kept } changed && kept == route && changed.Socket.Host == "new.example", "a new address lost the Tailscale route");
        Console.WriteLine("PASS A change of address is tried at the typed address alone (a Tailscale name through this PC's node), never vouched for by the saved Tailscale route, and keeps that route once changed");
    }

    private static void Names()
    {
        Check(TailnetNode.ChosenName("DESKTOP-4K2 Owner's") == "messagelink-desktop-4k2-owners", TailnetNode.ChosenName("DESKTOP-4K2 Owner's"));
        Check(TailnetNode.ChosenName(new string('A', 80)) is { Length: 63 } longName && longName.StartsWith("messagelink-a", StringComparison.Ordinal));
        Check(TailnetNode.ChosenName("!!!") == "messagelink-pc" && TailnetNode.ChosenName("") == "messagelink-pc" && TailnetNode.ChosenName("PC-") == "messagelink-pc");
        using var scratch = new Scratch();
        var state = Path.Combine(scratch.Root, "Tailnet");
        Check(TailnetNode.NodeName(state, "Laptop") == "messagelink-laptop" && File.ReadAllText(Path.Combine(state, TailnetNode.NodeNameFile)) == "messagelink-laptop");
        // Kept: Tailscale applies the name given at every start, so a renamed PC keeps the name its node has.
        Check(TailnetNode.NodeName(state, "Renamed") == "messagelink-laptop", "the node's name changed with the PC's");
        File.WriteAllText(Path.Combine(state, TailnetNode.NodeNameFile), "Not A Label");
        Check(TailnetNode.NodeName(state, "Renamed") == "messagelink-renamed", "a damaged name file was used");
        Console.WriteLine("PASS This PC's node is named messagelink- and the computer's name (lowercase, letters and digits, at most 63), kept in node-name and reused");
    }

    // ---- The supervisor ----

    // cmd.exe running a line, with the helper's pipes. With delayed, !NAME! reads a variable set earlier on the same
    // line (set /p).
    private static Process Stand(ProcessStartInfo given, string commands, bool delayed = false)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = given.RedirectStandardInput, RedirectStandardOutput = given.RedirectStandardOutput, RedirectStandardError = given.RedirectStandardError,
        };
        if (delayed) start.ArgumentList.Add("/v:on");
        start.ArgumentList.Add("/d");
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add(commands);
        return Process.Start(start)!;
    }

    private static string Helper(Scratch scratch)
    {
        var helper = Path.Combine(scratch.Root, "tailnet-helper.exe");
        File.WriteAllText(helper, "");
        return helper;
    }

    private static async Task NodeAsync()
    {
        if (!OperatingSystem.IsWindows()) { Console.WriteLine("PASS (the supervisor's checks use cmd.exe and run on Windows only)"); return; }
        using var scratch = new Scratch();
        var helper = Helper(scratch);
        var state = Path.Combine(scratch.Root, "Tailnet");
        var lines = new Lines();
        // What a helper says, from a file: cmd.exe would keep the quotes .NET escapes in an argument.
        var said = Path.Combine(scratch.Root, "said.txt");
        File.WriteAllText(said, string.Join(Environment.NewLine,
            "{\"event\":\"door\",\"port\":51028}",
            "{\"event\":\"status\",\"status\":{\"state\":\"NeedsLogin\",\"login\":\"https://login.tailscale.com/a/0123abcd\",\"lock\":\"off\"}}",
            "100.64.1.2 leaked",
            "{\"event\":\"status\",\"status\":{\"state\":\"Running\",\"user\":\"owner@example.com\",\"name\":\"messagelink-laptop\",\"address\":\"100.101.102.103\",\"lock\":\"off\",\"keyExpiry\":\"2027-05-01T10:00:00Z\"}}",
            "") );
        ProcessStartInfo? seen = null;
        var node = new TailnetNode(helper, state, lines.Add, info => { seen = info; return Stand(info, "type " + said + "& more >nul"); });
        var changes = 0;
        node.Changed += () => Interlocked.Increment(ref changes);
        Check(node.Phase == TailnetPhase.Off && !node.Enabled && node.DoorPort is null, "a node that never started");
        node.Start();
        Check(node.Enabled, "a started node is not enabled");
        await Until(() => node.Status is { Running: true }, "the helper's status");
        Check(node.DoorPort == 51028 && node.Phase == TailnetPhase.Running && node.Status is { User: "owner@example.com", Name: "messagelink-laptop", Address: "100.101.102.103" }
            && changes >= 3, $"{node.DoorPort} {node.Phase} {node.Status}");
        // Started with its state folder and name, its pipes, and an environment of SystemRoot and its own temporary
        // folder alone.
        Check(seen is { } info && info.ArgumentList.SequenceEqual(["--state", Path.GetFullPath(state), "--hostname", TailnetNode.ChosenName(Environment.MachineName)])
            && info.RedirectStandardInput && info.RedirectStandardOutput && !info.UseShellExecute
            && info.Environment.Keys.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(new[] { "SystemRoot", "TEMP", "TMP" }, StringComparer.OrdinalIgnoreCase)
            && info.Environment["TMP"] == Path.Combine(Path.GetFullPath(state), "tmp"), string.Join(" ", seen?.ArgumentList ?? []) + " / " + string.Join(",", seen?.Environment.Keys ?? []));
        Check(Directory.Exists(Path.Combine(state, "tmp")) && File.Exists(Path.Combine(state, TailnetNode.NodeNameFile)), "the state folder was not made");
        // Replies are matched by id, whatever order they come in; a helper's id 0 (a request it could not read) answers
        // nobody.
        var path = node.PathAsync("messagelink-server", "nAbC123CNTRL");
        var peers = node.PeersAsync();
        var failing = node.LoginAsync();
        await Until(() =>
        {
            node.Take("{\"id\":0,\"error\":\"bad_request\"}");
            node.Take("{\"id\":2,\"result\":[{\"name\":\"messagelink-server\",\"dns\":\"messagelink-server.example.ts.net\",\"address\":\"100.64.0.9\",\"id\":\"nAbC123CNTRL\",\"online\":true,\"mine\":true,\"tagged\":false,\"os\":\"linux\"}]}");
            node.Take("{\"id\":1,\"result\":\"relayed\"}");
            node.Take("{\"id\":3,\"error\":\"timeout\"}");
            return path.IsCompleted && peers.IsCompleted && failing.IsCompleted;
        }, "the replies");
        Check(await path == "relayed" && (await peers) is [{ Name: "messagelink-server", Id: "nAbC123CNTRL", Online: true, Mine: true, Os: "linux" }], "a reply went to the wrong call");
        Check(await Catch(() => failing) is TailnetCallException { Word: "timeout" }, "an error reply");
        var clock = Stopwatch.StartNew();
        await node.StopAsync();
        Check(clock.Elapsed < TailnetNode.StopWait + TimeSpan.FromSeconds(1) && node.Phase == TailnetPhase.Off && node.DoorPort is null && node.Status is null, "the stop");
        Check(await Catch(() => node.PeersAsync()) is TailnetCallException { Word: "not_running" }, "a stopped node answered");
        Check(lines.Count("^tailnet start$") == 1 && lines.Count("^tailnet door port_ok$") == 1 && lines.Count("^tailnet state=NeedsLogin$") == 1 && lines.Count("^tailnet state=Running$") == 1
            && lines.Count("^tailnet stopped code=0 unreadable_lines=") == 1, lines.ToString());
        // The sign-in page, the account, the names, the addresses and the devices are never in the log, nor anything
        // the helper said outside its form.
        foreach (var secret in new[] { "login.tailscale.com", "owner@example.com", "messagelink-laptop", "messagelink-server", "100.", "nAbC123CNTRL", "linux" })
            Check(!lines.All().Any(line => line.Contains(secret, StringComparison.Ordinal)), "the log says " + secret);
        Console.WriteLine("PASS tailnet-helper.exe is started with its state folder and name, its pipes and only SystemRoot and its own TMP; its door, status and replies (matched by id, in any order) are read, and the log says only fixed words: never the sign-in page, the account, a name, an address or a device");

        // Status as the screen reads it.
        Check(TailnetNode.PhaseOf(false, false, null) == TailnetPhase.Off && TailnetNode.PhaseOf(true, false, null) == TailnetPhase.Starting
            && TailnetNode.PhaseOf(true, true, null) == TailnetPhase.CouldNotStart
            && TailnetNode.PhaseOf(true, false, Status("NeedsLogin")) == TailnetPhase.NeedsLogin && TailnetNode.PhaseOf(true, false, Status("NeedsMachineAuth")) == TailnetPhase.NeedsApproval
            && TailnetNode.PhaseOf(true, false, Status("Running", "unsigned")) == TailnetPhase.Locked && TailnetNode.PhaseOf(true, false, Status("Running")) == TailnetPhase.Running
            && TailnetNode.PhaseOf(true, false, Status("Starting")) == TailnetPhase.Starting && TailnetNode.PhaseOf(true, false, Status("Stopped")) == TailnetPhase.Starting);
        Check(Status("NeedsLogin", login: "https://login.tailscale.com/a/1").SignInPage is not null && Status("NeedsLogin", login: "http://login.tailscale.com/a/1").SignInPage is null
            && Status("NeedsLogin", login: "https://tailscale.com.example.net/a/1").SignInPage is null && Status("NeedsLogin", login: "file:///c:/x").SignInPage is null,
            "a sign-in page that is not Tailscale's would open");
        Console.WriteLine("PASS The node's phase follows Tailscale's state (sign in, approval, Tailnet Lock, running), and only Tailscale's own https sign-in page is ever opened");
    }

    private static TailnetStatus Status(string state, string tailnetLock = "off", string? login = null) =>
        TailnetStatus.Parse(JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, string?> { ["state"] = state, ["lock"] = tailnetLock, ["login"] = login })).RootElement)!;

    private static async Task RestartsAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var scratch = new Scratch();
        var helper = Helper(scratch);
        var wait = TailnetNode.FirstWait;
        try
        {
            TailnetNode.FirstWait = TimeSpan.FromMilliseconds(30);
            var lines = new Lines();
            var starts = 0;
            var node = new TailnetNode(helper, Path.Combine(scratch.Root, "Tailnet"), lines.Add, info => { Interlocked.Increment(ref starts); return Stand(info, "exit 7"); });
            node.Start();
            await Until(() => Volatile.Read(ref starts) >= 3, "the helper started again");
            await node.StopAsync();
            Check(lines.Count("^tailnet exited code=7 restart_s=1$") >= 2 && lines.Count("^tailnet start$") >= 3 && node.Phase == TailnetPhase.Off, lines.ToString());
            // Spaced, doubling: 30, 60, 120 ms... never a tight loop.
            var counted = Volatile.Read(ref starts);
            // Fixed: nothing signals that the code under test decided to do nothing.
            await Task.Delay(150);
            Check(Volatile.Read(ref starts) == counted, "a stopped node started again");
            // A missing helper is said once and not tried again.
            var missingLines = new Lines();
            var missing = new TailnetNode(Path.Combine(scratch.Root, "none.exe"), Path.Combine(scratch.Root, "Tailnet"), missingLines.Add, _ => throw new InvalidOperationException("started"));
            missing.Start();
            await Until(() => missing.Phase == TailnetPhase.CouldNotStart, "a missing helper");
            Check(!missing.Enabled && !missing.Unreadable && missingLines.All() is ["tailnet start failed reason=no_helper"], missingLines.ToString());
            Console.WriteLine("PASS A helper that ends by itself is started again after a doubling wait, a stopped one never, and a missing helper is said once with no retry");
        }
        finally { TailnetNode.FirstWait = wait; }
    }

    private static async Task SignOutAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var scratch = new Scratch();
        var helper = Helper(scratch);
        var state = Path.Combine(scratch.Root, "Tailnet");
        var outside = Path.Combine(scratch.Root, "Outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "kept");
        void Identity()
        {
            Directory.CreateDirectory(Path.Combine(state, "logs"));
            File.WriteAllText(Path.Combine(state, TailnetNode.StateFile), "sealed");
            File.WriteAllText(Path.Combine(state, "logs", "x.log"), "");
            try { Directory.CreateSymbolicLink(Path.Combine(state, "link"), outside); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        // Signed out by Tailscale (exit 3 that nobody here asked for): its state goes and it is not started again.
        Identity();
        Check(TailnetNode.HasIdentity(state));
        var lines = new Lines();
        var starts = 0;
        var node = new TailnetNode(helper, state, lines.Add, info => { Interlocked.Increment(ref starts); return Stand(info, "exit 3"); });
        node.Start();
        await Until(() => lines.Count("^tailnet signed out from=tailscale$") == 1, "the sign-out");
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(100);
        Check(Volatile.Read(ref starts) == 1 && !Directory.Exists(state) && File.Exists(Path.Combine(outside, "keep.txt")) && node.Phase == TailnetPhase.Off && !node.Enabled,
            "a signed-out node: " + lines);
        // Use another account: the helper is asked (a "logout" request), ends with 3, its state goes, and it starts
        // again at once with none.
        Identity();
        lines = new Lines();
        starts = 0;
        // Each run reads its secret, says where its door is, reads one request (the logout) and ends as a signed-out
        // helper does. The door's line says the secret was read: set /p takes one line from what is in the pipe and
        // drops the rest, so the request must come after it.
        var door = Path.Combine(scratch.Root, "door.txt");
        File.WriteAllText(door, "{\"event\":\"door\",\"port\":51029}" + Environment.NewLine);
        var asked = new TailnetNode(helper, state, lines.Add, info => { Interlocked.Increment(ref starts); return Stand(info, "set /p S=& type " + door + "& set /p L=& exit 3", delayed: true); });
        asked.Start();
        await Until(() => asked.DoorPort is not null, "the helper running");
        var firstDoor = asked.Door;
        Check(firstDoor is { Port: 51029 } d1 && d1.Secret.SequenceEqual(asked.Secret), "the door's port and secret were not read together");
        await Within(asked.SignOutAsync(again: true));
        await Until(() => lines.Count("^tailnet start$") == 2 && asked.DoorPort is not null, "started again after the sign-out");
        Check(lines.Count("^tailnet signed out from=settings$") == 1 && lines.Count("^tailnet sign_out reply=not_running$") == 1 && !TailnetNode.HasIdentity(state) && asked.Enabled
            && File.Exists(Path.Combine(outside, "keep.txt")), lines.ToString());
        // Each helper gets its own door secret.
        Check(asked.Door is { } d2 && !d2.Secret.SequenceEqual(firstDoor!.Value.Secret), "a new helper was given the last one's door secret");
        // Sign out: the same, and it stays off.
        await Within(asked.SignOutAsync(again: false));
        await Until(() => asked.Phase == TailnetPhase.Off, "signed out and off");
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(100);
        Check(Volatile.Read(ref starts) == 2 && !asked.Enabled, "a signed-out node started again: " + lines);
        await asked.StopAsync();
        Console.WriteLine("PASS Exit 3 removes the node's state (a link in it unlinked, never followed) and nothing starts it again; Use another account signs out and starts anew at once, its new helper with its own door secret; Sign out stays off");

        var wait = TailnetNode.FirstWait;
        try
        {
            TailnetNode.FirstWait = TimeSpan.FromMilliseconds(20);
            // A helper that ends any other way once a sign-out was asked (killed after its logout went unanswered, or
            // crashed): still a sign-out, never a restart on the identity the person asked to leave.
            Identity();
            lines = new Lines();
            starts = 0;
            var crashing = new TailnetNode(helper, state, lines.Add, info => { Interlocked.Increment(ref starts); return Stand(info, "set /p S=& type " + door + "& set /p L=& exit 9", delayed: true); });
            crashing.Start();
            await Until(() => crashing.DoorPort is not null, "the crashing helper running");
            await Within(crashing.SignOutAsync(again: false));
            await Until(() => crashing.Phase == TailnetPhase.Off, "a crash during the sign-out");
            // Fixed: nothing signals that the code under test decided to do nothing.
            await Task.Delay(100);
            Check(Volatile.Read(ref starts) == 1 && !TailnetNode.HasIdentity(state) && lines.Count("^tailnet signed out from=settings code=9$") == 1 && lines.Count("restart_s=") == 0,
                "a helper that crashed while signing out came back: " + lines);
            // A later exit 3 is Tailscale's, not a stale sign-out from here.
            lines = new Lines();
            var later = new TailnetNode(helper, state, lines.Add, info => { Interlocked.Increment(ref starts); return Stand(info, "exit 3"); });
            // Sign in pressed in the moment a supervisor that just ended has said so but not yet returned: the node
            // starts, never stuck at Starting with no helper.
            var restarted = 0;
            later.Changed += () =>
            {
                if (lines.Count("^tailnet signed out from=tailscale$") == 1 && Interlocked.Exchange(ref restarted, 1) == 0) later.Start();
            };
            starts = 0;
            later.Start();
            await Until(() => Volatile.Read(ref starts) == 2 && lines.Count("^tailnet signed out from=tailscale$") == 2, "a start in the supervisor's last moment");
            await Until(() => later.Phase == TailnetPhase.Off, "the second run off");
            Check(lines.Count("from=settings") == 0, lines.ToString());
            await later.StopAsync();
            Console.WriteLine("PASS Once a sign-out is asked, a helper that crashes or is killed still counts as signed out and is never started again on the old identity; a start in a supervisor's last moment is never lost");
        }
        finally { TailnetNode.FirstWait = wait; }

        // Sign out for good also forgets where the saved server answers on Tailscale, so the next launch doesn't start
        // the node and ask Tailscale for a new sign-in.
        var protector = new Xor();
        var store = new SavedServerStore(scratch.Root, protector);
        var route = new TailnetRoute("messagelink-server", "nAbC123CNTRL", 8787);
        await store.StoreAsync(new SavedServer(NetworkEndpoint.SocketUri("wss://home.example:8787")!, NetworkEndpoint.ParseFingerprint(Pin)!, route));
        var empty = Path.Combine(scratch.Root, "NoIdentity");
        Check(PcTailnet.WantedAtLaunch(RemoteSettings.Resolve(_ => null, () => store.Read()), empty), "a saved route did not start the node");
        var forgetLines = new Lines();
        await PcTailnet.ForgetRouteAsync(store, forgetLines.Add);
        Check(await store.ReadAsync() is { Tailnet: null } left && left.Socket.Host == "home.example" && !PcTailnet.WantedAtLaunch(RemoteSettings.Resolve(_ => null, () => store.Read()), empty)
            && forgetLines.All().Length == 0, "a sign-out kept the route: " + forgetLines);
        Console.WriteLine("PASS Signing out for good forgets the saved server's Tailscale route (the server stays), so the next launch doesn't start Tailscale again");
    }

    private static async Task UnreadableAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var scratch = new Scratch();
        var helper = Helper(scratch);
        var wait = TailnetNode.FirstWait;
        try
        {
            TailnetNode.FirstWait = TimeSpan.FromMilliseconds(10);
            var lines = new Lines();
            var starts = 0;
            var node = new TailnetNode(helper, Path.Combine(scratch.Root, "Tailnet"), lines.Add, info => { Interlocked.Increment(ref starts); return Stand(info, "exit 4"); });
            node.Start();
            await Until(() => node.Phase == TailnetPhase.CouldNotStart, "an unreadable state");
            // Fixed: nothing signals that the code under test decided to do nothing.
            await Task.Delay(100);
            Check(Volatile.Read(ref starts) == 1 && node.Unreadable && !node.Enabled && lines.Count("^tailnet exited code=4 reason=unreadable$") == 1, lines.ToString());
            Console.WriteLine("PASS A sealed state this Windows user can't read (exit 4) is said once and never retried; the screen says Tailscale couldn't start");
        }
        finally { TailnetNode.FirstWait = wait; }
    }

    // ---- Finding the server ----

    private static X509Certificate2 Certificate(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        // Through PKCS#12, so SChannel can use the key on the server side.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    // A TLS server on 127.0.0.1 that finishes the handshake and counts what any client writes after it.
    private sealed class Tls : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private int handshakes, bytesAfter;
        public int Handshakes => Volatile.Read(ref handshakes);
        public int BytesAfter => Volatile.Read(ref bytesAfter);
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public Tls(X509Certificate2 certificate)
        {
            listener.Start();
            _ = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    Socket socket;
                    try { socket = await listener.AcceptSocketAsync(stop.Token); }
                    catch (Exception) { return; }
                    _ = Task.Run(async () =>
                    {
                        using var ssl = new SslStream(new NetworkStream(socket, true));
                        try
                        {
                            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, stop.Token);
                            Interlocked.Increment(ref handshakes);
                            var buffer = new byte[256];
                            int read;
                            while ((read = await ssl.ReadAsync(buffer, stop.Token)) > 0) Interlocked.Add(ref bytesAfter, read);
                        }
                        catch (Exception) { }
                    });
                }
            });
        }

        public ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            return ValueTask.CompletedTask;
        }
    }

    // The door, stood in for: the secret, a length byte and the target, then one answer byte and, on Open, the bytes
    // passed on to a port on 127.0.0.1.
    private sealed class Door : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        public byte[] Secret { get; } = RandomNumberGenerator.GetBytes(TailnetDial.SecretLength);
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public System.Collections.Concurrent.ConcurrentQueue<string> Targets { get; } = new();
        public Func<string, (TailnetAnswer Answer, int Port)> Decide { get; set; } = _ => (TailnetAnswer.NoDevice, 0);

        public Door()
        {
            listener.Start();
            _ = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    Socket socket;
                    try { socket = await listener.AcceptSocketAsync(stop.Token); }
                    catch (Exception) { return; }
                    _ = Task.Run(() => PassAsync(socket));
                }
            });
        }

        private async Task PassAsync(Socket socket)
        {
            try
            {
                using var near = new NetworkStream(socket, true);
                var head = new byte[TailnetDial.SecretLength + 1];
                await near.ReadExactlyAsync(head, stop.Token);
                if (!CryptographicOperations.FixedTimeEquals(head.AsSpan(0, TailnetDial.SecretLength), Secret)) return;
                var target = new byte[head[^1]];
                await near.ReadExactlyAsync(target, stop.Token);
                var text = Encoding.ASCII.GetString(target);
                Targets.Enqueue(text);
                var (answer, port) = Decide(text);
                if (answer != TailnetAnswer.Open)
                {
                    await near.WriteAsync(new[] { (byte)answer }, stop.Token);
                    return;
                }
                using var farSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await farSocket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), stop.Token);
                using var far = new NetworkStream(farSocket, true);
                await near.WriteAsync(new[] { (byte)TailnetAnswer.Open }, stop.Token);
                var up = near.CopyToAsync(far, stop.Token);
                var down = far.CopyToAsync(near, stop.Token);
                await Task.WhenAny(up, down);
            }
            catch (Exception) { }
        }

        public ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            return ValueTask.CompletedTask;
        }
    }

    private static TailnetPeer Peer(string name, string id, bool online = true, bool mine = false) => new(name, name + ".example.ts.net", "100.64.0.1", id, online, mine, false, "linux");

    private static async Task FinderAsync()
    {
        // Online devices only, with an id and a name the door takes; named like a server first, then this account's
        // own, then the rest, in the order listed; at most 24.
        var peers = new[]
        {
            Peer("anna-phone", "n1", mine: true), Peer("living-room-tv", "n2"), Peer("messagelink-server", "n3"), Peer("offline-server", "n4", online: false),
            Peer("nas", "n5", mine: true), Peer("bad/name", "n6"), Peer("noid", ""), Peer("backup-server", "n7", mine: true),
        };
        Check(TailnetFinder.Candidates(peers).Select(peer => peer.Name).SequenceEqual(["messagelink-server", "backup-server", "anna-phone", "nas", "living-room-tv"]),
            string.Join(",", TailnetFinder.Candidates(peers).Select(peer => peer.Name)));
        Check(TailnetFinder.Candidates(Enumerable.Range(0, 40).Select(index => Peer("device-" + index, "n" + index))).Count == TailnetFinder.MostCandidates);
        Check(TailnetFinder.Ports(9876, 8788).SequenceEqual([9876, 8788, 8787]) && TailnetFinder.Ports(null, 8787).SequenceEqual([8787]) && TailnetFinder.Ports(8787, 443).SequenceEqual([8787, 443]));

        // Through a stand-in door: the server shows the pinned certificate on one device and port, another device shows
        // another; only the handshake is made.
        await using var right = new Tls(Certificate("server"));
        await using var wrong = new Tls(Certificate("other"));
        await using var door = new Door();
        var pin = NetworkEndpoint.ParseFingerprint(Convert.ToHexStringLower(SHA256.HashData(Certificate("unused").RawData)))!;
        var rightPin = await PinOfAsync(right.Port);
        door.Decide = target => target switch
        {
            "backup-server/n7:8788" => (TailnetAnswer.Open, right.Port),
            _ when target.StartsWith("messagelink-server/", StringComparison.Ordinal) => (TailnetAnswer.Open, wrong.Port),
            _ => (TailnetAnswer.NoConnection, 0),
        };
        var lines = new Lines();
        var (route, tried) = await Within(TailnetFinder.FindAsync(peers, TailnetFinder.Ports(null, 8788), "home.example", rightPin,
            (target, ct) => TailnetDial.OpenAsync(door.Port, door.Secret, target, ct), lines.Add, CancellationToken.None));
        Check(route == new TailnetRoute("backup-server", "n7", 8788) && tried >= 3, $"{route} tried={tried}");
        Check(door.Targets.Contains("messagelink-server/n3:8788"), string.Join(",", door.Targets));
        await Until(() => right.Handshakes >= 1, "the server's handshake");
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(50);
        Check(right.BytesAfter == 0 && wrong.BytesAfter == 0, "something was written after the handshake");
        Check(lines.Count($"^tailnet find outcome=found tried={tried} ms=\\d+$") == 1 && !lines.All().Any(line => line.Contains("server", StringComparison.Ordinal) && !line.StartsWith("tailnet find", StringComparison.Ordinal)), lines.ToString());
        Check(!lines.All().Any(line => line.Contains("backup", StringComparison.Ordinal) || line.Contains("n7", StringComparison.Ordinal)), "the log names a device");
        // Nobody with the pin: none, every candidate asked on each port.
        var none = new Lines();
        var (missing, all) = await Within(TailnetFinder.FindAsync(peers, [8788], "home.example", pin, (target, ct) => TailnetDial.OpenAsync(door.Port, door.Secret, target, ct), none.Add,
            CancellationToken.None));
        Check(missing is null && all == 5 && none.Count("^tailnet find outcome=none tried=5 ms=\\d+$") == 1, none.ToString());
        Console.WriteLine("PASS The finder asks online devices named like a server first, then this account's own, then the rest (at most 24), on the saved, home and default ports, through the door with a TLS handshake alone, and keeps the first that shows the pin; its log names no device");
    }

    private static async Task<byte[]> PinOfAsync(int port)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        await using var ssl = new SslStream(client.GetStream(), false);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "server", RemoteCertificateValidationCallback = (_, _, _, _) => true });
        return ssl.RemoteCertificate!.GetCertHash(HashAlgorithmName.SHA256);
    }

    // ---- The routes ----

    private sealed class FakeNode(bool enabled, int? port, byte[] secret) : ITailnetDoor
    {
        public bool Enabled => enabled;
        public (int Port, byte[] Secret)? Door => port is { } open ? (open, secret) : null;
    }

    private static async Task DialerAsync()
    {
        var home = new Uri("wss://server.lan:8787/v1/socket");
        var route = new TailnetRoute("messagelink-server", "n3", 9876);
        var secret = RandomNumberGenerator.GetBytes(32);
        var up = new FakeNode(true, 1, secret);
        // A plain connection unless there is a Tailscale route to take: an enabled node and a known route, or an
        // address only Tailscale reaches.
        Check(RemoteServer.DialerFor(home, null, null, null) is null && RemoteServer.DialerFor(home, route, null, null) is null
            && RemoteServer.DialerFor(home, route, new FakeNode(false, 1, secret), null) is null && RemoteServer.DialerFor(home, null, up, null) is null, "a dialer with no Tailscale route");
        Check(RemoteServer.DialerFor(home, route, up, null) is { Routes: [{ Kind: "home" }, { Kind: "tailnet" }] }, "an enabled node with a route");
        // An address only Tailscale reaches is never "home": its direct route is a Tailscale app's on this PC.
        foreach (var host in new[] { "messagelink-server.example.ts.net", "MESSAGELINK-SERVER.EXAMPLE.TS.NET.", "100.64.0.1", "100.127.255.254", "[fd7a:115c:a1e0::1]" })
            Check(MessageLink.Core.Services.TailnetAddresses.IsTailnetHost(host) && RemoteServer.DialerFor(new Uri($"wss://{host.TrimEnd('.')}:8787/v1/socket"), null, null, null)
                is { Routes: [{ Kind: RemoteServer.RouteTailscaleApp }, { Kind: RemoteServer.RouteTailnet }] }, host);
        foreach (var host in new[] { "server.lan", "100.63.255.255", "100.128.0.1", "192.168.1.20", "[fd7a:115c:a1e1::1]", "ts.net.example.com", "" })
            Check(!MessageLink.Core.Services.TailnetAddresses.IsTailnetHost(host), "took " + host);

        // An address only Tailscale reaches, with no node running: its Tailscale route fails at once with the door off.
        var lines = new Lines();
        var offline = RemoteServer.DialerFor(new Uri("wss://100.64.0.1:8787/v1/socket"), null, null, lines.Add)!;
        var failure = await Catch(() => offline.Routes[1].Connect(CancellationToken.None));
        Check(failure is TailnetDoorException { Answer: TailnetAnswer.Off }, failure?.ToString());

        // Away from home: the home address refuses, and the server answers through the node's door at the saved route's
        // name, id and port; the pin is the trust.
        await using var server = new Tls(Certificate("server"));
        await using var door = new Door();
        var pin = await PinOfAsync(server.Port);
        door.Decide = target => target == "messagelink-server/n3:9876" ? (TailnetAnswer.Open, server.Port) : (TailnetAnswer.NoDevice, 0);
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var closedPort = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var away = RemoteServer.DialerFor(new Uri($"wss://127.0.0.1:{closedPort}/v1/socket"), route, new FakeNode(true, door.Port, door.Secret), lines.Add)!;
        away.HeadStart = TimeSpan.FromMilliseconds(50);
        Check(await Within(away.ProbeAsync("127.0.0.1", pin, CancellationToken.None)) && away.LastRoute == "tailnet" && door.Targets.Contains("messagelink-server/n3:9876"),
            "the server was not reached through the door: " + lines);
        Check(!lines.All().Any(line => line.Contains("messagelink", StringComparison.Ordinal) || line.Contains("127.0.0.1", StringComparison.Ordinal)), "a route's log names a device");

        // The run's routes are rebuilt only when they change, so the route that won last goes first again.
        var dialing = RemoteServer.Dialing(new RemoteSettings(new Uri("wss://messagelink-server.example.ts.net:8787/v1/socket"), NetworkEndpoint.ParseFingerprint(Pin), null), _ => { });
        Check(dialing() is { } first && ReferenceEquals(first, dialing()), "the routes were rebuilt with nothing changed");
        // ...until the network changes: then the given order (home first) holds again, so a laptop back home is not
        // kept on Tailscale by its head start.
        var kept = dialing()!;
        kept.Preferred = RemoteServer.RouteTailnet;
        Check(ReferenceEquals(dialing(), kept) && kept.Preferred == RemoteServer.RouteTailnet, "the preference went with nothing changed");
        RemoteServer.NetworkMoved();
        Check(ReferenceEquals(dialing(), kept) && kept.Preferred is null, "a network change kept the route that won away from home first");
        Check(RemoteServer.Dialing(new RemoteSettings(home, NetworkEndpoint.ParseFingerprint(Pin), null, route), _ => { })() is null, "routes without a node running here");
        Console.WriteLine("PASS The dialer has a Tailscale route only for an enabled node and a known route, or an address only Tailscale reaches (where a node that isn't running is the door off, and the direct route is a Tailscale app's, never home); away from home the server is reached through the door at its name, id and port with the pin as the trust; a run's routes are kept while they stay the same, and a network change drops the route that won last");
    }

    // ---- The card ----

    private static void Card()
    {
        // "At home" only when the home address won a choice of routes: a plain connection is just connected, and a
        // Tailscale name reached by a Tailscale app is through Tailscale.
        Check(TailnetCard.ConnectionWords(false, "tailnet", "direct") == ServerWords.TailscaleNotConnected && TailnetCard.ConnectionWords(true, null, null) == ServerWords.StateConnected
            && TailnetCard.ConnectionWords(true, "home", "direct") == ServerWords.TailscaleAtHome && TailnetCard.ConnectionWords(true, "tailnet", "direct") == ServerWords.TailscaleDirect
            && TailnetCard.ConnectionWords(true, "tailnet", "relayed") == ServerWords.TailscaleRelayed && TailnetCard.ConnectionWords(true, "tailnet", null) == ServerWords.ConnectedThroughTailscale
            && TailnetCard.ConnectionWords(true, RemoteServer.RouteTailscaleApp, "relayed") == ServerWords.ConnectedThroughTailscale);
        var up = ServerConnectionState.ConnectedAt(ProtocolVersion.Current);
        Check(TailnetCard.StateWords(up, "tailnet") == "Connected through Tailscale" && TailnetCard.StateWords(up, "home") == "Connected at home"
            && TailnetCard.StateWords(up, RemoteServer.RouteTailscaleApp) == "Connected through Tailscale"
            && TailnetCard.StateWords(up, null) == ServerWords.StateConnected);
        // Not connected, why: connecting at first, an update, signing in again (a token or a certificate turned away), or a server out of reach.
        Check(TailnetCard.StateWords(ServerConnectionState.Connecting, "tailnet") == ServerWords.StateConnecting
            && TailnetCard.StateWords(ServerConnectionState.RefusedFor(ServerRefusal.ServerOutdated), null) == ServerWords.StateNeedsUpdate
            && TailnetCard.StateWords(ServerConnectionState.RefusedFor(ServerRefusal.DeviceToken), null) == ServerWords.StateSignInAgain
            && TailnetCard.StateWords(ServerConnectionState.RefusedFor(ServerRefusal.Certificate), null) == ServerWords.StateSetUpAgain
            && TailnetCard.StateWords(ServerConnectionState.RefusedFor(ServerRefusal.AppOutdated), null) == ServerWords.StateUpdateApp
            && TailnetCard.StateWords(ServerConnectionState.WaitingToRetry, "home") == ServerWords.StateUnreachable);
        Check(TailnetCard.RowWords(ServerConnectionState.RefusedFor(ServerRefusal.ServerOutdated), null, null, TailnetPhase.NeedsLogin, TailnetFind.Found) == ServerWords.RowNeedsUpdate
            && TailnetCard.RowWords(ServerConnectionState.RefusedFor(ServerRefusal.DeviceToken), null, null, TailnetPhase.Off, TailnetFind.Found) == ServerWords.RowServerSignInAgain
            && TailnetCard.RowWords(ServerConnectionState.WaitingToRetry, null, null, TailnetPhase.Off, TailnetFind.Found) == ServerWords.RowUnreachable
            && TailnetCard.RowWords(ServerConnectionState.WaitingToRetry, null, null, TailnetPhase.NeedsLogin, TailnetFind.Found) == ServerWords.RowSignInAgain
            && TailnetCard.RowWords(ServerConnectionState.Connecting, null, null, TailnetPhase.Off, TailnetFind.Found) == ServerWords.StateConnecting);
        // The window's notice: none while connected or connecting; otherwise what to do.
        Check(ServerWords.BannerFor(up) is null && ServerWords.BannerFor(ServerConnectionState.Connecting) is null
            && ServerWords.BannerFor(ServerConnectionState.WaitingToRetry) == ServerWords.BannerUnreachable
            && ServerWords.BannerFor(ServerConnectionState.RefusedFor(ServerRefusal.ServerOutdated)) == ServerWords.BannerNeedsUpdate
            && ServerWords.BannerFor(ServerConnectionState.RefusedFor(ServerRefusal.Certificate)) == ServerWords.BannerSetUpAgain
            && ServerWords.BannerFor(ServerConnectionState.RefusedFor(ServerRefusal.AppOutdated)) == ServerWords.BannerUpdateApp
            && ServerWords.BannerFor(ServerConnectionState.RefusedFor(ServerRefusal.DeviceToken)) == ServerWords.BannerSignInAgain);
        // Each state says the same thing in all three places: one decision (ServerWords.NotConnected), each state its own words.
        var downs = new[] { ServerConnectionState.WaitingToRetry, ServerConnectionState.RefusedFor(ServerRefusal.ServerOutdated), ServerConnectionState.RefusedFor(ServerRefusal.AppOutdated),
            ServerConnectionState.RefusedFor(ServerRefusal.DeviceToken), ServerConnectionState.RefusedFor(ServerRefusal.Certificate) };
        Check(downs.Select(state => TailnetCard.StateWords(state, null)).Distinct().Count() == downs.Length
            && downs.All(state => TailnetCard.RowWords(state, null, null, TailnetPhase.Off, TailnetFind.Found) == "Not connected · " + TailnetCard.StateWords(state, null)), "the row and the screen disagree");
        // Connections' state line: the network that carries the connection, only the relay named of Tailscale's two
        // paths, and what the node waits for when not connected; a node that is off or starting, or running with the
        // server found, adds nothing.
        Check(TailnetCard.RowWords(up, null, null, TailnetPhase.Off, TailnetFind.Idle) == "Connected · Local network"
            && TailnetCard.RowWords(up, RemoteServer.RouteHome, "relayed", TailnetPhase.Running, TailnetFind.Found) == ServerWords.RowLocalNetwork
            && TailnetCard.RowWords(up, RemoteServer.RouteTailnet, "direct", TailnetPhase.Running, TailnetFind.Found) == "Connected · Tailscale"
            && TailnetCard.RowWords(up, RemoteServer.RouteTailnet, null, TailnetPhase.Running, TailnetFind.Found) == ServerWords.RowTailscale
            && TailnetCard.RowWords(up, RemoteServer.RouteTailnet, "relayed", TailnetPhase.Running, TailnetFind.Found) == "Connected · Tailscale relay"
            && TailnetCard.RowWords(up, RemoteServer.RouteTailscaleApp, "relayed", TailnetPhase.Off, TailnetFind.Idle) == ServerWords.RowTailscale, "the connected words");
        Check(TailnetCard.RowWords(ServerConnectionState.WaitingToRetry, null, null, TailnetPhase.Off, TailnetFind.Idle) == ServerWords.RowUnreachable
            && TailnetCard.RowWords(ServerConnectionState.WaitingToRetry, null, null, TailnetPhase.Starting, TailnetFind.Idle) == ServerWords.RowUnreachable
            && TailnetCard.RowWords(ServerConnectionState.WaitingToRetry, null, null, TailnetPhase.NeedsLogin, TailnetFind.Idle) == "Not connected · Sign in to Tailscale"
            && TailnetCard.RowWords(ServerConnectionState.WaitingToRetry, null, null, TailnetPhase.NeedsApproval, TailnetFind.Idle) == ServerWords.RowApprove
            && TailnetCard.RowWords(ServerConnectionState.WaitingToRetry, null, null, TailnetPhase.Locked, TailnetFind.Idle) == ServerWords.RowSignForLock
            && TailnetCard.RowWords(ServerConnectionState.WaitingToRetry, null, null, TailnetPhase.Running, TailnetFind.NotFound) == ServerWords.RowServerNotOnTailscale
            && TailnetCard.RowWords(ServerConnectionState.WaitingToRetry, null, null, TailnetPhase.Running, TailnetFind.Found) == ServerWords.RowUnreachable, "the not-connected words");
        // "Reach your server from anywhere" shows only until Tailscale is set up, and never once hidden, where it isn't
        // allowed, or for a server a Tailscale app reaches.
        Check(TailnetCard.AnywhereOffered(false, true, null, false, null) && TailnetCard.AnywhereOffered(false, true, TailnetPhase.Off, true, RemoteServer.RouteHome)
            && !TailnetCard.AnywhereOffered(true, true, null, false, null) && !TailnetCard.AnywhereOffered(false, false, null, false, null)
            && !TailnetCard.AnywhereOffered(false, true, null, true, null) && !TailnetCard.AnywhereOffered(false, true, TailnetPhase.NeedsLogin, false, null)
            && !TailnetCard.AnywhereOffered(false, true, TailnetPhase.Running, true, RemoteServer.RouteHome)
            && !TailnetCard.AnywhereOffered(false, true, null, false, RemoteServer.RouteTailscaleApp), "when the anywhere row shows");
        // A request to join that went through this PC's node can't open the server's page here, and doesn't say it is
        // open.
        Check(!ServerWords.WaitingBodyTailscale.Contains("browser", StringComparison.Ordinal) && ServerWords.All().Contains(ServerWords.WaitingBodyTailscale)
            && new JoinResult(JoinOutcome.NotHome).Sentence.Contains("or through Tailscale", StringComparison.Ordinal), "the join words through Tailscale");
        var running = new TailnetStatus("Running", null, "owner@example.com", "messagelink-laptop", "100.101.102.103", "off", null, "2027-05-01T10:00:00Z");
        var card = new TailnetCard(TailnetPhase.Running, running, true, TailnetFind.Idle, null, "Owner@Example.com", ServerWords.TailscaleAtHome, false);
        Check(card.OtherAccount is null && (card with { ServerAccount = "other@example.com" }).OtherAccount == "This PC is signed in to Tailscale as owner@example.com; your server belongs to other@example.com.");
        var culture = System.Globalization.CultureInfo.GetCultureInfo("en-GB");
        Check(card.StaySignedIn(culture) == "Tailscale signs this PC out on " + new DateTimeOffset(2027, 5, 1, 10, 0, 0, TimeSpan.Zero).ToLocalTime().ToString("D", culture) + "."
            && card.MachinePage == new Uri("https://login.tailscale.com/admin/machines/100.101.102.103"), card.StaySignedIn(culture));
        Check((card with { Status = running with { KeyExpiry = "off" } }).StaySignedIn(culture) == "Yes. Key expiry is off" && (card with { Status = running with { KeyExpiry = null } }).StaySignedIn(culture) is null);
        Check(new TailnetCard(TailnetPhase.Locked, running with { Lock = "unsigned", NodeKey = "nodekey:abc" }, true, TailnetFind.Idle, null, null, "", false).LockCommand == "tailscale lock sign nodekey:abc"
            && card.LockCommand is null);
        Check(TailnetCard.Off(false) is { Phase: TailnetPhase.Off, ServerSaved: false });
        // The setup pages' Tailscale step: on a PC that uses a server elsewhere, until it is signed in with key expiry
        // off; each state says what is left.
        Check(TailnetCard.SetupStepOffered(true, true, null, null, null) && TailnetCard.SetupStepOffered(true, true, RemoteServer.RouteHome, TailnetPhase.Running, "2027-05-01T10:00:00Z")
            && TailnetCard.SetupStepOffered(true, true, RemoteServer.RouteTailnet, TailnetPhase.NeedsLogin, "off")
            && !TailnetCard.SetupStepOffered(false, true, null, null, null) && !TailnetCard.SetupStepOffered(true, false, null, null, null)
            && !TailnetCard.SetupStepOffered(true, true, RemoteServer.RouteTailscaleApp, null, null) && !TailnetCard.SetupStepOffered(true, true, RemoteServer.RouteTailnet, TailnetPhase.Running, "off"),
            "when the setup pages have a Tailscale step");
        Check(TailnetCard.Off(true).SetupStep == AnywhereStep.SignIn && card.SetupStep == AnywhereStep.KeepSignedIn
            && (card with { Status = running with { KeyExpiry = "off" } }).SetupStep == AnywhereStep.Done
            && (card with { Status = running with { KeyExpiry = null } }).SetupStep == AnywhereStep.SignedIn
            && (card with { Status = running with { Address = null } }).SetupStep == AnywhereStep.SignedIn
            && (card with { Phase = TailnetPhase.Starting }).SetupStep == AnywhereStep.Starting
            && (card with { Phase = TailnetPhase.NeedsLogin, Status = running with { LoginUrl = null } }).SetupStep == AnywhereStep.SignIn
            && (card with { Phase = TailnetPhase.NeedsLogin, Status = running with { LoginUrl = "https://login.tailscale.com/a/abc" } }).SetupStep == AnywhereStep.FinishSignIn
            && (card with { Phase = TailnetPhase.NeedsApproval }).SetupStep == AnywhereStep.Approve && (card with { Phase = TailnetPhase.Locked }).SetupStep == AnywhereStep.Lock
            && (card with { Phase = TailnetPhase.CouldNotStart }).SetupStep == AnywhereStep.CouldNotStart, "the setup step's states");
        // Where key expiry is in Tailscale's admin console, in its own words, on the Server screen, the setup step and
        // the server's page.
        Check(ServerWords.TailscaleExpiryHint.Contains(ServerWords.TailscaleMachineSettings, StringComparison.Ordinal)
            && ServerWords.TailscaleExpiryHint.Contains(ServerWords.TailscaleDisableExpiry, StringComparison.Ordinal), ServerWords.TailscaleExpiryHint);
        // On screen it is "your Tailscale network", never "tailnet": Tailnet Lock is Tailscale's own name for its
        // feature.
        foreach (var sentence in ServerWords.All())
            Check(!sentence.Replace("Tailnet Lock", "", StringComparison.Ordinal).Contains("tailnet", StringComparison.OrdinalIgnoreCase), $"\"{sentence}\" says tailnet");
        Check(ServerWords.TailscaleIntro.EndsWith("Message Link runs Tailscale itself, so you don't need the Tailscale app.", StringComparison.Ordinal)
            && ServerWords.TailscaleApprove.Contains("Approve this PC in Tailscale's admin console, under Machines", StringComparison.Ordinal)
            && ServerWords.TailscaleCouldNotStart == "Tailscale couldn't start on this PC.", "the words drifted from the phone's");
        var guide = MessageLink.Presentation.Help.HelpGuide.Load().AllText;
        Check(guide.Contains("Sign in to Tailscale", StringComparison.Ordinal) && guide.Contains("Your phone and other PCs reach the server through Tailscale", StringComparison.Ordinal)
            && guide.Contains("Tailscale's coordination servers", StringComparison.Ordinal) && guide.Contains("Tailnet Lock", StringComparison.Ordinal), "the guide does not describe Tailscale on a PC");
        Console.WriteLine("PASS The card says how this PC reaches the server (at home, direct, or through Tailscale's relay), when Tailscale signs it out, another account and the Tailnet Lock command in the phone's words; never \"tailnet\"; the guide describes it");
    }

    // ---- Packaging and wiring ----

    private static void Packaging()
    {
        static string Read(params string[] parts) => File.ReadAllText(Path.Combine([TestKit.AppSourceRoot(), .. parts])).ReplaceLineEndings("\n");
        Check(Read("src", "MessageLink.App", "MessageLink.App.csproj").Contains("<Content Include=\"../../helpers/Tailnet/pc/bin/windows-amd64/tailnet-helper.exe\" Link=\"tailnet-helper.exe\" CopyToOutputDirectory=\"PreserveNewest\" Condition=\"Exists('../../helpers/Tailnet/pc/bin/windows-amd64/tailnet-helper.exe')\" />", StringComparison.Ordinal),
            "the app does not carry the helper");
        Check(Read("installer", "Publish-App.ps1").Contains("'tailnet-helper.exe'", StringComparison.Ordinal), "the publish does not require the helper");
        Check(Read("tools", "Stop-MessageLink.ps1").Contains("'messages-tailnet', 'tailnet-helper')", StringComparison.Ordinal), "Stop-MessageLink.ps1 does not know the helper");
        Check(Read("tools", "New-ThirdPartyNotices.ps1").Contains("Exe = 'tailnet-helper.exe'; Dir = 'helpers\\Tailnet\\pc'; Bin = 'bin\\windows-amd64'", StringComparison.Ordinal), "the notices do not list the helper");
        // Windows Firewall's prompt at the node's first port, Task Manager and Details show the description, not the
        // file name.
        Check(Read("helpers", "Tailnet", "Build.ps1").Contains("& $Go run . -out ../rsrc_windows_amd64.syso -version $appVersion", StringComparison.Ordinal)
            && Read("helpers", "Tailnet", "pc", "versioninfo", "main.go").Contains("const description = \"Message Link (Tailscale)\"", StringComparison.Ordinal), "the helper has no description");
        var built = Path.Combine(TestKit.AppSourceRoot(), "helpers", "Tailnet", "pc", "bin", "windows-amd64", "tailnet-helper.exe");
        if (File.Exists(built))
            Check(System.Diagnostics.FileVersionInfo.GetVersionInfo(built).FileDescription == "Message Link (Tailscale)", "the built helper predates its description; run helpers\\Tailnet\\Build.ps1");
        Check(Read("tools", "Release.ps1").Contains("helpers\\Tailnet\\pc", StringComparison.Ordinal) || Read("tools", "Release.ps1").Contains("Tailnet/pc", StringComparison.Ordinal),
            "a release does not rebuild a stale helper");
        // Every connection to a saved server is opened over its routes, and the node ends with the app (before a
        // relaunch starts another on the same state).
        Check(Read("src", "MessageLink.App", "Services", "RemoteServer.cs").Contains("PcTailnet.StartAtLaunch(settings, protector, log);", StringComparison.Ordinal)
            && Read("src", "MessageLink.App", "Services", "RemoteServer.cs").Contains("dialer: Dialing(settings, log)", StringComparison.Ordinal), "the window's connection has no routes");
        // Connect, join and change address on the Server screen dial over the routes too: ServerStandingChecks runs
        // them through this PC's place.
        Check(Read("src", "MessageLink.App", "MainWindow.Backup.cs").Contains("RemoteServer.Dialing(settings, AppLog.Write)", StringComparison.Ordinal), "a connection is opened without the server's routes");
        Check(Read("src", "MessageLink.App", "App.Lifecycle.cs").Contains("PcTailnet.StopAsync()", StringComparison.Ordinal), "the node does not end with the app");
        // The node's state is never in a PC backup: a copy restored elsewhere would make two devices on one key. The
        // backup takes named stores, none of them this.
        foreach (var file in Directory.EnumerateFiles(Path.Combine(TestKit.AppSourceRoot(), "src", "MessageLink.Backends", "Services", "Backup"), "*.cs"))
            Check(!File.ReadAllText(file).Contains("Tailnet", StringComparison.OrdinalIgnoreCase), Path.GetFileName(file) + " reaches the Tailscale state");
        Console.WriteLine("PASS The app carries tailnet-helper.exe, described as Message Link (Tailscale), the publish requires it, the stop script knows it, the notices list it, every connection to a saved server uses its routes, the node ends with the app, and no PC backup holds its state");
    }

    // The two Tailscale nodes open a UDP port on every interface, at random; the package declares an inbound rule for
    // each, so Windows Firewall never asks and its install keeps one rule per node at the version's path. Exactly these
    // two: a rule for anything else lets in what nothing listens for.
    private static void FirewallRules()
    {
        var root = TestKit.AppSourceRoot();
        var manifest = System.Xml.Linq.XDocument.Parse(File.ReadAllText(Path.Combine(root, "installer", "Package.appxmanifest")));
        System.Xml.Linq.XNamespace f = "http://schemas.microsoft.com/appx/manifest/foundation/windows10", desktop2 = "http://schemas.microsoft.com/appx/manifest/desktop/windows10/2";
        var extensions = manifest.Root!.Element(f + "Extensions")?.Elements(desktop2 + "Extension").Where(e => (string?)e.Attribute("Category") == "windows.firewallRules").ToList() ?? [];
        // The schema takes one FirewallRules per Extension, and nothing else in it.
        Check(extensions.All(e => e.Elements().Count() == 1 && e.Elements(desktop2 + "FirewallRules").Count() == 1), "an extension holds other than one FirewallRules");
        var rules = extensions.Select(e => e.Element(desktop2 + "FirewallRules")).ToList();
        var nodes = new[] { MessageLink.Server.Linux.TailnetDoor.Executable + ".exe", TailnetNode.Executable + ".exe" };
        Check(rules.Count == 2 && rules.All(r => r is not null) && rules.Select(r => (string?)r!.Attribute("Executable") ?? "").Order().SequenceEqual(nodes.Order()),
            "the package's firewall rules are not exactly the two Tailscale nodes'");
        foreach (var rule in rules.SelectMany(r => r!.Elements()))
            Check(rule.Name == desktop2 + "Rule" && (string?)rule.Attribute("Direction") == "in" && (string?)rule.Attribute("IPProtocol") == "UDP" && (string?)rule.Attribute("Profile") == "all"
                && rule.Attributes().Count() == 3, "a node's rule is not inbound UDP on every network type, with no port");
        Check(rules.All(r => r!.Elements().Count() == 1), "a node has more than one rule");
        Check(((string?)manifest.Root.Attribute("IgnorableNamespaces"))!.Split(' ').Contains("desktop2"), "desktop2 is not ignorable");
        var publish = File.ReadAllText(Path.Combine(root, "installer", "Publish-App.ps1"));
        Check(nodes.All(node => publish.Contains($"'{node}'", StringComparison.Ordinal)), "the publish does not require both nodes, so a rule could name a file the package lacks");
        Console.WriteLine("PASS The Store package declares one inbound UDP rule on every network type, with no port, for each Tailscale node (messages-tailnet.exe, tailnet-helper.exe) and for nothing else, and the publish requires both");
    }
}
