using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Core.Services;
using MessageLink.Server.Network;
using MessageLink.Protocol;
using MessageLink.Terminal;
using MessageLink.Terminal.Connection;
using static ProtocolTransportChecks;

// mlink: finding and connecting to a server, joining one, and mlink's own folder and protector. Every server here is in
// this process: a network server on 127.0.0.1 or a pipe server with a name of its own, over scratch folders. Nothing
// reads the app's data folder or starts a program.
internal static class MlinkConnectionChecks
{
    public static async Task RunAsync()
    {
        Paths();
        KeysVolume();
        await ProtectorAsync();
        KeyFile();
        await JoinWithCodeAsync();
        await JoinRoutesAsync();
        await JoinByAskingAsync();
        await LoopbackAsync();
        await ThisPcAsync();
        await ThisPcWordsAsync();
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(4);

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at MlinkConnectionChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // Bytes pass through changed, so a sealed file is never its plain text: the app's protector, as the server's own
    // files are sealed in these checks.
    private sealed class Xor : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Scratch : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mlink-connection-" + Guid.NewGuid().ToString("N"));
        public Scratch() => Directory.CreateDirectory(Path);
        public string Sub(string name) => System.IO.Path.Combine(Path, name);
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    // One mlink: its folder, its protector (DPAPI-NG on Windows, as the program's own), what it said, what it logged
    // and how it answers questions.
    private sealed class Terminal
    {
        private readonly List<string> log = [];
        public StringWriter Said { get; } = new();
        public string Folder { get; }
        public IStateProtector Protector { get; }
        public MlinkContext Context { get; }
        public List<string> Asked { get; } = [];

        public Terminal(string folder, Func<string, string?>? answer = null)
        {
            Folder = MlinkPaths.EnsureFolder(folder);
            Protector = MlinkProtector.Create(Folder);
            Context = new MlinkContext(Folder, Protector, line => { lock (log) log.Add(line); }, "0.0.0-test", TextWriter.Synchronized(Said), question =>
            {
                lock (Asked) Asked.Add(question);
                return answer?.Invoke(question);
            });
        }

        public string[] Log() { lock (log) return [.. log]; }
        public string Text => Said.ToString();
        public JoinedServerStore Store => new(Folder, Protector);
    }

    private static ServerSearch Nowhere(string root) => new()
    {
        Windows = true, DataRoot = root, PipeSuffix = ".mlinkcheck" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)), ServerRunning = () => false,
        ConnectWait = Patience, StartWait = Patience, AppProtector = new Xor(), Join = new JoinOptions("Test terminal") { ConnectTimeout = Patience },
    };

    private static async Task<(NetworkServer Host, Clock Clock, List<string> Log)> HostAsync(string folder, bool page = false)
    {
        var clock = new Clock();
        var log = new List<string>();
        var options = new NetworkServerOptions(folder, new Xor(), line => { lock (log) log.Add(line); }) { BindAddress = "127.0.0.1", Port = 0, Time = clock };
        if (page) options = NetworkRig.WithPassword(options);
        return (await NetworkServer.StartAsync(All(new Fake()), new OperationJournal(), "9.9.9", options), clock, log);
    }

    // The server's page, approving the first request that waits, and the finish code it then shows.
    private static async Task<string?> ApproveFirstAsync(NetworkServer host)
    {
        var clock = Stopwatch.StartNew();
        while (host.Joins.Waiting().Count == 0)
        {
            if (clock.Elapsed > Patience) return null;
            await Task.Delay(5);
        }
        return (await host.Joins.ApproveAsync(host.Joins.Waiting()[0].Id, "page")).FinishCode;
    }

    private static bool Contains(byte[] haystack, byte[] needle) => needle.Length > 0 && haystack.AsSpan().IndexOf(needle) >= 0;

    // ---- The folder and the protector ----

    private static void Paths()
    {
        string? Env(string name, Dictionary<string, string> values) => values.GetValueOrDefault(name);
        Check(MlinkPaths.Folder(name => Env(name, new() { [MlinkPaths.HomeVariable] = "C:/scratch/mlink" }), true, () => "unused") == Path.GetFullPath("C:/scratch/mlink"), "MLINK_HOME did not win");
        Check(MlinkPaths.Folder(_ => null, true, () => @"D:\data\Terminal") == @"D:\data\Terminal", "Windows did not use the app's data folder");
        Check(MlinkPaths.Folder(name => Env(name, new() { ["XDG_CONFIG_HOME"] = "/home/a/.cfg", ["HOME"] = "/home/a" }), false, () => "unused") == Path.Combine("/home/a/.cfg", "message-link"));
        Check(MlinkPaths.Folder(name => Env(name, new() { ["XDG_CONFIG_HOME"] = "relative", ["HOME"] = "/home/a" }), false, () => "unused") == Path.Combine("/home/a", ".config", "message-link"),
            "a relative XDG_CONFIG_HOME was used");
        // In the server's container (HOME=/data, the appdata share; MESSAGES_KEYS=/keys, the volume no share reaches):
        // the keys volume's mlink, when it is there.
        var container = new Dictionary<string, string> { [MlinkPaths.KeysVariable] = "/keys", ["HOME"] = "/data" };
        Check(MlinkPaths.Folder(name => Env(name, container), false, () => "unused", folder => folder == "/keys") == Path.Combine("/keys", "mlink"), "the container's mlink was not in the keys volume");
        Check(MlinkPaths.Folder(name => Env(name, container), false, () => "unused", _ => false) == Path.Combine("/data", ".config", "message-link"), "a keys folder that is not there was used");
        Check(MlinkPaths.Folder(name => Env(name, new(container) { [MlinkPaths.HomeVariable] = "C:/scratch/mlink" }), false, () => "unused", _ => true) == Path.GetFullPath("C:/scratch/mlink"),
            "MLINK_HOME did not win over the keys volume");
        Check(MlinkPaths.Folder(name => Env(name, container), true, () => @"D:\data\Terminal", _ => true) == @"D:\data\Terminal", "Windows used MESSAGES_KEYS");
        using var scratch = new Scratch();
        var folder = MlinkPaths.EnsureFolder(scratch.Sub("home"));
        Check(Directory.Exists(folder));
        if (!OperatingSystem.IsWindows())
            Check(File.GetUnixFileMode(folder) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "the folder is not 0700");
        Console.WriteLine("PASS mlink's folder is MLINK_HOME, else the app's data folder's Terminal on Windows, else the keys volume's mlink in the server's container, else $XDG_CONFIG_HOME/message-link or ~/.config/message-link (0700 off Windows)");
    }

    // mlink's folder in the server's keys volume: a fresh server beside it still makes its keys (the folder is not one
    // of its keys), and one with keys still reads them.
    private static void KeysVolume()
    {
        using var scratch = new Scratch();
        var data = scratch.Sub("data");
        var keys = scratch.Sub("keys");
        Directory.CreateDirectory(data);
        MlinkPaths.EnsureFolder(Path.Combine(keys, MlinkPaths.KeysFolderName));
        MlinkProtector.EnsureKey(Path.Combine(keys, MlinkPaths.KeysFolderName));
        Check(MlinkPaths.KeysFolderName == MessageLink.Server.Linux.LinuxServerKeys.TerminalFolder, "mlink's folder in the keys volume and the server's name for it differ");
        var log = new List<string>();
        var (made, refusal) = MessageLink.Server.Linux.LinuxServerKeys.Prepare(data, keys, log.Add);
        Check(made is not null && refusal is null, "a fresh server beside mlink's folder refused to make its keys: " + refusal);
        var (again, second) = MessageLink.Server.Linux.LinuxServerKeys.Prepare(data, keys, log.Add);
        Check(again is not null && second is null && File.Exists(Path.Combine(keys, MlinkPaths.KeysFolderName, MlinkProtector.KeyFileName)), "the server's second start, or mlink's key: " + second);
        Console.WriteLine("PASS mlink's folder in the server's keys volume does not stop a fresh server making its keys, and the server leaves it alone");
    }

    // The key file is complete or absent: never a file a later start cannot use.
    private static void KeyFile()
    {
        using var scratch = new Scratch();
        var folder = MlinkPaths.EnsureFolder(scratch.Sub("home"));
        var key = MlinkProtector.EnsureKey(folder);
        var first = File.ReadAllBytes(key);
        Check(first.Length == 32 && MlinkProtector.EnsureKey(folder) == key && File.ReadAllBytes(key).SequenceEqual(first), "a key that was there was replaced");
        // An empty file, as a stop between making the file and writing it leaves: it never sealed anything, so it is
        // made again.
        File.WriteAllBytes(key, []);
        MlinkProtector.EnsureKey(folder);
        Check(new FileInfo(key).Length == 32, "an empty key file was kept");
        // Several mlinks at once with no key: one key wins, every one of them uses it, and nothing is left beside it.
        File.Delete(key);
        var made = Enumerable.Range(0, 8).Select(_ => Task.Run(() => MlinkProtector.EnsureKey(folder))).ToArray();
        Task.WaitAll(made);
        var winner = File.ReadAllBytes(key);
        Check(winner.Length == 32 && Directory.GetFiles(folder).Select(Path.GetFileName).SequenceEqual([MlinkProtector.KeyFileName]), "a racing start left a second file or a short key");
        if (!OperatingSystem.IsWindows()) Check(File.GetUnixFileMode(key) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "the key file is not 0600");
        Console.WriteLine("PASS mlink's key file is written beside and moved into place: an existing key stays, an empty one is made again, and racing starts share one key");
    }

    private static async Task ProtectorAsync()
    {
        using var scratch = new Scratch();
        var folder = MlinkPaths.EnsureFolder(scratch.Sub("home"));
        var protector = MlinkProtector.Create(folder);
        var secret = RandomNumberGenerator.GetBytes(32);
        var sealedBytes = await protector.ProtectAsync(secret);
        Check(!Contains(sealedBytes, secret) && (await protector.UnprotectAsync(sealedBytes)).SequenceEqual(secret), "a sealed value did not come back");
        var garbage = RandomNumberGenerator.GetBytes(200);
        Check(await Fails(() => protector.UnprotectAsync(garbage)), "garbage was opened");
        var damaged = (byte[])sealedBytes.Clone();
        damaged[^1] ^= 0xFF;
        Check(await Fails(() => protector.UnprotectAsync(damaged)), "a damaged value was opened");
        if (OperatingSystem.IsWindows())
        {
            Check(protector is DpapiNgProtector, "Windows does not use DPAPI-NG");
            // The token the PC's server keeps is read through ClientToken, as mlink reads it.
            var token = new ClientToken(folder, protector);
            var made = await token.GetOrCreateAsync();
            Check((await token.ReadAsync())!.SequenceEqual(made), "ClientToken did not read its own file back");
        }
        else
        {
            var key = Path.Combine(folder, MlinkProtector.KeyFileName);
            Check(File.GetUnixFileMode(key) == (UnixFileMode.UserRead | UnixFileMode.UserWrite) && new FileInfo(key).Length == 32, "the key file is not 0600 or not 32 bytes");
            Check((await MlinkProtector.Create(folder).UnprotectAsync(sealedBytes)).SequenceEqual(secret), "a second protector over the same key did not open the value");
        }
        Console.WriteLine("PASS mlink's protector (DPAPI-NG for this user on Windows, a 0600 key file elsewhere) round-trips and refuses garbage and a damaged value");
    }

    private static async Task<bool> Fails(Func<Task> action)
    {
        try { await action(); return false; }
        catch (Exception) { return true; }
    }

    // ---- Flow A: the link with a pairing code ----

    private static async Task JoinWithCodeAsync()
    {
        using var scratch = new Scratch();
        var (host, clock, _) = await HostAsync(scratch.Sub("server"));
        await using var _ = host;
        var terminal = new Terminal(scratch.Sub("home"));
        var name = $"127.0.0.1:{host.Port}";
        var options = new JoinOptions("Test terminal") { ConnectTimeout = Patience };

        // A code the server never gave: said plainly, nothing kept.
        Check(await JoinCommand.RunAsync(terminal.Context, JoinLink.Line(name, host.Fingerprint, "22222-22222"), options, CancellationToken.None) == 1
            && terminal.Text.Contains("didn't accept that pairing code", StringComparison.Ordinal) && !terminal.Store.Exists, "a refused code was kept, or not said");
        Check(await JoinCommand.RunAsync(terminal.Context, "not a link or an address!", options, CancellationToken.None) == 2, "nonsense was taken");

        clock.Now += PairingCodes.LongestWait;
        var code = host.IssuePairingCode();
        Check(await JoinCommand.RunAsync(terminal.Context, JoinLink.Build(null, name, host.Fingerprint, code, null), options, CancellationToken.None) == 0, terminal.Text);
        Check(terminal.Text.Contains($"Joined {name}. Run mlink to open your conversations.", StringComparison.Ordinal), terminal.Text);
        var token = (await terminal.Store.Token.ReadAsync())!;
        var id = host.Devices.Authenticate(token);
        Check(id is not null && host.Devices.List(null).Single(device => device.Id == id).Name == "Test terminal", "the server does not list the terminal by its name");
        foreach (var file in new[] { terminal.Store.BindingPath, terminal.Store.TokenPath })
        {
            var bytes = File.ReadAllBytes(file);
            Check(!Contains(bytes, token) && !Contains(bytes, Encoding.ASCII.GetBytes(ClientToken.Encode(token))) && !Contains(bytes, Encoding.ASCII.GetBytes("127.0.0.1"))
                && !Contains(bytes, Encoding.ASCII.GetBytes(host.Fingerprint)), "a saved file holds the token, the address or the pin in the clear");
            if (!OperatingSystem.IsWindows()) Check(File.GetUnixFileMode(file) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "a saved file is not 0600");
        }
        Check(!terminal.Log().Any(line => line.Contains(code, StringComparison.Ordinal) || line.Contains(ClientToken.Encode(token), StringComparison.Ordinal)
            || line.Contains(host.Fingerprint, StringComparison.Ordinal) || line.Contains("127.0.0.1", StringComparison.Ordinal)) && terminal.Log().Any(line => line.StartsWith("mlink join flow=code outcome=joined server=", StringComparison.Ordinal)),
            string.Join(" | ", terminal.Log()));

        var search = Nowhere(scratch.Sub("no-data"));
        await using (var link = await ServerConnector.ConnectAsync(terminal.Context, search, CancellationToken.None))
            Check(link is { ServerId: var serverId, Name: var linkName, OnThisMachine: true, Client.IsConnected: true } && serverId == host.Fingerprint && linkName == name, "the saved server was not connected");
        Console.WriteLine("PASS mlink join with the link from the server's page pairs with its code (a refused one is said and nothing kept), keeps the pin and the token sealed and 0600, logs neither, and mlink then connects to that server");

        // Another certificate where the pinned one was: refused before the token is sent, and said.
        var saved = (await terminal.Store.ReadAsync())!;
        await terminal.Store.StoreAsync(saved with { Fingerprint = RandomNumberGenerator.GetBytes(32) }, token);
        Check(await ServerConnector.ConnectAsync(terminal.Context, search, CancellationToken.None) is null
            && terminal.Text.Contains($"The server at {name} has a different certificate than the one this terminal trusts.", StringComparison.Ordinal), terminal.Text);
        await terminal.Store.StoreAsync(saved, token);
        // Removed on the server's page: a refused token is the plain sentence, with the way back.
        await host.Devices.RevokeAsync(id!);
        Check(await ServerConnector.ConnectAsync(terminal.Context, search, CancellationToken.None) is null
            && terminal.Text.Contains($"This terminal is no longer allowed on {name}. Join it again: mlink join {name}", StringComparison.Ordinal), terminal.Text);
        Console.WriteLine("PASS A server whose certificate changed, and one that removed this terminal, are each said in one plain sentence with the way back, and nothing opens");

        // What this terminal kept of the server's rows goes with it; this PC's own server's stays.
        var replica = Replica(terminal.Folder, host.Fingerprint);
        var thisPc = Replica(terminal.Folder, "local");
        // Another mlink still connected holds the replica open: nothing is forgotten, and it says to close the other.
        using (new FileStream(Path.Combine(replica, "replica.db"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            Check(await JoinCommand.LeaveAsync(terminal.Context) == 1 && File.Exists(terminal.Store.BindingPath) && Directory.Exists(replica)
                && terminal.Text.Contains("This terminal couldn't forget the server. Close any other mlink, then try again.", StringComparison.Ordinal), "leave forgot a server whose replica is in use");
        Check(await JoinCommand.LeaveAsync(terminal.Context) == 0 && !File.Exists(terminal.Store.BindingPath) && !File.Exists(terminal.Store.TokenPath)
            && terminal.Text.Contains($"Forgot {name}. Remove this terminal on the server's page too.", StringComparison.Ordinal), "leave kept something");
        Check(!Directory.Exists(replica) && File.Exists(Path.Combine(thisPc, "replica.db")), "leave kept the server's replica, or removed another");
        Check(await JoinCommand.LeaveAsync(terminal.Context) == 0 && terminal.Text.Contains("This terminal hasn't joined a server.", StringComparison.Ordinal));
        // A saved server that is not there any more.
        await terminal.Store.StoreAsync(saved, token);
        await host.DisposeAsync();
        Check(await ServerConnector.ConnectAsync(terminal.Context, search with { ConnectWait = TimeSpan.FromSeconds(2) }, CancellationToken.None) is null
            && terminal.Text.Contains($"Message Link Server at {name} can't be reached.", StringComparison.Ordinal), terminal.Text);
        Console.WriteLine("PASS mlink leave deletes the saved server, its token and its replica, and says to remove the terminal on the server's page; a saved server that is gone is said, not waited on");
    }

    // A server's replica folder in mlink's folder, with a file in it, as a session leaves one.
    private static string Replica(string folder, string serverId)
    {
        var path = Path.Combine(folder, ReplicatedStateStore.FolderName, serverId);
        Directory.CreateDirectory(path);
        File.WriteAllBytes(Path.Combine(path, "replica.db"), [1, 2, 3]);
        return path;
    }

    // ---- Flow A's two routes: the next is tried only when the first never reached the server's upgrade ----

    private static async Task JoinRoutesAsync()
    {
        using var scratch = new Scratch();
        var options = new JoinOptions("Test terminal") { ConnectTimeout = Patience };

        // The home address takes the connection and drops it before TLS: the code was never presented, so the Tailscale
        // name is tried, and that server refuses this version after its upgrade: said at once, with what to do.
        await using (var dropping = new Listener())
        await using (var refusing = new Upgrading(refuseVersion: true))
        {
            var terminal = new Terminal(scratch.Sub("version"));
            var link = JoinLink.Build("127.0.0.1", $"127.0.0.1:{dropping.Port}", refusing.Fingerprint, "22222-22222", null, refusing.Port);
            Check(await JoinCommand.RunAsync(terminal.Context, link, options, CancellationToken.None) == 1 && dropping.Accepted >= 1 && refusing.Upgrades == 1
                && terminal.Text.Contains($"This version of Message Link can't talk to 127.0.0.1:{refusing.Port}. Update Message Link or the server, then make a new link on the server's page", StringComparison.Ordinal)
                && !terminal.Store.Exists && terminal.Log().Any(line => line.StartsWith("mlink join flow=code outcome=version", StringComparison.Ordinal)), terminal.Text);
        }
        // A server that greets with 24, older than mlink accepts, is refused by mlink itself with the same words, and
        // nothing is saved.
        await using (var older = new Upgrading(refuseVersion: false, answers: ProtocolVersion.OldestServer - 1))
        {
            var terminal = new Terminal(scratch.Sub("older"));
            var link = JoinLink.Build(null, $"127.0.0.1:{older.Port}", older.Fingerprint, "22222-22222", null);
            Check(await JoinCommand.RunAsync(terminal.Context, link, options, CancellationToken.None) == 1 && older.Upgrades == 1
                && terminal.Text.Contains($"This version of Message Link can't talk to 127.0.0.1:{older.Port}. Update Message Link or the server", StringComparison.Ordinal)
                && !terminal.Store.Exists && terminal.Log().Any(line => line.StartsWith("mlink join flow=code outcome=version", StringComparison.Ordinal)), terminal.Text);
            // Asking to join by its address is refused the same way.
            var asking = new Terminal(scratch.Sub("older-ask"));
            Check(await JoinCommand.RunAsync(asking.Context, $"127.0.0.1:{older.Port}", options, CancellationToken.None) == 1
                && asking.Text.Contains($"This version of Message Link can't talk to 127.0.0.1:{older.Port}. Update Message Link or the server, then ask again.", StringComparison.Ordinal)
                && !asking.Store.Exists && asking.Log().Any(line => line.StartsWith("mlink join flow=ask outcome=version", StringComparison.Ordinal)), asking.Text);
        }
        // The home address upgrades and then drops: the code is spent, so the Tailscale name is never tried, and the
        // person is told to make a new link.
        await using (var closing = new Upgrading(refuseVersion: false))
        await using (var second = new Listener())
        {
            var terminal = new Terminal(scratch.Sub("interrupted"));
            var link = JoinLink.Build("127.0.0.1", $"127.0.0.1:{closing.Port}", closing.Fingerprint, "22222-22222", null, second.Port);
            Check(await JoinCommand.RunAsync(terminal.Context, link, options, CancellationToken.None) == 1 && closing.Upgrades == 1 && second.Accepted == 0
                && terminal.Text.Contains($"Message Link reached 127.0.0.1:{closing.Port}, but joining didn't finish. Make a new link on the server's page, then try again.", StringComparison.Ordinal)
                && !terminal.Store.Exists && terminal.Log().Any(line => line.StartsWith("mlink join flow=code outcome=interrupted", StringComparison.Ordinal)), terminal.Text);
        }
        Console.WriteLine("PASS mlink join tries the link's next address only when the first never reached the server's upgrade; a failure after it is said at once (a version refused, or a server older than protocol 25: update Message Link or the server; otherwise a new link)");
    }

    // Takes connections on 127.0.0.1 and closes each at once, counting them.
    private sealed class Listener : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private int accepted;
        public int Accepted => Volatile.Read(ref accepted);
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public Listener()
        {
            listener.Start();
            _ = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try { using var socket = await listener.AcceptSocketAsync(stop.Token); Interlocked.Increment(ref accepted); }
                    catch (Exception) { return; }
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

    // A server on 127.0.0.1 that finishes TLS with its own certificate and answers the WebSocket upgrade, then, once
    // the client's hello arrives, either refuses its version (the hello a server too new for this build answers with)
    // or drops the connection.
    private sealed class Upgrading : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly X509Certificate2 certificate;
        private readonly bool refuseVersion;
        private readonly int? answers;
        private int upgrades;
        public int Upgrades => Volatile.Read(ref upgrades);
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public string Fingerprint => Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256));

        /// <param name="answers">Greets with this version and no error, as a server that old would.</param>
        public Upgrading(bool refuseVersion, int? answers = null)
        {
            this.refuseVersion = refuseVersion; this.answers = answers;
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=upgrading", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
            // Through PKCS#12, so SChannel can use the key on the server side.
            certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
            listener.Start();
            _ = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                Socket socket;
                try { socket = await listener.AcceptSocketAsync(stop.Token); }
                catch (Exception) { return; }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await using var ssl = new SslStream(new NetworkStream(socket, true));
                        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, stop.Token);
                        var buffer = new byte[16384];
                        var total = 0;
                        string head;
                        while (true)
                        {
                            var read = await ssl.ReadAsync(buffer.AsMemory(total), stop.Token);
                            if (read == 0) return;
                            total += read;
                            head = Encoding.ASCII.GetString(buffer, 0, total);
                            if (head.Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                        }
                        var line = head.Split("\r\n").First(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase));
                        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(line[(line.IndexOf(':') + 1)..].Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                        await ssl.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), stop.Token);
                        await ssl.FlushAsync(stop.Token);
                        Interlocked.Increment(ref upgrades);
                        // The client's hello.
                        if (await ssl.ReadAsync(buffer, stop.Token) == 0) return;
                        if (!refuseVersion && answers is null) return;
                        var hello = Encoding.UTF8.GetBytes(Frames.Serialize(answers is { } version
                            ? new HelloFrame(version, "9.9.9", Server: HelloFrame.ServerName, MinProtocol: ProtocolVersion.Minimum)
                            : new HelloFrame(ProtocolVersion.Current, "9.9.9", Server: HelloFrame.ServerName, MinProtocol: ProtocolVersion.Minimum,
                                Error: new ProtocolError(ProtocolErrorCodes.ProtocolUnsupported, "This version of Message Link cannot talk to that server."))));
                        byte[] frame = hello.Length < 126 ? [0x81, (byte)hello.Length, .. hello] : [0x81, 126, (byte)(hello.Length >> 8), (byte)hello.Length, .. hello];
                        await ssl.WriteAsync(frame, stop.Token);
                        await ssl.FlushAsync(stop.Token);
                        while (await ssl.ReadAsync(buffer, stop.Token) > 0) { }
                    }
                    catch (Exception) { }
                });
            }
        }

        public ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            return ValueTask.CompletedTask;
        }
    }

    // ---- Flow B: the address alone ----

    private static async Task JoinByAskingAsync()
    {
        using var scratch = new Scratch();
        var (host, hostClock, _) = await HostAsync(scratch.Sub("server"), page: true);
        await using var __ = host;
        var finish = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminal = new Terminal(scratch.Sub("home"), question => question.Contains("finish code", StringComparison.Ordinal) ? finish.Task.Wait(Patience) ? finish.Task.Result : null : null);
        // An earlier server, replaced only once this one lets the terminal in.
        var earlier = new JoinedServer(new Uri("wss://old.lan:8787/v1/socket"), RandomNumberGenerator.GetBytes(32));
        await terminal.Store.StoreAsync(earlier, RandomNumberGenerator.GetBytes(32));
        var earlierReplica = Replica(terminal.Folder, earlier.ServerId);
        var name = $"127.0.0.1:{host.Port}";
        var approving = Task.Run(async () => finish.TrySetResult(await ApproveFirstAsync(host)));
        var joined = await JoinCommand.RunAsync(terminal.Context, name, new JoinOptions("Test terminal") { ConnectTimeout = Patience }, CancellationToken.None);
        await approving;
        Check(joined == 0 && terminal.Text.Contains($"Joined {name}, in place of old.lan. Run mlink to open your conversations.", StringComparison.Ordinal), terminal.Text);
        Check(terminal.Text.Contains("On the server's page, approve \"Test terminal\". Check that it shows the code ", StringComparison.Ordinal)
            && terminal.Asked.Count == 1 && terminal.Asked[0].Contains("finish code", StringComparison.Ordinal), "the code to match, or the finish code, was not asked for");
        // The way to the page that answers the request, at its requests to join.
        Check(terminal.Text.Contains($"The server's page: https://127.0.0.1:{host.Port}/?section=join", StringComparison.Ordinal), "the server's page was not given");
        Check((await terminal.Store.ReadAsync())?.ServerId == host.Fingerprint, "the server that let the terminal in was not saved");
        Check(!Directory.Exists(earlierReplica), "the replaced server's replica was kept");
        Check(!terminal.Log().Any(line => line.Contains(finish.Task.Result!, StringComparison.Ordinal)), "the finish code was logged");
        await using (var link = await ServerConnector.ConnectAsync(terminal.Context, Nowhere(scratch.Sub("no-data")), CancellationToken.None))
            Check(link is { Client.IsConnected: true } && link.ServerId == host.Fingerprint, "the joined server was not connected");
        Console.WriteLine("PASS mlink join with an address asks the server, shows the code to match and the name to approve, takes the finish code, then replaces the earlier server (and its replica) and says which");

        // A finish code that never matches: nothing is kept, and the server the terminal had stays.
        var before = File.ReadAllBytes(terminal.Store.BindingPath);
        var keptReplica = Replica(terminal.Folder, host.Fingerprint);
        hostClock.Now += JoinRequests.UnansweredSpacing;
        var wrong = new Terminal(terminal.Folder, question => question.Contains("finish code", StringComparison.Ordinal) ? "222-222" : null);
        var approvingAgain = Task.Run(() => ApproveFirstAsync(host));
        Check(await JoinCommand.RunAsync(wrong.Context, name, new JoinOptions("Test terminal") { ConnectTimeout = Patience }, CancellationToken.None) == 1
            && wrong.Text.Contains("The finish code didn't match the server's, so this terminal kept nothing.", StringComparison.Ordinal) && wrong.Asked.Count == NetworkEndpoint.FinishTries, wrong.Text);
        await approvingAgain;
        Check(File.ReadAllBytes(terminal.Store.BindingPath).SequenceEqual(before), "a join that did not finish replaced the saved server");
        Check(File.Exists(Path.Combine(keptReplica, "replica.db")), "a join that did not finish removed the saved server's replica");
        Console.WriteLine("PASS A finish code that never matches keeps nothing after three tries, and the server the terminal had stays saved with its replica");
    }

    // ---- Inside the server's own container ----

    private static async Task LoopbackAsync()
    {
        using var scratch = new Scratch();
        var (host, _, _) = await HostAsync(scratch.Sub("server"), page: true);
        await using var __ = host;
        var search = Nowhere(scratch.Sub("no-data")) with { Windows = false, LoopbackPort = host.Port };

        var declined = new Terminal(scratch.Sub("declined"), _ => "n");
        Check(await ServerConnector.ConnectAsync(declined.Context, search, CancellationToken.None) is null
            && declined.Text.Contains("Message Link Server is running on this machine.", StringComparison.Ordinal)
            && declined.Text.Contains($"To join it later, run mlink join 127.0.0.1:{host.Port}.", StringComparison.Ordinal) && !declined.Store.Exists, declined.Text);

        var finish = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminal = new Terminal(scratch.Sub("home"), question => question.Contains("finish code", StringComparison.Ordinal) ? finish.Task.Wait(Patience) ? finish.Task.Result : null : "y");
        var approving = Task.Run(async () => finish.TrySetResult(await ApproveFirstAsync(host)));
        await using (var link = await ServerConnector.ConnectAsync(terminal.Context, search, CancellationToken.None))
        {
            await approving;
            Check(link is { Client.IsConnected: true, OnThisMachine: true } && link.ServerId == host.Fingerprint, terminal.Text);
            Check(terminal.Text.Contains($"Joined 127.0.0.1:{host.Port}.", StringComparison.Ordinal) && !terminal.Text.Contains("Run mlink", StringComparison.Ordinal), terminal.Text);
        }
        var nobody = new Terminal(scratch.Sub("nobody"));
        await host.DisposeAsync();
        Check(await ServerConnector.ConnectAsync(nobody.Context, search, CancellationToken.None) is null
            && nobody.Text.Contains("There's no Message Link Server on this machine.", StringComparison.Ordinal) && nobody.Text.Contains("mlink join <link>", StringComparison.Ordinal) && nobody.Asked.Count == 0, nobody.Text);
        Console.WriteLine("PASS Off Windows with nothing saved, mlink offers to ask the server on 127.0.0.1 to let it in and then connects to it as on this machine; with no server there it says how to join");
    }

    // ---- This PC's own server over the pipe ----

    private static async Task ThisPcAsync()
    {
        using var scratch = new Scratch();
        var root = scratch.Sub("data");
        MoveMarker.Write(root, new MoveMark(MoveState.Moved, Id: "switch", Server: MoveMarker.LocalServer));
        var search = Nowhere(root);
        var token = new ClientToken(Path.Combine(root, "Server"), search.AppProtector!);
        await using var pipe = PipeServer.Dispatching(PipeEndpoint.PipeNameForCurrentUser(search.PipeSuffix), token, All(new Fake()), "9.9.9");
        var started = 0;
        search = search with
        {
            ServerRunning = () => Volatile.Read(ref started) > 0,
            StartServer = () =>
            {
                Interlocked.Increment(ref started);
                _ = Task.Run(async () => { await Task.Delay(100); await pipe.StartAsync(); });
                return new ServerStart(true);
            },
            ConnectWait = TimeSpan.FromSeconds(1),
        };
        var terminal = new Terminal(scratch.Sub("home"));
        await using (var link = await ServerConnector.ConnectAsync(terminal.Context, search, CancellationToken.None))
        {
            Check(link is { ServerId: "local", Name: "this PC's server", OnThisMachine: true, Client.IsConnected: true } && started == 1, terminal.Text);
            Check(terminal.Text.Contains("Starting Message Link Server.", StringComparison.Ordinal) && terminal.Log().Any(line => line.StartsWith("mlink connect via=pipe outcome=started", StringComparison.Ordinal)),
                string.Join(" | ", terminal.Log()));
        }
        // Running already: reached, not started again.
        await using (var link = await ServerConnector.ConnectAsync(terminal.Context, search, CancellationToken.None))
            Check(link is { Client.IsConnected: true } && started == 1, "a running server was started again");
        Console.WriteLine("PASS On Windows, a data folder that runs its own server is reached over the pipe with the server's client token; one not running is started and waited for, once");

        // A token the server does not hold (its file replaced): the plain sentence, nothing opened.
        await token.StoreAsync(RandomNumberGenerator.GetBytes(ClientToken.Length));
        Check(await ServerConnector.ConnectAsync(terminal.Context, search, CancellationToken.None) is null
            && terminal.Text.Contains("This PC's Message Link Server didn't accept mlink.", StringComparison.Ordinal), terminal.Text);
        // A server that ends as it starts is said, not waited on for the whole bound.
        var gone = new Terminal(scratch.Sub("gone"));
        var stopped = Nowhere(root) with { StartServer = () => new ServerStart(true, Exited: Task.FromResult(1)), ConnectWait = TimeSpan.FromSeconds(1) };
        var clock = Stopwatch.StartNew();
        Check(await ServerConnector.ConnectAsync(gone.Context, stopped, CancellationToken.None) is null && clock.Elapsed < TimeSpan.FromSeconds(3)
            && gone.Text.Contains("Message Link Server stopped as it started.", StringComparison.Ordinal), gone.Text);
        var cannot = new Terminal(scratch.Sub("cannot"));
        Check(await ServerConnector.ConnectAsync(cannot.Context, Nowhere(root) with { StartServer = () => new ServerStart(false, "missing"), ConnectWait = TimeSpan.FromSeconds(1) }, CancellationToken.None) is null
            && cannot.Text.Contains("Message Link Server isn't running, and mlink couldn't start it.", StringComparison.Ordinal), cannot.Text);
        Console.WriteLine("PASS A refused client token, a server that stops as it starts and one that cannot be started are each one plain sentence");
    }

    private static async Task ThisPcWordsAsync()
    {
        using var scratch = new Scratch();
        var missing = new Terminal(scratch.Sub("missing"));
        Check(await ServerConnector.ConnectAsync(missing.Context, Nowhere(scratch.Sub("no-data")), CancellationToken.None) is null
            && missing.Text.Contains("Message Link isn't set up on this PC.", StringComparison.Ordinal), missing.Text);

        // An in-process copy (no marker): no server on this PC, and nothing started.
        var plain = scratch.Sub("plain");
        Directory.CreateDirectory(plain);
        var starts = 0;
        var none = new Terminal(scratch.Sub("none"));
        Check(await ServerConnector.ConnectAsync(none.Context, Nowhere(plain) with { StartServer = () => { starts++; return new ServerStart(false); } }, CancellationToken.None) is null
            && none.Text.Contains("There's no Message Link Server on this PC.", StringComparison.Ordinal) && starts == 0, none.Text);

        var unfinished = scratch.Sub("unfinished");
        MoveMarker.Write(unfinished, new MoveMark(MoveState.Moving, Id: "move", Server: Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))));
        var moving = new Terminal(scratch.Sub("moving"));
        Check(await ServerConnector.ConnectAsync(moving.Context, Nowhere(unfinished), CancellationToken.None) is null
            && moving.Text.Contains("can't tell which server it uses", StringComparison.Ordinal), moving.Text);

        // Moved to a server elsewhere: only its address is read from the app's saved server, never its key, and joining
        // is offered.
        var moved = scratch.Sub("moved");
        var pin = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        MoveMarker.Write(moved, new MoveMark(MoveState.Moved, Id: "move", Server: pin));
        var settings = Encoding.UTF8.GetBytes($"v2\nwss://server.lan:8787/v1/socket\n{pin}\n\n\n");
        File.WriteAllBytes(Path.Combine(moved, "Server", "remote.settings"), await new Xor().ProtectAsync(settings));
        var elsewhere = new Terminal(scratch.Sub("elsewhere"), _ => "n");
        Check(await ServerConnector.ConnectAsync(elsewhere.Context, Nowhere(moved), CancellationToken.None) is null
            && elsewhere.Text.Contains("This PC uses Message Link Server at server.lan.", StringComparison.Ordinal)
            && elsewhere.Asked.SingleOrDefault() == "Ask server.lan to let this terminal in now? (y/n) "
            && elsewhere.Text.Contains("To join it later, run mlink join server.lan, or use the link from the server's page: Add a device, then PC.", StringComparison.Ordinal), elsewhere.Text);
        Console.WriteLine("PASS With nothing saved, a PC without Message Link, one that runs no server, one whose record of its server an older move left unfinished, and one that uses a server elsewhere (joining offered) are each said plainly");
    }
}
