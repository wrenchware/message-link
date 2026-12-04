using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Server.Network;
using MessageLink.Protocol;
using static ProtocolTransportChecks;

// The network transport (the home-network form): Kestrel on 127.0.0.1 with an ephemeral port, HTTPS only, one WebSocket
// route, a self-signed certificate the client pins, pairing codes and device tokens; the window's hidden `remote`
// client of it; and then the whole protocol conformance run again with every connection a real TCP+TLS+WebSocket
// connection (LoopbackChannel.Transport), as the pipe's is. Nothing here leaves this machine: every host binds
// 127.0.0.1, in a temporary folder of its own.
internal static class ProtocolNetworkChecks
{
    public static bool Owns(string method) => method.StartsWith("devices.", StringComparison.Ordinal);

    public static async Task RunAsync()
    {
        Catalogue();
        Settings();
        Choice();
        await CertificateAsync();
        Codes();
        await RegistryAsync();
        await RegistrySafetyAsync();
        await PairingAsync();
        await PairingTokenLostAsync();
        await PairingConnectionAsync();
        await PinningAsync();
        await RefusalsAsync();
        await PlainHttpAsync();
        await DoorAsync();
        await CapAsync();
        await LimitsAsync();
        await RevokeAsync();
        JoinMatching();
        JoinDoor();
        await JoiningAsync();
        await JoinConnectionAsync();
        await StopAsync();
        await RemoteClientAsync();
        await UnreachableLinkAsync();
        await LatencyAsync();
        await ConformanceAsync();
        AspNetCoreStaysOut();
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolNetworkChecks.cs:{line}{(what is null ? "" : " " + what)}");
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

    private static async Task<Exception?> Catch(Func<Task> action)
    {
        try { await action().WaitAsync(Patience); return null; }
        catch (Exception ex) { return ex; }
    }

    // Bytes pass through changed, so a sealed file is never its plain text.
    private sealed class Xor : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
    }

    private sealed class Folder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "messages-network-" + Guid.NewGuid().ToString("N"));
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Lines
    {
        private readonly List<string> lines = [];
        public void Add(string line) { lock (lines) lines.Add(line); }
        public string[] All() { lock (lines) return [.. lines]; }
        public bool Has(string pattern) => All().Any(line => Regex.IsMatch(line, pattern));
        public int Count(string pattern) => All().Count(line => Regex.IsMatch(line, pattern));
    }

    // A network server on 127.0.0.1 in a folder of its own, with its log kept. Served by dispatchers over `services`,
    // or by `serve` when a test wants the server's end of each connection itself.
    private sealed class Wire : IAsyncDisposable
    {
        private readonly Folder folder;
        public Lines Log { get; } = new();
        public Clock Clock { get; } = new();
        public NetworkServer Host { get; private set; } = null!;
        public string Data => folder.Path;
        public Uri Socket => new($"wss://127.0.0.1:{Host.Port}{NetworkEndpoint.Target}");
        public byte[] Pin => Convert.FromHexString(Host.Fingerprint);

        private Wire(Folder? folder) { this.folder = folder ?? new Folder(); }

        // Every harness peer is 127.0.0.1, so the per-address share is the door's whole size here unless a check asks
        // for less (DoorAsync does).
        public NetworkServerOptions Options(int maxPending, int? perAddress = null) =>
            (Tune ?? (options => options))(new(folder.Path, new Xor(), Log.Add) { BindAddress = "127.0.0.1", Port = 0, MaxPending = maxPending, MaxPendingPerAddress = perAddress ?? maxPending, Time = Clock });

        // A check that wants other limits than the defaults.
        private Func<NetworkServerOptions, NetworkServerOptions>? Tune { get; set; }

        public static async Task<Wire> StartAsync(ProtocolServices? services = null, int maxPending = 8, Func<NetworkServer.Admitted, Task>? serve = null, Folder? folder = null,
            int? perAddress = null, Func<NetworkServerOptions, NetworkServerOptions>? tune = null)
        {
            var wire = new Wire(folder) { Tune = tune };
            wire.Host = serve is not null
                ? await NetworkServer.StartAsync(serve, "9.9.9", wire.Options(maxPending, perAddress))
                : await NetworkServer.StartAsync(services ?? All(new Fake()), new OperationJournal(), "9.9.9", wire.Options(maxPending, perAddress));
            return wire;
        }

        /// <summary>The code the server printed last: the one line meant to show it.</summary>
        public string Code() => Log.All().Select(line => Regex.Match(line, "^server pairing code=(\\S+) expires_s=600$")).Last(match => match.Success).Groups[1].Value;

        /// <summary>Moves the codes' clock past any wait a code try left (the global second, and this machine's own),
        /// within one code's lifetime.</summary>
        public void Pace() => Clock.Now += PairingCodes.LongestWait;

        public async Task<byte[]> PairAsync(string name = "Test PC")
        {
            Pace();
            if (!Host.Pairing.Open) Host.IssuePairingCode();
            return (await NetworkEndpoint.ClaimAsync(Socket, Pin, Code(), name, "0.0.0-test").WaitAsync(Patience)).Token;
        }

        public Func<CancellationToken, Task<IFrameChannel>> Connector(byte[] token, Lines? log = null, byte[]? pin = null) =>
            NetworkEndpoint.Connector(Socket, pin ?? Pin, _ => Task.FromResult<byte[]?>(token), log is null ? null : log.Add);

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            folder.Dispose();
        }
    }

    // ---- The methods ----

    private static void Catalogue()
    {
        var entries = ProtocolMethods.Catalog.Where(entry => Owns(entry.Name)).ToList();
        Check(entries.Select(entry => entry.Name).Order(StringComparer.Ordinal).SequenceEqual([ProtocolMethods.DevicesApproveJoin, ProtocolMethods.DevicesDenyJoin, ProtocolMethods.DevicesJoinLink, ProtocolMethods.DevicesJoinRequests,
            ProtocolMethods.DevicesList, ProtocolMethods.DevicesPairNew, ProtocolMethods.DevicesRename, ProtocolMethods.DevicesRevoke]),
            "devices.approveJoin, devices.denyJoin, devices.joinLink, devices.joinRequests, devices.list, devices.pairNew, devices.rename and devices.revoke");
        Check(entries.All(entry => !entry.Mutation), "a device method is journaled");
        Check(ProtocolDispatcher.Mismatches().Count == 0, string.Join("; ", ProtocolDispatcher.Mismatches()));
        // Pairing and joining are the door's, never a dispatcher's: a connection with a token cannot reach them, and
        // they are not in the catalogue.
        foreach (var method in new[] { NetworkPairing.ClaimMethod, NetworkPairing.JoinStartMethod, NetworkPairing.JoinNonceMethod, NetworkPairing.JoinWaitMethod, NetworkPairing.JoinAckMethod })
            Check(!ProtocolMethods.All.Contains(method) && !ProtocolDispatcher.Methods.Contains(method), method);
        Console.WriteLine("PASS The devices.* methods (requests to join among them) are unjournaled catalogue methods that only a network host serves, and pairing and joining are in no dispatcher's routes");
    }

    // ---- The client's settings ----

    private static void Settings()
    {
        Check(NetworkEndpoint.SocketUri("wss://server.lan")!.ToString() == "wss://server.lan:8787/v1/socket");
        Check(NetworkEndpoint.SocketUri("wss://192.168.1.20:9443/")!.ToString() == "wss://192.168.1.20:9443/v1/socket");
        Check(NetworkEndpoint.SocketUri(" wss://[fd00::5]:8787 ")!.ToString() == "wss://[fd00::5]:8787/v1/socket");
        foreach (var bad in new[] { null, "", "ws://server.lan:8787", "https://server.lan:8787", "server.lan:8787", "wss://user:pass@server.lan", "wss://server.lan/?x=1", "file:///c:/x" })
            Check(NetworkEndpoint.SocketUri(bad) is null, "accepted " + bad);
        var hex = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        Check(NetworkEndpoint.ParseFingerprint(hex)!.SequenceEqual(Convert.FromHexString(hex)));
        var colons = string.Join(':', Enumerable.Range(0, 32).Select(i => hex.Substring(i * 2, 2).ToUpperInvariant()));
        Check(NetworkEndpoint.ParseFingerprint(colons)!.SequenceEqual(Convert.FromHexString(hex)), "colons and capitals");
        foreach (var bad in new[] { null, "", hex[..^1], hex + "0", hex[..^1] + "g" })
            Check(NetworkEndpoint.ParseFingerprint(bad) is null, "accepted fingerprint " + bad);

        var good = RemoteSettings.Read(name => name switch
        {
            RemoteSettings.UrlVariable => "wss://server.lan", RemoteSettings.FingerprintVariable => hex, RemoteSettings.PairingCodeVariable => " abcde-fghjk ", _ => null,
        });
        Check(good.Problem is null && good.Socket!.Port == 8787 && good.PairingCode == "abcde-fghjk");
        Check(RemoteSettings.Read(_ => null).Problem == "url");
        Check(RemoteSettings.Read(name => name == RemoteSettings.UrlVariable ? "wss://server.lan" : name == RemoteSettings.FingerprintVariable ? "nope" : null) is { Problem: "fingerprint", PairingCode: null });
        Check(RemoteSettings.Read(name => name == RemoteSettings.UrlVariable ? "ws://server.lan" : hex).Problem == "url", "a plain ws:// server was accepted");
        Console.WriteLine("PASS The remote client takes only wss:// addresses (port 8787 when none is given, always /v1/socket) and a 64-hex SHA-256 fingerprint, with or without colons");
    }

    private static void Choice()
    {
        var scratch = Path.Combine(Path.GetTempPath(), "messages-choice-" + Guid.NewGuid().ToString("N"));
        var remote = ProtocolMode.Choose("remote", scratch, isRealData: _ => false, marker: _ => MoveMark.Absent);
        Check(remote is { Mode: HostingMode.Local, Remote: true, Refused: false, OwnServer: false } && remote.Lines.Count == 0, "remote is not a client that starts nothing");
        var local = ProtocolMode.Choose("local", scratch, isRealData: _ => false, marker: _ => MoveMark.Absent);
        Check(local == new ProtocolChoice(HostingMode.Local, local.Lines) && !local.Remote, "local changed");
        Check(ProtocolMode.Choose("Remote", scratch, isRealData: _ => false, marker: _ => MoveMark.Absent) is { Remote: false, OwnServer: true }, "the word's case was taken");
        Check(!Directory.Exists(scratch), "choosing wrote something");
        Console.WriteLine("PASS MESSAGELINK_PROTOCOL=remote is the client mode with the server on the network: nothing started; local is as it was");
    }

    // ---- The certificate ----

    private static async Task CertificateAsync()
    {
        using var folder = new Folder();
        var log = new Lines();
        string first;
        using (var made = ServerCertificate.LoadOrCreate(folder.Path, ["messages.lan", "192.168.1.20", "not a name!"], log.Add))
        {
            first = NetworkEndpoint.Fingerprint(made);
            Check(made.HasPrivateKey && made.GetECDsaPublicKey() is not null && made.Subject == ServerCertificate.Subject);
            var names = made.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
            Check(names.EnumerateDnsNames().Contains("messages.lan") && names.EnumerateDnsNames().Contains(Environment.MachineName, StringComparer.OrdinalIgnoreCase)
                && names.EnumerateIPAddresses().Contains(IPAddress.Parse("192.168.1.20")) && !names.EnumerateDnsNames().Contains("not a name!"), "the alternative names");
            Check(made.NotAfter > DateTime.Now.AddYears(9) && made.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority == false);
        }
        var key = Path.Combine(folder.Path, "tls", "server.key");
        var certificate = Path.Combine(folder.Path, "tls", "server.crt");
        Check(File.ReadAllText(key).StartsWith("-----BEGIN PRIVATE KEY-----", StringComparison.Ordinal) && File.ReadAllText(certificate).StartsWith("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal));
        if (!OperatingSystem.IsWindows())
            Check(File.GetUnixFileMode(key) == (UnixFileMode.UserRead | UnixFileMode.UserWrite) && File.GetUnixFileMode(Path.GetDirectoryName(key)!) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "the key is readable by others");
        // The same certificate on every later start, whatever names are configured by then.
        using (var again = ServerCertificate.LoadOrCreate(folder.Path, ["other.lan"], log.Add)) Check(NetworkEndpoint.Fingerprint(again) == first, "the certificate was remade");
        Check(log.Count("^server tls created$") == 1 && log.Count($"^server tls fingerprint sha256={first}$") == 2 && Regex.IsMatch(first, "^[0-9a-f]{64}$"));
        var keyText = File.ReadAllText(key);
        Check(!log.All().Any(line => line.Contains("PRIVATE", StringComparison.Ordinal) || keyText.Split('\n').Skip(1).Take(2).Any(part => part.Length > 8 && line.Contains(part.Trim(), StringComparison.Ordinal))), "the key was logged");
        // A certificate with no key is refused, not replaced; a key with no certificate (a start that died between the
        // writes) is made again.
        File.Move(key, key + ".aside");
        Check(await Catch(() => Task.Run(() => ServerCertificate.LoadOrCreate(folder.Path, [], log.Add))) is InvalidDataException && log.Has("^server tls refused reason=no_key$"));
        File.Move(key + ".aside", key);
        File.Delete(certificate);
        using (var remade = ServerCertificate.LoadOrCreate(folder.Path, [], log.Add)) Check(NetworkEndpoint.Fingerprint(remade) != first, "a deleted certificate came back");
        Console.WriteLine("PASS The certificate is ECDSA P-256, self-signed, made once with the configured names and the machine's, kept with its key and reused; its fingerprint is logged, the key never; a lone certificate is refused");
    }

    // ---- Pairing codes ----

    private static void Codes()
    {
        var clock = new Clock();
        var log = new Lines();
        var codes = new PairingCodes(clock, log.Add);
        Check(!codes.Open && codes.Take("ABCDE-FGHJK") is null && log.All().Length == 0, "no code is open until one is issued");
        codes.Issue();
        var code = Regex.Match(log.All().Single(), "^server pairing code=([23456789ABCDEFGHJKMNPQRSTUVWXYZ]{5}-[23456789ABCDEFGHJKMNPQRSTUVWXYZ]{5}) expires_s=600$").Groups[1].Value;
        Check(code.Length == 11 && codes.Open);
        // As typed: any case, with or without the dash.
        var taken = codes.Take(code.ToLowerInvariant().Replace("-", ""));
        Check(taken is not null && !codes.Open && PairingCodes.Same(taken, code) && !PairingCodes.Same(taken, "22222-22222") && log.Has("^server pairing code closed reason=taken$"));
        Check(codes.Take(code) is null, "a code was taken twice");
        // Wrong codes do not burn it: they are paced. One code is looked at per second from anywhere, and a try too
        // soon is not looked at at all (the right code included, which stays good).
        clock.Now += TimeSpan.FromSeconds(1);
        codes.Issue();
        code = Regex.Match(log.All().Last(line => line.StartsWith("server pairing code=", StringComparison.Ordinal)), "code=(\\S+)").Groups[1].Value;
        var wrong = code[0] == 'A' ? "B" + code[1..] : "A" + code[1..];
        var attacker = IPAddress.Parse("192.168.1.66");
        var owner = IPAddress.Parse("192.168.1.20");
        var tries = 0;
        foreach (var attempt in new[] { wrong, "", null, "0OIL1-0OIL1", new string('A', 500), wrong, wrong, wrong, wrong, wrong })
        {
            Check(codes.Take(attempt, attacker, out var paced) is null && !paced, "a wrong try at the source's pace was paced");
            clock.Now += PairingCodes.Wait(++tries);
        }
        Check(codes.Open && !log.Has("reason=attempts"), "wrong codes burnt the code");
        // Too soon after a wrong one, from anywhere: not looked at, and the right code from that source is refused
        // without being spent.
        Check(codes.Take(wrong, attacker, out _) is null);
        Check(codes.Take(code, owner, out var tooSoon) is null && tooSoon && codes.Open, "a try within the global second was looked at");
        // Each source waits longer after each wrong code past the first three, up to five minutes; another source is
        // not held by it.
        Check(PairingCodes.Wait(1) == TimeSpan.FromSeconds(1) && PairingCodes.Wait(3) == TimeSpan.FromSeconds(1) && PairingCodes.Wait(4) == TimeSpan.FromSeconds(2)
            && PairingCodes.Wait(6) == TimeSpan.FromSeconds(8) && PairingCodes.Wait(20) == PairingCodes.LongestWait && PairingCodes.Wait(1000) == PairingCodes.LongestWait);
        clock.Now += TimeSpan.FromSeconds(1);
        Check(codes.Take(code, attacker, out var held) is null && held, "a source past its wrong codes was not made to wait");
        // An IPv6 /64 is one source: a machine cannot step round its wait by changing addresses inside it.
        Check(PairingCodes.Key(IPAddress.Parse("fd00:1:2:3::5")) == PairingCodes.Key(IPAddress.Parse("fd00:1:2:3:aaaa::9"))
            && PairingCodes.Key(IPAddress.Parse("fd00:1:2:4::5")) != PairingCodes.Key(IPAddress.Parse("fd00:1:2:3::5"))
            && PairingCodes.Key(IPAddress.Parse("::ffff:192.168.1.66")) == PairingCodes.Key(attacker));
        // The right code, at the pace, still works after all of that.
        Check(codes.Take(code, owner, out _) is not null && !codes.Open, "the right code was lost to someone else's wrong ones");
        // Ten minutes, then gone.
        codes.Issue();
        code = Regex.Match(log.All().Last(line => line.StartsWith("server pairing code=", StringComparison.Ordinal)), "code=(\\S+)").Groups[1].Value;
        clock.Now += PairingCodes.Lifetime - TimeSpan.FromSeconds(1);
        Check(codes.Open);
        clock.Now += TimeSpan.FromSeconds(2);
        Check(!codes.Open && codes.Take(code) is null && log.Has("^server pairing code closed reason=expired$"));
        // Issuing replaces: one open code at a time.
        codes.Issue();
        var older = Regex.Match(log.All().Last(line => line.StartsWith("server pairing code=", StringComparison.Ordinal)), "code=(\\S+)").Groups[1].Value;
        codes.Issue();
        var newer = Regex.Match(log.All().Last(line => line.StartsWith("server pairing code=", StringComparison.Ordinal)), "code=(\\S+)").Groups[1].Value;
        Check(older == newer || codes.Take(older) is null, "a replaced code still worked");
        // What a peer presented is never written.
        Check(!log.All().Any(line => line.Contains(wrong, StringComparison.Ordinal) || line.Contains("0OIL1", StringComparison.Ordinal)));
        // Shown elsewhere when the server says so: the log then holds no code.
        var shownLog = new Lines();
        var shown = new Lines();
        var quiet = new PairingCodes(clock, shownLog.Add, shown.Add);
        var quietCode = quiet.Issue();
        Check(shown.All().Single() == $"server pairing code={quietCode} expires_s=600" && shownLog.All().SequenceEqual(["server pairing code issued expires_s=600"]));
        Console.WriteLine("PASS A pairing code is 10 characters of an unambiguous alphabet, single use, gone after 10 minutes; wrong tries never burn it but are paced (1 a second from anywhere, a doubling wait per source), and only the issuing line shows it");
    }

    // ---- The paired devices ----

    private static async Task RegistryAsync()
    {
        using var folder = new Folder();
        var clock = new Clock();
        var log = new Lines();
        var registry = await DeviceRegistry.LoadAsync(folder.Path, new Xor(), clock, log.Add);
        Check(registry.Count == 0 && !File.Exists(registry.Path) && log.Has("^server devices count=0$"));
        var pending = registry.BeginJoin("Not acknowledged")!.Value;
        Check(registry.Count == 0 && registry.Authenticate(pending.Token) is null && !File.Exists(registry.Path));
        var established = (await registry.AddAsync("Established"))!.Value;
        Check((await DeviceRegistry.LoadAsync(folder.Path, new Xor(), clock, log.Add)).Authenticate(pending.Token) is null,
            "another device's save persisted an unacknowledged token");
        registry.DropJoin(pending.Id);
        Check(await registry.RevokeAsync(established.Id));
        Check(!await registry.AcknowledgeJoinAsync(pending.Id));
        var acknowledged = registry.BeginJoin("Acknowledged")!.Value;
        Check(await registry.AcknowledgeJoinAsync(acknowledged.Id) && registry.Authenticate(acknowledged.Token) == acknowledged.Id);
        Check(await registry.RevokeAsync(acknowledged.Id));
        var (id, token) = (await registry.AddAsync("Living room PC é"))!.Value;
        Check(Regex.IsMatch(id, "^[0-9a-f]{16}$") && token.Length == 32 && registry.Authenticate(token) == id);
        Check(registry.Authenticate(RandomNumberGenerator.GetBytes(32)) is null && registry.Authenticate(null) is null && registry.Authenticate(token[..31]) is null);
        var (other, otherToken) = (await registry.AddAsync("  \u0001 "))!.Value;
        Check(registry.List(id).Single(device => device.Id == other).Name == "Device" && registry.List(id).Single(device => device.Id == id) is { Current: true, Name: "Living room PC é" });
        Check(DeviceRegistry.CleanName(new string('x', 200)).Length == NetworkPairing.MaxDeviceName);
        // Sealed on disk: neither the name, the token nor its hash in the clear.
        var bytes = await File.ReadAllBytesAsync(registry.Path);
        var text = Encoding.UTF8.GetString(bytes);
        Check(!text.Contains("Living room", StringComparison.Ordinal) && !text.Contains(ClientToken.Encode(token), StringComparison.Ordinal)
            && !text.Contains(Convert.ToBase64String(SHA256.HashData(token)), StringComparison.Ordinal), "devices.json is not sealed");
        var plain = Encoding.UTF8.GetString(await new Xor().UnprotectAsync(bytes));
        // As JSON writes it: the default encoder escapes '+' in base64 (+), so a hash holding one is not found as
        // typed.
        var hashed = System.Text.Json.JsonEncodedText.Encode(Convert.ToBase64String(SHA256.HashData(token))).ToString();
        Check(plain.Contains(hashed, StringComparison.Ordinal) && !plain.Contains(ClientToken.Encode(token), StringComparison.Ordinal), "the token itself was kept");
        // Read back by a later start; seen is noted, at most once a minute. Read once the write is done: a read during
        // it holds the file open, Windows then refuses the move over it (server devices save failed
        // type=UnauthorizedAccessException), and seen is not written again within the minute.
        var unseen = registry.Generation;
        registry.Seen(id);
        await Until(() => registry.Generation > unseen, "seen being written");
        Check((await DeviceRegistry.LoadAsync(folder.Path, new Xor(), clock, _ => { })).List(null).Single(device => device.Id == id).LastSeen == clock.Now, "seen being kept");
        var reloaded = await DeviceRegistry.LoadAsync(folder.Path, new Xor(), clock, log.Add);
        Check(reloaded.Count == 2 && reloaded.Authenticate(token) == id && reloaded.Authenticate(otherToken) == other);
        // Revoked: gone at once, and from the file.
        var revoked = new List<string>();
        reloaded.Revoked += revoked.Add;
        Check(await reloaded.RevokeAsync(other) && !await reloaded.RevokeAsync(other) && revoked.SequenceEqual([other]));
        Check(reloaded.Authenticate(otherToken) is null && !reloaded.Has(other) && (await DeviceRegistry.LoadAsync(folder.Path, new Xor(), clock, _ => { })).Count == 1);
        Check(log.Has($"^server device paired id={id}$") && log.Has($"^server device revoked id={other}$"));
        // An unreadable file stops the server instead of being replaced.
        await File.WriteAllBytesAsync(registry.Path, [1, 2, 3]);
        Check(await Catch(() => DeviceRegistry.LoadAsync(folder.Path, new Xor(), clock, log.Add)) is InvalidDataException && log.Has("^server devices unreadable action=refused$"));
        Check((await File.ReadAllBytesAsync(registry.Path)).SequenceEqual(new byte[] { 1, 2, 3 }), "an unreadable devices.json was overwritten");
        // Full is full.
        using var full = new Folder();
        var many = await DeviceRegistry.LoadAsync(full.Path, new Xor(), clock, _ => { });
        for (var i = 0; i < DeviceRegistry.MaxDevices; i++) Check(await many.AddAsync("d" + i) is not null);
        Check(await many.AddAsync("one too many") is null && many.Count == DeviceRegistry.MaxDevices);
        Check(!log.All().Any(line => line.Contains("Living room", StringComparison.Ordinal) || line.Contains(ClientToken.Encode(token), StringComparison.Ordinal)), "a name or token was logged");
        Console.WriteLine("PASS Paired devices keep only a hash of their token, sealed, are found in fixed time, are revoked at once and from the file, and an unreadable list stops the host");
    }

    // XOR that can be told to fail its writes, as a full disk or a lost key would.
    private sealed class Failing : IStateProtector
    {
        public volatile bool Fail;
        public Task<byte[]> ProtectAsync(byte[] value) => Fail ? Task.FromException<byte[]>(new IOException("disk full")) : new Xor().ProtectAsync(value);
        public Task<byte[]> UnprotectAsync(byte[] value) => new Xor().UnprotectAsync(value);
    }

    // A revoke that cannot be kept is not half done; no device outranks another; an older list put back is refused.
    private static async Task RegistrySafetyAsync()
    {
        using var folder = new Folder();
        using var keys = new Folder();
        var clock = new Clock();
        var log = new Lines();
        var protector = new Failing();
        var registry = await DeviceRegistry.LoadAsync(folder.Path, protector, clock, log.Add, keys.Path);
        var (first, _) = (await registry.AddAsync("First"))!.Value;
        var (second, secondToken) = (await registry.AddAsync("Second"))!.Value;
        var (third, _) = (await registry.AddAsync("Third"))!.Value;
        Check(registry.List(second).All(device => !device.Owner) && registry.List(second).Single(device => device.Current).Id == second && registry.Generation == 3, "a device outranks another");

        // The write fails: the revoke fails, the device is back where it was, its token still works, nothing is raised
        // and the file still lists it.
        var raised = new List<string>();
        registry.Revoked += raised.Add;
        var onDisk = await File.ReadAllBytesAsync(registry.Path);
        protector.Fail = true;
        Check(await Catch(() => registry.RevokeAsync(second)) is IOException, "a revoke that could not be kept succeeded");
        protector.Fail = false;
        Check(registry.Has(second) && registry.Authenticate(secondToken) == second && raised.Count == 0 && registry.List(null).Select(device => device.Id).SequenceEqual([first, second, third])
            && (await File.ReadAllBytesAsync(registry.Path)).SequenceEqual(onDisk), "a failed revoke left the device half revoked");
        Check(log.Has("^server device revoke failed type=IOException$") && !log.Has($"^server device revoked id={second}$"));
        // Kept this time.
        Check(await registry.RevokeAsync(second) && raised.SequenceEqual([second]) && registry.Authenticate(secondToken) is null);

        // An older list put back over the newer one (a backup restored) brings back the revoked device: refused at
        // start, never trusted.
        var reloaded = await DeviceRegistry.LoadAsync(folder.Path, protector, clock, _ => { }, keys.Path);
        Check(reloaded.Count == 2 && reloaded.Generation == registry.Generation, "the newest list did not load");
        await File.WriteAllBytesAsync(registry.Path, onDisk);
        var rollbackLog = new Lines();
        Check(await Catch(() => DeviceRegistry.LoadAsync(folder.Path, protector, clock, rollbackLog.Add, keys.Path)) is InvalidDataException
            && rollbackLog.All().SequenceEqual(["server devices rolled_back action=refused"]), "an older list was taken");
        Check((await File.ReadAllBytesAsync(registry.Path)).SequenceEqual(onDisk), "the refused list was overwritten");
        // Deleting the list is still how everything is unpaired.
        File.Delete(registry.Path);
        var empty = await DeviceRegistry.LoadAsync(folder.Path, protector, clock, _ => { }, keys.Path);
        Check(empty.Count == 0, "a deleted list was refused");
        var (fresh, _) = (await empty.AddAsync("Fresh"))!.Value;
        Check(empty.Has(fresh) && (await DeviceRegistry.LoadAsync(folder.Path, protector, clock, _ => { }, keys.Path)).Count == 1);
        // A list without generations (a bare array) is read as generation 0, and a list ahead of the record (a stop
        // between the writes) is taken.
        using var legacy = new Folder();
        Directory.CreateDirectory(legacy.Path);
        await File.WriteAllBytesAsync(Path.Combine(legacy.Path, DeviceRegistry.FileName), await new Xor().ProtectAsync(Encoding.UTF8.GetBytes(
            $$"""[{"id":"0123456789abcdef","name":"Old","created":"2026-10-09T12:00:00+00:00","hash":"{{Convert.ToBase64String(new byte[32])}}"}]""")));
        var old = await DeviceRegistry.LoadAsync(legacy.Path, new Xor(), clock, _ => { }, keys.Path + "-none");
        Check(old.Count == 1 && old.Has("0123456789abcdef") && old.Generation == 0, "a list from before generations was not read");
        // The generation is kept with the keys, never in the data folder; it says nothing but a number.
        Check(!File.Exists(Path.Combine(folder.Path, DeviceRegistry.GenerationFile)) && Regex.IsMatch(File.ReadAllText(Path.Combine(keys.Path, DeviceRegistry.GenerationFile)), "^[0-9]+$"));
        Console.WriteLine("PASS A revoke that cannot be written fails and leaves the device as it was; no device outranks another; a list older than the generation kept with the keys is refused, a deleted one still unpairs everything");
    }

    // ---- Pairing end to end ----

    // A claim whose answer could not be sent: the device made for it is removed again, so no slot is held by a token
    // nobody received.
    private static async Task PairingTokenLostAsync()
    {
        using var folder = new Folder();
        var log = new Lines();
        var registry = await DeviceRegistry.LoadAsync(folder.Path, new Xor(), new Clock(), log.Add);
        var code = "ABCDEFGHJK"u8.ToArray();
        var channel = new LosingChannel();
        channel.In.Writer.TryWrite(Frames.Serialize(new HelloFrame(ProtocolVersion.Current, "0.0.0-test")));
        channel.In.Writer.TryWrite(Frames.Serialize(RequestFrame.Create("1", NetworkPairing.ClaimMethod, new PairClaimParams("ABCDEFGHJK", "Phone"))));
        await PairingSession.RunAsync(channel, code, registry, "0.0.0-test", log.Add, CancellationToken.None);
        Check(channel.Sent == 2, $"the claim's answer was not tried, sends={channel.Sent}");
        Check(registry.Count == 0 && log.Has("^server pairing undone reason=send$") && log.Has("^server device revoked id="), "a device whose token never left was kept");
        Console.WriteLine("PASS A pairing claim whose answer cannot be sent leaves no device behind: the one made for it is revoked");
    }

    // The hello's answer goes; the claim's answer finds the connection gone.
    private sealed class LosingChannel : IFrameChannel
    {
        public readonly System.Threading.Channels.Channel<string> In = System.Threading.Channels.Channel.CreateUnbounded<string>();
        public int Sent;
        public System.Threading.Channels.ChannelReader<string> Incoming => In.Reader;
        public ValueTask SendAsync(string frame, CancellationToken cancellationToken = default) =>
            ++Sent == 1 ? ValueTask.CompletedTask : throw new System.Threading.Channels.ChannelClosedException();
        public void Close() => In.Writer.TryComplete();
    }

    private static async Task PairingAsync()
    {
        await using var wire = await Wire.StartAsync();
        // No device yet: a code is printed at start, and the host listens on one https address only.
        Check(wire.Host.Pairing.Open && wire.Log.Count("^server pairing code=") == 1 && wire.Host.Addresses.Count == 1 && wire.Host.Addresses[0].StartsWith("https://", StringComparison.Ordinal), string.Join(",", wire.Host.Addresses));
        Check(wire.Log.Has($"^server network listening port={wire.Host.Port}$") && wire.Log.Has("^server tls fingerprint sha256=[0-9a-f]{64}$"));
        var code = wire.Code();
        var wrong = code[0] == 'A' ? "B" + code[1..] : "A" + code[1..];

        // A wrong code is refused at the door, before any frame.
        Check(await Catch(() => NetworkEndpoint.ClaimAsync(wire.Socket, wire.Pin, wrong, "Test PC", "0.0.0-test")) is PairingRefusedException);
        // The right one gives a token, which then opens the protocol.
        wire.Pace();
        var (id, token) = await NetworkEndpoint.ClaimAsync(wire.Socket, wire.Pin, code.ToLowerInvariant(), "Test PC", "0.0.0-test").WaitAsync(Patience);
        Check(token.Length == 32 && wire.Host.Devices.Authenticate(token) == id && wire.Log.Has($"^server device paired id={id}$"));
        using (var client = new ProtocolClient(wire.Connector(token), "0.0.0-test"))
        {
            Check((await client.CallAsync<IReadOnlyList<ChatSnooze>>(ProtocolMethods.SnoozesList).WaitAsync(Patience)).Count >= 0);
            var devices = await client.CallAsync<IReadOnlyList<PairedDevice>>(ProtocolMethods.DevicesList).WaitAsync(Patience);
            Check(devices.Single() is { Current: true, Name: "Test PC" } only && only.Id == id && only.LastSeen is not null, "devices.list");
            // What it runs, as its hello said, and where it connected from, for the page.
            Check(wire.Host.Devices.SystemOf(id) is { Client: "windows", App: "0.0.0-test", Address: "127.0.0.1", ViaTailnet: false } system && system.Os == ClientSystem.Current.Os,
                "the hello's system wasn't noted");
        }
        // Used once: the same code again is refused.
        Check(await Catch(() => NetworkEndpoint.ClaimAsync(wire.Socket, wire.Pin, code, "Second", "0.0.0-test")) is PairingRefusedException && wire.Host.Devices.Count == 1);

        // Wrong tries never burn it: one too soon after another is answered 429 without being looked at (the client
        // sees a connection to try again, not a refusal), and the right code at the pace still pairs.
        wire.Pace();
        wire.Host.IssuePairingCode();
        code = wire.Code();
        wrong = code[0] == 'A' ? "B" + code[1..] : "A" + code[1..];
        Check(await Catch(() => NetworkEndpoint.ClaimAsync(wire.Socket, wire.Pin, wrong, "x", "0.0.0-test")) is PairingRefusedException);
        for (var i = 0; i < 6; i++)
        {
            Check(await Catch(() => NetworkEndpoint.ClaimAsync(wire.Socket, wire.Pin, wrong, "x", "0.0.0-test")) is PairingPacedException, "a try too soon was looked at");
            Check(await Catch(() => NetworkEndpoint.ClaimAsync(wire.Socket, wire.Pin, code, "x", "0.0.0-test")) is PairingPacedException, "the right code too soon was looked at");
        }
        Check(wire.Host.Pairing.Open && !wire.Log.Has("reason=attempts"), "wrong tries burnt the code");
        Check(wire.Log.Has("^protocol connection refused reason=") && !wire.Log.All().Any(line => line.Contains(wrong, StringComparison.Ordinal)));
        wire.Pace();
        Check((await NetworkEndpoint.ClaimAsync(wire.Socket, wire.Pin, code, "Second PC", "0.0.0-test").WaitAsync(Patience)).Token.Length == 32 && wire.Host.Devices.Count == 2,
            "the right code did not pair after wrong ones");

        // Expired after ten minutes.
        wire.Pace();
        wire.Host.IssuePairingCode();
        code = wire.Code();
        wire.Clock.Now += PairingCodes.Lifetime + TimeSpan.FromSeconds(1);
        Check(await Catch(() => NetworkEndpoint.ClaimAsync(wire.Socket, wire.Pin, code, "x", "0.0.0-test")) is PairingRefusedException && wire.Log.Has("^server pairing code closed reason=expired$"));
        Check(wire.Host.Devices.Count == 2, "a refused pairing added a device");
        // With a device paired, an expired code is not replaced by itself (the page makes one).
        wire.Host.CheckPairing();
        Check(!wire.Host.Pairing.Open, "a paired host opened a code by itself");

        // A server with a device prints no code at its next start, unless asked to.
        var folder = wire.Data;
        var restartLog = new Lines();
        await using (var again = await NetworkServer.StartAsync(All(new Fake()), new OperationJournal(), "9.9.9", new NetworkServerOptions(folder, new Xor(), restartLog.Add) { BindAddress = "127.0.0.1", Port = 0 }))
            Check(!again.Pairing.Open && !restartLog.Has("^server pairing code=") && again.Fingerprint == wire.Host.Fingerprint, "a paired host printed a code, or its certificate changed");
        var askedLog = new Lines();
        await using (var asked = await NetworkServer.StartAsync(All(new Fake()), new OperationJournal(), "9.9.9", new NetworkServerOptions(folder, new Xor(), askedLog.Add) { BindAddress = "127.0.0.1", Port = 0, Pair = true }))
            Check(asked.Pairing.Open && askedLog.Count("^server pairing code=") == 1, "--pair printed no code");

        // Nothing presented was logged: not a token, not a wrong code. The codes appear only in the lines that issued
        // them.
        foreach (var line in wire.Log.All().Where(line => !line.StartsWith("server pairing code=", StringComparison.Ordinal)))
            Check(!line.Contains(ClientToken.Encode(token), StringComparison.Ordinal) && !line.Contains(wrong, StringComparison.Ordinal) && !line.Contains(code, StringComparison.Ordinal)
                && !line.Contains("Bearer", StringComparison.OrdinalIgnoreCase) && !line.Contains("Test PC", StringComparison.Ordinal), "logged: " + line);
        // An unpaired server whose code ran out prints a new one by itself, with no restart.
        await using (var unpaired = await Wire.StartAsync())
        {
            var first = unpaired.Code();
            unpaired.Host.CheckPairing();
            Check(unpaired.Log.Count("^server pairing code=") == 1, "an open code was replaced");
            unpaired.Clock.Now += PairingCodes.Lifetime + TimeSpan.FromSeconds(1);
            unpaired.Host.CheckPairing();
            Check(unpaired.Log.Count("^server pairing code=") == 2 && unpaired.Host.Pairing.Open && unpaired.Code() != first, "an expired code on an unpaired host was not replaced");
            Check(await Catch(() => NetworkEndpoint.ClaimAsync(unpaired.Socket, unpaired.Pin, first, "x", "0.0.0-test")) is PairingRefusedException);
            unpaired.Pace();
            Check((await NetworkEndpoint.ClaimAsync(unpaired.Socket, unpaired.Pin, unpaired.Code(), "x", "0.0.0-test").WaitAsync(Patience)).Token.Length == 32);
        }
        Console.WriteLine("PASS Pairing: a code printed at a first start trades once for a device token that opens the protocol; wrong tries are paced (429) and never burn it; a reused or expired code is refused at the door; an unpaired host replaces an expired code by itself; nothing presented is logged");
    }

    // A connection let in with the code may pair and nothing else, and the code it came with is spent either way.
    private static async Task PairingConnectionAsync()
    {
        await using var wire = await Wire.StartAsync();
        var code = wire.Code();
        var (socket, status) = await UpgradeAsync(wire, NetworkPairing.Header + ": " + code);
        Check(status.StartsWith("HTTP/1.1 101", StringComparison.Ordinal) && socket is not null, status);
        var channel = new WebSocketFrameChannel(socket!);
        using (var client = new ProtocolClient(channel, "0.0.0-test"))
        {
            await client.ConnectAsync().WaitAsync(Patience);
            Check(await Catch(() => client.CallAsync<IReadOnlyList<ChatSnooze>>(ProtocolMethods.SnoozesList)) is BackendException { Failure: BackendFailure.Forbidden }, "a pairing connection reached a method");
            await Until(() => channel.Incoming.Completion.IsCompleted, "the pairing connection being closed");
        }
        Check(!wire.Host.Pairing.Open && wire.Host.Devices.Count == 0 && wire.Log.Has("^server pairing refused reason=method$"));

        // A claim naming another code than the one it came in with is refused, and adds nothing.
        wire.Pace();
        wire.Host.IssuePairingCode();
        code = wire.Code();
        var (second, _) = await UpgradeAsync(wire, NetworkPairing.Header + ": " + code);
        var channel2 = new WebSocketFrameChannel(second!);
        using (var client = new ProtocolClient(channel2, "0.0.0-test"))
        {
            await client.ConnectAsync().WaitAsync(Patience);
            Check(await Catch(() => client.CallAsync<PairClaimParams, PairClaimed>(NetworkPairing.ClaimMethod, new("22222-22222", "x"))) is BackendException { Failure: BackendFailure.Forbidden });
        }
        Check(wire.Host.Devices.Count == 0 && wire.Log.Has("^server pairing refused reason=code$"));
        // A token-holding connection cannot pair (the method is unknown to it).
        wire.Host.IssuePairingCode();
        var token = await wire.PairAsync();
        using (var client = new ProtocolClient(wire.Connector(token), "0.0.0-test"))
        {
            wire.Host.IssuePairingCode();
            var ex = await Catch(() => client.CallAsync<PairClaimParams, PairClaimed>(NetworkPairing.ClaimMethod, new(wire.Code(), "x")));
            // unknown_method, which the client reports as an answer it could not use.
            Check(ex is BackendException { Failure: BackendFailure.InvalidResponse } && wire.Host.Pairing.Open && wire.Host.Devices.Count == 1, "a token connection paired: " + ex?.GetType().Name);
        }
        Console.WriteLine("PASS A connection let in with the pairing code may only say hello and claim, with that same code; anything else is forbidden and closes it, and the code is spent");
    }

    // ---- Pinning ----

    private static async Task PinningAsync()
    {
        await using var wire = await Wire.StartAsync();
        var token = await wire.PairAsync();
        await using var impostor = await Wire.StartAsync();
        Check(impostor.Host.Fingerprint != wire.Host.Fingerprint);
        var refusedBefore = wire.Host.Refused;
        var lines = new Lines();
        // Pinned to the real host, pointed at another one with a certificate of the same shape: refused in the TLS
        // handshake, before the request is written.
        var wrongHost = NetworkEndpoint.Connector(impostor.Socket, wire.Pin, _ => Task.FromResult<byte[]?>(token), lines.Add);
        Check(await Catch(() => wrongHost(CancellationToken.None)) is CertificateMismatchException);
        Check(impostor.Host.Refused == 0 && impostor.Host.Connections == 0 && !impostor.Log.Has("^protocol connection (accepted|refused)"), "the impostor saw a request");
        // A wrong pin against the real server: the same, and the server never sees the token.
        var wrongPin = RandomNumberGenerator.GetBytes(32);
        Check(await Catch(() => wire.Connector(token, lines, wrongPin)(CancellationToken.None)) is CertificateMismatchException);
        Check(wire.Host.Refused == refusedBefore && !wire.Log.Has("^protocol connection accepted transport=network device="), "a request reached the host past a wrong pin");
        Check(lines.Count("^protocol remote refused reason=fingerprint$") == 2 && !lines.All().Any(line => line.Contains(ClientToken.Encode(token), StringComparison.Ordinal)));
        // A pairing claim is held to the pin too: the code never goes to the wrong server.
        wire.Host.IssuePairingCode();
        Check(await Catch(() => NetworkEndpoint.ClaimAsync(impostor.Socket, wire.Pin, wire.Code(), "x", "0.0.0-test")) is CertificateMismatchException && impostor.Host.Refused == 0);
        Check(NetworkEndpoint.IsPinned(null, wire.Pin) == false && NetworkEndpoint.IsPinned(null, []) == false);
        // The right pin is fine.
        var channel = await wire.Connector(token)(CancellationToken.None).WaitAsync(Patience);
        channel.Close();
        Console.WriteLine("PASS The client trusts only the pinned fingerprint: another host or a wrong pin fails in the TLS handshake, before the token or a code is sent, and says reason=fingerprint");
    }

    // ---- The door: what is refused, and how it is logged ----

    // A TLS connection that accepts any certificate (the test is checking the host, not the pin) and sends `head` as
    // written; what comes back up to the blank line.
    private static async Task<(SslStream Stream, TcpClient Tcp, string Status)> RawAsync(int port, string head)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port).WaitAsync(Patience);
        var ssl = new SslStream(tcp.GetStream(), false);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "127.0.0.1", RemoteCertificateValidationCallback = (_, _, _, _) => true }).WaitAsync(Patience);
        await ssl.WriteAsync(Encoding.ASCII.GetBytes(head));
        await ssl.FlushAsync();
        var answer = new StringBuilder();
        var one = new byte[1];
        while (!answer.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await ssl.ReadAsync(one).AsTask().WaitAsync(Patience) == 0) break;
            answer.Append((char)one[0]);
        }
        return (ssl, tcp, answer.ToString());
    }

    private static string Request(string? header, string target = NetworkEndpoint.Target, bool upgrade = true, string method = "GET") =>
        $"{method} {target} HTTP/1.1\r\nHost: 127.0.0.1\r\n" + (upgrade ? $"Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))}\r\nSec-WebSocket-Version: 13\r\n" : "")
        + (header is null ? "" : header + "\r\n") + "\r\n";

    private static async Task<string> StatusAsync(Wire wire, string request)
    {
        var (ssl, tcp, head) = await RawAsync(wire.Host.Port, request);
        // The connection is closed after a refusal: one answer per connection.
        bool closed;
        try { closed = head.StartsWith("HTTP/1.1 101", StringComparison.Ordinal) || await ssl.ReadAsync(new byte[1]).AsTask().WaitAsync(Patience) == 0; }
        catch (IOException) { closed = true; }
        ssl.Dispose();
        tcp.Dispose();
        Check(closed, "a refused connection was kept open");
        return head;
    }

    private static async Task<(WebSocket? Socket, string Status)> UpgradeAsync(Wire wire, string header)
    {
        var (ssl, _, head) = await RawAsync(wire.Host.Port, Request(header));
        return (head.StartsWith("HTTP/1.1 101", StringComparison.Ordinal) ? WebSocket.CreateFromStream(ssl, new WebSocketCreationOptions { IsServer = false, KeepAliveInterval = TimeSpan.Zero }) : null, head);
    }

    private static async Task RefusalsAsync()
    {
        var fake = new Fake();
        await using var wire = await Wire.StartAsync(All(fake));
        var token = await wire.PairAsync();
        var good = ClientToken.HeaderValue(token);
        var wrong = ClientToken.HeaderValue(RandomNumberGenerator.GetBytes(32));
        var before = wire.Host.Refused;
        string Status(string head) => head.Split("\r\n")[0];

        // Only GET /v1/socket exists, whoever asks.
        foreach (var target in new[] { "/", "/v1", "/v1/other", "/v1/socket/x", "/favicon.ico", "/V1/SOCKET", "/v1%2Fsocket" })
            Check(Status(await StatusAsync(wire, Request("Authorization: " + good, target))).StartsWith("HTTP/1.1 404", StringComparison.Ordinal), target);
        Check(Status(await StatusAsync(wire, Request("Authorization: " + good, method: "POST"))).StartsWith("HTTP/1.1 404", StringComparison.Ordinal));
        // No token, a wrong one, another scheme: 401. The right token without an upgrade, or from a browser page: 400.
        Check(await StatusAsync(wire, Request(null)) is var missing && missing.StartsWith("HTTP/1.1 401", StringComparison.Ordinal) && missing.Contains("WWW-Authenticate: Bearer", StringComparison.OrdinalIgnoreCase), missing);
        Check(Status(await StatusAsync(wire, Request("Authorization: " + wrong))).StartsWith("HTTP/1.1 401", StringComparison.Ordinal));
        Check(Status(await StatusAsync(wire, Request("Authorization: Basic " + good[7..]))).StartsWith("HTTP/1.1 401", StringComparison.Ordinal));
        Check(Status(await StatusAsync(wire, Request("Authorization: " + good, upgrade: false))).StartsWith("HTTP/1.1 400", StringComparison.Ordinal));
        Check(Status(await StatusAsync(wire, Request("Authorization: " + good + "\r\nOrigin: http://192.168.1.5"))).StartsWith("HTTP/1.1 400", StringComparison.Ordinal));
        // A token judged alone: a code beside a wrong token does not let it in.
        Check(Status(await StatusAsync(wire, Request("Authorization: " + wrong + "\r\n" + NetworkPairing.Header + ": 22222-22222"))).StartsWith("HTTP/1.1 401", StringComparison.Ordinal));
        // No server banner.
        Check(!(await StatusAsync(wire, Request(null))).Contains("Server:", StringComparison.OrdinalIgnoreCase), "Kestrel names itself");
        var refusals = wire.Host.Refused - before;
        Check(refusals == 15, "refusals counted " + refusals);
        Check(fake.Calls.IsEmpty && wire.Host.Connections == 0, "a refused request reached the dispatcher");

        // Rate-limited per reason: each reason's first refusal, then one line in a hundred of it, carrying its count
        // (DoorRefusals).
        for (var i = 0; i < 100 && wire.Log.All().All(line => line != "protocol connection refused reason=token count=100"); i++) await StatusAsync(wire, Request("Authorization: " + wrong));
        var lines = wire.Log.All().Where(line => line.StartsWith("protocol connection refused", StringComparison.Ordinal)).ToArray();
        Check(lines.SequenceEqual(["protocol connection refused reason=handshake", "protocol connection refused reason=token", "protocol connection refused reason=token count=100"]), string.Join("|", lines));
        Check(wire.Log.All().All(line => !line.Contains(good[7..], StringComparison.Ordinal) && !line.Contains(wrong[7..], StringComparison.Ordinal) && !line.Contains("192.168.1.5", StringComparison.Ordinal)
            && !line.Contains("favicon", StringComparison.Ordinal)), "something a peer sent was logged");
        // And the right token, by hand, is admitted.
        var (socket, status) = await UpgradeAsync(wire, "Authorization: " + good);
        Check(status.StartsWith("HTTP/1.1 101", StringComparison.Ordinal) && socket is not null, status);
        await Until(() => wire.Host.Connections == 1, "the admitted connection");
        socket!.Abort();
        Console.WriteLine("PASS Only GET /v1/socket exists (404 for anything else); no or a wrong token is 401, a request that is not an upgrade or comes from a browser page is 400; refusals close the connection and are logged by reason, the first and then one in a hundred");
    }

    private static async Task PlainHttpAsync()
    {
        await using var wire = await Wire.StartAsync();
        // Plain HTTP on the port gets no HTTP answer: there is no listener that speaks it.
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, wire.Host.Port).WaitAsync(Patience);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(Request(null)));
        var received = new MemoryStream();
        var buffer = new byte[1024];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer).AsTask().WaitAsync(Patience)) > 0) received.Write(buffer, 0, read);
        }
        catch (IOException) { }
        var answer = Encoding.ASCII.GetString(received.ToArray());
        Check(!answer.Contains("HTTP/", StringComparison.Ordinal), "plain HTTP was answered: " + answer.Length);
        Check(wire.Host.Refused == 0 && wire.Host.Connections == 0, "a plain request reached the door's handler");
        Console.WriteLine("PASS Plain HTTP on the port is not spoken: the connection ends in the TLS layer with no HTTP answer");
    }

    private static async Task DoorAsync()
    {
        await using var wire = await Wire.StartAsync(maxPending: 2);
        var token = await wire.PairAsync();
        // Two peers that connect and say nothing hold the door; a third is dropped unread, and logged once.
        var idle = new List<TcpClient>();
        for (var i = 0; i < 2; i++)
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, wire.Host.Port).WaitAsync(Patience);
            idle.Add(tcp);
        }
        await Until(() => wire.Host.Pending == 2, "two in the door");
        using (var third = new TcpClient())
        {
            await third.ConnectAsync(IPAddress.Loopback, wire.Host.Port).WaitAsync(Patience);
            int read;
            try { read = await third.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(Patience); }
            catch (IOException) { read = 0; }
            Check(read == 0, "a third peer was let in");
        }
        await Until(() => wire.Host.Dropped == 1, "the drop being counted");
        Check(wire.Log.Count("^protocol connection dropped reason=pending count=1$") == 1);
        foreach (var tcp in idle) tcp.Dispose();
        await Until(() => wire.Host.Pending == 0, "the door emptying");
        // Admitted connections leave the door: more of them than its size stay open together.
        var clients = new List<ProtocolClient>();
        for (var i = 0; i < 4; i++)
        {
            var client = new ProtocolClient(wire.Connector(token), "0.0.0-test");
            await client.ConnectAsync().WaitAsync(Patience);
            clients.Add(client);
        }
        // Counted by the server just after the dispatcher starts, so a client can be answered a moment before.
        await Until(() => wire.Host.Connections == 4 && wire.Host.Pending == 0, "four connections open with the door empty");
        foreach (var client in clients) Check((await client.CallAsync<IReadOnlyList<ChatSnooze>>(ProtocolMethods.SnoozesList).WaitAsync(Patience)) is not null);
        foreach (var client in clients) client.Dispose();
        await Until(() => wire.Host.Connections == 0, "the connections closing");

        // One address gets only its share of the door (two by default): a third idle connection from it is dropped,
        // while another address still gets in. Windows answers on all of 127.0.0.0/8, so two loopback addresses stand
        // in for two machines.
        await using var shared = await Wire.StartAsync(maxPending: 8, perAddress: new NetworkServerOptions("x", new Xor(), _ => { }).MaxPendingPerAddress);
        Check(new NetworkServerOptions("x", new Xor(), _ => { }).MaxPendingPerAddress == 2, "the default per-address share changed");
        var greedy = new List<TcpClient>();
        TcpClient From(string address)
        {
            var tcp = new TcpClient(new IPEndPoint(IPAddress.Parse(address), 0));
            greedy.Add(tcp);
            return tcp;
        }
        try
        {
            for (var i = 0; i < 2; i++) await From("127.0.0.2").ConnectAsync(IPAddress.Loopback, shared.Host.Port).WaitAsync(Patience);
            await Until(() => shared.Host.Pending == 2, "two from one address in the door");
            var third = From("127.0.0.2");
            await third.ConnectAsync(IPAddress.Loopback, shared.Host.Port).WaitAsync(Patience);
            int read;
            try { read = await third.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(Patience); }
            catch (IOException) { read = 0; }
            Check(read == 0, "a third connection from one address was let in");
            await Until(() => shared.Host.Dropped == 1, "the per-address drop being counted");
            Check(shared.Log.Count("^protocol connection dropped reason=pending_address count=1$") == 1 && shared.Host.Pending == 2);
            await From("127.0.0.3").ConnectAsync(IPAddress.Loopback, shared.Host.Port).WaitAsync(Patience);
            await Until(() => shared.Host.Pending == 3, "another address being let in");
            Check(shared.Host.Dropped == 1, "another address was dropped");
        }
        finally { foreach (var tcp in greedy) tcp.Dispose(); }
        await Until(() => shared.Host.Pending == 0, "the door emptying");
        // Its places come back when its connections go.
        var token2 = await shared.PairAsync();
        using (var client = new ProtocolClient(shared.Connector(token2), "0.0.0-test")) await client.ConnectAsync().WaitAsync(Patience);
        Console.WriteLine("PASS The door holds at most its size of connections not yet admitted and at most two from one address, drops the next one unread with one log line, and an admitted connection leaves it");
    }

    private static async Task CapAsync()
    {
        var accepted = System.Threading.Channels.Channel.CreateUnbounded<WebSocketFrameChannel>();
        await using var wire = await Wire.StartAsync(serve: admitted =>
        {
            accepted.Writer.TryWrite(admitted.Channel);
            return admitted.Channel.Completion;
        });
        var token = await wire.PairAsync();
        // Exactly the cap is carried both ways; one byte more closes the connection and is never delivered.
        var client = await wire.Connector(token)(CancellationToken.None).WaitAsync(Patience);
        var server = await accepted.Reader.ReadAsync().AsTask().WaitAsync(Patience);
        var atCap = new string('z', WebSocketFrameChannel.MaxMessageBytes);
        await client.SendAsync(atCap);
        Check(await server.Incoming.ReadAsync().AsTask().WaitAsync(Patience) == atCap, "4 MiB was not carried");
        await server.SendAsync(atCap);
        Check(await client.Incoming.ReadAsync().AsTask().WaitAsync(Patience) == atCap);
        var (raw, _) = await UpgradeAsync(wire, "Authorization: " + ClientToken.HeaderValue(token));
        var rawServer = await accepted.Reader.ReadAsync().AsTask().WaitAsync(Patience);
        var big = new byte[WebSocketFrameChannel.MaxMessageBytes + 1];
        Array.Fill(big, (byte)'q');
        _ = Task.Run(async () => { try { await raw!.SendAsync(big, WebSocketMessageType.Text, true, CancellationToken.None); } catch (Exception) { } });
        Check(!await rawServer.Incoming.WaitToReadAsync().AsTask().WaitAsync(Patience) && !rawServer.Incoming.TryRead(out _), "an oversize message was delivered");
        await Until(() => wire.Log.Has("^protocol connection closed reason=too_big$"), "the oversize close being logged");
        // The server says 1009 and lets go. Over TCP the peer, still sending, may lose that close to the reset of a
        // socket closed under unread data, so it sees either the close or the end of the connection; never anything
        // else.
        try
        {
            var closing = await raw!.ReceiveAsync(new byte[16], CancellationToken.None).WaitAsync(Patience);
            Check(closing.MessageType == WebSocketMessageType.Close && raw.CloseStatus == WebSocketCloseStatus.MessageTooBig, "the close did not say why");
        }
        catch (WebSocketException) { }
        Check(!wire.Log.All().Any(line => line.Contains("qqqq", StringComparison.Ordinal) || line.Contains("zzzz", StringComparison.Ordinal)));
        client.Close();
        Console.WriteLine("PASS Over TLS a message of exactly 4 MiB crosses both ways, and one byte more closes the connection without delivering anything, logged as reason=too_big");
    }

    // ---- What one paired device may use up----

    private static async Task LimitsAsync()
    {
        // The socket is read only while the queue has room: a peer that sends faster than the server serves waits on
        // TCP, and no message is lost or reordered.
        var accepted = System.Threading.Channels.Channel.CreateUnbounded<WebSocketFrameChannel>();
        await using (var wire = await Wire.StartAsync(serve: admitted =>
        {
            accepted.Writer.TryWrite(admitted.Channel);
            return admitted.Channel.Completion;
        }))
        {
            var token = await wire.PairAsync();
            var (raw, _) = await UpgradeAsync(wire, "Authorization: " + ClientToken.HeaderValue(token));
            var server = await accepted.Reader.ReadAsync().AsTask().WaitAsync(Patience);
            const int sent = WebSocketFrameChannel.IncomingCapacity * 4;
            for (var i = 0; i < sent; i++) await raw!.SendAsync(Encoding.UTF8.GetBytes("frame-" + i), WebSocketMessageType.Text, true, CancellationToken.None);
            await Until(() => server.Incoming.Count >= WebSocketFrameChannel.IncomingCapacity, "the queue filling");
            await Task.Delay(300);
            Check(server.Incoming.Count <= WebSocketFrameChannel.IncomingCapacity, $"{server.Incoming.Count} messages were queued past the bound");
            for (var i = 0; i < sent; i++)
                Check(await server.Incoming.ReadAsync().AsTask().WaitAsync(Patience) == "frame-" + i, "a message was lost or out of order at " + i);
            server.Close();
        }

        // One device, at most its share of connections: the newest are kept and the oldest answered out and closed, so
        // a device that reconnects is never locked out by what it left half-open, and another device is not touched.
        await using (var wire = await Wire.StartAsync(serve: admitted => admitted.Channel.Completion, tune: options => options with { MaxConnectionsPerDevice = 2 }))
        {
            var tokenA = await wire.PairAsync("Device A");
            var tokenB = await wire.PairAsync("Device B");
            var first = await wire.Connector(tokenA)(CancellationToken.None).WaitAsync(Patience);
            var other = await wire.Connector(tokenB)(CancellationToken.None).WaitAsync(Patience);
            var second = await wire.Connector(tokenA)(CancellationToken.None).WaitAsync(Patience);
            // The client is through at the upgrade's answer, a moment before the server counts the connection.
            await Until(() => wire.Host.Connections == 3 || wire.Log.Has("reason=device_limit"), "three connections being counted");
            Check(wire.Host.Connections == 3 && !wire.Log.Has("reason=device_limit"));
            var third = await wire.Connector(tokenA)(CancellationToken.None).WaitAsync(Patience);
            Check(!await first.Incoming.WaitToReadAsync().AsTask().WaitAsync(Patience), "the oldest connection of the device stayed open");
            await Until(() => wire.Log.Count("^protocol connection ended reason=device_limit device=[0-9a-f]{16}$") == 1 && wire.Host.Connections == 3, "the surplus connection leaving");
            await second.SendAsync("{}");
            await third.SendAsync("{}");
            await other.SendAsync("{}");
            Check(wire.Log.Count("reason=device_limit") == 1, "another connection was ended");
            second.Close(); third.Close(); other.Close();
        }

        // Upgraded connections are counted on their own: Kestrel stops counting them against its connection limit.
        await using (var wire = await Wire.StartAsync(serve: admitted => admitted.Channel.Completion, tune: options => options with { MaxUpgradedConnections = 2 }))
        {
            var token = await wire.PairAsync();
            var one = await wire.Connector(token)(CancellationToken.None).WaitAsync(Patience);
            var two = await wire.Connector(token)(CancellationToken.None).WaitAsync(Patience);
            Check(await Catch(() => wire.Connector(token)(CancellationToken.None)) is not null, "a connection past the upgraded limit was admitted");
            Check(wire.Host.Connections == 2, "the refused connection was served");
            one.Close(); two.Close();
        }
        Console.WriteLine("PASS A paired device cannot use the host up: the socket is read only while 64 messages or fewer wait, nothing is lost; a device keeps its newest 4 connections (the oldest are closed); upgraded connections have a limit of their own");
    }

    // ---- Revoking ----

    private static async Task RevokeAsync()
    {
        await using var wire = await Wire.StartAsync();
        var tokenA = await wire.PairAsync("Device A");
        var tokenB = await wire.PairAsync("Device B");
        var idA = wire.Host.Devices.Authenticate(tokenA)!;
        var idB = wire.Host.Devices.Authenticate(tokenB)!;
        var channelA = await wire.Connector(tokenA)(CancellationToken.None).WaitAsync(Patience);
        var channelB = await wire.Connector(tokenB)(CancellationToken.None).WaitAsync(Patience);
        using var a = new ProtocolClient(channelA, "0.0.0-test");
        using var b = new ProtocolClient(channelB, "0.0.0-test");
        await a.ConnectAsync().WaitAsync(Patience);
        await b.ConnectAsync().WaitAsync(Patience);
        var list = await a.CallAsync<IReadOnlyList<PairedDevice>>(ProtocolMethods.DevicesList).WaitAsync(Patience);
        Check(list.Count == 2 && list.All(device => !device.Owner) && list.Single(device => device.Current).Id == idA && list.Single(device => !device.Current) is { Name: "Device B" } other && other.Id == idB, "devices.list marked someone");
        // A token is never an admin's, and the device paired first is no different: neither may revoke or rename the
        // other or open a code for a new device. The page does those.
        var refusals = 0;
        foreach (var (client, target) in new[] { (a, idB), (b, idA) })
        {
            Check(await Catch(() => client.CallAsync<DeviceIdParams, DeviceRevoked>(ProtocolMethods.DevicesRevoke, new(target))) is BackendException { Failure: BackendFailure.Forbidden }
                && wire.Host.Devices.Has(target), "a device revoked another");
            Check(await Catch(() => client.CallAsync<DeviceRenameParams, DeviceRenamed>(ProtocolMethods.DevicesRename, new(target, "Taken"))) is BackendException { Failure: BackendFailure.Forbidden }
                && wire.Host.Devices.List(null).Single(device => device.Id == target).Name != "Taken", "a device renamed another");
            Check(await Catch(() => client.CallAsync<PairingCodeIssued>(ProtocolMethods.DevicesPairNew)) is BackendException { Failure: BackendFailure.Forbidden }
                && await Catch(() => client.CallAsync<JoinLinkParams, JoinLinkIssued>(ProtocolMethods.DevicesJoinLink, new())) is BackendException { Failure: BackendFailure.Forbidden }
                && !wire.Host.Pairing.Open, "a device opened a pairing code");
            refusals++;
        }
        Check(wire.Log.Count("^server device revoke refused reason=on_page$") == refusals && wire.Log.Count("^server device rename refused reason=on_page$") == refusals
            && wire.Log.Count("^server pairing refused reason=on_page$") == refusals * 2 && !wire.Log.Has("not_owner"), string.Join(" | ", wire.Log.All()));
        // The page may: a new code without a restart, printed as every code is, which then pairs a third device.
        var issued = wire.Host.IssuePairingCode();
        Check(issued == wire.Code() && wire.Host.Pairing.Open, "the page's code");
        wire.Pace();
        var (idC, tokenC) = await NetworkEndpoint.ClaimAsync(wire.Socket, wire.Pin, issued, "Device C", "0.0.0-test").WaitAsync(Patience);
        // Any device may revoke itself.
        using (var c = new ProtocolClient(wire.Connector(tokenC), "0.0.0-test"))
            Check((await c.CallAsync<DeviceIdParams, DeviceRevoked>(ProtocolMethods.DevicesRevoke, new(idC)).WaitAsync(Patience)).Revoked && !wire.Host.Devices.Has(idC), "a device could not revoke itself");
        // The page revokes B: B's connection is closed and B's token no longer opens one.
        Check(await wire.Host.Devices.RevokeAsync(idB).WaitAsync(Patience));
        await Until(() => channelB.Incoming.Completion.IsCompleted, "B's connection being closed");
        Check(await Catch(() => wire.Connector(tokenB)(CancellationToken.None)) is UnauthorizedAccessException, "a revoked token opened a connection");
        Check(!await wire.Host.Devices.RevokeAsync(idB).WaitAsync(Patience), "a second revoke found something");
        Check((await a.CallAsync<IReadOnlyList<PairedDevice>>(ProtocolMethods.DevicesList).WaitAsync(Patience)).Single().Id == idA);
        // A revokes itself: the answer arrives, then its connection is closed, and its token is refused from then on.
        Check((await a.CallAsync<DeviceIdParams, DeviceRevoked>(ProtocolMethods.DevicesRevoke, new(idA)).WaitAsync(Patience)).Revoked, "a device could not revoke itself");
        await Until(() => channelA.Incoming.Completion.IsCompleted, "A's own connection being closed");
        Check(await Catch(() => wire.Connector(tokenA)(CancellationToken.None)) is UnauthorizedAccessException && wire.Host.Devices.Count == 0);
        Check(wire.Log.Has($"^server device revoked id={idB}$") && wire.Log.Has($"^server device revoked id={idA}$"));
        // A revoked device's reconnecting client keeps being refused, as a connection that is not there.
        using var again = new ProtocolClient(wire.Connector(tokenB), "0.0.0-test");
        Check(await Catch(() => again.ConnectAsync()) is BackendException { Failure: BackendFailure.Unavailable }, "a revoked client was not simply unavailable");
        Console.WriteLine("PASS devices.list marks the asker and nobody as above another; no device, the first paired included, revokes or renames another or opens a new code (devices.pairNew, devices.joinLink), any device revokes itself; a revoke closes the device's connections (its own after the answer) and its token is refused from the next upgrade on");
    }

    // ---- Asking to join (protocol 21) ----

    private static void JoinMatching()
    {
        var certificate = RandomNumberGenerator.GetBytes(32);
        var mine = RandomNumberGenerator.GetBytes(JoinMatch.NonceLength);
        var theirs = RandomNumberGenerator.GetBytes(JoinMatch.NonceLength);
        var code = JoinMatch.Code(certificate, mine, theirs, "r-1");
        Check(Regex.IsMatch(code, "^[23456789ABCDEFGHJKMNPQRSTUVWXYZ]{3}-[23456789ABCDEFGHJKMNPQRSTUVWXYZ]{3}$") && code == JoinMatch.Code(certificate, mine, theirs, "r-1"), code);
        // Every input moves it: another certificate (a party in between shows its own), either nonce, another request.
        Check(JoinMatch.Code(RandomNumberGenerator.GetBytes(32), mine, theirs, "r-1") != code && JoinMatch.Code(certificate, RandomNumberGenerator.GetBytes(16), theirs, "r-1") != code
            && JoinMatch.Code(certificate, mine, RandomNumberGenerator.GetBytes(16), "r-1") != code && JoinMatch.Code(certificate, mine, theirs, "r-2") != code, "an input did not change the code");
        // Spread over the alphabet: no position stuck on a few characters.
        var seen = Enumerable.Range(0, 2000).Select(i => JoinMatch.Code(certificate, mine, theirs, "r-" + i)).ToList();
        Check(Enumerable.Range(0, 7).Where(i => i != 3).All(i => seen.Select(c => c[i]).Distinct().Count() == JoinMatch.Alphabet.Length), "a position of the code does not use the whole alphabet");
        Check(JoinMatch.Commit(theirs) == Convert.ToHexStringLower(SHA256.HashData(theirs)) && JoinMatch.ParseNonce(Convert.ToHexStringLower(theirs))!.SequenceEqual(theirs)
            && JoinMatch.ParseNonce(Convert.ToHexStringLower(theirs)[..^2]) is null && JoinMatch.ParseNonce(new string('g', 32)) is null && JoinMatch.ParseNonce(null) is null);
        Console.WriteLine("PASS A request's code is six characters of the unmistakable alphabet, the same at both ends and different for another certificate, either nonce or another request; the commitment is the nonce's SHA-256");
    }

    private static void JoinDoor()
    {
        var clock = new Clock();
        var log = new Lines();
        var joins = new JoinRequests(clock, log.Add);
        JoinRequests.Admission Admit(string address, out JoinRequests.Request? request) => joins.Admit(IPAddress.Parse(address), out request);
        var held = new List<JoinRequests.Request>();
        for (var i = 1; i <= JoinRequests.MaxWaiting; i++)
        {
            Check(Admit($"192.168.1.{i}", out var request) == JoinRequests.Admission.Admitted, "a source was not let in");
            held.Add(request!);
            // Any two a second apart, wherever they come from.
            if (i < JoinRequests.MaxWaiting) Check(Admit($"192.168.2.{i}", out _) == JoinRequests.Admission.Paced, "two were let in together");
            clock.Now += JoinRequests.GlobalSpacing;
        }
        Check(Admit("192.168.3.1", out _) == JoinRequests.Admission.Full, "more than the most waiting were let in");
        // A place comes back when its connection leaves; the source still waits its spacing, while another may come.
        joins.Leave(held[0]);
        Check(Admit("192.168.1.1", out _) == JoinRequests.Admission.Paced, "a source asked again straight away");
        clock.Now += JoinRequests.SourceSpacing;
        Check(Admit("192.168.1.1", out _) == JoinRequests.Admission.Paced, "an abandoned source returned after only ten seconds");
        Check(Admit("192.168.3.1", out var fifth) == JoinRequests.Admission.Admitted, "another source was kept out by the one that left");
        // One per source while it waits: an IPv6 /64 is one source.
        joins.Leave(fifth!);
        joins.Leave(held[1]);
        clock.Now += JoinRequests.UnansweredSpacing;
        Check(Admit("fd00:1:2:3::10", out var six) == JoinRequests.Admission.Admitted);
        clock.Now += JoinRequests.GlobalSpacing;
        Check(Admit("fd00:1:2:3::99", out _) == JoinRequests.Admission.Paced, "two addresses of one /64 were two sources");
        // Not shown to the server's owner before its code is known; shown with the name cleaned, then gone once it runs
        // out.
        Check(joins.Waiting().Count == 0, "a request with no code was shown");
        joins.Start(six!, "  Laptop" + (char)0x202E + "\n ");
        Check(joins.Waiting().Count == 0 && joins.Deny(six!.Id, "app") is { Denied: false }, "a request with no code could be answered");
        var code = joins.Match(six!, RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(32));
        Check(joins.Waiting().Count == 0, "a nonce alone showed a request");
        joins.Wait(six!);
        Check(joins.Waiting().Single() is { DeviceName: "Laptop", Source: "fd00:1:2:3::10" } shown && shown.Code == code && shown.Expires == shown.Asked + JoinRequests.Lifetime, "the request was not shown as asked");
        clock.Now += JoinRequests.Lifetime;
        Check(joins.Waiting().Count == 0 && six!.Decided.Task.IsCompleted && six.Decided.Task.Result == JoinRequests.Outcome.Expired, "a request outlived its lifetime");
        Check(log.Count("^server join refused reason=paced$") == 1 && log.Count("^server join refused reason=full$") == 1 && !log.All().Any(line => line.Contains("Laptop", StringComparison.Ordinal) || line.Contains(code, StringComparison.Ordinal) || line.Contains("192.168", StringComparison.Ordinal)),
            string.Join(" | ", log.All()));
        joins.SetPaused(true);
        clock.Now += JoinRequests.UnansweredSpacing;
        Check(Admit("192.168.9.9", out _) == JoinRequests.Admission.Paced);
        joins.SetPaused(false);
        Check(Admit("192.168.9.9", out _) == JoinRequests.Admission.Admitted);
        Console.WriteLine($"PASS The door to join holds {JoinRequests.MaxWaiting} at most, lets two in a second apart, one per source (an IPv6 /64 is one) and a source again only after 10 s; a request is shown only once its code is known, with its name cleaned, until it runs out at 10 minutes; nothing logged names it");
    }

    private static async Task JoiningAsync()
    {
        // Nobody to approve: a server with no device paired and no page says so, and its first device pairs with the
        // code it printed.
        await using (var empty = await Wire.StartAsync())
            Check(await Catch(() => NetworkEndpoint.JoinAsync(empty.Socket, "Laptop", "0.0.0-test", _ => { })) is JoinNotOfferedException { NoApprover: true }, "a host nobody could approve on took a request");
        // Only the page answers a request, so a paired device does not change that: with no page, a request says so at
        // once rather than waiting for nobody.
        await using (var noPage = await Wire.StartAsync())
        {
            await noPage.PairAsync("Paired PC");
            Check(await Catch(() => NetworkEndpoint.JoinAsync(noPage.Socket, "Laptop", "0.0.0-test", _ => { })) is JoinNotOfferedException { NoApprover: true }, "a request was taken with nobody to answer it");
        }

        await using var wire = await Wire.StartAsync(tune: NetworkRig.WithPassword);
        var firstToken = await wire.PairAsync("First PC");
        var secondToken = await wire.PairAsync("Second PC");
        using var first = new ProtocolClient(wire.Connector(firstToken), "0.0.0-test");
        using var second = new ProtocolClient(wire.Connector(secondToken), "0.0.0-test");
        await first.ConnectAsync().WaitAsync(Patience);
        await second.ConnectAsync().WaitAsync(Patience);
        Task<IReadOnlyList<JoinRequest>> Waiting() => second.CallAsync<IReadOnlyList<JoinRequest>>(ProtocolMethods.DevicesJoinRequests).WaitAsync(Patience);
        async Task<JoinRequest> RequestArrivedAsync()
        {
            // Showing the nonce-derived code precedes sending the wait on the other socket. Visibility starts at that
            // wait, so another device's independent connection must not take the displayed code for arrival.
            await Until(() => wire.Host.Joins.Waiting().Count == 1, "the join wait reaching the server");
            return (await Waiting()).Single();
        }
        // The page's answer: it calls the door's own requests (ServerPage), and no device can.
        Task<JoinApproved> Approve(string id) => wire.Host.Joins.ApproveAsync(id, "page").WaitAsync(Patience);
        // The finish code is what the test types: whatever is set on the returned source, or (when set) each typed code
        // in turn.
        (Task<JoinedDevice> Asking, Task<string> Shown, TaskCompletionSource<string?> Finish) Ask(string name, CancellationToken cancellationToken = default, Queue<string>? typedFirst = null,
            List<bool>? asked = null)
        {
            var shown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            return (NetworkEndpoint.JoinAsync(wire.Socket, name, "0.0.0-test", code => shown.TrySetResult(code), cancellationToken,
                finishCode: (again, token) => { asked?.Add(again); return typedFirst is { Count: > 0 } ? Task.FromResult<string?>(typedFirst.Dequeue()) : finish.Task.WaitAsync(token); }),
                shown.Task, finish);
        }

        // Asked: the device shows its code once both nonces are known, and any paired device sees the same code, the
        // name and the address it asked from, so that its person can be told.
        var askedAgain = new List<bool>();
        var (asking, shown, finishing) = Ask("Laptop", typedFirst: new(["AAA-AAA"]), asked: askedAgain);
        var code = await shown.WaitAsync(Patience);
        var request = await RequestArrivedAsync();
        Check(request is { DeviceName: "Laptop", Source: "127.0.0.1" } && request.Code == code, "a paired device did not see the request as the device showed it");
        // Every device sees requests and none answers them, the first paired included: the page does.
        foreach (var client in new[] { first, second })
        {
            Check((await client.CallAsync<IReadOnlyList<JoinRequest>>(ProtocolMethods.DevicesJoinRequests).WaitAsync(Patience)).Single().Id == request.Id, "a paired device was not shown the request");
            Check(await Catch(() => client.CallAsync<JoinIdParams, JoinApproved>(ProtocolMethods.DevicesApproveJoin, new(request.Id))) is BackendException { Failure: BackendFailure.Forbidden }
                && await Catch(() => client.CallAsync<JoinIdParams, JoinDenied>(ProtocolMethods.DevicesDenyJoin, new(request.Id))) is BackendException { Failure: BackendFailure.Forbidden }, "a device answered a request");
        }
        Check(wire.Log.Count("^server join approve refused reason=on_page$") == 2 && wire.Log.Count("^server join deny refused reason=on_page$") == 2 && !asking.IsCompleted && wire.Host.Joins.Waiting().Count == 1, "a device answered a request");
        // Approved: the page is given the finish code at once and nothing is paired yet; the device's person types a
        // wrong code (asked again), then the right one in any case and with spaces, and only then is it paired on its
        // own connection, given its key there, and pinning the certificate it saw; its key opens the socket.
        var approved = await Approve(request.Id);
        Check(approved is { Approved: true, DeviceId: null, FinishCode: { Length: 7 } } && wire.Host.Devices.Count == 2, "an approval paired before the finish code was typed");
        await Until(() => askedAgain.Count == 2, "the device asking again after a wrong finish code");
        Check(askedAgain.SequenceEqual([false, true]) && wire.Host.Devices.Count == 2 && !asking.IsCompleted, "a wrong finish code was taken");
        finishing.SetResult(" " + approved.FinishCode!.ToLowerInvariant().Replace("-", " "));
        var joined = await asking.WaitAsync(Patience);
        Check(joined.Pin.SequenceEqual(wire.Pin) && wire.Host.Devices.Authenticate(joined.Token) == joined.DeviceId, "the finish code did not pair the device");
        Check((await first.CallAsync<IReadOnlyList<PairedDevice>>(ProtocolMethods.DevicesList).WaitAsync(Patience)).Single(device => device.Id == joined.DeviceId) is { Name: "Laptop", Owner: false });
        using (var laptop = new ProtocolClient(wire.Connector(joined.Token, pin: joined.Pin), "0.0.0-test"))
        {
            await laptop.ConnectAsync().WaitAsync(Patience);
            Check((await laptop.CallAsync<IReadOnlyList<JoinRequest>>(ProtocolMethods.DevicesJoinRequests).WaitAsync(Patience)).Count == 0
                && await Catch(() => laptop.CallAsync<JoinIdParams, JoinApproved>(ProtocolMethods.DevicesApproveJoin, new(request.Id))) is BackendException { Failure: BackendFailure.Forbidden }, "a device that joined manages the server");
        }
        Check((await Waiting()).Count == 0 && !(await Approve(request.Id)).Approved, "an answered request was still there");

        // Turned away: the device is told so, and nothing is paired. While one waits, its source cannot ask again.
        wire.Clock.Now += JoinRequests.UnansweredSpacing;
        var (declined, declinedShown, _) = Ask("Stranger");
        await declinedShown.WaitAsync(Patience);
        Check(await Catch(() => NetworkEndpoint.JoinAsync(wire.Socket, "Again", "0.0.0-test", _ => { })) is PairingPacedException, "one source asked twice at once");
        var stranger = await RequestArrivedAsync();
        Check(wire.Host.Joins.Deny(stranger.Id, "page").Denied);
        Check(await Catch(() => declined) is JoinDeclinedException && wire.Host.Devices.Count == 3 && !(await Approve(stranger.Id)).Approved, "a declined device was paired");

        // Nobody answers: the request runs out at the server's time, and the device is told so.
        wire.Clock.Now += JoinRequests.UnansweredSpacing;
        var (expiring, expiringShown, _) = Ask("Slow Tablet");
        await expiringShown.WaitAsync(Patience);
        await RequestArrivedAsync();
        wire.Clock.Now += JoinRequests.Lifetime;
        wire.Host.CheckPairing();
        Check(await Catch(() => expiring) is JoinExpiredException && (await Waiting()).Count == 0 && wire.Host.Devices.Count == 3, "a request outlived its lifetime");

        // The device stops asking: the request is withdrawn at once, and an approval after it pairs nothing.
        wire.Clock.Now += JoinRequests.UnansweredSpacing;
        using var leave = new CancellationTokenSource();
        var (leaving, leavingShown, _) = Ask("Gone Phone", leave.Token);
        await leavingShown.WaitAsync(Patience);
        var left = await RequestArrivedAsync();
        // The server reads nothing while it waits, so the cancelled wait ends only after the protocol client's cancel
        // grace (12 s in the app), and the connection with it.
        var grace = ProtocolClient.CancelGrace;
        ProtocolClient.CancelGrace = TimeSpan.FromMilliseconds(300);
        try
        {
            leave.Cancel();
            Check(await Catch(() => leaving) is OperationCanceledException, "a cancelled request did not stop");
        }
        finally { ProtocolClient.CancelGrace = grace; }
        await Until(() => wire.Log.Count("^server join outcome=withdrawn$") == 1, "the request being withdrawn");
        Check((await Waiting()).Count == 0 && !(await Approve(left.Id)).Approved && wire.Host.Devices.Count == 3, "a device that left could be paired");

        // Approved, but the finish code is never right: after three tries the device keeps nothing, and the server,
        // never asked for the token, pairs nothing.
        wire.Clock.Now += JoinRequests.UnansweredSpacing;
        var (mistyped, mistypedShown, _) = Ask("Typo Tab", typedFirst: new(["222-222", "333-333", "444-444"]));
        await mistypedShown.WaitAsync(Patience);
        var typo = await RequestArrivedAsync();
        var typoApproved = await Approve(typo.Id);
        Check(await Catch(() => mistyped) is JoinFinishMismatchException && typoApproved.FinishCode is { } typoFinish && !new[] { "222-222", "333-333", "444-444" }.Contains(typoFinish),
            "three wrong finish codes were taken");
        await Until(() => wire.Log.Count("^server join outcome=unfinished$") == 1, "the unfinished join being logged");
        Check(wire.Host.Devices.Count == 3, "a device whose finish code never matched was paired");

        Check(wire.Log.Has("^server join approved via=page$") && wire.Log.Has("^server join declined via=page$") && wire.Log.Has($"^server join outcome=approved id={joined.DeviceId}$")
            && wire.Log.Has("^server join outcome=declined$") && wire.Log.Has("^server join outcome=expired$") && wire.Log.Has("^protocol connection accepted transport=network purpose=join$"), string.Join(" | ", wire.Log.All()));
        Check(!wire.Log.All().Any(line => new[] { "Laptop", "Stranger", "Slow Tablet", "Gone Phone", "Typo Tab", code, stranger.Code, left.Code, approved.FinishCode!, typoApproved.FinishCode! }
            .Any(secret => line.Contains(secret, StringComparison.Ordinal))), "a join log line names a device, its code or its finish code");
        Console.WriteLine("PASS A device asks to join with nothing but the address: it shows a code and every paired device sees the same one with its name and address, none of them may answer it (the page does); approved, it is paired on its own connection and pins the certificate it saw; declined, run out or withdrawn, nothing is paired and the device is told which; a source asks one at a time; nothing logged names it");
    }

    private static async Task JoinConnectionAsync()
    {
        await using var wire = await Wire.StartAsync(tune: NetworkRig.WithPassword);
        await wire.PairAsync("Test PC");
        async Task<WebSocketFrameChannel> OpenAsync()
        {
            wire.Clock.Now += JoinRequests.UnansweredSpacing;
            var (raw, head) = await UpgradeAsync(wire, NetworkPairing.JoinHeader + ": 1");
            Check(raw is not null, head);
            return new WebSocketFrameChannel(raw!);
        }
        async Task<Frame?> NextAsync(WebSocketFrameChannel channel)
        {
            if (!await channel.Incoming.WaitToReadAsync().AsTask().WaitAsync(Patience)) return null;
            return channel.Incoming.TryRead(out var text) && Frames.TryParse(text, out var frame, out _) ? frame : null;
        }
        async Task<bool> EndedAsync(WebSocketFrameChannel channel)
        {
            try { return !await channel.Incoming.WaitToReadAsync().AsTask().WaitAsync(Patience); }
            catch (Exception ex) when (ex is not TimeoutException) { return true; }
        }
        Task SendAsync(WebSocketFrameChannel channel, Frame frame) => channel.SendAsync(Frames.Serialize(frame)).AsTask();

        // A client older than asking to join is told so in a hello and let go.
        var old = await OpenAsync();
        await SendAsync(old, new HelloFrame(ProtocolVersion.WholeHistory, "0.0.0-test"));
        Check(await NextAsync(old) is HelloFrame { Error.Code: ProtocolErrorCodes.ProtocolUnsupported } && await EndedAsync(old), "an older client got further than its hello");

        // Anything but the three steps, in their order, is refused and ends the connection: a method of the protocol,
        // or a step out of turn.
        foreach (var (method, after) in new[] { (ProtocolMethods.ChatsList, 0), (ProtocolMethods.DevicesList, 0), (NetworkPairing.ClaimMethod, 0), (NetworkPairing.JoinWaitMethod, 0),
            (NetworkPairing.JoinNonceMethod, 0), (NetworkPairing.JoinAckMethod, 0), (NetworkPairing.JoinFinishMethod, 0), (NetworkPairing.JoinStartMethod, 1), (NetworkPairing.JoinWaitMethod, 1),
            (NetworkPairing.JoinAckMethod, 1), (NetworkPairing.JoinFinishMethod, 1) })
        {
            var channel = await OpenAsync();
            await SendAsync(channel, new HelloFrame(ProtocolVersion.Current, "0.0.0-test"));
            Check(await NextAsync(channel) is HelloFrame { Error: null, Protocol: ProtocolVersion.Current });
            if (after == 1)
            {
                await SendAsync(channel, RequestFrame.Create("1", NetworkPairing.JoinStartMethod, new PairJoinParams("Raw")));
                Check(await NextAsync(channel) is ResponseFrame { Error: null } started && started.ResultAs<PairJoinStarted>() is { } begun && Regex.IsMatch(begun.Commitment, "^[0-9a-f]{64}$"));
                // Asked, but no code yet: nothing for anyone to see.
                Check(wire.Host.Joins.Waiting().Count == 0, "a request was shown before its code was known");
            }
            await SendAsync(channel, RequestFrame.Create("2", method, new PairJoinWaitParams("x")));
            Check(await NextAsync(channel) is ResponseFrame { Error.Code: ProtocolErrorCodes.Forbidden } && await EndedAsync(channel), $"{method} was served on a join connection");
        }
        // A nonce for another request, one that is not a nonce, or none at all, ends it too.
        foreach (var nonce in new[] { ("other", new string('a', 32)), ("mine", "not a nonce"), ("none", "") })
        {
            var channel = await OpenAsync();
            await SendAsync(channel, new HelloFrame(ProtocolVersion.Current, "0.0.0-test"));
            await NextAsync(channel);
            await SendAsync(channel, RequestFrame.Create("1", NetworkPairing.JoinStartMethod, new PairJoinParams("Raw")));
            var id = (await NextAsync(channel) as ResponseFrame)!.ResultAs<PairJoinStarted>()!.RequestId;
            await SendAsync(channel, nonce.Item1 == "none" ? new RequestFrame("2", NetworkPairing.JoinNonceMethod)
                : RequestFrame.Create("2", NetworkPairing.JoinNonceMethod, new PairJoinNonceParams(nonce.Item1 == "other" ? "someone-else" : id, nonce.Item2)));
            Check(await NextAsync(channel) is ResponseFrame { Error.Code: ProtocolErrorCodes.Forbidden } && await EndedAsync(channel), "a bad nonce was taken: " + nonce.Item1);
        }
        // A request with no name is still a request (as "Device"); the server's nonce is the one it committed to.
        var honest = await OpenAsync();
        await SendAsync(honest, new HelloFrame(ProtocolVersion.Minimum, "0.0.0-test"));
        await NextAsync(honest);
        await SendAsync(honest, new RequestFrame("1", NetworkPairing.JoinStartMethod));
        var commitment = (await NextAsync(honest) as ResponseFrame)!.ResultAs<PairJoinStarted>()!;
        await SendAsync(honest, RequestFrame.Create("2", NetworkPairing.JoinNonceMethod, new PairJoinNonceParams(commitment.RequestId, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)))));
        var answered = (await NextAsync(honest) as ResponseFrame)!.ResultAs<PairJoinNonce>()!;
        Check(JoinMatch.Commit(JoinMatch.ParseNonce(answered.ServerNonce)!) == commitment.Commitment && answered.ExpiresSeconds == (int)JoinRequests.Lifetime.TotalSeconds
            && wire.Host.Joins.Waiting().Count == 0, "the server's nonce differs or a nonce alone showed the request");
        // Gone before it was approved: withdrawn, and the next request from this address waits its spacing out first.
        await SendAsync(honest, RequestFrame.Create("3", NetworkPairing.JoinWaitMethod, new PairJoinWaitParams(commitment.RequestId)));
        await Until(() => wire.Host.Joins.Waiting().Count == 1, "the wait reaching the server");
        var withdrawn = wire.Log.Count("^server join outcome=withdrawn$");
        honest.Close();
        await Until(() => wire.Log.Count("^server join outcome=withdrawn$") > withdrawn, "the request leaving with its connection");

        // A device asking to join: the approval answers the page with a finish code at once, the wait answers the proof of it
        // over this request's transcript (not the token), and nothing is paired until the device asks for its token.
        // The proof matches that code and this certificate only: another code, or the transcript a party in between
        // would have (its own certificate), does not give it.
        var finisher = await OpenAsync();
        await SendAsync(finisher, new HelloFrame(ProtocolVersion.Minimum, "0.0.0-test"));
        Check(await NextAsync(finisher) is HelloFrame { Protocol: ProtocolVersion.Minimum });
        await SendAsync(finisher, RequestFrame.Create("1", NetworkPairing.JoinStartMethod, new PairJoinParams("Raw 22")));
        var finisherStarted = (await NextAsync(finisher) as ResponseFrame)!.ResultAs<PairJoinStarted>()!;
        var finisherNonce = RandomNumberGenerator.GetBytes(16);
        await SendAsync(finisher, RequestFrame.Create("2", NetworkPairing.JoinNonceMethod, new PairJoinNonceParams(finisherStarted.RequestId, Convert.ToHexStringLower(finisherNonce))));
        var finisherServerNonce = JoinMatch.ParseNonce((await NextAsync(finisher) as ResponseFrame)!.ResultAs<PairJoinNonce>()!.ServerNonce)!;
        await SendAsync(finisher, RequestFrame.Create("3", NetworkPairing.JoinWaitMethod, new PairJoinWaitParams(finisherStarted.RequestId)));
        await Until(() => wire.Host.Joins.Waiting().Count == 1, "the finish wait reaching the server");
        var before22 = wire.Host.Devices.Count;
        var finishGiven = await wire.Host.Joins.ApproveAsync(finisherStarted.RequestId, "app").WaitAsync(Patience);
        Check(finishGiven is { Approved: true, DeviceId: null, FinishCode: { } finishCode } && Regex.IsMatch(finishCode, "^[" + JoinMatch.Alphabet + "]{3}-[" + JoinMatch.Alphabet + "]{3}$"),
            "the approver was not given a finish code");
        var proven = (await NextAsync(finisher) as ResponseFrame)!.ResultAs<PairJoinApproved>()!;
        Check(proven.FinishSeconds == (int)JoinRequests.FinishWait.TotalSeconds && wire.Host.Devices.Count == before22, "the wait handed more than the proof");
        Check(JoinMatch.FinishMatches(finishGiven.FinishCode, proven.Proof, wire.Pin, finisherNonce, finisherServerNonce, finisherStarted.RequestId)
            && JoinMatch.FinishMatches(finishGiven.FinishCode!.ToLowerInvariant().Replace("-", ""), proven.Proof, wire.Pin, finisherNonce, finisherServerNonce, finisherStarted.RequestId)
            && !JoinMatch.FinishMatches("222-222", proven.Proof, wire.Pin, finisherNonce, finisherServerNonce, finisherStarted.RequestId)
            && !JoinMatch.FinishMatches(finishGiven.FinishCode, proven.Proof, RandomNumberGenerator.GetBytes(32), finisherNonce, finisherServerNonce, finisherStarted.RequestId)
            && !JoinMatch.FinishMatches(finishGiven.FinishCode, proven.Proof, wire.Pin, RandomNumberGenerator.GetBytes(16), finisherServerNonce, finisherStarted.RequestId)
            && !JoinMatch.FinishMatches(finishGiven.FinishCode, "not a proof", wire.Pin, finisherNonce, finisherServerNonce, finisherStarted.RequestId),
            "the finish code's proof does not hold to its code and its transcript");
        await SendAsync(finisher, RequestFrame.Create("4", NetworkPairing.JoinFinishMethod, new PairJoinFinishParams(finisherStarted.RequestId)));
        Check(await NextAsync(finisher) is ResponseFrame { Error: null } claimedFrame && claimedFrame.ResultAs<PairClaimed>() is { } claimed22 && !wire.Host.Devices.Has(claimed22.DeviceId),
            "the finished device was not handed its token");
        await SendAsync(finisher, RequestFrame.Create("5", NetworkPairing.JoinAckMethod, new PairJoinAckParams(finisherStarted.RequestId)));
        Check(await NextAsync(finisher) is ResponseFrame { Error: null } && wire.Host.Devices.Count == before22 + 1 && wire.Log.Has("^server join outcome=approved id="), "the finished device did not join");
        finisher.Close();
        await Until(() => wire.Host.Joins.Waiting().Count == 0, "the finished request leaving with its connection");
        // Handed its token after the finish code, and gone without saying it kept it: the device is removed again.
        var quitter = await OpenAsync();
        await SendAsync(quitter, new HelloFrame(ProtocolVersion.Minimum, "0.0.0-test"));
        await NextAsync(quitter);
        await SendAsync(quitter, RequestFrame.Create("1", NetworkPairing.JoinStartMethod, new PairJoinParams("Raw quitter")));
        var quitterStarted = (await NextAsync(quitter) as ResponseFrame)!.ResultAs<PairJoinStarted>()!;
        await SendAsync(quitter, RequestFrame.Create("2", NetworkPairing.JoinNonceMethod, new PairJoinNonceParams(quitterStarted.RequestId, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)))));
        await NextAsync(quitter);
        await SendAsync(quitter, RequestFrame.Create("3", NetworkPairing.JoinWaitMethod, new PairJoinWaitParams(quitterStarted.RequestId)));
        await Until(() => wire.Host.Joins.Waiting().Count == 1, "the quitter's wait reaching the server");
        var devicesBefore = wire.Host.Devices.Count;
        Check((await wire.Host.Joins.ApproveAsync(quitterStarted.RequestId, "app").WaitAsync(Patience)) is { Approved: true, FinishCode: not null });
        await NextAsync(quitter);
        await SendAsync(quitter, RequestFrame.Create("4", NetworkPairing.JoinFinishMethod, new PairJoinFinishParams(quitterStarted.RequestId)));
        Check(await NextAsync(quitter) is ResponseFrame { Error: null } quitterFrame && quitterFrame.ResultAs<PairClaimed>() is { } quitterToken && !wire.Host.Devices.Has(quitterToken.DeviceId)
            && wire.Host.Devices.Authenticate(ClientToken.Decode(quitterToken.Token)) is null, "an unacknowledged token was activated");
        quitter.Close();
        await Until(() => wire.Log.Has("^server join outcome=failed reason=not_kept$"), "the unacknowledged device being removed");
        Check(wire.Host.Devices.Count == devicesBefore, "a device that never said it kept its token stayed paired");

        // Refusals are sampled as the door's are: the first of each reason, then one in a hundred.
        Check(wire.Log.Count("^server join refused reason=method$") == 1 && wire.Log.Count("^server join refused reason=nonce$") == 1, string.Join(" | ", wire.Log.All()));

        // A joining device asks only a server that proves the approval, before any step: anything answering at the
        // address could otherwise say it is older and skip the proof. Its client refuses any server older than
        // ProtocolVersion.OldestServer, which is past the finish code (MlinkConnectionChecks has one refused), and it is
        // made with that floor. No harness server speaks less on its join door, so the order is read from the source.
        Check(ProtocolVersion.OldestServer >= ProtocolVersion.JoinFinish, "a client takes a server that cannot prove an approval");
        var endpoint = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.Protocol", "NetworkEndpoint.cs"));
        var join = endpoint.IndexOf("public static async Task<JoinedDevice> JoinAsync(", StringComparison.Ordinal);
        var guard = endpoint.IndexOf("using var client = new ProtocolClient(channel, appVersion);", join, StringComparison.Ordinal);
        var check = endpoint.IndexOf("if (JoinMatch.FinishMatches(typed, approved.Proof, seen, mine, committed, started.RequestId)) break;", StringComparison.Ordinal);
        Check(guard > 0 && guard < endpoint.IndexOf("NetworkPairing.JoinStartMethod, new(deviceName)", StringComparison.Ordinal) && check > guard
            && check < endpoint.IndexOf("NetworkPairing.JoinFinishMethod, new(started.RequestId)", StringComparison.Ordinal)
            && check < endpoint.IndexOf("if (keep is not null) await keep(joined).ConfigureAwait(false);", StringComparison.Ordinal),
            "a joining device takes a server that cannot prove the approval, or asks for its token or keeps anything before the finish code matched");

        // From outside the home network, nobody may ask.
        foreach (var (address, home) in new (string, bool)[] { ("192.168.1.20", true), ("8.8.8.8", false), ("2001:db8::1", false), ("fd00::1", true) })
            Check(ServerPage.FromHome(IPAddress.Parse(address)) == home, address);
        Console.WriteLine("PASS A join connection takes a hello from a client that knows joining, then pair.join, pair.joinNonce, pair.joinWait (and from 22 pair.joinFinish) and pair.joinAck in that order and nothing else (any other request, a step out of turn or a bad or missing nonce is refused and ends it, sampled in the log); the server's nonce matches its commitment; a device of 21 gets its token on the wait, and one that never says it kept it is removed again and the approval says so; a device of 22 gets the finish code's proof, which holds only to that code and that transcript, and is paired only when it asks to finish");
    }

    // ---- Starting on a taken port, and stopping ----

    private static async Task StopAsync()
    {
        var fake = new Fake();
        var wire = await Wire.StartAsync(All(fake));
        var token = await wire.PairAsync();
        // A second host on the same port does not start, and leaves the first serving.
        using (var second = new Folder())
        {
            var options = new NetworkServerOptions(second.Path, new Xor(), _ => { }) { BindAddress = "127.0.0.1", Port = wire.Host.Port };
            Check(await Catch(() => NetworkServer.StartAsync(All(new Fake()), new OperationJournal(), "9.9.9", options)) is IOException, "a second host took a port in use");
        }
        var channel = await wire.Connector(token)(CancellationToken.None).WaitAsync(Patience);
        using var client = new ProtocolClient(channel, "0.0.0-test");
        await client.ConnectAsync().WaitAsync(Patience);
        // A stop answers what was asked, refuses what comes after, closes the connections and lets the port go.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        fake.Enter = async (method, _) =>
        {
            if (method != ProtocolMethods.ChatsGet) return;
            Interlocked.Increment(ref entered);
            await gate.Task;
        };
        var asked = client.CallAsync<ChatIdParams, MessageLink.Core.Messaging.ChatSummary>(ProtocolMethods.ChatsGet, new("chat-1"));
        await Until(() => Volatile.Read(ref entered) == 1, "the request reaching the port");
        // Draining begins before StopAsync first waits.
        var stopping = wire.Host.StopAsync(TimeSpan.FromSeconds(5));
        Check(!stopping.IsCompleted, "the stop did not wait for the request it had accepted");
        Check(await Catch(() => client.CallAsync<IReadOnlyList<ChatSnooze>>(ProtocolMethods.SnoozesList)) is BackendException { Failure: BackendFailure.Unavailable }, "a request after the stop began was served");
        gate.SetResult();
        Check((await asked.WaitAsync(Patience)).Id == "chat-1", "a request accepted before the stop lost its answer");
        await stopping.WaitAsync(Patience);
        await Until(() => channel.Incoming.Completion.IsCompleted, "the connection closing");
        Check(await Catch(() => wire.Connector(token)(CancellationToken.None)) is not null, "the stopped host still answered");
        await wire.DisposeAsync();
        Console.WriteLine("PASS A host does not start on a port in use; a stop answers what it had accepted, refuses the rest as unavailable, closes the connections and lets the port go");
    }

    // ---- The window's remote client ----

    private static async Task RemoteClientAsync()
    {
        await using var wire = await Wire.StartAsync();
        using var client = new Folder();
        var settings = new RemoteSettings(wire.Socket, wire.Pin, wire.Code());
        var token = new ClientToken(Path.Combine(client.Path, "Server"), new Xor(), RemoteServer.TokenFile);
        var binding = new ServerBinding(Path.Combine(client.Path, "Server", RemoteServer.ServerFile), new Xor());
        var lines = new Lines();
        // First run: no token, a code. The window's link claims a token and opens the protocol connection with it in
        // that same attempt: one call of the connector, no reconnect pause between pairing and the first token
        // connection.
        var calls = 0;
        var connector = RemoteServer.Connector(settings, token, binding, "0.0.0-test", "Test PC", lines.Add);
        // A server on the network is held to the protocol, not to the app's version: the test server says 9.9.9 and
        // this app 9.9.8.
        using (var link = new LocalLink(ct => { Interlocked.Increment(ref calls); return connector(ct); }, "9.9.8", lines.Add, startServer: null, () => TimeSpan.Zero,
            (TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5))))
        {
            link.Begin();
            try { await Until(() => wire.Host.Connections == 1, "the first token connection"); }
            catch (TimeoutException) { throw new TimeoutException("the first token connection never came: " + string.Join(" | ", lines.All()) + " // " + string.Join(" | ", wire.Log.All())); }
            Check(Volatile.Read(ref calls) == 1 && !lines.Has("^protocol reconnect attempt") && lines.Has("^protocol paired outcome=ok ms=\\d+$")
                && wire.Log.Has("^protocol connection accepted transport=network device=[0-9a-f]{16} ms=\\d+$"), "pairing and the first connection were not one attempt: " + string.Join(" | ", lines.All()));
            Check((await link.Client.CallAsync<IReadOnlyList<PairedDevice>>(ProtocolMethods.DevicesList).WaitAsync(Patience)).Single() is { Current: true, Name: "Test PC", Owner: false });
        }
        await Until(() => wire.Host.Connections == 0, "the link closing");
        var kept = await token.ReadAsync();
        Check(kept is not null && token.Path == Path.Combine(client.Path, "Server", "remote.token") && !(await File.ReadAllBytesAsync(token.Path)).SequenceEqual(kept), "the token is not kept protected");
        Check(await binding.MatchesAsync(wire.Pin, "127.0.0.1") == true && (await File.ReadAllBytesAsync(binding.Path)).AsSpan().IndexOf("127.0.0.1"u8) < 0, "the server is not kept with the token, protected");
        Check(lines.Count("^protocol paired outcome=ok") == 1 && !wire.Host.Pairing.Open);
        // A later run with the token (and the code still in its environment) presents the token and claims nothing.
        wire.Host.IssuePairingCode();
        var claims = 0;
        Task<byte[]> Counted(string code, CancellationToken ct) { Interlocked.Increment(ref claims); throw new InvalidOperationException(); }
        using (var later = new ProtocolClient(RemoteServer.Connector(settings with { PairingCode = wire.Code() }, token, binding, "0.0.0-test", "Test PC", lines.Add, Counted), "0.0.0-test"))
            await later.ConnectAsync().WaitAsync(Patience);
        Check(claims == 0 && wire.Host.Pairing.Open && wire.Host.Devices.Count == 1, "a paired client claimed again");

        // The settings now name another server (another pin, or another server): the token is not presented there. With
        // no code for it, nothing connects; the device pairs again.
        await using var other = await Wire.StartAsync();
        var changed = new Lines();
        var otherAccepted = other.Host.Refused;
        var toOther = RemoteServer.Connector(new RemoteSettings(other.Socket, other.Pin, null), token, binding, "0.0.0-test", "Test PC", changed.Add);
        Check(await Catch(() => toOther(CancellationToken.None)) is IOException && other.Host.Refused == otherAccepted && other.Host.Connections == 0, "the token went to another server");
        Check(changed.Has("^protocol token refused reason=server_changed$") && changed.Has("^protocol remote refused reason=unpaired"), string.Join(" | ", changed.All()));
        var renamed = new Lines();
        var otherHost = RemoteServer.Connector(new RemoteSettings(new Uri($"wss://localhost:{wire.Host.Port}"), wire.Pin, null), token, binding, "0.0.0-test", "Test PC", renamed.Add);
        Check(await Catch(() => otherHost(CancellationToken.None)) is IOException && renamed.Has("^protocol token refused reason=server_changed$"), "the token went to another host name");
        // With a code for the new server it pairs there, and from then on the token and binding are the new server's
        // (the old server's token is gone).
        var repaired = new Lines();
        var toOtherPaired = RemoteServer.Connector(new RemoteSettings(other.Socket, other.Pin, other.Code()), token, binding, "0.0.0-test", "Test PC", repaired.Add);
        var channel = await toOtherPaired(CancellationToken.None).WaitAsync(Patience);
        channel.Close();
        Check(repaired.Has("^protocol paired outcome=ok") && other.Host.Devices.Count == 1 && await binding.MatchesAsync(other.Pin, "127.0.0.1") == true
            && !(await token.ReadAsync())!.SequenceEqual(kept!), "re-pairing with the new server");
        // A token kept without a binding is bound to the server it is next presented to, once.
        using var older = new Folder();
        var olderToken = new ClientToken(Path.Combine(older.Path, "Server"), new Xor(), RemoteServer.TokenFile);
        var olderBinding = new ServerBinding(Path.Combine(older.Path, "Server", RemoteServer.ServerFile), new Xor());
        wire.Pace();
        await olderToken.StoreAsync(await wire.PairAsync("Older PC"));
        var legacy = new Lines();
        var legacyConnector = RemoteServer.Connector(new RemoteSettings(wire.Socket, wire.Pin, null), olderToken, olderBinding, "0.0.0-test", "Older PC", legacy.Add);
        (await legacyConnector(CancellationToken.None).WaitAsync(Patience)).Close();
        (await legacyConnector(CancellationToken.None).WaitAsync(Patience)).Close();
        Check(legacy.Count("^protocol token bound reason=legacy$") == 1 && await olderBinding.MatchesAsync(wire.Pin, "127.0.0.1") == true, "a token from before the binding");

        // A refused code is said once and not tried again in that run.
        using var fresh = new Folder();
        var noToken = new ClientToken(fresh.Path, new Xor(), RemoteServer.TokenFile);
        var freshBinding = new ServerBinding(Path.Combine(fresh.Path, RemoteServer.ServerFile), new Xor());
        var refusedLines = new Lines();
        wire.Pace();
        wire.Host.IssuePairingCode();
        var refusing = RemoteServer.Connector(settings with { PairingCode = "22222-22222" }, noToken, freshBinding, "0.0.0-test", "x", refusedLines.Add,
            async (code, ct) => { Interlocked.Increment(ref claims); return (await NetworkEndpoint.ClaimAsync(wire.Socket, wire.Pin, code, "x", "0.0.0-test", ct)).Token; });
        for (var i = 0; i < 3; i++) Check(await Catch(() => refusing(CancellationToken.None)) is IOException);
        Check(claims == 1 && refusedLines.Count("^protocol paired outcome=refused$") == 1 && refusedLines.Count("^protocol remote refused reason=unpaired") == 1 && await noToken.ReadAsync() is null);
        // A code tried too soon is a failed connection (said as paced), not a refusal: the next attempt tries it again.
        var pacedLines = new Lines();
        var pacing = RemoteServer.Connector(settings with { PairingCode = "22222-22222" }, noToken, freshBinding, "0.0.0-test", "x", pacedLines.Add);
        Check(await Catch(() => pacing(CancellationToken.None)) is PairingPacedException && pacedLines.Has("^protocol paired outcome=failed reason=paced$") && !pacedLines.Has("outcome=refused"));
        // Settings that cannot work never connect, and say which.
        var invalid = new Lines();
        var nothing = RemoteServer.Connector(new RemoteSettings(null, wire.Pin, null), token, binding, "0.0.0-test", "x", invalid.Add);
        Check(await Catch(() => nothing(CancellationToken.None)) is IOException && invalid.All().SequenceEqual(["protocol remote settings invalid reason=url"]));
        foreach (var line in lines.All().Concat(refusedLines.All()).Concat(changed.All()).Concat(repaired.All()))
            Check(!line.Contains(ClientToken.Encode(kept!), StringComparison.Ordinal) && !line.Contains("22222", StringComparison.Ordinal) && !line.Contains(wire.Host.Fingerprint, StringComparison.Ordinal)
                && !line.Contains("127.0.0.1", StringComparison.Ordinal), "logged: " + line);
        Console.WriteLine("PASS The remote client pairs and opens its first token connection in one attempt, keeps the token and its server (pin and host) protected, presents it only to that server, re-pairs for another, and tries a refused code once");
    }

    // A link to a server on the network starts nothing: when the server is not there, a launch stops waiting at once.
    private static async Task UnreachableLinkAsync()
    {
        var lines = new Lines();
        using var link = new LocalLink(_ => Task.FromException<IFrameChannel>(new IOException("nobody")), "0.0.0-test", lines.Add, startServer: null, () => TimeSpan.Zero,
            (TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(40)));
        link.Begin();
        await link.Ready.WaitAsync(Patience);
        Check(link.Failure == LinkFailure.Unreachable && !link.OwnsServer && link.ServerExit is null && lines.Has("^server start ms=\\d+ outcome=unreachable remote=yes$"), string.Join("|", lines.All()));
        Console.WriteLine("PASS A remote link whose server is not there starts nothing, says outcome=unreachable and lets the launch stop waiting");
    }

    // ---- What a call costs ----

    private static async Task LatencyAsync()
    {
        var fake = new Fake();
        await using var wire = await Wire.StartAsync(All(fake));
        var token = await wire.PairAsync();
        var network = await MeasureAsync(wire.Connector(token));
        var (clientEnd, serverEnd) = LoopbackChannel.CreateInProcessPair();
        _ = new ProtocolDispatcher(serverEnd, All(fake), "9.9.9").Start();
        var inMemory = await MeasureAsync(_ => Task.FromResult(clientEnd));
        Console.WriteLine($"LATENCY snoozes.list x500 over TCP+TLS+WebSocket on 127.0.0.1, median / p90 / max: network {network.Median:0} / {network.P90:0} / {network.Max:0} us; in memory {inMemory.Median:0} / {inMemory.P90:0} / {inMemory.Max:0} us");
        Check(network.Median < 20_000, $"a call over the network took {network.Median:0} us");
        Console.WriteLine("PASS A small call over TCP+TLS is measured: 500 snoozes.list round trips");
    }

    private static async Task<(double Median, double P90, double Max)> MeasureAsync(Func<CancellationToken, Task<IFrameChannel>> connector)
    {
        using var client = new ProtocolClient(connector, "0.0.0-test");
        await client.ConnectAsync().WaitAsync(Patience);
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

    // ---- The whole conformance run, over TCP, TLS and a WebSocket ----

    // A host whose connections the test pairs itself: CreatePair is what LoopbackChannel.Transport points at, the
    // client end and the host's end of one new, real connection, admitted by a paired device's token.
    private sealed class NetworkWire(Wire wire, byte[] token, System.Threading.Channels.Channel<WebSocketFrameChannel> accepted)
    {
        private readonly object gate = new();
        private readonly List<IFrameChannel> ends = [];
        public int Pairs;

        public (IFrameChannel Client, IFrameChannel Server) CreatePair()
        {
            lock (gate)
            {
                var pair = Task.Run(async () =>
                {
                    var client = await wire.Connector(token)(CancellationToken.None);
                    var server = await accepted.Reader.ReadAsync().AsTask().WaitAsync(Patience);
                    return (client, (IFrameChannel)server);
                }).GetAwaiter().GetResult();
                ends.Add(pair.client); ends.Add(pair.Item2);
                Pairs++;
                return pair;
            }
        }

        public void CloseAll()
        {
            lock (gate) foreach (var end in ends) end.Close();
        }
    }

    private static async Task ConformanceAsync()
    {
        var accepted = System.Threading.Channels.Channel.CreateUnbounded<WebSocketFrameChannel>();
        await using var wire = await Wire.StartAsync(serve: admitted =>
        {
            accepted.Writer.TryWrite(admitted.Channel);
            return admitted.Channel.Completion;
        });
        var network = new NetworkWire(wire, await wire.PairAsync(), accepted);
        LoopbackChannel.Transport = network.CreatePair;
        HarnessIsolation.Passes.Tag = "[over TCP+TLS]";
        try
        {
            // The suites the pipe re-runs, each connection now a real TLS socket to Kestrel on 127.0.0.1.
            await Suite.Run(ProtocolTransportChecks.RunAsync, "ProtocolTransportChecks.RunAsync over TCP+TLS");
            await Suite.Run(ProtocolMutationChecks.RunAsync, "ProtocolMutationChecks.RunAsync over TCP+TLS");
            await Suite.Run(ProtocolEventChecks.RunAsync, "ProtocolEventChecks.RunAsync over TCP+TLS");
            await Suite.Run(ProtocolMediaChecks.RunAsync, "ProtocolMediaChecks.RunAsync over TCP+TLS");
            await Suite.Run(ProtocolStateChecks.RunAsync, "ProtocolStateChecks.RunAsync over TCP+TLS");
            await Suite.Run(ProtocolAccountChecks.RunAsync, "ProtocolAccountChecks.RunAsync over TCP+TLS");
            await Suite.Run(ProtocolReadingChecks.RunAsync, "ProtocolReadingChecks.RunAsync over TCP+TLS");
            await Suite.Run(ProtocolDiagnosticsChecks.RunAsync, "ProtocolDiagnosticsChecks.RunAsync over TCP+TLS");
            await Suite.Run(ProtocolKeptHistoryChecks.RunAsync, "ProtocolKeptHistoryChecks.RunAsync over TCP+TLS");
            await Suite.Run(ProtocolIncomingChecks.RunAsync, "ProtocolIncomingChecks.RunAsync over TCP+TLS");
            await Suite.Run(ProtocolClientStateChecks.RunAsync, "ProtocolClientStateChecks.RunAsync over TCP+TLS");
            await Suite.Run(ProtocolShutdownChecks.RunAsync, "ProtocolShutdownChecks.RunAsync over TCP+TLS");
            await Suite.Run(ProtocolReconnectChecks.RunAsync, "ProtocolReconnectChecks.RunAsync over TCP+TLS");
            await Suite.Run(ProtocolJournalChecks.RunAsync, "ProtocolJournalChecks.RunAsync over TCP+TLS");
            await Suite.Run(ProtocolIdentityChecks.RunAsync, "ProtocolIdentityChecks.RunAsync over TCP+TLS");
        }
        finally
        {
            LoopbackChannel.Transport = null;
            HarnessIsolation.Passes.Tag = null;
            network.CloseAll();
        }
        Console.WriteLine($"PASS The protocol suites ran over {network.Pairs} real TCP+TLS+WebSocket connections to Kestrel, each admitted by a paired device's token");
        // A run with --only leaves out suites by name, these among them; every run that is a release check has them
        // all.
        Check(Only.Active || network.Pairs > 100, "the suites made " + network.Pairs + " connections");
    }

    // ---- ASP.NET Core stays out of the app ----

    private static void AspNetCoreStaysOut()
    {
        var root = RepositoryRoot();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>([Path.Combine(root, "src", "MessageLink.App", "MessageLink.App.csproj")]);
        while (queue.TryDequeue(out var project))
        {
            project = Path.GetFullPath(project);
            if (!seen.Add(project)) continue;
            var text = File.ReadAllText(project);
            Check(!Regex.IsMatch(text, "<(FrameworkReference|PackageReference)[^>]*Microsoft\\.AspNetCore", RegexOptions.IgnoreCase)
                && !Regex.IsMatch(text, "<ProjectReference[^>]*MessageLink\\.Server\\.Network", RegexOptions.IgnoreCase)
                && !Regex.IsMatch(text, "Sdk=\"[^\"]*\\.Web", RegexOptions.IgnoreCase), Path.GetFileName(project) + " brings ASP.NET Core into the app");
            foreach (Match reference in Regex.Matches(text, "<ProjectReference\\s+Include=\"([^\"]+)\""))
                queue.Enqueue(Path.Combine(Path.GetDirectoryName(project)!, reference.Groups[1].Value.Replace('\\', Path.DirectorySeparatorChar)));
        }
        Check(seen.Count >= 5 && seen.Any(path => path.EndsWith("MessageLink.Protocol.csproj", StringComparison.OrdinalIgnoreCase)), "the app's references were not walked");
        // What restore resolved for the app, when it has run: no framework reference to ASP.NET Core. (Its runtime pack
        // is in every self-contained app's download list whether or not anything uses it; the frameworks referenced are
        // what count.)
        var assets = Path.Combine(root, "src", "MessageLink.App", "obj", "project.assets.json");
        if (File.Exists(assets))
        {
            using var restored = System.Text.Json.JsonDocument.Parse(File.ReadAllText(assets));
            var frameworks = restored.RootElement.GetProperty("project").GetProperty("frameworks").EnumerateObject()
                .SelectMany(framework => framework.Value.TryGetProperty("frameworkReferences", out var references) ? references.EnumerateObject().Select(reference => reference.Name) : []).ToList();
            Check(frameworks.Count > 0 && !frameworks.Any(name => name.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase)), "the app's restore references ASP.NET Core: " + string.Join(",", frameworks));
        }
        // The client end of the network transport is in Protocol, which needs none of it; the server's end is the one
        // project that does.
        Check(typeof(NetworkEndpoint).Assembly.GetReferencedAssemblies().All(name => !name.Name!.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)));
        Check(typeof(NetworkServer).Assembly.GetReferencedAssemblies().Any(name => name.Name!.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)));
        Console.WriteLine($"PASS MessageLink.App and the {seen.Count - 1} projects it references name no ASP.NET Core; only MessageLink.Server.Network (and the Linux server) do");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
