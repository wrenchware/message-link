using System.Diagnostics;
using System.IO.Pipes;
using System.Net.WebSockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using static ProtocolTransportChecks;

// The local transport: one WebSocket over a named pipe, admitted by a token. The pipe's name and access list, the token
// file, a refused connection that never reaches a frame, the 4 MiB cap, a connection killed mid-send, the cost of a
// call; and then the whole protocol conformance run again with every connection a real pipe
// (LoopbackChannel.Transport), so a host behind a pipe is held to exactly what the in-process one is. The pipes here
// carry a name made up for the test; the real MessageLink.Server.<user> pipe is never opened.
internal static class ProtocolPipeChecks
{
    public static async Task RunAsync()
    {
        Names();
        Access();
        await TokenFileAsync();
        await RefusalsAsync();
        await FramesAsync();
        await OversizeAsync();
        await KilledMidSendAsync();
        await LatencyAsync();
        await ConformanceAsync();
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolPipeChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task Until(Func<bool> condition, string what = "a condition the test waits for")
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Patience) throw new TimeoutException(what + " never held");
            await Task.Delay(2);
        }
    }

    // Bytes pass through changed, so a protected file is never the token itself and a file of the wrong length can be
    // told from one that was written.
    private sealed class Xor : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
    }

    private sealed class Folder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "messages-pipe-" + Guid.NewGuid().ToString("N"));
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
    }

    private static string TestPipeName() => PipeEndpoint.PipeName("test-user-" + Guid.NewGuid().ToString("N"), ".harness");

    // A host on a test pipe whose connections the test can see, and a way to make a client for it. CreatePair is what
    // LoopbackChannel.Transport is pointed at: it is the client end and the server's end of one new connection, both
    // real.
    private sealed class PipeWire : IAsyncDisposable
    {
        private readonly object gate = new();
        private readonly System.Threading.Channels.Channel<WebSocketFrameChannel> accepted = System.Threading.Channels.Channel.CreateUnbounded<WebSocketFrameChannel>();
        private readonly List<IFrameChannel> ends = [];
        private readonly Folder folder = new();

        public string Name { get; } = TestPipeName();
        public ClientToken Token { get; }
        public PipeServer Host { get; }
        public List<string> Log { get; } = [];
        public int Served;
        public int Pairs;
        public Func<CancellationToken, Task<IFrameChannel>> Connect { get; }

        private PipeWire()
        {
            Token = new ClientToken(folder.Path, new Xor());
            Host = new PipeServer(Name, Token, channel =>
            {
                Interlocked.Increment(ref Served);
                accepted.Writer.TryWrite((WebSocketFrameChannel)channel);
                return Task.CompletedTask;
            }, line => { lock (Log) Log.Add(line); });
            Connect = PipeEndpoint.Connector(Name, Token, line => { lock (Log) Log.Add(line); });
        }

        public static async Task<PipeWire> StartAsync()
        {
            var wire = new PipeWire();
            await wire.Host.StartAsync();
            return wire;
        }

        public (IFrameChannel Client, IFrameChannel Server) CreatePair()
        {
            lock (gate)
            {
                var pair = Task.Run(async () =>
                {
                    var client = await Connect(CancellationToken.None);
                    var server = await accepted.Reader.ReadAsync().AsTask().WaitAsync(Patience);
                    return (client, (IFrameChannel)server);
                }).GetAwaiter().GetResult();
                ends.Add(pair.client); ends.Add(pair.Item2);
                Pairs++;
                return pair;
            }
        }

        public bool Logged(string pattern) { lock (Log) return Log.Any(line => Regex.IsMatch(line, pattern)); }

        /// <summary>The server's end of the next connection nobody has taken yet.</summary>
        public async Task<IFrameChannel> NextAsync() => await accepted.Reader.ReadAsync().AsTask().WaitAsync(Patience);

        public async ValueTask DisposeAsync()
        {
            foreach (var end in ends) end.Close();
            await Host.DisposeAsync();
            folder.Dispose();
        }
    }

    // ---- The pipe's name and who may open it ----

    private static void Names()
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("S-1-5-21-1-2-3-1001")))[..12];
        Check(PipeEndpoint.PipeName("S-1-5-21-1-2-3-1001") == "MessageLink.Server." + hash);
        Check(PipeEndpoint.PipeName("S-1-5-21-1-2-3-1001", ".dev") == "MessageLink.Server." + hash + ".dev", "the instance suffix follows the hash");
        Check(PipeEndpoint.PipeName("S-1-5-21-1-2-3-1001") == PipeEndpoint.PipeName("S-1-5-21-1-2-3-1001"), "the name changes between calls");
        Check(PipeEndpoint.PipeName("S-1-5-21-1-2-3-1002") != PipeEndpoint.PipeName("S-1-5-21-1-2-3-1001"), "two users share a pipe name");
        Check(Regex.IsMatch(PipeEndpoint.PipeName("anyone"), "^MessageLink\\.Server\\.[0-9a-f]{12}$"));
        Check(!PipeEndpoint.PipeName("S-1-5-21-1-2-3-1001").Contains("1001"), "the user's id appears in the name");
        foreach (var bad in new[] { "\\x", "a/b", "a b", "é", "a:b" })
            Check(Throws<ArgumentException>(() => PipeEndpoint.PipeName("u", bad)), "suffix " + bad);
        Check(Throws<ArgumentException>(() => PipeEndpoint.PipeName("")));
        // The current user's name is made from that user's SID and nothing else.
        var sid = OperatingSystem.IsWindows() ? WindowsIdentity.GetCurrent().User!.Value : Environment.UserName;
        Check(PipeEndpoint.CurrentUserKey() == sid && PipeEndpoint.PipeNameForCurrentUser(".x") == PipeEndpoint.PipeName(sid, ".x"));
        Console.WriteLine("PASS The pipe is named MessageLink.Server. plus 12 hex of the user's SID hash plus the instance suffix, the same every time, different per user, and a bad suffix is refused");
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    private static void Access()
    {
        if (!OperatingSystem.IsWindows()) { Console.WriteLine("PASS The pipe's access list is a Windows matter and this run is not on Windows"); return; }
        AccessOnWindows();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void AccessOnWindows()
    {
        var me = WindowsIdentity.GetCurrent().User!;
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        var name = TestPipeName();
        using var server = PipeEndpoint.CreateServer(name, first: true);
        var security = server.GetAccessControl();
        Check((SecurityIdentifier?)security.GetOwner(typeof(SecurityIdentifier)) == me, "the pipe is not owned by the user");
        var rules = security.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        Check(rules.Any(rule => rule.AccessControlType == AccessControlType.Deny && (SecurityIdentifier)rule.IdentityReference == network
            && rule.PipeAccessRights.HasFlag(PipeAccessRights.ReadWrite)), "the NETWORK SID is not denied");
        Check(rules.Any(rule => rule.AccessControlType == AccessControlType.Allow && (SecurityIdentifier)rule.IdentityReference == me), "the current user is not allowed");
        // Nobody else is granted anything: not Everyone, not Users, not Authenticated Users.
        foreach (var rule in rules.Where(rule => rule.AccessControlType == AccessControlType.Allow))
        {
            var who = (SecurityIdentifier)rule.IdentityReference;
            Check(who == me || who.IsWellKnown(WellKnownSidType.LocalSystemSid) || who.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid),
                "an unexpected account may open the pipe: " + who.Value);
        }
        var deny = rules.Where(rule => rule.AccessControlType == AccessControlType.Deny).ToList();
        var firstAllow = rules.FindIndex(rule => rule.AccessControlType == AccessControlType.Allow);
        Check(deny.Count >= 1 && rules.IndexOf(deny[0]) < firstAllow, "the deny is not ahead of the allows");
        // The listener is the first instance of its name: a second claim on a name that is taken fails rather than
        // sharing it.
        Check(Throws<Exception>(() => { using var squatter = PipeEndpoint.CreateServer(name, first: true); }), "a second first instance was made");
        using (PipeEndpoint.CreateServer(name, first: false)) { }
        Console.WriteLine("PASS The host's pipe grants the current user and denies the NETWORK SID before any allow, grants nobody else, and refuses a second first instance of its name");
    }

    // ---- The token ----

    private static async Task TokenFileAsync()
    {
        using var folder = new Folder();
        var protector = new Xor();
        var token = new ClientToken(Path.Combine(folder.Path, "Server"), protector);
        Check(await token.ReadAsync() is null, "a token before any was made");
        var made = await token.GetOrCreateAsync();
        Check(made.Length == 32 && made.Any(b => b != 0));
        var file = Path.Combine(folder.Path, "Server", "client.token");
        Check(token.Path == file && File.Exists(file));
        var stored = await File.ReadAllBytesAsync(file);
        Check(!stored.SequenceEqual(made) && (await protector.UnprotectAsync(stored)).SequenceEqual(made), "the file holds the token protected, not plain");
        // The same on the next use, from another object (the client's side, or the server after a restart).
        Check((await token.GetOrCreateAsync()).SequenceEqual(made));
        Check((await new ClientToken(Path.Combine(folder.Path, "Server"), protector).ReadAsync())!.SequenceEqual(made));
        Check((await new ClientToken(Path.Combine(folder.Path, "Server"), protector).GetOrCreateAsync()).SequenceEqual(made), "a second host made another token");
        // Two tokens are two secrets.
        var other = await new ClientToken(Path.Combine(folder.Path, "Other"), protector).GetOrCreateAsync();
        Check(!other.SequenceEqual(made));
        // A file that cannot be read back is no token; the server makes a new one and the client, reading afresh,
        // presents it.
        await File.WriteAllBytesAsync(file, [1, 2, 3]);
        Check(await token.ReadAsync() is null);
        var replaced = await token.GetOrCreateAsync();
        Check(replaced.Length == 32 && !replaced.SequenceEqual(made) && (await token.ReadAsync())!.SequenceEqual(replaced));

        // The comparison.
        var header = ClientToken.HeaderValue(made);
        Check(Regex.IsMatch(header, "^Bearer [A-Za-z0-9_-]{43}$"));
        Check(ClientToken.Matches(made, header) && ClientToken.Matches(made, header.Replace("Bearer", "bearer")));
        Check(!ClientToken.Matches(made, ClientToken.HeaderValue(other)));
        foreach (var bad in new[] { null, "", "Bearer", "Bearer ", "Bearer !!", header[..^1], header + "A", "Basic " + header[7..], header[7..], "Bearer " + new string('A', 200),
                     ClientToken.HeaderValue(new byte[32]), ClientToken.HeaderValue(made[..31]) })
            Check(!ClientToken.Matches(made, bad), "accepted: " + bad);
        Console.WriteLine("PASS The client token is 32 random bytes made on first use, kept protected, read back by the client, replaced only when it cannot be read, and matched exactly or not at all");
    }

    // ---- A connection with no right to be there ----

    // What a client that is not this app sends: its own request text, read back to the status line. 101 gives the
    // socket.
    private static async Task<(string Status, WebSocket? Socket, NamedPipeClientStream Pipe)> RawAsync(string name, string request)
    {
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(3000);
        await pipe.WriteAsync(Encoding.ASCII.GetBytes(request));
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await pipe.ReadAsync(one).AsTask().WaitAsync(Patience) == 0) break;
            head.Append((char)one[0]);
        }
        var status = head.ToString().Split("\r\n")[0];
        return (status, status.Contains(" 101 ") ? WebSocket.CreateFromStream(pipe, false, null, TimeSpan.Zero) : null, pipe);
    }

    private static string Request(string? authorization, string target = "/v1/socket", bool upgrade = true) =>
        $"GET {target} HTTP/1.1\r\nHost: x\r\n" + (upgrade ? $"Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))}\r\nSec-WebSocket-Version: 13\r\n" : "")
        + (authorization is null ? "" : $"Authorization: {authorization}\r\n") + "\r\n";

    private static async Task RefusalsAsync()
    {
        await using var wire = await PipeWire.StartAsync();
        var secret = (await wire.Token.ReadAsync())!;
        var good = ClientToken.HeaderValue(secret);
        var wrong = ClientToken.HeaderValue(RandomNumberGenerator.GetBytes(32));

        // A client with the wrong token is turned away by the real connector, and the server never sees a frame.
        using var impostorFolder = new Folder();
        var impostor = new ClientToken(impostorFolder.Path, new Xor());
        await impostor.GetOrCreateAsync();
        var connector = PipeEndpoint.Connector(wire.Name, impostor);
        Check(await Catch(() => connector(CancellationToken.None)) is UnauthorizedAccessException, "a wrong token was admitted");
        await Until(() => wire.Host.Refused == 1);
        Check(wire.Logged("^protocol connection refused reason=token$") && wire.Served == 0);

        // A client with no token at all cannot even make the request.
        using var emptyFolder = new Folder();
        Check(await Catch(() => PipeEndpoint.Connector(wire.Name, new ClientToken(emptyFolder.Path, new Xor()))(CancellationToken.None)) is IOException);
        Check(wire.Host.Refused == 1, "a client with no token reached the door");

        // And one that connects without sending the header, or with garbage, is answered 401 or 400 and nothing is
        // dispatched, even with a frame glued behind it.
        var glued = "\u0081\u0005hello"; // what a frame would start with
        var (missing, missingSocket, p1) = await RawAsync(wire.Name, Request(null) + glued);
        using (p1) Check(missing.StartsWith("HTTP/1.1 401") && missingSocket is null, missing);
        var (badScheme, _, p2) = await RawAsync(wire.Name, Request("Basic " + good[7..]));
        using (p2) Check(badScheme.StartsWith("HTTP/1.1 401"), badScheme);
        var (wrongToken, _, p3) = await RawAsync(wire.Name, Request(wrong));
        using (p3) Check(wrongToken.StartsWith("HTTP/1.1 401"), wrongToken);
        var (notUpgrade, _, p4) = await RawAsync(wire.Name, Request(good, upgrade: false));
        using (p4) Check(notUpgrade.StartsWith("HTTP/1.1 400"), notUpgrade);
        var (elsewhere, _, p5) = await RawAsync(wire.Name, Request(good, target: "/v1/other"));
        using (p5) Check(elsewhere.StartsWith("HTTP/1.1 404"), elsewhere);
        var (garbage, _, p6) = await RawAsync(wire.Name, "{\"t\":\"hello\",\"protocol\":1,\"app\":\"1\"}\r\n\r\n");
        using (p6) Check(garbage.StartsWith("HTTP/1.1 404") || garbage.StartsWith("HTTP/1.1 400"), garbage);
        await Until(() => wire.Host.Refused == 7, "every refusal being counted");
        Check(wire.Served == 0, "a refused connection reached the dispatcher");
        lock (wire.Log)
        {
            // Seven refusals, one line: the first is logged and then one in a hundred (checked at length in
            // ServerLocalFixChecks), so a peer that keeps knocking cannot fill the log. The counter above has them all.
            Check(wire.Log.Count(line => line == "protocol connection refused reason=token") == 1 && wire.Log.Count(line => line.StartsWith("protocol connection refused", StringComparison.Ordinal)) == 1, string.Join("|", wire.Log));
            Check(wire.Log.All(line => Regex.IsMatch(line, "^protocol connection refused reason=(token|handshake)$")), "an unexpected log line");
            Check(!wire.Log.Any(line => line.Contains(good[7..]) || line.Contains(wrong[7..]) || line.Contains(Convert.ToBase64String(secret))), "a token was logged");
        }

        // The right token, by hand, is admitted: one connection, served.
        var (accepted, socket, p7) = await RawAsync(wire.Name, Request(good));
        using (p7) { Check(accepted.StartsWith("HTTP/1.1 101") && socket is not null, accepted); socket!.Abort(); }
        await Until(() => wire.Served == 1);
        Console.WriteLine("PASS A wrong, missing, malformed or wrongly addressed request is refused with 401, 400 or 404 and logged as reason=token or reason=handshake, no token is logged and no frame is dispatched; the right token is admitted");
    }

    // ---- Frames ----

    private static async Task FramesAsync()
    {
        await using var wire = await PipeWire.StartAsync();
        var (client, server) = wire.CreatePair();
        // Both ways, in order, exactly as sent, including text a naive transport would damage.
        var texts = new[] { "{\"t\":\"hello\"}", "", "é 😀 " + (char)0x2028 + " line\nbreak", new string('x', 70_000), new string('y', 1_000_000) };
        foreach (var text in texts) await client.SendAsync(text);
        foreach (var text in texts) Check(await Within(server.Incoming.ReadAsync().AsTask()) == text);
        foreach (var text in texts.Reverse()) await server.SendAsync(text);
        foreach (var text in texts.Reverse()) Check(await Within(client.Incoming.ReadAsync().AsTask()) == text);
        // Exactly at the cap is carried.
        var atCap = new string('z', WebSocketFrameChannel.MaxMessageBytes);
        await client.SendAsync(atCap);
        Check(await Within(server.Incoming.ReadAsync().AsTask()) == atCap, "a message of exactly 4 MiB was not carried");

        // A message in fragments is one frame.
        var (raw, rawServer) = await RawPairAsync(wire);
        var parts = new[] { "{\"t\":\"re", "q\",\"id\":\"1\",", "\"method\":\"x.y\"}" };
        for (var i = 0; i < parts.Length; i++) await raw.SendAsync(Encoding.UTF8.GetBytes(parts[i]), WebSocketMessageType.Text, i == parts.Length - 1, CancellationToken.None);
        Check(await Within(rawServer.Incoming.ReadAsync().AsTask()) == string.Concat(parts), "fragments were not joined");

        // Close: what was sent is still read, then the other end sees the end; a send after is closed.
        await client.SendAsync("last");
        client.Close();
        client.Close();
        Check(await Within(server.Incoming.ReadAsync().AsTask()) == "last");
        Check(!await Within(server.Incoming.WaitToReadAsync().AsTask()), "the other end did not see the close");
        Check(await Catch(() => client.SendAsync("after").AsTask()) is System.Threading.Channels.ChannelClosedException);
        await Until(() => server.Incoming.Completion.IsCompleted);
        Check(await Catch(() => server.SendAsync("after").AsTask()) is System.Threading.Channels.ChannelClosedException, "a send to a closed connection did not fail as a closed channel");

        // A connection that is dropped without a close is the same to both: the end of the stream and sends that fail
        // as closed.
        var (client2, server2) = wire.CreatePair();
        ((WebSocketFrameChannel)server2).Abort();
        Check(!await Within(client2.Incoming.WaitToReadAsync().AsTask()), "an abort was not seen as an end");
        Check(await Catch(() => client2.SendAsync("x").AsTask()) is System.Threading.Channels.ChannelClosedException);
        Console.WriteLine("PASS Frames cross the pipe in both directions unchanged up to exactly 4 MiB, fragments are joined, a close is seen by the other end after what was sent, and a dropped connection ends it and fails later sends as a closed channel");
    }

    // A raw WebSocket on the client side (so a test can fragment or send what the app never would) and the server's
    // channel for it.
    private static async Task<(WebSocket Raw, IFrameChannel Server)> RawPairAsync(PipeWire wire)
    {
        var served = wire.Served;
        var (status, socket, _) = await RawAsync(wire.Name, Request(ClientToken.HeaderValue((await wire.Token.ReadAsync())!)));
        Check(status.StartsWith("HTTP/1.1 101"), status);
        await Until(() => wire.Served == served + 1);
        return (socket!, await wire.NextAsync());
    }

    private static async Task OversizeAsync()
    {
        await using var wire = await PipeWire.StartAsync();
        // A message over the cap, however it is cut up, closes the connection and is never delivered. Nothing of it is
        // logged.
        foreach (var fragmented in new[] { false, true })
        {
            var (raw, server) = await RawPairAsync(wire);
            var big = new byte[WebSocketFrameChannel.MaxMessageBytes + 1];
            Array.Fill(big, (byte)'q');
            if (!fragmented) _ = SendIgnoringAsync(raw, big, true);
            else
                _ = Task.Run(async () =>
                {
                    try
                    {
                        for (var at = 0; at < big.Length; at += 512 * 1024)
                            await raw.SendAsync(big.AsMemory(at, Math.Min(512 * 1024, big.Length - at)), WebSocketMessageType.Text, at + 512 * 1024 >= big.Length, CancellationToken.None);
                    }
                    catch (Exception) { }
                });
            Check(!await Within(server.Incoming.WaitToReadAsync().AsTask()), "the connection was not closed");
            Check(!server.Incoming.TryRead(out _), "an oversize message was delivered");
            await Until(() => wire.Logged("^protocol connection closed reason=too_big$"), "the oversize close being logged");
            var closing = await raw.ReceiveAsync(new byte[16], CancellationToken.None).WaitAsync(Patience);
            Check(closing.MessageType == WebSocketMessageType.Close && raw.CloseStatus == WebSocketCloseStatus.MessageTooBig, "the close did not say why");
        }
        // A binary message and text that is not UTF-8 also close it.
        var (binary, binaryServer) = await RawPairAsync(wire);
        await binary.SendAsync(new byte[] { 1, 2, 3 }, WebSocketMessageType.Binary, true, CancellationToken.None);
        Check(!await Within(binaryServer.Incoming.WaitToReadAsync().AsTask()) && wire.Logged("^protocol connection closed reason=binary$"));
        var (bad, badServer) = await RawPairAsync(wire);
        // The framework may refuse the encoding first; either way the connection ends. Its answer is read so that the
        // server is not left waiting to write it.
        var answer = bad.ReceiveAsync(new byte[16], CancellationToken.None);
        await bad.SendAsync(new byte[] { 0xC3, 0x28 }, WebSocketMessageType.Text, true, CancellationToken.None);
        Check(!await Within(badServer.Incoming.WaitToReadAsync().AsTask()), "text that is not UTF-8 was delivered");
        Check((await Within(answer)).MessageType == WebSocketMessageType.Close);
        lock (wire.Log) Check(!wire.Log.Any(line => line.Contains("qqqq")));
        // The client end of the same cap: the server refusing it is how the app sees an over-cap frame, as a lost
        // connection.
        var (client, server2) = wire.CreatePair();
        await client.SendAsync(new string('w', WebSocketFrameChannel.MaxMessageBytes + 1));
        Check(!await Within(server2.Incoming.WaitToReadAsync().AsTask()) && !await Within(client.Incoming.WaitToReadAsync().AsTask()), "both ends see it close");
        Console.WriteLine("PASS A message over 4 MiB, whole or in fragments, a binary message and text that is not UTF-8 each close the connection without delivering anything and are logged by reason only");
    }

    private static async Task SendIgnoringAsync(WebSocket socket, byte[] bytes, bool end)
    {
        try { await socket.SendAsync(bytes, WebSocketMessageType.Text, end, CancellationToken.None); }
        catch (Exception) { }
    }

    // ---- A connection killed under a send ----

    private static async Task KilledMidSendAsync()
    {
        using var folder = new Folder();
        var name = TestPipeName();
        var token = new ClientToken(folder.Path, new Xor());
        var fake = new Fake();
        var journal = new OperationJournal();
        var lines = new List<string>();
        var served = new List<WebSocketFrameChannel>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        fake.Enter = async (method, _) =>
        {
            if (method != ProtocolMethods.MessagesSend) return;
            Interlocked.Increment(ref entered);
            await gate.Task;
        };
        PipeServer Start() => new(name, token, channel =>
        {
            lock (served) served.Add((WebSocketFrameChannel)channel);
            return new ProtocolDispatcher(channel, All(fake), "9.9.9", log: line => { lock (lines) lines.Add(line); }, journal: journal).Start();
        });
        var host = Start();
        await host.StartAsync();
        try
        {
            using var client = new ProtocolClient(PipeEndpoint.Connector(name, token), "0.0.0-test", log: line => { lock (lines) lines.Add(line); })
            {
                ReconnectDelay = TimeSpan.FromMilliseconds(5),
                MaxReconnectDelay = TimeSpan.FromMilliseconds(40),
                RunningCheckDelay = TimeSpan.FromMilliseconds(5),
                CallRetryInterval = TimeSpan.Zero,
            };
            var proxy = new MessagingProxy(client, new ServerStateCache());
            var outcomes = new List<OperationOutcome>();
            client.Reconciled += (_, outcome) => { lock (outcomes) outcomes.Add(outcome); };
            await Within(client.ConnectAsync());

            // The connection is dropped with no goodbye while the server is still in the middle of the send.
            var send = Catch(() => proxy.SendTextAsync("chat-1", "one"));
            await Until(() => Volatile.Read(ref entered) == 1);
            lock (served) served[0].Abort();
            var ex = await send;
            Check(ex is SendException { OutcomeUnknown: true, Message: ProtocolClient.InterruptedSentence }, "a killed pipe must leave an unknown send: " + ex?.GetType().Name);
            var id = ((SendException)ex!).OperationId!;
            // The server goes on and ends what it had started; the client comes back by itself and asks about it, and
            // is told.
            gate.SetResult();
            await Until(() => journal.Lookup(id).State == OpState.Done, "the host finishing the send");
            await Until(() => { lock (outcomes) return outcomes.Count == 1; }, "the reconcile answer");
            lock (outcomes) Check(outcomes[0] is { Verdict: OperationVerdict.Done, Receipt.PendingMessageId: "pending:one" } && outcomes[0].OperationId == id);
            Check(client.IsConnected && fake.CallsOf(ProtocolMethods.MessagesSend) == 1, "the send reached the host more than once");

            // The pipe itself goes away (the server stopped) and a server starts again on the same name with the same
            // journal: the same client reconnects.
            await host.DisposeAsync();
            await Until(() => !client.IsConnected, "the loss being seen");
            Check(await Catch(() => proxy.GetChatAsync("chat-1")) is BackendException { Failure: BackendFailure.Unavailable }, "a call while the pipe is gone");
            host = Start();
            await host.StartAsync();
            await Until(() => client.IsConnected, "the reconnect");
            Check((await Within(proxy.GetChatAsync("chat-1"))).Id == "chat-1");
            Check(fake.CallsOf(ProtocolMethods.MessagesSend) == 1);
            lock (lines) Check(!lines.Any(line => line.Contains(id, StringComparison.Ordinal)), "an operation id was logged");
        }
        finally { await host.DisposeAsync(); }
        Console.WriteLine("PASS A pipe killed mid-send leaves an unknown send naming its operation, the client reconnects over the pipe by itself, ops.status reports the send done, it reached the host once, and a host that starts again on the same pipe is reconnected to");
    }

    // ---- What a call costs ----

    private static async Task LatencyAsync()
    {
        using var folder = new Folder();
        var token = new ClientToken(folder.Path, new Xor());
        var name = TestPipeName();
        var fake = new Fake();
        await using var host = PipeServer.Dispatching(name, token, All(fake), "9.9.9");
        await host.StartAsync();
        // Same server, same client, same calls: once over a pipe, once in memory.
        var piped = await MeasureAsync(PipeEndpoint.Connector(name, token));
        var (clientEnd, serverEnd) = LoopbackChannel.CreateInProcessPair();
        _ = new ProtocolDispatcher(serverEnd, All(fake), "9.9.9").Start();
        var inMemory = await MeasureAsync(_ => Task.FromResult(clientEnd));
        Console.WriteLine($"LATENCY snoozes.list x500, median / p90 / max: pipe {piped.Median:0} / {piped.P90:0} / {piped.Max:0} us; in memory {inMemory.Median:0} / {inMemory.P90:0} / {inMemory.Max:0} us");
        Check(piped.Median < 20_000, $"a call over the pipe took {piped.Median:0} us");
        Console.WriteLine("PASS A small call over the pipe is measured: 500 snoozes.list round trips");
    }

    private static async Task<(double Median, double P90, double Max)> MeasureAsync(Func<CancellationToken, Task<IFrameChannel>> connector)
    {
        using var client = new ProtocolClient(connector, "0.0.0-test");
        await Within(client.ConnectAsync());
        for (var i = 0; i < 50; i++) await client.CallAsync<IReadOnlyList<ChatSnooze>>(ProtocolMethods.SnoozesList);
        var micros = new double[500];
        for (var i = 0; i < micros.Length; i++)
        {
            var started = Stopwatch.GetTimestamp();
            await client.CallAsync<IReadOnlyList<ChatSnooze>>(ProtocolMethods.SnoozesList);
            micros[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds * 1000;
        }
        Array.Sort(micros);
        return (micros[micros.Length / 2], micros[(int)(micros.Length * 0.9)], micros[^1]);
    }

    // ---- The whole conformance run, over the pipe ----

    private static async Task ConformanceAsync()
    {
        await using var wire = await PipeWire.StartAsync();
        LoopbackChannel.Transport = wire.CreatePair;
        HarnessIsolation.Passes.Tag = "[over a pipe]";
        try
        {
            // Every suite that runs a client against a dispatcher; ProtocolChecks opens no transport.
            await Suite.Run(ProtocolTransportChecks.RunAsync, "ProtocolTransportChecks.RunAsync over a pipe");
            await Suite.Run(ProtocolMutationChecks.RunAsync, "ProtocolMutationChecks.RunAsync over a pipe");
            await Suite.Run(ProtocolEventChecks.RunAsync, "ProtocolEventChecks.RunAsync over a pipe");
            await Suite.Run(ProtocolMediaChecks.RunAsync, "ProtocolMediaChecks.RunAsync over a pipe");
            await Suite.Run(ProtocolStateChecks.RunAsync, "ProtocolStateChecks.RunAsync over a pipe");
            await Suite.Run(ProtocolAccountChecks.RunAsync, "ProtocolAccountChecks.RunAsync over a pipe");
            await Suite.Run(ProtocolReadingChecks.RunAsync, "ProtocolReadingChecks.RunAsync over a pipe");
            await Suite.Run(ProtocolDiagnosticsChecks.RunAsync, "ProtocolDiagnosticsChecks.RunAsync over a pipe");
            await Suite.Run(ProtocolKeptHistoryChecks.RunAsync, "ProtocolKeptHistoryChecks.RunAsync over a pipe");
            await Suite.Run(ProtocolIncomingChecks.RunAsync, "ProtocolIncomingChecks.RunAsync over a pipe");
            await Suite.Run(ProtocolClientStateChecks.RunAsync, "ProtocolClientStateChecks.RunAsync over a pipe");
            await Suite.Run(ProtocolShutdownChecks.RunAsync, "ProtocolShutdownChecks.RunAsync over a pipe");
            await Suite.Run(ProtocolReconnectChecks.RunAsync, "ProtocolReconnectChecks.RunAsync over a pipe");
            await Suite.Run(ProtocolJournalChecks.RunAsync, "ProtocolJournalChecks.RunAsync over a pipe");
            await Suite.Run(ProtocolIdentityChecks.RunAsync, "ProtocolIdentityChecks.RunAsync over a pipe");
        }
        finally
        {
            LoopbackChannel.Transport = null;
            HarnessIsolation.Passes.Tag = null;
        }
        Console.WriteLine($"PASS The protocol suites ran over {wire.Pairs} real pipe connections, each admitted by the token");
        Check(wire.Pairs > 100, "the suites made " + wire.Pairs + " connections");

        // And the suites that build their fixture as the app wires it (Wired) once more, with the proxies made by the
        // window's own client half (ProtocolSeams.Over, what MESSAGELINK_PROTOCOL=local hands the window) instead of
        // one by one: the app's side of the protocol held to the same conformance, over the same real pipes.
        var before = wire.Pairs;
        LoopbackChannel.Transport = wire.CreatePair;
        Wired.ThroughSeamsByDefault = true;
        HarnessIsolation.Passes.Tag = "[over a pipe, through the window's client half]";
        try
        {
            await Suite.Run(ProtocolTransportChecks.RunAsync, "ProtocolTransportChecks.RunAsync over a pipe through the client half");
            await Suite.Run(ProtocolMutationChecks.RunAsync, "ProtocolMutationChecks.RunAsync over a pipe through the client half");
            await Suite.Run(ProtocolReadingChecks.RunAsync, "ProtocolReadingChecks.RunAsync over a pipe through the client half");
        }
        finally
        {
            LoopbackChannel.Transport = null;
            Wired.ThroughSeamsByDefault = false;
            HarnessIsolation.Passes.Tag = null;
        }
        Console.WriteLine($"PASS The suites that wire a fixture as the app does ran again through the window's client half over {wire.Pairs - before} real pipe connections");
        Check(wire.Pairs - before > 30, "the client half's re-run made " + (wire.Pairs - before) + " connections");
    }
}
