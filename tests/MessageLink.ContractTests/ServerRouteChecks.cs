using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using MessageLink.Core.Services;
using MessageLink.Server.Network;
using MessageLink.Protocol;
using static ProtocolTransportChecks;

// The client's routes to a server: the tailnet node's local door (TailnetDial, the same preamble and one-byte answer as
// android/tailnet/door.go), the dialer that races a server's routes (home and tailnet) with the pin as the whole of the
// trust, and NetworkEndpoint over a dialed connection, end to end against a real network host on 127.0.0.1 through a
// stand-in door. Nothing here reaches Tailscale: the door is a TcpListener in this process.
internal static class ServerRouteChecks
{
    public static async Task RunAsync()
    {
        Targets();
        await DoorAsync();
        await DoorSilenceAsync();
        await RacesAsync();
        await HeadStartAsync();
        await FailuresAsync();
        await LosersAsync();
        await InvokerRulesAsync();
        await EndToEndAsync();
        await ProbeAsync();
    }

    // What .NET allows beside an HttpMessageInvoker, which NetworkEndpoint's dialed path relies on (measured on .NET
    // 10): the proxy (other than null), the certificate callback, client certificates, credentials and cookies are
    // refused with ArgumentException before any connection is made; the HTTP version, keep-alive, response details and
    // a request header are not. An invoker given to ConnectAsync is never disposed by the socket.
    private static async Task InvokerRulesAsync()
    {
        var connects = 0;
        using var invoker = new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = (_, _) => { Interlocked.Increment(ref connects); return ValueTask.FromException<Stream>(new IOException("no connection here")); },
        });
        var uri = new Uri("ws://server.lan:8787/v1/socket");
        async Task<Exception?> Connect(Action<ClientWebSocketOptions> set)
        {
            using var socket = new ClientWebSocket();
            set(socket.Options);
            return await Catch(() => socket.ConnectAsync(uri, invoker, CancellationToken.None));
        }
        foreach (var set in new Action<ClientWebSocketOptions>[] { o => o.RemoteCertificateValidationCallback = (_, _, _, _) => true, o => o.Proxy = new WebProxy("http://127.0.0.1:9"),
            o => o.Credentials = new NetworkCredential("a", "b"), o => o.UseDefaultCredentials = true, o => o.Cookies = new CookieContainer() })
            Check(await Connect(set) is ArgumentException);
        Check(connects == 0, "a refused option still connected");
        var allowed = await Connect(o =>
        {
            o.Proxy = null;
            o.HttpVersion = HttpVersion.Version11;
            o.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
            o.KeepAliveInterval = NetworkEndpoint.KeepAlive;
            o.KeepAliveTimeout = NetworkEndpoint.KeepAlive;
            o.CollectHttpResponseDetails = true;
            o.SetRequestHeader("Authorization", "Bearer x");
        });
        Check(allowed is WebSocketException { InnerException: HttpRequestException { InnerException: IOException } } && connects == 1, allowed?.ToString());
        // Still usable after two sockets were done with it: the socket does not own it.
        Check(await Connect(_ => { }) is WebSocketException && connects == 2);
        Console.WriteLine("PASS Beside an invoker .NET refuses the proxy, the certificate callback, credentials and cookies before connecting, takes the endpoint's other options, and leaves the invoker to its owner");
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(4);

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerRouteChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Patience) throw new TimeoutException(what + " never held");
            await Task.Delay(5);
        }
    }

    private static async Task<Exception?> Catch(Func<Task> action)
    {
        try { await action().WaitAsync(Patience); return null; }
        catch (Exception ex) { return ex; }
    }

    private sealed class Lines
    {
        private readonly List<string> lines = [];
        public void Add(string line) { lock (lines) lines.Add(line); }
        public string[] All() { lock (lines) return [.. lines]; }
        public int Count(string pattern) => All().Count(line => Regex.IsMatch(line, pattern));
    }

    private sealed class Xor : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 10, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // A stream that says when it was closed: the dialer and the endpoint must close every connection they do not hand
    // out, and only those.
    private sealed class Tracked(Stream inner) : Stream
    {
        private int disposed;
        public bool Disposed => Volatile.Read(ref disposed) == 1;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => inner.WriteAsync(buffer, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.WriteAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            Volatile.Write(ref disposed, 1);
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
        public override async ValueTask DisposeAsync()
        {
            Volatile.Write(ref disposed, 1);
            await inner.DisposeAsync();
            GC.SuppressFinalize(this);
        }
    }

    private static X509Certificate2 Certificate(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        // Through PKCS#12, so SChannel can use the key on the server side.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    private static readonly Lazy<X509Certificate2> Right = new(() => Certificate("server"));
    private static readonly Lazy<X509Certificate2> Wrong = new(() => Certificate("other"));
    private static byte[] Pin(X509Certificate certificate) => certificate.GetCertHash(HashAlgorithmName.SHA256);

    // A TLS server on 127.0.0.1 that finishes the handshake with its certificate and then holds the connection,
    // counting both.
    private sealed class Tls : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly X509Certificate2 certificate;
        private int accepted, handshakes, bytesAfter;
        public int Accepted => Volatile.Read(ref accepted);
        public int Handshakes => Volatile.Read(ref handshakes);
        /// <summary>What any client wrote after its handshake, in bytes.</summary>
        public int BytesAfter => Volatile.Read(ref bytesAfter);
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public Tls(X509Certificate2 certificate)
        {
            this.certificate = certificate;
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
                Interlocked.Increment(ref accepted);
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
        }

        public ServerRoute Route(string kind, List<Tracked>? opened = null, Func<CancellationToken, Task>? before = null, Action? called = null, bool heed = true) => new(kind, async cancellationToken =>
        {
            called?.Invoke();
            if (before is not null) await before(cancellationToken);
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try { await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, Port), heed ? cancellationToken : CancellationToken.None); }
            catch { socket.Dispose(); throw; }
            var stream = new Tracked(new NetworkStream(socket, true));
            if (opened is not null) lock (opened) opened.Add(stream);
            return stream;
        });

        public ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            return ValueTask.CompletedTask;
        }
    }

    // A route that fails at once the way a home address away from home or a door does.
    private static ServerRoute Failing(string kind, Func<Exception> error, Action? called = null) =>
        new(kind, _ => { called?.Invoke(); return Task.FromException<Stream>(error()); });

    private static SocketException Refused() => new((int)SocketError.ConnectionRefused);

    // The phone's and the PC's door, stood in for: the secret, a length byte and the target; then one answer byte and,
    // on Open, the bytes passed on.
    private sealed class Door : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private int wrongSecrets, passed;
        public byte[] Secret { get; } = RandomNumberGenerator.GetBytes(TailnetDial.SecretLength);
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public ConcurrentQueue<string> Targets { get; } = new();
        public int WrongSecrets => Volatile.Read(ref wrongSecrets);
        public int Passed => Volatile.Read(ref passed);
        /// <summary>The answer for a target, and on Open the port on 127.0.0.1 it is passed on to. Null answers nothing
        /// at all.</summary>
        public Func<string, (TailnetAnswer Answer, int Port)?> Decide { get; set; } = _ => (TailnetAnswer.NoDevice, 0);

        public Door()
        {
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
                _ = Task.Run(() => PassAsync(socket));
            }
        }

        private async Task PassAsync(Socket socket)
        {
            try
            {
                using var near = new NetworkStream(socket, true);
                var head = new byte[TailnetDial.SecretLength + 1];
                await near.ReadExactlyAsync(head, stop.Token);
                if (!CryptographicOperations.FixedTimeEquals(head.AsSpan(0, TailnetDial.SecretLength), Secret) || head[^1] == 0)
                {
                    Interlocked.Increment(ref wrongSecrets);
                    return;
                }
                var target = new byte[head[^1]];
                await near.ReadExactlyAsync(target, stop.Token);
                var text = Encoding.ASCII.GetString(target);
                Targets.Enqueue(text);
                if (Decide(text) is not { } decided)
                {
                    await Task.Delay(Timeout.Infinite, stop.Token);
                    return;
                }
                if (decided.Answer != TailnetAnswer.Open)
                {
                    await near.WriteAsync(new[] { (byte)decided.Answer }, stop.Token);
                    return;
                }
                using var farSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await farSocket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, decided.Port), stop.Token);
                using var far = new NetworkStream(farSocket, true);
                await near.WriteAsync(new[] { (byte)TailnetAnswer.Open }, stop.Token);
                Interlocked.Increment(ref passed);
                // Both ways until either side is done, the half-close passed on, then a moment for the other (a
                // WebSocket's closing frames), as door.go's splice.
                async Task Copy(NetworkStream from, NetworkStream to, Socket toSocket)
                {
                    try { await from.CopyToAsync(to, stop.Token); toSocket.Shutdown(SocketShutdown.Send); }
                    catch (Exception) { }
                }
                var up = Copy(near, far, farSocket);
                var down = Copy(far, near, socket);
                await Task.WhenAny(up, down);
                await Task.WhenAny(Task.WhenAll(up, down), Task.Delay(2000));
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

    // ---- The door's client ----

    private static void Targets()
    {
        Check(TailnetDial.Target("server", null, 8787) == "server:8787");
        Check(TailnetDial.Target("messages-server", "nAbC123CNTRL", 443) == "messages-server/nAbC123CNTRL:443");
        Check(TailnetDial.Target("100.101.102.103", null, 8787) == "100.101.102.103:8787");
        Check(TailnetDial.Target("fd7a:115c:a1e0::1", null, 8787) == "[fd7a:115c:a1e0::1]:8787");
        Check(TailnetDial.Target("[fd7a:115c:a1e0::1]", "n1", 8787) == "[fd7a:115c:a1e0::1/n1]:8787");
        foreach (var (name, id, port) in new (string, string?, int)[] { ("", null, 1), ("a/b", null, 1), ("a:b", null, 1), ("a", "", 1), ("a", "x/y", 1), ("a", "x:y", 1),
            ("a", new string('n', 65), 1), ("a", null, 0), ("a", null, 65536) })
            Check(Catch(() => Task.FromResult(TailnetDial.Target(name, id, port))).Result is ArgumentException, $"took {name}/{id}:{port}");
        Check(TailnetDial.Word(TailnetAnswer.SignedOut) == "signedout" && TailnetDial.Word(TailnetAnswer.OtherDevice) == "otherdevice");
        Check(Enum.GetValues<TailnetAnswer>().Select(answer => (byte)answer).SequenceEqual(new byte[] { 0, 1, 2, 3, 4, 5, 6 }), "the answers are not door.go's");
        Check(new TailnetDoorException(TailnetAnswer.Busy) is IOException { Message: var message } && !message.Contains("server", StringComparison.OrdinalIgnoreCase));
        Console.WriteLine("PASS The door's target is name:port, name/id:port, or an IPv6 literal in brackets; a name with / or :, a bad node id or a port out of range is refused; answers are door.go's bytes");
    }

    private static async Task DoorAsync()
    {
        // Something to pass on to: an echo.
        var echo = new TcpListener(IPAddress.Loopback, 0);
        echo.Start();
        _ = Task.Run(async () =>
        {
            using var socket = await echo.AcceptSocketAsync();
            using var stream = new NetworkStream(socket, true);
            var buffer = new byte[64];
            int read;
            while ((read = await stream.ReadAsync(buffer)) > 0) await stream.WriteAsync(buffer.AsMemory(0, read));
        });
        await using var door = new Door();
        var echoPort = ((IPEndPoint)echo.LocalEndpoint).Port;
        door.Decide = target => target == "server/n1:8787" ? (TailnetAnswer.Open, echoPort) : (TailnetAnswer.NoDevice, 0);
        await using (var open = await TailnetDial.OpenAsync(door.Port, door.Secret, TailnetDial.Target("server", "n1", 8787), CancellationToken.None).WaitAsync(Patience))
        {
            await open.WriteAsync("ping"u8.ToArray());
            var back = new byte[4];
            await open.ReadExactlyAsync(back).AsTask().WaitAsync(Patience);
            Check(Encoding.ASCII.GetString(back) == "ping" && door.Targets.Last() == "server/n1:8787", "the door did not pass the bytes on");
        }
        echo.Stop();
        foreach (var answer in Enum.GetValues<TailnetAnswer>().Where(answer => answer != TailnetAnswer.Open))
        {
            door.Decide = _ => (answer, 0);
            Check(await Catch(() => TailnetDial.OpenAsync(door.Port, door.Secret, "server:8787", CancellationToken.None)) is TailnetDoorException door1 && door1.Answer == answer, answer.ToString());
        }
        // An answer the door does not have is read as the connection not opening.
        door.Decide = _ => ((TailnetAnswer)42, 0);
        Check(await Catch(() => TailnetDial.OpenAsync(door.Port, door.Secret, "server:8787", CancellationToken.None)) is TailnetDoorException { Answer: TailnetAnswer.NoConnection });
        // A wrong secret is answered with silence and a close: the door is as good as off to whoever does not have it.
        Check(await Catch(() => TailnetDial.OpenAsync(door.Port, RandomNumberGenerator.GetBytes(32), "server:8787", CancellationToken.None)) is TailnetDoorException { Answer: TailnetAnswer.Off });
        await Until(() => door.WrongSecrets == 1, "the door reading the wrong secret");
        Check(await Catch(() => TailnetDial.OpenAsync(door.Port, new byte[31], "server:8787", CancellationToken.None)) is ArgumentException);
        Check(await Catch(() => TailnetDial.OpenAsync(door.Port, door.Secret, new string('a', 256), CancellationToken.None)) is ArgumentException);
        Check(await Catch(() => TailnetDial.OpenAsync(door.Port, door.Secret, "", CancellationToken.None)) is ArgumentException);
        Console.WriteLine("PASS The door's client sends the secret, the length and the target, and gets the connection on Open, each other answer as TailnetDoorException, and a wrong secret's silence as Off");
    }

    private static async Task DoorSilenceAsync()
    {
        await using var door = new Door { Decide = _ => null };
        var clock = Stopwatch.StartNew();
        Check(await Catch(() => TailnetDial.OpenAsync(door.Port, door.Secret, "server:8787", CancellationToken.None, TimeSpan.FromMilliseconds(150))) is TailnetDoorException { Answer: TailnetAnswer.NoConnection },
            "a door that said nothing was not a connection that did not open");
        Check(clock.Elapsed < TimeSpan.FromSeconds(2), "the answer wait was not kept");
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        Check(await Catch(() => TailnetDial.OpenAsync(door.Port, door.Secret, "server:8787", cancel.Token)) is OperationCanceledException, "a cancelled open was not cancelled");
        // No door at all (the node is not running): off.
        var gone = new TcpListener(IPAddress.Loopback, 0);
        gone.Start();
        var port = ((IPEndPoint)gone.LocalEndpoint).Port;
        gone.Stop();
        Check(await Catch(() => TailnetDial.OpenAsync(port, door.Secret, "server:8787", CancellationToken.None)) is TailnetDoorException { Answer: TailnetAnswer.Off }, "no door was not off");
        Console.WriteLine("PASS A door that says nothing within the wait is NoConnection, a cancelled open is cancelled, and no door listening is Off");
    }

    // ---- The dialer ----

    private static async Task RacesAsync()
    {
        await using var good = new Tls(Right.Value);
        await using var other = new Tls(Wrong.Value);
        var pin = Pin(Right.Value);
        bool Trust(X509Certificate? certificate) => NetworkEndpoint.IsPinned(certificate, pin);

        // Home dead (away from home): the tailnet wins without waiting out the head start.
        var lines = new Lines();
        var dialer = new ServerDialer([Failing("home", Refused), good.Route("tailnet")], lines.Add) { HeadStart = TimeSpan.FromSeconds(3) };
        var clock = Stopwatch.StartNew();
        var (stream, route) = await dialer.OpenAsync("server.lan", Trust, CancellationToken.None).WaitAsync(Patience);
        Check(route == "tailnet" && dialer.Preferred == "tailnet" && dialer.LastRoute == "tailnet" && stream is SslStream { IsAuthenticated: true }, route);
        Check(clock.Elapsed < TimeSpan.FromSeconds(2), "a failed route did not start the next at once");
        Check(lines.Count("^protocol route failed route=home reason=refused$") == 1 && lines.Count("^protocol route outcome=ok route=tailnet ms=\\d+$") == 1, string.Join(" | ", lines.All()));
        await stream.DisposeAsync();

        // Home answers with another certificate (something else at that address): the tailnet is still tried, and wins.
        lines = new Lines();
        dialer = new ServerDialer([other.Route("home"), good.Route("tailnet")], lines.Add) { HeadStart = TimeSpan.FromSeconds(3) };
        (stream, route) = await dialer.OpenAsync("server.lan", Trust, CancellationToken.None).WaitAsync(Patience);
        Check(route == "tailnet" && lines.Count("^protocol route failed route=home reason=certificate$") == 1, string.Join(" | ", lines.All()));
        await stream.DisposeAsync();

        // Every route with another certificate: the certificate is the answer, as on a plain connection.
        dialer = new ServerDialer([other.Route("home"), other.Route("tailnet")]) { HeadStart = TimeSpan.FromSeconds(3) };
        Check(await Catch(() => dialer.OpenAsync("server.lan", Trust, CancellationToken.None)) is CertificateMismatchException);
        // One route behaves as a plain connection: the certificate refused, or the connection made.
        Check(await Catch(() => new ServerDialer([other.Route("home")]).OpenAsync("server.lan", Trust, CancellationToken.None)) is CertificateMismatchException);
        var single = new ServerDialer([good.Route("home")]);
        (stream, route) = await single.OpenAsync("server.lan", Trust, CancellationToken.None).WaitAsync(Patience);
        Check(route == "home" && single.LastRoute == "home");
        await stream.DisposeAsync();
        Check(await Catch(() => new ServerDialer([]).OpenAsync("server.lan", Trust, CancellationToken.None)) is ServerUnreachableException { Failures.Count: 0 });
        Console.WriteLine("PASS The dialer takes the tailnet when home is dead or answers with another certificate, starts the next route at once on a failure, and with one route is a plain pinned connection");
    }

    private static async Task HeadStartAsync()
    {
        await using var good = new Tls(Right.Value);
        var pin = Pin(Right.Value);
        bool Trust(X509Certificate? certificate) => NetworkEndpoint.IsPinned(certificate, pin);
        int home = 0, tailnet = 0;
        ServerRoute Home(Func<CancellationToken, Task>? before = null) => good.Route("home", before: before, called: () => Interlocked.Increment(ref home));
        ServerRoute Tailnet() => good.Route("tailnet", called: () => Interlocked.Increment(ref tailnet));

        // Both good: the first in order wins inside its head start, and the other is never started.
        var lines = new Lines();
        var dialer = new ServerDialer([Home(), Tailnet()], lines.Add) { HeadStart = TimeSpan.FromSeconds(3) };
        var (stream, route) = await dialer.OpenAsync("server.lan", Trust, CancellationToken.None).WaitAsync(Patience);
        await stream.DisposeAsync();
        Check(route == "home" && home == 1 && tailnet == 0, $"home {home} tailnet {tailnet}");
        // The route that won last goes first.
        dialer.Preferred = "tailnet";
        (stream, route) = await dialer.OpenAsync("server.lan", Trust, CancellationToken.None).WaitAsync(Patience);
        await stream.DisposeAsync();
        Check(route == "tailnet" && home == 1 && tailnet == 1 && dialer.Preferred == "tailnet", $"home {home} tailnet {tailnet}");
        Check(lines.Count("^protocol route outcome=ok route=home ") == 1 && lines.Count("^protocol route outcome=ok route=tailnet ") == 1, "a route was logged other than when it changed");
        (stream, _) = await dialer.OpenAsync("server.lan", Trust, CancellationToken.None).WaitAsync(Patience);
        await stream.DisposeAsync();
        Check(lines.Count("^protocol route outcome=ok") == 2, "the same route again was logged");

        // A slow first route: the next starts when its head start is out, and the faster one wins.
        home = tailnet = 0;
        dialer = new ServerDialer([Home(ct => Task.Delay(1500, ct)), Tailnet()]) { HeadStart = TimeSpan.FromMilliseconds(100) };
        var clock = Stopwatch.StartNew();
        (stream, route) = await dialer.OpenAsync("server.lan", Trust, CancellationToken.None).WaitAsync(Patience);
        await stream.DisposeAsync();
        Check(route == "tailnet" && home == 1 && tailnet == 1 && clock.Elapsed >= TimeSpan.FromMilliseconds(90) && clock.Elapsed < TimeSpan.FromSeconds(1.2),
            $"{route} after {clock.ElapsedMilliseconds} ms");
        Console.WriteLine("PASS Routes race with a head start: the preferred (last winning) route goes first, the next starts only when the head start is out, and only a change of route is logged");
    }

    private static async Task FailuresAsync()
    {
        var pin = Pin(Right.Value);
        bool Trust(X509Certificate? certificate) => NetworkEndpoint.IsPinned(certificate, pin);
        await using var other = new Tls(Wrong.Value);

        // Home refused, the node signed out: unreachable, each route's word, and the door's answer as what says the
        // most.
        var lines = new Lines();
        var dialer = new ServerDialer([Failing("home", Refused), Failing("tailnet", () => new TailnetDoorException(TailnetAnswer.SignedOut))], lines.Add);
        var error = await Catch(() => dialer.OpenAsync("server.lan", Trust, CancellationToken.None));
        Check(error is ServerUnreachableException { InnerException: TailnetDoorException { Answer: TailnetAnswer.SignedOut } } unreachable
            && unreachable.Failures.Select(failure => failure.Route + "=" + failure.Reason).SequenceEqual(["home=refused", "tailnet=door_signedout"]), error?.ToString());
        Check(lines.Count("^protocol route failed route=tailnet reason=door_signedout$") == 1);

        // Home timed out, the node off: home's timeout says more than "off"; a wrong certificate on one route is not a
        // certificate answer for the whole.
        dialer = new ServerDialer([new ServerRoute("home", ct => Task.Delay(Timeout.Infinite, ct).ContinueWith<Stream>(_ => throw new OperationCanceledException(ct), TaskScheduler.Default)),
            Failing("tailnet", () => new TailnetDoorException(TailnetAnswer.Off))]) { HeadStart = TimeSpan.FromMilliseconds(20) };
        error = await Catch(() => dialer.OpenAsync("server.lan", Trust, CancellationToken.None, TimeSpan.FromMilliseconds(250)));
        Check(error is ServerUnreachableException { InnerException: OperationCanceledException } late
            && late.Failures.Select(failure => failure.Route + "=" + failure.Reason).Order().SequenceEqual(["home=timeout", "tailnet=door_off"]), error?.ToString());
        dialer = new ServerDialer([other.Route("home"), Failing("tailnet", () => new TailnetDoorException(TailnetAnswer.NoDevice))]);
        error = await Catch(() => dialer.OpenAsync("server.lan", Trust, CancellationToken.None));
        Check(error is ServerUnreachableException { InnerException: TailnetDoorException } mixed
            && mixed.Failures.Select(failure => failure.Reason).SequenceEqual(["certificate", "door_nodevice"]), error?.ToString());
        // The words a failure is logged with.
        Check(ServerDialer.Reason(new SocketException((int)SocketError.TimedOut)) == "timeout" && ServerDialer.Reason(new SocketException((int)SocketError.HostUnreachable)) == "unreachable"
            && ServerDialer.Reason(new IOException("x", Refused())) == "refused" && ServerDialer.Reason(new TailnetDoorException(TailnetAnswer.OtherDevice)) == "door_otherdevice");
        // Failures are logged the first time and then one in a hundred.
        lines = new Lines();
        dialer = new ServerDialer([Failing("home", Refused)], lines.Add);
        for (var i = 0; i < 100; i++) await Catch(() => dialer.OpenAsync("server.lan", Trust, CancellationToken.None));
        Check(lines.All().SequenceEqual(["protocol route failed route=home reason=refused", "protocol route failed route=home reason=refused count=100"]), string.Join(" | ", lines.All()));
        // Cancelled by the caller: cancelled, not unreachable.
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        dialer = new ServerDialer([new ServerRoute("home", async ct => { await Task.Delay(Timeout.Infinite, ct); return Stream.Null; })]);
        Check(await Catch(() => dialer.OpenAsync("server.lan", Trust, cancel.Token)) is OperationCanceledException);
        Console.WriteLine("PASS When no route opens, each route's word is kept (refused, timeout, certificate, door_<answer>), the door's telling answer is the inner failure, and only all-certificate is a mismatch");
    }

    private static async Task LosersAsync()
    {
        await using var good = new Tls(Right.Value);
        var pin = Pin(Right.Value);
        bool Trust(X509Certificate? certificate) => NetworkEndpoint.IsPinned(certificate, pin);
        // A home route whose connection opens only after the tailnet has won (it does not heed cancelling): closed,
        // never handed out.
        var opened = new List<Tracked>();
        var dialer = new ServerDialer([good.Route("home", opened, _ => Task.Delay(400), heed: false), good.Route("tailnet", opened)]) { HeadStart = TimeSpan.FromMilliseconds(30) };
        var (stream, route) = await dialer.OpenAsync("server.lan", Trust, CancellationToken.None).WaitAsync(Patience);
        Check(route == "tailnet");
        await Until(() => { lock (opened) return opened.Count == 2; }, "the late connection");
        Tracked late, winner;
        lock (opened) (winner, late) = (opened[0], opened[1]);
        await Until(() => late.Disposed, "the losing connection closing");
        Check(!winner.Disposed, "the winner was closed");
        await stream.DisposeAsync();
        Check(winner.Disposed);
        Console.WriteLine("PASS A route that loses the race is closed even when its connection opens after the winner's, and the winner's is left open");
    }

    // ---- End to end: a network server reached through the stand-in door ----

    private sealed class Host : IAsyncDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "messages-route-" + Guid.NewGuid().ToString("N"));
        public Lines Log { get; } = new();
        public Clock Clock { get; } = new();
        public NetworkServer Network { get; private set; } = null!;
        public byte[] Pin => Convert.FromHexString(Network.Fingerprint);

        public static async Task<Host> StartAsync()
        {
            var host = new Host();
            host.Network = await NetworkServer.StartAsync(All(new Fake()), new OperationJournal(), "9.9.9",
                new NetworkServerOptions(host.folder, new Xor(), host.Log.Add) { BindAddress = "127.0.0.1", Port = 0, MaxPending = 8, MaxPendingPerAddress = 8, Time = host.Clock });
            return host;
        }

        public int Seen => Log.Count("^protocol connection (accepted|refused)");

        public async ValueTask DisposeAsync()
        {
            await Network.DisposeAsync();
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task EndToEndAsync()
    {
        await using var host = await Host.StartAsync();
        await using var door = new Door();
        door.Decide = target => target == $"server/nSERVER:{host.Network.Port}" ? (TailnetAnswer.Open, host.Network.Port) : (TailnetAnswer.NoDevice, 0);
        var opened = new List<Tracked>();
        var routeLines = new Lines();
        var tailnet = new ServerRoute("tailnet", async ct =>
        {
            var stream = new Tracked(await TailnetDial.OpenAsync(door.Port, door.Secret, TailnetDial.Target("server", "nSERVER", host.Network.Port), ct));
            lock (opened) opened.Add(stream);
            return stream;
        });
        var dialer = new ServerDialer([Failing("home", Refused), tailnet], routeLines.Add);
        // The saved address is a name nothing here resolves: everything goes through the door, and TLS and the upgrade
        // still use it.
        var socket = new Uri($"wss://server.lan:{host.Network.Port}{NetworkEndpoint.Target}");

        // Pairing through the dialer.
        host.Clock.Now += PairingCodes.LongestWait;
        var code = host.Network.IssuePairingCode();
        var (_, token) = await NetworkEndpoint.ClaimAsync(socket, host.Pin, code, "Laptop", "0.0.0-test", connectTimeout: TimeSpan.FromSeconds(3), dialer: dialer).WaitAsync(Patience);
        Check(token.Length == ClientToken.Length && host.Network.Devices.Count == 1);
        await Until(() => { lock (opened) return opened.Count == 1 && opened[0].Disposed; }, "the pairing connection closing");

        // The device's own connection: hello, a call, the route it came by; then closing it closes the dialed
        // connection.
        var lines = new Lines();
        var connector = NetworkEndpoint.Connector(socket, host.Pin, _ => Task.FromResult<byte[]?>(token), lines.Add, TimeSpan.FromSeconds(3), dialer);
        var channel = await connector(CancellationToken.None).WaitAsync(Patience);
        Check(channel is WebSocketFrameChannel { Route: "tailnet" } && dialer.LastRoute == "tailnet", "the channel does not say its route");
        Tracked dialed;
        lock (opened) dialed = opened[^1];
        using (var client = new ProtocolClient(channel, "0.0.0-test"))
        {
            await client.ConnectAsync().WaitAsync(Patience);
            // The handler that carried the upgrade is gone by now: the connection must not depend on it, or on anything
            // a collection could finalize.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Check((await client.CallAsync<IReadOnlyList<PairedDevice>>(ProtocolMethods.DevicesList).WaitAsync(Patience)).Single() is { Current: true, Name: "Laptop" });
            Check(!dialed.Disposed && host.Network.Connections == 1);
        }
        await Until(() => dialed.Disposed, "the dialed connection closing with the channel");
        await Until(() => host.Network.Connections == 0, "the host seeing the connection end");
        Check(routeLines.Count("^protocol route outcome=ok route=tailnet ms=\\d+$") == 1 && routeLines.Count("^protocol route failed route=home reason=refused$") == 1, string.Join(" | ", routeLines.All()));

        // A token the server refuses: refused as on a direct connection, and the dialed connection is closed with the
        // refusal.
        var refused = NetworkEndpoint.Connector(socket, host.Pin, _ => Task.FromResult<byte[]?>(RandomNumberGenerator.GetBytes(32)), lines.Add, TimeSpan.FromSeconds(3), dialer);
        Check(await Catch(() => refused(CancellationToken.None)) is UnauthorizedAccessException and not ServerRestoredException);
        lock (opened) dialed = opened[^1];
        await Until(() => dialed.Disposed, "the refused connection closing");
        Check(lines.Count("^protocol remote refused reason=token$") == 1);
        // Another pin: refused in the handshake, and nothing reaches the server. With home not answering at all, that
        // is one route's word, not the answer.
        var seen = host.Seen;
        var otherPin = RandomNumberGenerator.GetBytes(32);
        var wrongPin = NetworkEndpoint.Connector(socket, otherPin, _ => Task.FromResult<byte[]?>(token), lines.Add, TimeSpan.FromSeconds(3), dialer);
        Check(await Catch(() => wrongPin(CancellationToken.None)) is ServerUnreachableException unreachable
            && unreachable.Failures.Select(failure => failure.Route + "=" + failure.Reason).Order().SequenceEqual(["home=refused", "tailnet=certificate"]));
        var onlyTailnet = NetworkEndpoint.Connector(socket, otherPin, _ => Task.FromResult<byte[]?>(token), lines.Add, TimeSpan.FromSeconds(3), new ServerDialer([tailnet]));
        Check(await Catch(() => onlyTailnet(CancellationToken.None)) is CertificateMismatchException);
        Check(host.Seen == seen && lines.Count("^protocol remote refused reason=fingerprint$") == 1, "a request reached the host past a wrong pin");
        Check(!lines.All().Concat(routeLines.All()).Any(line => line.Contains("server", StringComparison.OrdinalIgnoreCase) || line.Contains(ClientToken.Encode(token), StringComparison.Ordinal)),
            "a name or the token was logged");
        Console.WriteLine("PASS Through the door, NetworkEndpoint pairs, says hello and calls over the dialed TLS (route tailnet), maps a refused token and a wrong pin as directly, and closes every dialed connection");
    }

    private static async Task ProbeAsync()
    {
        await using var host = await Host.StartAsync();
        await using var door = new Door();
        door.Decide = target => target == $"server/nSERVER:{host.Network.Port}" ? (TailnetAnswer.Open, host.Network.Port) : (TailnetAnswer.NoDevice, 0);
        ServerRoute Through(string name, string? id) => new("tailnet", ct => TailnetDial.OpenAsync(door.Port, door.Secret, TailnetDial.Target(name, id, host.Network.Port), ct));
        var refusedBefore = host.Network.Refused;
        var seen = host.Seen;
        Check(await ServerDialer.ProbeAsync(Through("server", "nSERVER"), "server", host.Pin, CancellationToken.None).WaitAsync(Patience), "the server's own pin did not match");
        Check(!await ServerDialer.ProbeAsync(Through("server", "nSERVER"), "server", RandomNumberGenerator.GetBytes(32), CancellationToken.None).WaitAsync(Patience), "another pin matched");
        Check(!await ServerDialer.ProbeAsync(Through("laptop", "nOTHER"), "laptop", host.Pin, CancellationToken.None).WaitAsync(Patience), "no such device matched");
        var dialer = new ServerDialer([Failing("home", Refused), Through("server", "nSERVER")]);
        Check(await dialer.ProbeAsync("server", host.Pin, CancellationToken.None).WaitAsync(Patience) && !await dialer.ProbeAsync("server", RandomNumberGenerator.GetBytes(32), CancellationToken.None).WaitAsync(Patience));
        await Until(() => door.Passed == 4, "the probes passing the door");
        // Only the handshake: no request reached the server, so it neither refused nor accepted anything.
        await Task.Delay(100);
        Check(host.Network.Refused == refusedBefore && host.Seen == seen && host.Network.Connections == 0, "a probe sent the host a request");
        // And to a plain TLS server: nothing at all written after the handshake.
        await using var tls = new Tls(Right.Value);
        Check(await ServerDialer.ProbeAsync(tls.Route("tailnet"), "server", Pin(Right.Value), CancellationToken.None).WaitAsync(Patience));
        await Until(() => tls.Handshakes == 1, "the probe's handshake");
        await Task.Delay(50);
        Check(tls.BytesAfter == 0, "a probe wrote after its handshake");
        Console.WriteLine("PASS A probe through the door is a TLS handshake only: true for the server's pin, false for another pin or no such device, and the host sees no request");
    }
}
