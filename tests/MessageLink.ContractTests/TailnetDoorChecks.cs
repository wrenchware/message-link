using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MessageLink.Core.Services;
using MessageLink.Server.Network;
using MessageLink.Protocol;
using MessageLink.Server.Linux;
using static ProtocolTransportChecks;

// The server's door on its tailnet: the relay socket's first line, the relay listener seeing each tailnet
// device as itself (its own place in the door, the page's home-network rule, a device admitted with via=tailnet), the
// Linux server's switch, the supervisor that runs messages-tailnet and where its lines go, and the image, template and
// compose file that carry it. The Go door itself is tested by its own go test (helpers/Tailnet/Build-Linux.ps1, and the
// image's build). Nothing here reaches Tailscale: the relay socket is a Unix socket in a temporary folder, and the door
// is a stand-in process.
internal static class TailnetDoorChecks
{
    public static async Task RunAsync()
    {
        Options();
        HeaderLines();
        await HeaderReadsAsync();
        await RelayListenerAsync();
        Routes();
        await SupervisorAsync();
        Choice();
        await SwitchAsync();
        await OutboundAsync();
        Packaging();
    }

    // The Linux server's kept choice: the page's switch wins over MESSAGES_TAILNET once used, and only then.
    private static void Choice()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-choice-" + Guid.NewGuid().ToString("N"));
        try
        {
            Check(TailnetChoice.At(root, given: true) && !TailnetChoice.At(root, given: false), "the install's setting does not decide the first start");
            TailnetChoice.Save(root, false);
            Check(!TailnetChoice.At(root, given: true), "MESSAGES_TAILNET=1 turned the door back on after the page turned it off");
            TailnetChoice.Save(root, true);
            Check(TailnetChoice.At(root, given: false), "the page's choice to turn it on was not kept");
            File.WriteAllText(Path.Combine(root, "Server", TailnetChoice.FileName), "{broken");
            Check(TailnetChoice.At(root, given: true) && !TailnetChoice.At(root, given: false), "a damaged choice was not the install's setting");
        }
        finally { try { Directory.Delete(root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        Console.WriteLine("PASS The Linux server keeps the page's Tailscale choice in its data folder, and it wins over MESSAGES_TAILNET once the page has been used");
    }

    // The page's switch, one for every server: off stops the door and clears its Needs attention item, on starts it
    // again; the choice is kept on each turn and never at the start.
    private static async Task SwitchAsync()
    {
        static bool Attention(TailnetBoard board) => new ServerAttention(new AttentionFacts { TailnetEnabled = board.Enabled, Tailnet = board.Latest }, DateTimeOffset.UtcNow)
            .Items.Any(item => item.Kind == AttentionKinds.Tailscale);
        var log = new Lines();
        var kept = new List<bool>();
        var missing = new TailnetBoard(true);
        var none = new TailnetSwitch(missing, () => TailnetDoor.Start(Path.Combine(Path.GetTempPath(), "no-such-door-" + Guid.NewGuid().ToString("N")), "state", "relay.sock", "messages-server", 8787,
            log.Add, log.Add), kept.Add, log.Add);
        Check(missing.Turn is not null, "the switch is not the page's");
        none.Begin(true);
        Check(!missing.Enabled && kept.Count == 0, "a door that could not start still showed as starting, or the start kept a choice");
        // The page then says nothing changed, and the next start agrees.
        Check(!missing.Turn!(true) && kept.Count == 0 && !missing.Enabled, "a turn on that failed was kept, or showed as on");
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("PASS The page's Tailscale switch keeps the choice and says when the door can't start (its process checks use cmd.exe, so they run on Windows only)");
            return;
        }
        var root = Path.Combine(Path.GetTempPath(), "messages-switch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var stand = Path.Combine(root, "messages-tailnet.exe");
        File.WriteAllText(stand, "");
        var report = Path.Combine(root, "report.txt");
        File.WriteAllText(report, "tailnet page {\"state\":\"NeedsLogin\",\"login\":\"https://login.tailscale.com/a/0123abcd\"}" + Environment.NewLine);
        kept.Clear();
        try
        {
            var board = new TailnetBoard(true);
            // Every door launched, and whether one was launched while an earlier one still ran.
            var launched = new List<Process>();
            var beside = false;
            // The door disposes of a process once it has ended with it.
            static bool Ended(Process door) { try { return door.HasExited; } catch (InvalidOperationException) { return true; } }
            var doors = new TailnetSwitch(board, () => TailnetDoor.Start(stand, Path.Combine(root, "Tailnet"), "relay.sock", "messages-server", 8787, log.Add, log.Add,
                // A door that takes about a second to close its node once its input ends.
                given =>
                {
                    lock (launched)
                    {
                        beside |= launched.Any(earlier => !Ended(earlier));
                        var door = Stand(given, "type " + report + "& more >nul& ping -n 2 127.0.0.1 >nul");
                        launched.Add(door);
                        return door;
                    }
                }, board), kept.Add, log.Add);
            doors.Begin(true);
            await Until(() => board.Latest is { NeedsLogin: true } && Attention(board), "the door waiting for a sign-in");
            Check(kept.Count == 0, "the start kept a choice, so MESSAGES_TAILNET would no longer count");
            // The page answers before the door has closed: it may have been reached through that door.
            var clock = Stopwatch.StartNew();
            Check(board.Turn!(false) && clock.Elapsed < TimeSpan.FromMilliseconds(500), "turning off waited for the door to close before the page could answer");
            Check(!board.Enabled && board.Latest is null && !Attention(board) && kept.SequenceEqual([false]), "turning off left the door or its Needs attention item");
            await Until(() => log.Count("^server tailnet stopped code=0") == 1, "the door closed");
            Check(log.Count("^server tailnet turned on=no$") == 1 && log.Count("^server tailnet stop forced$") == 0, string.Join(" | ", log.All()));
            Check(board.Turn!(true) && board.Enabled && kept.SequenceEqual([false, true]), "turning on again");
            await Until(() => board.Latest is { NeedsLogin: true } && log.Count("^server tailnet started$") == 2, "the door started again");
            // Off and straight back on: the new door starts only once the old one has closed, never beside it.
            Check(board.Turn!(false) && board.Turn!(true), "off and on again");
            await Until(() => log.Count("^server tailnet started$") == 3, "the door started a third time");
            Check(!beside, "a door started while the one turned off was still closing");
            await doors.StopAsync();
            Check(launched.All(Ended), "the stop left a door running");
        }
        finally { try { Directory.Delete(root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        Console.WriteLine("PASS The page's Tailscale switch stops the door and clears its Needs attention item when turned off, starts it again when turned on, and keeps each choice but never the start's");
    }

    // The way out to a Hermes on another computer: the Hermes backend's connections to a tailnet address (or a MagicDNS
    // name) go through the door's dial door with that run's secret, in the phone's door format (TailnetDial), and
    // everything else is connected directly. Its refusals name only the answer.
    private static async Task OutboundAsync()
    {
        Check(TailnetAddresses.IsTailnetHost("100.64.0.5") && TailnetAddresses.IsTailnetHost("100.127.255.254")
            && !TailnetAddresses.IsTailnetHost("100.63.0.1") && !TailnetAddresses.IsTailnetHost("100.128.0.1")
            && TailnetAddresses.IsTailnetHost("fd7a:115c:a1e0::5") && TailnetAddresses.IsTailnetHost("[fd7a:115c:a1e0:ab12::1]")
            && !TailnetAddresses.IsTailnetHost("fd7a:115c:a1e1::5") && TailnetAddresses.IsTailnetHost("::ffff:100.64.0.5")
            && TailnetAddresses.IsTailnetHost("hermes-vm.tail1234.ts.net") && TailnetAddresses.IsTailnetHost("Hermes-VM.tail1234.TS.NET.")
            && !TailnetAddresses.IsTailnetHost("192.168.1.20") && !TailnetAddresses.IsTailnetHost("hermes") && !TailnetAddresses.IsTailnetHost("ts.net.example.com"),
            "which hosts are on the tailnet");
        var secret = RandomNumberGenerator.GetBytes(TailnetDial.SecretLength);
        var asked = new System.Collections.Concurrent.ConcurrentQueue<string>();
        // A stand-in dial door: reads the secret and the target, answers open (or no device for one target), then
        // answers one HTTP request.
        var door = new TcpListener(IPAddress.Loopback, 0);
        door.Start();
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try { client = await door.AcceptTcpClientAsync(); } catch (Exception) { return; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        var head = new byte[TailnetDial.SecretLength + 1];
                        await stream.ReadExactlyAsync(head);
                        if (!head.AsSpan(0, TailnetDial.SecretLength).SequenceEqual(secret)) return;
                        var target = new byte[head[^1]];
                        await stream.ReadExactlyAsync(target);
                        var text = Encoding.ASCII.GetString(target);
                        asked.Enqueue(text);
                        if (text.StartsWith("100.64.0.9", StringComparison.Ordinal)) { stream.WriteByte((byte)TailnetAnswer.NoDevice); return; }
                        stream.WriteByte((byte)TailnetAnswer.Open);
                        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                        while (await reader.ReadLineAsync() is { Length: > 0 }) { }
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 7\r\nConnection: close\r\n\r\nthrough"u8.ToArray());
                    }
                });
            }
        });
        // A plain server on this machine, for a host that is not on the tailnet.
        var direct = new TcpListener(IPAddress.Loopback, 0);
        direct.Start();
        var directServing = Task.Run(async () =>
        {
            using var client = await direct.AcceptTcpClientAsync();
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            while (await reader.ReadLineAsync() is { Length: > 0 }) { }
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\ndirect"u8.ToArray());
        });
        // A proxy set for the machine is never used for a tailnet host: the connection to a tailnet Hermes goes through
        // the door, not to the proxy.
        var machineProxy = HttpClient.DefaultProxy;
        try
        {
            var outbound = new MessageLink.Server.TailnetOutbound();
            HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9", BypassOnLocal: false);
            using var http = MessageLink.App.Services.Hermes.HermesBackend.Http(outbound.ConnectAsync);
            outbound.Open(((IPEndPoint)door.LocalEndpoint).Port, secret);
            Check(await http.GetStringAsync("http://100.64.0.5:8642/v1/models") == "through", "a tailnet address through the door");
            Check(await http.GetStringAsync("http://hermes-vm.tail1234.ts.net:8642/v1/models") == "through", "a MagicDNS name through the door");
            Check(await http.GetStringAsync("http://[fd7a:115c:a1e0::5]:8642/v1/models") == "through", "a tailnet IPv6 address through the door");
            // Any other address keeps the machine's proxy, so the dead one is taken away first.
            HttpClient.DefaultProxy = machineProxy;
            Check(await http.GetStringAsync($"http://127.0.0.1:{((IPEndPoint)direct.LocalEndpoint).Port}/") == "direct", "a home address went through the door");
            Check(asked.ToArray() is ["100.64.0.5:8642", "hermes-vm.tail1234.ts.net:8642", "[fd7a:115c:a1e0::5]:8642"], string.Join(" ", asked));
            HttpRequestException? refused = null;
            try { await http.GetStringAsync("http://100.64.0.9:8642/v1/models"); }
            catch (HttpRequestException failure) { refused = failure; }
            Check(refused?.InnerException is TailnetDoorException { Answer: TailnetAnswer.NoDevice } door3 && !door3.Message.Contains("100.64", StringComparison.Ordinal),
                "a device the door refused");
            // A run that ended closes only its own way out: a later run's stays open.
            var later = RandomNumberGenerator.GetBytes(TailnetDial.SecretLength);
            outbound.Open(4242, later);
            outbound.Close(secret);
            Check(outbound.IsOpen, "an earlier run's end closed a later run's way out");
            outbound.Close(later);
            Check(!outbound.IsOpen);
            Console.WriteLine("PASS Hermes at a tailnet address is reached through the door's dial door with its run's secret; other addresses directly");
        }
        finally
        {
            HttpClient.DefaultProxy = machineProxy;
            door.Stop();
            direct.Stop();
            await Task.WhenAny(serving, Task.Delay(1000));
            await Task.WhenAny(directServing, Task.Delay(1000));
        }
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at TailnetDoorChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static string RepoSource(params string[] parts) => File.ReadAllText(Path.Combine([RepositoryRoot(), .. parts]));

    private sealed class Lines
    {
        private readonly List<string> lines = [];
        public void Add(string line) { lock (lines) lines.Add(line); }
        public string[] All() { lock (lines) return [.. lines]; }
        public int Count(string pattern) => All().Count(line => Regex.IsMatch(line, pattern));
    }

    private static void Options()
    {
        var off = LinuxServerOptions.Parse([], _ => null);
        Check(off is { Tailnet: false, TailnetName: "messagelink-server" }, "the tailnet door is on by default or misnamed");
        var on = LinuxServerOptions.Parse([], name => name switch { "MESSAGES_TAILNET" => "1", "MESSAGES_TAILNET_NAME" => "home-messages", _ => null });
        Check(on is { Tailnet: true, TailnetName: "home-messages" });
        Check(!LinuxServerOptions.Parse([], name => name == "MESSAGES_TAILNET" ? "yes" : null).Tailnet, "a word other than 1 turned the door on");
        var defaultStart = TailnetDoor.StartInfo("door", Path.GetTempPath(), "socket", off.TailnetName, 8787, defaultName: true);
        Check(!defaultStart.ArgumentList.Contains("--hostname"), "the door's persisted default name was overridden");
        Console.WriteLine("PASS The Linux server preserves configured node names and lets the door retain its default across restarts");
    }

    private static void HeaderLines()
    {
        IPEndPoint? Parse(string line) => TailnetRelay.Parse(Encoding.ASCII.GetBytes(line));
        Check(Parse("PROXY TCP4 100.101.102.103 100.64.0.5 51234 8787\r\n") is { } four && four.Address.Equals(IPAddress.Parse("100.101.102.103")) && four.Port == 51234);
        Check(Parse("PROXY TCP6 fd7a:115c:a1e0::1 fd7a:115c:a1e0:ab12::2 40000 8787\r\n") is { } six && six.Address.Equals(IPAddress.Parse("fd7a:115c:a1e0::1")) && six.Port == 40000);
        Check(Parse("PROXY TCP4 100.127.255.255 100.64.0.0 1 65535\r\n") is not null, "the edges of 100.64.0.0/10");
        foreach (var refused in new[]
        {
            "PROXY TCP4 192.0.2.50 100.64.0.5 51234 8787\r\n",        // the home network is not the tailnet
            "PROXY TCP4 100.64.1.2 192.168.1.5 51234 8787\r\n",         // nor is the door's own side anything else
            "PROXY TCP4 100.128.0.1 100.64.0.5 51234 8787\r\n",         // just past 100.64.0.0/10
            "PROXY TCP4 100.63.255.255 100.64.0.5 51234 8787\r\n",      // just before it
            "PROXY TCP4 100.064.1.2 100.64.0.5 51234 8787\r\n",         // a form IPAddress reads but the protocol does not write
            "PROXY TCP4 100.64.1.2 100.64.0.5 0 8787\r\n",
            "PROXY TCP4 100.64.1.2 100.64.0.5 65536 8787\r\n",
            "PROXY TCP4 100.64.1.2 100.64.0.5 051234 8787\r\n",
            "PROXY TCP6 fd7a:115c:a1e1::1 fd7a:115c:a1e0::2 40000 8787\r\n",   // not Tailscale's /48
            "PROXY TCP6 ::ffff:100.64.1.2 fd7a:115c:a1e0::2 40000 8787\r\n",  // an IPv4 address in IPv6 dress
            "PROXY TCP4 fd7a:115c:a1e0::1 fd7a:115c:a1e0::2 40000 8787\r\n",  // the wrong family
            "PROXY TCP6 100.64.1.2 100.64.0.5 51234 8787\r\n",
            "PROXY UNKNOWN\r\n",
            "proxy TCP4 100.64.1.2 100.64.0.5 51234 8787\r\n",
            "PROXY TCP4 100.64.1.2 100.64.0.5 51234 8787\n",
            "PROXY TCP4  100.64.1.2 100.64.0.5 51234 8787\r\n",
            "PROXY TCP4 100.64.1.2 100.64.0.5 51234 8787 \r\n",
            "PROXY TCP4 100.64.1.2 100.64.0.5 51234 8787\r\nX",
            "PROXY TCP4 100.64.1.2 100.64.0.5 51234 8787" + (char)0xE9 + "\r\n",
            "PROXY TCP6 " + new string('f', 4) + string.Concat(Enumerable.Repeat(":ffff", 7)) + " fd7a:115c:a1e0::2 40000 8787" + new string(' ', 20) + "\r\n",
        })
            Check(Parse(refused) is null, "taken: " + refused.ReplaceLineEndings("\\n"));
        // The protocol's own longest line is an UNKNOWN one with two full IPv6 addresses: 107 bytes. The longest the
        // door writes fits.
        Check(Encoding.ASCII.GetByteCount("PROXY UNKNOWN ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff 65535 65535\r\n") == TailnetRelay.MaxLine
            && Encoding.ASCII.GetByteCount("PROXY TCP6 ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff 65535 65535\r\n") < TailnetRelay.MaxLine);
        // A tailnet's IPv6 devices share one /64, so each counts as its own address; any other IPv6 /64 is still one
        // machine.
        Check(PairingCodes.Key(IPAddress.Parse("fd7a:115c:a1e0:ab12:4843:cd96:6201:101")) != PairingCodes.Key(IPAddress.Parse("fd7a:115c:a1e0:ab12:4843:cd96:6201:202"))
            && PairingCodes.Key(IPAddress.Parse("fd00:1:2:3::10")) == PairingCodes.Key(IPAddress.Parse("fd00:1:2:3::99")), "a tailnet's IPv6 devices count as one");
        Console.WriteLine("PASS The relay's first line is taken only in the PROXY protocol's exact form, from and to tailnet addresses (100.64.0.0/10, fd7a:115c:a1e0::/48), in one family, with ports 1 to 65535; a tailnet IPv6 device counts as itself, not as its /64");
    }

    private static async Task HeaderReadsAsync()
    {
        // In two writes, with the device's own bytes after it: the line is taken, and the rest is left for TLS.
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.ASCII.GetBytes("PROXY TCP4 100.64.1.2 1"));
        await pipe.Writer.WriteAsync(Encoding.ASCII.GetBytes("00.64.0.5 51234 8787\r\n\x16\x03\x01rest"));
        var read = await Within(TailnetRelay.ReadAsync(pipe.Reader, CancellationToken.None));
        Check(read?.ToString() == "100.64.1.2:51234", read?.ToString());
        var left = await pipe.Reader.ReadAsync();
        Check(Encoding.ASCII.GetString(left.Buffer.ToArray()) == "\x16\x03\x01rest", "the bytes after the line were taken");
        pipe.Reader.AdvanceTo(left.Buffer.End);
        // No line end within the protocol's length, or the connection ending first: nothing.
        var long_ = new Pipe();
        await long_.Writer.WriteAsync(Encoding.ASCII.GetBytes("PROXY TCP4 " + new string('1', 200)));
        Check(await Within(TailnetRelay.ReadAsync(long_.Reader, CancellationToken.None)) is null);
        var ended = new Pipe();
        await ended.Writer.WriteAsync(Encoding.ASCII.GetBytes("PROXY TCP4 100.64.1.2 100.64.0.5 51234 8787"));
        await ended.Writer.CompleteAsync();
        Check(await Within(TailnetRelay.ReadAsync(ended.Reader, CancellationToken.None)) is null);
        Console.WriteLine("PASS The relay reads its line across writes, leaves the device's TLS bytes after it untouched, and gives up on a line too long or a connection that ends first");
    }

    // A connection to the relay socket that has sent its first line, for an IPv4 or an IPv6 tailnet device.
    private static async Task<NetworkStream> RelayAsync(string socket, string device, int port = 50000)
    {
        var unix = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await Within(unix.ConnectAsync(new UnixDomainSocketEndPoint(socket)));
        var stream = new NetworkStream(unix, ownsSocket: true);
        var line = device.Contains(':') ? $"PROXY TCP6 {device} {Door6} {port} 8787\r\n" : $"PROXY TCP4 {device} 100.64.0.5 {port} 8787\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(line));
        return stream;
    }

    // Tailscale's IPv6 form: one /64 for the whole tailnet, the device in the last 32 bits.
    private const string Door6 = "fd7a:115c:a1e0:ab12:4843:cd96:6240:5";

    private static async Task<(SslStream Tls, string Head)> AskAsync(Stream stream, string request)
    {
        var tls = new SslStream(stream, false);
        await Within(tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "messages-server", RemoteCertificateValidationCallback = (_, _, _, _) => true }));
        await tls.WriteAsync(Encoding.ASCII.GetBytes(request));
        await tls.FlushAsync();
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await Within(tls.ReadAsync(one).AsTask()) == 1) head.Append((char)one[0]);
        return (tls, head.ToString());
    }

    private static async Task RelayListenerAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-relay-" + Guid.NewGuid().ToString("N")[..12]);
        var socket = Path.Combine(root, "run", "relay.sock");
        Directory.CreateDirectory(Path.Combine(root, "run"));
        // A socket left by an earlier run is removed, not refused.
        File.WriteAllText(socket, "");
        var log = new Lines();
        const string password = "correct horse battery";
        // The door's word on the node: its Tailscale name, the only Host the page socket answers.
        var board = new TailnetBoard(true);
        board.Set(new TailnetView("Running", Name: "messages-server", DnsName: "messages-server.tail1234.ts.net."));
        var host = await NetworkServer.StartAsync(All(new Fake()), new OperationJournal(), "9.9.9",
            new NetworkServerOptions(Path.Combine(root, "data"), new UnmarkedXorProtector(), log.Add)
            {
                BindAddress = "127.0.0.1", Port = 0, KeysFolder = Path.Combine(root, "keys"), PagePassword = password, PasswordGrace = TimeSpan.Zero, MaxPending = 8, MaxPendingPerAddress = 2, RelaySocket = socket,
                Tailnet = board,
            });
        var streams = new List<Stream>();
        try
        {
            Check(log.Count($"^server network listening port={host.Port} relay=on$") == 1, string.Join(" | ", log.All()));
            Check(host.Addresses.Count == 3, "the relay socket or the page socket beside it is not listened on");

            // A device paired over the home network, admitted through the tailnet door: the server says so.
            var token = (await Within(NetworkEndpoint.ClaimAsync(new Uri($"wss://127.0.0.1:{host.Port}{NetworkEndpoint.Target}"), Convert.FromHexString(host.Fingerprint),
                Regex.Match(log.All().Last(line => line.StartsWith("server pairing code=", StringComparison.Ordinal)), "code=(\\S+)").Groups[1].Value, "Phone", "0.0.0-test"))).Token;
            var (tls, head) = await AskAsync(await RelayAsync(socket, "100.101.102.103"),
                $"GET {NetworkEndpoint.Target} HTTP/1.1\r\nHost: messages-server\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))}\r\nSec-WebSocket-Version: 13\r\nAuthorization: {ClientToken.HeaderValue(token)}\r\n\r\n");
            streams.Add(tls);
            Check(head.StartsWith("HTTP/1.1 101", StringComparison.Ordinal), head);
            await Until(() => log.Count("^protocol connection accepted transport=network device=[0-9a-f]{16} ms=\\d+ via=tailnet$") == 1, "the tailnet admission's log line");
            Check(log.Count("^protocol connection accepted transport=network device=[0-9a-f]{16} ms=\\d+$") == 0 && !log.All().Any(line => line.Contains("100.101.102.103", StringComparison.Ordinal)),
                "a home-network connection was said to be the tailnet's, or the device's address was logged");

            // Shared carrier space alone is not trusted. This path is trusted because it came through the private
            // relay.
            using (var browser = new HttpClient(new SocketsHttpHandler
            {
                UseCookies = false, AllowAutoRedirect = false,
                SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
                ConnectCallback = async (_, _) => await RelayAsync(socket, "100.101.102.103", 50001),
            }) { BaseAddress = new Uri("https://messages-server:8787") })
            {
                var login = await Within(browser.GetAsync("/login"));
                Check(login.StatusCode == HttpStatusCode.OK && (await login.Content.ReadAsStringAsync()).Contains("type=\"password\"", StringComparison.Ordinal), login.StatusCode.ToString());
            }

            // A tagged door relays every untagged device on the tailnet, anyone's (relay.go's admit), so what it relays
            // is not the network of the server's owner: no page, and no join asked. Nor before the door has said what
            // its node is.
            foreach (var (view, what) in new (TailnetView? View, string What)[] { (new TailnetView("Running", Name: "messages-server", DnsName: "messages-server.tail1234.ts.net.", Tagged: true), "a tagged door"), (null, "a door not yet heard from") })
            {
                var untrustedBoard = new TailnetBoard(true);
                if (view is not null) untrustedBoard.Set(view);
                var untrustedRoot = Path.Combine(root, "untrusted-" + (view is null ? "unheard" : "tagged"));
                var untrustedSocket = Path.Combine(untrustedRoot, "run", "relay.sock");
                Directory.CreateDirectory(Path.Combine(untrustedRoot, "run"));
                await using var untrusted = await NetworkServer.StartAsync(All(new Fake()), new OperationJournal(), "9.9.9",
                    new NetworkServerOptions(Path.Combine(untrustedRoot, "data"), new UnmarkedXorProtector(), _ => { })
                    {
                        BindAddress = "127.0.0.1", Port = 0, KeysFolder = Path.Combine(untrustedRoot, "keys"), PagePassword = password, PasswordGrace = TimeSpan.Zero, RelaySocket = untrustedSocket,
                        Tailnet = untrustedBoard,
                    });
                // Over either address family: Tailscale's IPv6 range is unique-local, which the home check alone would
                // take as the LAN.
                foreach (var device in new[] { "100.101.102.103", "fd7a:115c:a1e0:ab12:4843:cd96:6201:101" })
                {
                    using (var browser = new HttpClient(new SocketsHttpHandler
                    {
                        UseCookies = false, AllowAutoRedirect = false,
                        SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
                        ConnectCallback = async (_, _) => await RelayAsync(untrustedSocket, device, 50001),
                    }) { BaseAddress = new Uri("https://messages-server:8787") })
                    {
                        var login = await Within(browser.GetAsync("/login"));
                        Check(login.StatusCode != HttpStatusCode.OK && !(await login.Content.ReadAsStringAsync()).Contains("type=\"password\"", StringComparison.Ordinal), what + " gave the page to " + device + ": " + login.StatusCode);
                    }
                    var (refusedTls, refusedHead) = await AskAsync(await RelayAsync(untrustedSocket, device, 50002),
                        $"GET {NetworkEndpoint.Target} HTTP/1.1\r\nHost: messages-server\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))}\r\nSec-WebSocket-Version: 13\r\n{NetworkPairing.JoinHeader}: 1\r\n\r\n");
                    streams.Add(refusedTls);
                    Check(!refusedHead.StartsWith("HTTP/1.1 101", StringComparison.Ordinal), what + " let " + device + " ask to join: " + refusedHead);
                }
            }

            // The page door: a browser on the tailnet's own name, whose TLS (Tailscale's certificate) the door ended on
            // 443, reaches the page socket in plain HTTP behind the same PROXY line. The page answers there and nothing
            // else does; it names the server to a PC by that name with the door's port.
            var pageSocket = TailnetRelay.PageSocket(socket);
            var onNamePort = 50010;
            using (var onName = new HttpClient(new SocketsHttpHandler
            {
                UseCookies = false, AllowAutoRedirect = false,
                ConnectCallback = async (_, _) => await RelayAsync(pageSocket, "100.101.102.103", onNamePort++),
            }) { BaseAddress = new Uri("http://messages-server.tail1234.ts.net") })
            {
                var login = await Within(onName.GetAsync("/login"));
                Check(login.StatusCode == HttpStatusCode.OK && (await login.Content.ReadAsStringAsync()).Contains("type=\"password\"", StringComparison.Ordinal), "the page door's sign-in: " + login.StatusCode);
                Check((await Within(onName.GetAsync(NetworkEndpoint.Target))).StatusCode == HttpStatusCode.NotFound
                    && (await Within(onName.PostAsync(NetworkServer.ReportPath, new StringContent("{}")))).StatusCode == HttpStatusCode.NotFound, "the page door answered more than the page");
                using (var elsewhere = new HttpRequestMessage(HttpMethod.Get, "/login"))
                {
                    elsewhere.Headers.Host = "evil.example";
                    Check((await Within(onName.SendAsync(elsewhere))).StatusCode == HttpStatusCode.NotFound, "the page door answered another Host");
                }
                using var signIn = new HttpRequestMessage(HttpMethod.Post, "/login") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["password"] = password }) };
                signIn.Headers.Add("Origin", "https://messages-server.tail1234.ts.net");
                var signedIn = await Within(onName.SendAsync(signIn));
                var cookie = signedIn.Headers.TryGetValues("Set-Cookie", out var set) ? set.Single() : "";
                Check(signedIn.StatusCode == HttpStatusCode.SeeOther && cookie.StartsWith(ServerPage.CookieName + "=", StringComparison.Ordinal) && cookie.Contains("secure", StringComparison.OrdinalIgnoreCase), "the page door's sign-in: " + cookie);
                using var pair = new HttpRequestMessage(HttpMethod.Get, "/");
                pair.Headers.Add("Cookie", cookie[..cookie.IndexOf(';')]);
                var home = await (await Within(onName.SendAsync(pair))).Content.ReadAsStringAsync();
                Check(home.Contains(">messages-server.tail1234.ts.net:8787<", StringComparison.Ordinal), "the page door named the server without the door's port");
            }

            var (joinTls, joinHead) = await AskAsync(await RelayAsync(socket, "100.101.102.103", 50002),
                $"GET {NetworkEndpoint.Target} HTTP/1.1\r\nHost: messages-server\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))}\r\nSec-WebSocket-Version: 13\r\n{NetworkPairing.JoinHeader}: 1\r\n\r\n");
            streams.Add(joinTls);
            Check(joinHead.StartsWith("HTTP/1.1 101", StringComparison.Ordinal), "the verified tailnet path could not ask to join: " + joinHead);

            // A phone that scanned Add a phone's code pairs through the tailnet door with the code alone, as it would
            // at home.
            var code = host.IssuePairingCode();
            // Codes are checked at most once a second from anywhere (PairingCodes): one too soon after the claim above
            // is told to wait, and tries again.
            string pairHead;
            for (var attempt = 0; ; attempt++)
            {
                var (pairTls, answered) = await AskAsync(await RelayAsync(socket, "100.101.102.104", 50003 + attempt),
                    $"GET {NetworkEndpoint.Target} HTTP/1.1\r\nHost: messages-server\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))}\r\nSec-WebSocket-Version: 13\r\n{NetworkPairing.Header}: {code}\r\n\r\n");
                streams.Add(pairTls);
                pairHead = answered;
                if (!answered.StartsWith("HTTP/1.1 429", StringComparison.Ordinal) || attempt == 2) break;
                // Fixed: the pairing limit's window is real time.
                await Task.Delay(1100);
            }
            Check(pairHead.StartsWith("HTTP/1.1 101", StringComparison.Ordinal) && !host.Pairing.Open, "a pairing code through the tailnet door was not taken: " + pairHead);
            await Until(() => log.Count("^protocol connection accepted transport=network purpose=pairing$") == 2, "the pairing through the door");

            // A line from anywhere but the tailnet, or none at all, ends the connection unread and is counted (the
            // first logged, as every drop).
            int read;
            foreach (var bad in new[] { "PROXY TCP4 192.0.2.50 100.64.0.5 50000 8787\r\n", "GET / HTTP/1.1\r\n" })
            {
                var unix = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await Within(unix.ConnectAsync(new UnixDomainSocketEndPoint(socket)));
                await using var stream = new NetworkStream(unix, ownsSocket: true);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(bad));
                try { read = await Within(stream.ReadAsync(new byte[1]).AsTask()); }
                catch (IOException) { read = 0; }
                Check(read == 0, "a connection with a bad first line was served");
            }
            await Until(() => host.Dropped == 2 && host.Pending == 0, "the bad lines' drops, and the page's connection leaving the door");
            Check(log.Count("^protocol connection dropped reason=relay count=1$") == 1, string.Join(" | ", log.All()));

            // Each tailnet device has its own places in the door (the harness's own connections all come from
            // 127.0.0.1): two idle ones from one fill its share, a third from it is dropped, another device still gets
            // in.
            for (var i = 0; i < 2; i++) streams.Add(await RelayAsync(socket, "100.64.7.7", 51000 + i));
            await Until(() => host.Pending == 2, "two from one tailnet device in the door");
            var third = await RelayAsync(socket, "100.64.7.7", 51002);
            try { read = await Within(third.ReadAsync(new byte[1]).AsTask()); }
            catch (IOException) { read = 0; }
            Check(read == 0, "a third connection from one tailnet device was let in");
            await third.DisposeAsync();
            await Until(() => host.Dropped == 3, "the per-device drop");
            streams.Add(await RelayAsync(socket, "100.64.8.8"));
            await Until(() => host.Pending == 3, "another tailnet device being let in");
            Check(host.Dropped == 3, "another tailnet device was dropped");
            // The same over IPv6, where every device of a tailnet shares one /64 that the door would otherwise count as
            // one machine.
            for (var i = 0; i < 2; i++) streams.Add(await RelayAsync(socket, "fd7a:115c:a1e0:ab12:4843:cd96:6201:101", 52000 + i));
            await Until(() => host.Pending == 5, "two from one IPv6 tailnet device in the door");
            var sixth = await RelayAsync(socket, "fd7a:115c:a1e0:ab12:4843:cd96:6201:101", 52002);
            try { read = await Within(sixth.ReadAsync(new byte[1]).AsTask()); }
            catch (IOException) { read = 0; }
            Check(read == 0, "a third connection from one IPv6 tailnet device was let in");
            await sixth.DisposeAsync();
            await Until(() => host.Dropped == 4, "the IPv6 per-device drop");
            streams.Add(await RelayAsync(socket, "fd7a:115c:a1e0:ab12:4843:cd96:6201:202"));
            await Until(() => host.Pending == 6, "another IPv6 tailnet device of the same /64 being let in");
            Check(host.Dropped == 4, "another IPv6 tailnet device was dropped as the first one's /64");
            // Browsers on the page socket wait in a door of their own: two from a device that has a connection in the
            // relay's door take none of its places there.
            for (var i = 0; i < 2; i++) streams.Add(await RelayAsync(TailnetRelay.PageSocket(socket), "100.64.8.8", 53000 + i));
            await Until(() => host.Pending == 8, "two browsers from one device in the page's door");
            streams.Add(await RelayAsync(socket, "100.64.8.8", 53010));
            await Until(() => host.Pending == 9, "the device let into the relay's door beside its browsers");
            Check(host.Dropped == 4, "a device's browsers took its places in the relay's door");
            Console.WriteLine("PASS The relay socket serves the same routes behind the same TLS: a tailnet device is admitted with its token (logged via=tailnet), the page sees it as a home address, each device (IPv4 or IPv6) has its own places in the door, and a bad first line is dropped unread");
        }
        finally
        {
            foreach (var stream in streams) await stream.DisposeAsync();
            await host.DisposeAsync();
            try { Directory.Delete(root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void Routes()
    {
        foreach (var (line, where) in new[]
        {
            ("tailnet login url=https://login.tailscale.com/a/1a2b3c4d5e6f", "console"),
            ("tailnet login url=https://headscale.example.net:8443/register/nodekey:abc", "console"),
            ("tailnet lock sign node_key=nodekey:" + new string('a', 64), "console"),
            ("tailnet state=Running", "log"),
            ("tailnet starting", "log"),
            ("tailnet paths direct=1 relayed=0", "log"),
            ("tailnet key expires_days=-3", "log"),
            ("tailnet connection refused reason=other_user count=100", "log"),
            // The page's report: held for the page alone (it names the tailnet's owner and carries the sign-in link),
            // never a log.
            ("tailnet page {\"state\":\"Running\",\"owner\":\"owner@example.com\"}", "page"),
            // It names the tailnet's devices, so it may run past other lines' 1,024 characters (13 devices did), up to
            // 64 KiB.
            ("tailnet page {" + new string('a', 1100) + "}", "page"),
            ("tailnet page {" + new string('a', 70_000) + "}", "unreadable"),
            // Never in the server's log: a link (the sign-in is a secret's worth), an address, a name, anything not the
            // door's form.
            ("tailnet login url=http://login.tailscale.com/a/1a2b", "unreadable"),
            ("tailnet login url=https://login.tailscale.com/a/1a2b <b>", "unreadable"),
            ("tailnet login url=abc123", "unreadable"),
            // Signed out while running, and Use another Tailscale account: fixed words.
            ("tailnet login asked reason=signed_out", "log"),
            ("tailnet login failed reason=interactive", "log"),
            ("tailnet logged_out", "log"),
            ("tailnet page_door listening", "log"),
            ("tailnet page_door failed reason=listen", "log"),
            ("tailnet stopped reason=forget", "log"),
            ("tailnet lock sign node_key=nodekey:short", "unreadable"),
            ("tailnet peer 100.64.1.2", "unreadable"),
            ("tailnet peer name=Dave's-phone", "unreadable"),
            ("panic: runtime error", "unreadable"),
            ("tailnet state=" + new string('A', 1100), "unreadable"),
        })
            Check(TailnetDoor.Route(line) == where, $"{line} went to {TailnetDoor.Route(line)}");
        var start = TailnetDoor.StartInfo("messages-tailnet", "/keys/Tailnet", "/tmp/messages-tailnet/relay.sock", "messages-server", 8787);
        Check(start.ArgumentList.SequenceEqual(["--state", "/keys/Tailnet", "--socket", "/tmp/messages-tailnet/relay.sock", "--page-socket", "/tmp/messages-tailnet/page.sock", "--hostname", "messages-server", "--port", "8787"]));
        // Linux: the parent watch's process id; Windows (the PC's own server): SystemRoot, which a Go program needs to
        // find the system's libraries.
        Check(start.Environment.Count == (OperatingSystem.IsLinux() || OperatingSystem.IsWindows() ? 1 : 0) && start.RedirectStandardInput && start.RedirectStandardOutput && start.RedirectStandardError,
            "the door inherits the server's environment: " + string.Join(",", start.Environment.Keys));
        // With an auth key (MESSAGES_TAILNET_AUTHKEY) the door is told to read it from its input: the key is in no
        // argument and no variable.
        var keyed = TailnetDoor.StartInfo("messages-tailnet", "/keys/Tailnet", "/tmp/messages-tailnet/relay.sock", "messages-server", 8787, authKeyOnInput: true);
        Check(keyed.ArgumentList[^1] == "--authkey-stdin" && keyed.ArgumentList.Count == start.ArgumentList.Count + 1 && keyed.Environment.Count == start.Environment.Count);
        foreach (var (key, looks) in new (string?, bool)[] { ("tskey-auth-kAbc123CNTRL-xyz789", true), ("tskey-abcdef12", true), (null, false), ("", false), ("hunter2-not-a-key", false),
            ("tskey-auth-has space", false), ("tskey-auth-x\ntailnet login url=https://evil.example/", false), ("tskey-auth-" + new string('a', 600), false) })
            Check(TailnetDoor.LooksLikeAuthKey(key) == looks, $"auth key form {key?.Length}");
        Check(TailnetDoor.Route("tailnet authkey=given") == "log" && TailnetDoor.Route("tailnet authkey refused reason=form") == "log");
        Console.WriteLine("PASS The door's sign-in link and Tailnet Lock key go to the container's own log only, its report for the page to the page alone, its fixed-word lines to the server's, anything else nowhere; it starts with an empty environment, and an auth key goes on its input alone");
    }

    private static async Task SupervisorAsync()
    {
        var log = new Lines();
        var shown = new Lines();
        Check(TailnetDoor.Start("messages-tailnet", "state", "relay.sock", "Bad_Name", 8787, log.Add, shown.Add) is null && log.Count("^server tailnet refused reason=name$") == 1);
        Check(TailnetDoor.Start(Path.Combine(Path.GetTempPath(), "no-such-door-" + Guid.NewGuid().ToString("N")), "state", "relay.sock", "messages-server", 8787, log.Add, shown.Add) is null
            && log.Count("^server tailnet refused reason=no_door$") == 1);
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("PASS The door supervisor refuses a bad name and a missing door (its process checks use cmd.exe, so they run on Windows only)");
            return;
        }
        var root = Path.Combine(Path.GetTempPath(), "messages-door-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var stand = Path.Combine(root, "messages-tailnet.exe");
        File.WriteAllText(stand, "");
        var wait = TailnetDoor.FirstWait;
        try
        {
            // A door that says what a real one does and then waits for its input to end, as main.go does. The report is
            // printed from a file: cmd.exe keeps the backslashes .NET puts before the quotes of an argument.
            var report = Path.Combine(root, "report.txt");
            File.WriteAllText(report, "tailnet page {\"state\":\"NeedsLogin\",\"login\":\"https://login.tailscale.com/a/0123abcd\",\"owner\":\"owner@example.com\"}" + Environment.NewLine);
            Process Talking(System.Diagnostics.ProcessStartInfo given) => Stand(given, "echo tailnet starting& echo tailnet state=NeedsLogin& echo tailnet login url=https://login.tailscale.com/a/0123abcd"
                + "& type " + report + "& echo 100.64.1.2 leaked& more >nul");
            var board = new TailnetBoard(true);
            var door = TailnetDoor.Start(stand, Path.Combine(root, "Tailnet"), "relay.sock", "messages-server", 8787, log.Add, shown.Add, Talking, board);
            Check(door is not null && Directory.Exists(Path.Combine(root, "Tailnet")));
            await Until(() => log.Count("^tailnet state=NeedsLogin$") == 1 && shown.Count("^tailnet login url=") == 1, "the door's lines");
            Check(log.Count("^server tailnet started$") == 1 && log.Count("login") == 0 && shown.All().Length == 1, "the sign-in link reached the server's log");
            // The report for the page reaches the page's board, and neither log: it names the tailnet's owner and
            // carries the link.
            await Until(() => board.Latest is { NeedsLogin: true }, "the door's report on the board");
            Check(board.Latest is { Login: "https://login.tailscale.com/a/0123abcd", Owner: "owner@example.com" }
                && !log.All().Concat(shown.All()).Any(line => line.Contains("owner@example.com", StringComparison.Ordinal) || line.Contains("tailnet page", StringComparison.Ordinal)), "the report reached a log");
            var clock = Stopwatch.StartNew();
            await door!.StopAsync();
            Check(clock.Elapsed < TailnetDoor.StopWait && log.Count("^server tailnet stop forced$") == 0, "the door did not end with its input");
            Check(log.Count("^server tailnet stopped code=0 unreadable_lines=1$") == 1, string.Join(" | ", log.All()));
            Check(board.Latest is null, "a stopped door's last report still showed");
            Check(!log.All().Concat(shown.All()).Any(line => line.Contains("100.64.1.2", StringComparison.Ordinal)), "a line outside the door's form was passed on");

            // One that ends by itself is started again after its wait, doubling.
            TailnetDoor.FirstWait = TimeSpan.FromMilliseconds(30);
            var quitting = new Lines();
            var again = TailnetDoor.Start(stand, Path.Combine(root, "Tailnet"), "relay.sock", "messages-server", 8787, quitting.Add, shown.Add, given => Stand(given, "exit 7"));
            await Until(() => quitting.Count("^server tailnet started$") >= 3, "the door started again");
            await again!.StopAsync();
            Check(quitting.Count("^server tailnet exited code=7 restart_s=1$") >= 2 && quitting.Count("^server tailnet start failed") == 0, string.Join(" | ", quitting.All()));

            // An auth key reaches the door as its input's first line, and the door still ends when the input ends; a
            // key not of Tailscale's form is never handed on.
            TailnetDoor.FirstWait = wait;
            const string Key = "tskey-auth-kAbc123CNTRL-xyz789";
            var keyed = new Lines();
            System.Diagnostics.ProcessStartInfo? seen = null;
            var given = TailnetDoor.Start(stand, Path.Combine(root, "Tailnet"), "relay.sock", "messages-server", 8787, keyed.Add, shown.Add,
                info => { seen = info; return Stand(info, "set /p K=& (if !K!==" + Key + " (echo tailnet authkey=given) else (echo tailnet authkey refused reason=form))& more >nul", delayed: true); },
                authKey: Key);
            await Until(() => keyed.Count("^tailnet authkey=given$") == 1, "the door read its key");
            await given!.StopAsync();
            Check(keyed.Count("^server tailnet stopped code=0") == 1 && keyed.Count("^server tailnet stop forced$") == 0, string.Join(" | ", keyed.All()));
            Check(seen is { } info && info.ArgumentList.Contains("--authkey-stdin") && !info.ArgumentList.Any(argument => argument.Contains("tskey", StringComparison.Ordinal))
                && !info.Environment.Values.Any(value => value?.Contains("tskey", StringComparison.Ordinal) == true), "the key went somewhere but the door's input");
            Check(!keyed.All().Concat(shown.All()).Any(line => line.Contains(Key, StringComparison.Ordinal)), "the key reached a log");
            var refused = new Lines();
            System.Diagnostics.ProcessStartInfo? plain = null;
            var unkeyed = TailnetDoor.Start(stand, Path.Combine(root, "Tailnet"), "relay.sock", "messages-server", 8787, refused.Add, shown.Add,
                info => { plain = info; return Stand(info, "more >nul"); }, authKey: "not a key");
            await Until(() => refused.Count("^server tailnet started$") == 1, "the door without a key");
            await unkeyed!.StopAsync();
            Check(refused.Count("^server tailnet authkey refused reason=form$") == 1 && plain is { } bare && !bare.ArgumentList.Contains("--authkey-stdin")
                && !refused.All().Any(line => line.Contains("not a key", StringComparison.Ordinal)), string.Join(" | ", refused.All()));
            // The way out (Hermes on another computer): each run is given a new secret for its dial door on its input,
            // after the key, and the way out opens on the port that run says and closes when it ends. The secret
            // reaches no log. (The key goes first when there is one, as above: two "set /p" in a row lose a line on a
            // pipe, so this stand-in reads only the one.)
            var dialing = new Lines();
            var outbound = new MessageLink.Server.TailnetOutbound();
            var dialer = TailnetDoor.Start(stand, Path.Combine(root, "Tailnet"), "relay.sock", "messages-server", 8787, dialing.Add, shown.Add,
                info => Stand(info, "set /p L=& (if \"!L:~0,5!\"==\"dial \" if not \"!L:~68,1!\"==\"\" if \"!L:~69,1!\"==\"\" (echo tailnet dial port=4242))& more >nul", delayed: true),
                outbound: outbound);
            await Until(() => outbound.IsOpen, "the way out opened on the door's port");
            await dialer!.StopAsync();
            Check(!outbound.IsOpen, "the way out stayed open after its door ended");
            Check(dialing.Count("^tailnet dial port=4242$") == 1 && !dialing.All().Concat(shown.All()).Any(line => Regex.IsMatch(line, "[0-9a-f]{64}")), string.Join(" | ", dialing.All()));
            Check(TailnetDoor.DialPort("tailnet dial port=4242") == 4242 && TailnetDoor.DialPort("tailnet dial port=0") is null && TailnetDoor.DialPort("tailnet dial port=65536") is null
                && TailnetDoor.DialPort("tailnet dial port=+1") is null && TailnetDoor.DialPort("tailnet dial port=") is null && TailnetDoor.DialPort("tailnet listening port=8787") is null);
            // Use another Tailscale account: "logout" on the running door's input; it signs out and ends with the
            // forget code, its state folder is emptied (a link in it unlinked, never followed), and it starts again at
            // once, so it asks for a new sign-in. With no door running there is nothing to ask.
            TailnetDoor.FirstWait = TimeSpan.FromSeconds(30);
            var forgetting = new Lines();
            var state = Path.Combine(root, "Forget");
            Directory.CreateDirectory(Path.Combine(state, "logs"));
            File.WriteAllText(Path.Combine(state, "tailscaled.state"), "{}");
            File.WriteAllText(Path.Combine(state, "logs", "x.log"), "");
            var outside = Path.Combine(root, "Outside");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "keep.txt"), "kept");
            var linked = false;
            try { Directory.CreateSymbolicLink(Path.Combine(state, "link"), outside); linked = true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            var signBoard = new TailnetBoard(true);
            Check(signBoard.SignOut is null, "a board with no door offered to sign out");
            var runs = 0;
            var signing = TailnetDoor.Start(stand, state, "relay.sock", "messages-server", 8787, forgetting.Add, shown.Add, info =>
            {
                Interlocked.Increment(ref runs);
                return Stand(info, "echo tailnet listening port=8787& set /p L=& (if !L!==logout (echo tailnet logged_out& exit 3) else (more >nul))", delayed: true);
            }, signBoard);
            await Until(() => forgetting.Count("^tailnet listening port=8787$") == 1, "the door's first run");
            Check(signBoard.SignOut?.Invoke() == true, "the running door was not asked to sign out");
            await Until(() => forgetting.Count("^server tailnet forgotten$") == 1 && forgetting.Count("^tailnet listening port=8787$") == 2, "the door forgotten and started again");
            Check(runs == 2 && forgetting.Count("^server tailnet sign_out asked$") == 1 && forgetting.Count("^tailnet logged_out$") == 1
                && forgetting.Count("^server tailnet exited code=3 reason=sign_out$") == 1, string.Join(" | ", forgetting.All()));
            Check(Directory.Exists(state) && Directory.GetFileSystemEntries(state).Length == 0, "the door's state was not forgotten");
            Check(File.Exists(Path.Combine(outside, "keep.txt")) || !linked, "forgetting followed a link out of the state folder");
            await signing!.StopAsync();
            Check(signBoard.SignOut?.Invoke() == false, "a stopped door was asked to sign out");
            // Reset server on a PC's own server: the same sign-out, waited for, and the door stays off afterwards; with
            // none running it says so.
            var leavingLines = new Lines();
            var leaveState = Path.Combine(root, "Leave");
            Directory.CreateDirectory(leaveState);
            File.WriteAllText(Path.Combine(leaveState, "tailscaled.state"), "{}");
            var leaveBoard = new TailnetBoard(true);
            var leaveRuns = 0;
            var leaving = TailnetDoor.Start(stand, leaveState, "relay.sock", "messages-server", 8787, leavingLines.Add, shown.Add, info =>
            {
                Interlocked.Increment(ref leaveRuns);
                return Stand(info, "echo tailnet listening port=8787& set /p L=& (if !L!==logout (echo tailnet logged_out& exit 3) else (more >nul))", delayed: true);
            }, leaveBoard);
            await Until(() => leavingLines.Count("^tailnet listening port=8787$") == 1, "the door to leave");
            Check(leaveBoard.Leave is { } leaveNow && await leaveNow(TimeSpan.FromSeconds(4)), "the door did not leave");
            // Fixed: nothing signals that the code under test decided to do nothing.
            await Task.Delay(300);
            Check(leaveRuns == 1 && leavingLines.Count("^server tailnet left$") == 1 && leavingLines.Count("^server tailnet forgotten$") == 1 &&
                Directory.GetFileSystemEntries(leaveState).Length == 0, string.Join(" | ", leavingLines.All()));
            Check(await leaveBoard.Leave!(TimeSpan.FromSeconds(1)) == false, "a door that left was asked again");
            await leaving!.StopAsync();
            // A sign-out Tailscale did not confirm (offline): the door still ends with the forget code, but the reset
            // is told it did not leave, so the page says to remove the PC by hand. Two resets at once share the one
            // leave.
            var failingLines = new Lines();
            var failState = Path.Combine(root, "LeaveFails");
            Directory.CreateDirectory(failState);
            var failBoard = new TailnetBoard(true);
            var failing = TailnetDoor.Start(stand, failState, "relay.sock", "messages-server", 8787, failingLines.Add, shown.Add, info =>
                Stand(info, "echo tailnet listening port=8787& set /p L=& (if !L!==logout (ping -n 2 127.0.0.1 >nul& echo tailnet logout failed reason=logout& exit 3) else (more >nul))", delayed: true), failBoard);
            await Until(() => failingLines.Count("^tailnet listening port=8787$") == 1, "the door whose sign-out fails");
            var first = failBoard.Leave!(TimeSpan.FromSeconds(6));
            var second = failBoard.Leave!(TimeSpan.FromSeconds(6));
            Check(!await first && !await second && failingLines.Count("^server tailnet sign_out asked$") == 1 && failingLines.Count("^server tailnet left$") == 1,
                string.Join(" | ", failingLines.All()));
            await failing!.StopAsync();            var page = RepoSource("src", "MessageLink.Server.Network", "ServerPage.Backups.cs");
            var reset = page[page.IndexOf("private async Task ResetAsync", StringComparison.Ordinal)..];
            Check(reset.Contains("tailnetOutcome == \"not_left\" ? Para(", StringComparison.Ordinal) && reset.IndexOf("SignOutAll", StringComparison.Ordinal) < reset.IndexOf("await leave(TailnetLeaveWait)", StringComparison.Ordinal) &&
                reset.IndexOf("await leave(TailnetLeaveWait)", StringComparison.Ordinal) < reset.IndexOf("ServerRestore.StageResetAsync", StringComparison.Ordinal) &&
                reset.Contains("if (ResetLeavesTailnet)", StringComparison.Ordinal), "the reset does not leave the tailnet before it is staged");
            Check(RepoSource("src", "MessageLink.Server.Windows", "ServerNetwork.cs").Contains("DesktopTrust = true, ResetLeavesTailnet = true,", StringComparison.Ordinal) &&
                RepoSource("src", "MessageLink.Server.Network", "NetworkServerOptions.cs").Contains("public bool ResetLeavesTailnet { get; init; }", StringComparison.Ordinal) &&
                !Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", "MessageLink.Server.Linux"), "*.cs", SearchOption.AllDirectories).Any(file => File.ReadAllText(file).Contains("ResetLeavesTailnet", StringComparison.Ordinal)),
                "only the PC's own server leaves the tailnet on a reset");
            // On Windows, the default launcher places the door in HelperJob so it ends with MessageLinkServer.exe
            // however the server exits, and logs if job assignment fails.
            var doorSource = RepoSource("src", "MessageLink.Server.Linux", "TailnetDoor.cs");
            Check(doorSource.Contains("launch ?? (info => LaunchDoor(info, log))", StringComparison.Ordinal) &&
                doorSource.Contains("var process = HelperJob.Start(start);", StringComparison.Ordinal) &&
                doorSource.Contains("var placement = HelperJob.Assign(process);", StringComparison.Ordinal) &&
                doorSource.Contains("log($\"server tailnet job={placement}\");", StringComparison.Ordinal),
                "the tailnet door is not assigned to HelperJob with failure logging on Windows");
            Console.WriteLine("PASS Reset server on a PC's own server signs the tailnet door out of Tailscale and forgets it before the reset is staged, and the door stays off; a Linux server keeps its node");
            TailnetDoor.FirstWait = wait;
            Console.WriteLine("PASS The door supervisor refuses a bad name and a missing door, passes the door's lines on and its report to the page's board, ends it by ending its input (no kill), starts one that ended again after a doubling wait, hands an auth key to the door on its input alone, and on Use another Tailscale account signs it out, forgets its state and starts it again at once");
        }
        finally
        {
            TailnetDoor.FirstWait = wait;
            try { Directory.Delete(root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // The stand-in: cmd.exe running a line, with the door's pipes.
    // With delayed, !NAME! reads a variable set earlier on the same line (set /p).
    private static Process Stand(System.Diagnostics.ProcessStartInfo given, string commands, bool delayed = false)
    {
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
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

    private static void Packaging()
    {
        static string Read(params string[] parts) => File.ReadAllText(Path.Combine([RepositoryRoot(), .. parts])).ReplaceLineEndings("\n");
        foreach (var image in new[] { "Dockerfile" })
        {
            var dockerfile = Read("docker", "messages-server", image);
            Check(dockerfile.Contains(" AS tailnet-door\n", StringComparison.Ordinal) && dockerfile.Contains("COPY helpers/Tailnet/door/ ./", StringComparison.Ordinal)
                && dockerfile.Contains("COPY --from=tailnet-door /out/messages-tailnet /app/messages-tailnet", StringComparison.Ordinal)
                && dockerfile.Contains("COPY --from=tailnet-door /out/licenses/ /app/licenses/tailnet/", StringComparison.Ordinal), image + " does not build the tailnet door with its licences");
        }
        var template = System.Xml.Linq.XDocument.Load(Path.Combine(RepositoryRoot(), "docker", "messages-server", "unraid", "messages-server.xml"));
        Check(template.Descendants("Config").SingleOrDefault(config => (string?)config.Attribute("Target") == "MESSAGES_TAILNET") is { } field && field.Value == "0"
            && (string?)field.Attribute("Default") == "0", "the Unraid template has no tailnet switch, or it is on by default");
        var install = Read("docker", "messages-server", "install-unraid.sh");
        Check(install.Contains("Target=\"MESSAGES_TAILNET\"", StringComparison.Ordinal) && install.Contains("-e MESSAGES_TAILNET=", StringComparison.Ordinal), "the install script drops the tailnet switch");
        var compose = Read("docker", "messages-server", "compose.yaml");
        Check(compose.Contains("MESSAGES_TAILNET:", StringComparison.Ordinal) && compose.Contains("MESSAGES_TAILNET_AUTHKEY:", StringComparison.Ordinal)
            && compose.Contains(":/backups\"", StringComparison.Ordinal), "compose lacks the tailnet's switch, its auth key or the backups folder");
        Check(template.Descendants("Config").Any(config => (string?)config.Attribute("Target") == "/backups")
            && template.Descendants("Config").SingleOrDefault(config => (string?)config.Attribute("Target") == "MESSAGES_TAILNET_AUTHKEY") is { } key && (string?)key.Attribute("Mask") == "true",
            "the Unraid template lacks the backups path, or shows the auth key");
        // The auth key is taken out of the server's environment before any helper can start, and never kept in the
        // options (whose text would print it).
        var program = Read("src", "MessageLink.Server.Linux", "Program.cs");
        Check(program.IndexOf("Environment.SetEnvironmentVariable(TailnetAuthKeyVariable, null);", StringComparison.Ordinal) is var cleared and > 0
            && cleared < program.IndexOf("LinuxServerOptions.Parse(args", StringComparison.Ordinal)
            && !Read("src", "MessageLink.Server.Linux", "LinuxServerOptions.cs").Contains("environment(\"MESSAGES_TAILNET_AUTHKEY\")", StringComparison.Ordinal), "helpers could inherit the auth key");
        // The Linux package (bare Linux, LXC, Proxmox) carries the door the server starts beside itself, and install.sh
        // refuses a package without it.
        Check(Read("tools", "Build-ServerTarball.ps1").Contains("Exe = 'messages-tailnet'", StringComparison.Ordinal)
            && Read("docker", "messages-server", "systemd", "install.sh").Contains("messages-tailnet", StringComparison.Ordinal), "the Linux package has no tailnet door");
        Check(Read(".github", "dependabot.yml").Contains("      - /helpers/Tailnet/door\n", StringComparison.Ordinal), "Dependabot does not watch the door's Tailscale");
        // A change to the door alone (a Tailscale security release) must rebuild the images servers pull.
        Check(Read(".github", "workflows", "messages-server.yml").Contains("      - 'helpers/Tailnet/door/**'\n", StringComparison.Ordinal), "the image workflow does not rebuild for the door");
        var watch = Read("helpers", "Tailnet", "door", "parentwatch_linux.go");
        Check(watch.StartsWith("//go:build linux", StringComparison.Ordinal) && watch.Contains("PR_SET_PDEATHSIG", StringComparison.Ordinal) && watch.Contains("MESSAGES_HELPER_PARENT_PID", StringComparison.Ordinal),
            "the door does not follow the server's death");
        var main = Read("helpers", "Tailnet", "door", "main.go");
        // Its input read to the end (commands, go test's TestCommands), then the node closed.
        Check(main.Contains("logtail.Disable()", StringComparison.Ordinal) && Regex.IsMatch(main, @"commands\(input, func\(\) \{[\s\S]*?\}\)\s*cancel\(\)\s*listener\.Close\(\)"),
            "the door uploads Tailscale's log or ignores its input ending");
        Check(Read("src", "MessageLink.Server.Linux", "LinuxServerRun.cs") is var run
            && run.IndexOf("await network.StopAsync(", StringComparison.Ordinal) < run.IndexOf("await doors.StopAsync()", StringComparison.Ordinal), "the door stops before the host's drain");
        Console.WriteLine("PASS Both images build the tailnet door from source with its modules' licences; the Unraid template, the install script and compose carry its switch, off; Dependabot watches it and a change to it rebuilds the images; it ends with the server, uploads nothing, and stops after the host's drain");
    }
}
