using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.App.Services.Move;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Presentation.Help;
using MessageLink.Protocol;
using static NetworkRig;
using static TestKit;
using static StateImportChecks;

// Settings' Message Link Server screen: the server saved in the data folder instead of environment variables, the
// launch mode that follows which server a root uses, and the screen's decisions, everything but the window itself.
// The server here is a real one on a scratch folder behind TLS and a pinned certificate (NetworkRig).
internal static class ServerSetupChecks
{
    public static async Task RunAsync()
    {
        await SavedSettingsAsync();
        Resolving();
        await ConnectingAsync();
        await JoiningAsync();
        await LaunchModeAsync();
        Pages();
        Words();
        Wiring();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerSetupChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static readonly DateTimeOffset At = new(2026, 10, 11, 12, 0, 0, TimeSpan.Zero);
    private static readonly string Pin = new('c', 64);
    private static string? NoVariables(string name) => null;

    // Keeps what it was asked to protect, so a check can say that something was never written.
    private sealed class SpyProtector : IStateProtector
    {
        private readonly XorProtector inner = new();
        public List<string> Protected { get; } = [];
        public Task<byte[]> ProtectAsync(byte[] value) { Protected.Add(Encoding.UTF8.GetString(value)); return inner.ProtectAsync(value); }
        public Task<byte[]> UnprotectAsync(byte[] value) => inner.UnprotectAsync(value);
    }

    // A PC that cannot protect anything (its key store gone): every save fails as Windows' own would.
    private sealed class Refusing : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => throw new System.Security.Cryptography.CryptographicException("refused");
        public Task<byte[]> UnprotectAsync(byte[] value) => throw new System.Security.Cryptography.CryptographicException("refused");
    }

    private static string Folder(string root) => Path.Combine(root, "Server");

    private static async Task SavedSettingsAsync()
    {
        using var pc = new Pc();
        var spy = new SpyProtector();
        var store = new SavedServerStore(Folder(pc.Root), spy);
        Check(await store.ReadAsync() is null && store.Read() is null, "a server was saved from nothing");

        var server = new SavedServer(NetworkEndpoint.SocketUri("wss://home.example:8787")!, NetworkEndpoint.ParseFingerprint(Pin)!);
        await store.StoreAsync(server);
        var read = await store.ReadAsync();
        Check(read is not null && read.Socket == server.Socket && read.Fingerprint.SequenceEqual(server.Fingerprint) && read.Display == "home.example:8787" && read.ServerId == Pin,
            "the saved server did not come back");
        Check(store.Read() is { } sync && sync.Socket == server.Socket, "the synchronous read differs");

        // Protected: the file is what the protector made of it, and a file the protector did not make is not read as
        // settings.
        var raw = await File.ReadAllBytesAsync(store.Path);
        Check(Path.GetFileName(store.Path) == "remote.settings" && raw[0] == 0xEE && !Encoding.UTF8.GetString(raw).Contains("home.example", StringComparison.Ordinal)
            && !Encoding.UTF8.GetString(raw).Contains(Pin, StringComparison.Ordinal), "the settings are in the file in the clear");
        await File.WriteAllTextAsync(store.Path, "v1\nwss://home.example:8787\n" + Pin);
        Check(await store.ReadAsync() is null, "plain text was read as settings");
        await File.WriteAllBytesAsync(store.Path, [0xEE, 1, 2, 3]);
        Check(await store.ReadAsync() is null, "damaged settings were read");
        await store.StoreAsync(server);

        // Forgetting removes the settings and the token and its binding, and nothing else in the folder.
        await new ClientToken(Folder(pc.Root), spy, RemoteServer.TokenFile).StoreAsync(new byte[32]);
        await new ServerBinding(Path.Combine(Folder(pc.Root), RemoteServer.ServerFile), spy).StoreAsync(server.Fingerprint, "home.example");
        var other = Path.Combine(Folder(pc.Root), "moved.json");
        await File.WriteAllTextAsync(other, "{}");
        store.Forget();
        Check(!File.Exists(store.Path) && !File.Exists(Path.Combine(Folder(pc.Root), RemoteServer.TokenFile)) && !File.Exists(Path.Combine(Folder(pc.Root), RemoteServer.ServerFile)) && File.Exists(other),
            "forgetting left the server or removed more than it should");
        store.Forget();
        Console.WriteLine("PASS The server saved from Settings round-trips, is protected (plain or damaged text is not read), and forgetting it removes its token and binding and nothing else");
    }

    private static void Resolving()
    {
        var saved = new SavedServer(NetworkEndpoint.SocketUri("wss://saved.example:9000")!, NetworkEndpoint.ParseFingerprint(Pin)!);
        string? Env(string name) => name switch
        {
            RemoteSettings.UrlVariable => "wss://env.example:8787", RemoteSettings.FingerprintVariable => new string('d', 64), RemoteSettings.PairingCodeVariable => "  CODE-1 ", _ => null,
        };

        // The environment wins when it names a server, and the saved one is not even read.
        var fromEnvironment = RemoteSettings.Resolve(Env, () => throw new InvalidOperationException("the saved server was read"));
        Check(fromEnvironment.Socket!.Host == "env.example" && fromEnvironment.ServerId == new string('d', 64) && fromEnvironment.PairingCode == "CODE-1" && RemoteSettings.NamedByEnvironment(Env), "the environment did not win");
        // With nothing in the environment, the saved server; the code, if the environment gives one, is still the
        // environment's alone.
        var fromSaved = RemoteSettings.Resolve(NoVariables, () => saved);
        Check(fromSaved.Socket == saved.Socket && fromSaved.ServerId == Pin && fromSaved.PairingCode is null && fromSaved.Problem is null && !RemoteSettings.NamedByEnvironment(NoVariables), "the saved server was not used");
        Check(RemoteSettings.Resolve(name => name == RemoteSettings.PairingCodeVariable ? "ONLY-A-CODE" : null, () => saved) is { PairingCode: "ONLY-A-CODE" } withCode && withCode.Socket == saved.Socket,
            "a code alone hid the saved server");
        Check(RemoteSettings.Resolve(NoVariables, () => null).Problem == "url", "no server anywhere is usable");
        // A server is never assembled from two places: an environment that names only half of one does not borrow the
        // other half from what is saved.
        var half = RemoteSettings.Resolve(name => name == RemoteSettings.UrlVariable ? "wss://env.example:8787" : null, () => saved);
        Check(half.Socket!.Host == "env.example" && half.Fingerprint is null && half.Problem == "fingerprint", "half an environment borrowed the saved fingerprint");
        var other = RemoteSettings.Resolve(name => name == RemoteSettings.FingerprintVariable ? new string('d', 64) : null, () => saved);
        Check(other.Socket is null && other.Problem == "url", "half an environment borrowed the saved address");
        Console.WriteLine("PASS The environment's server wins when it names one (the saved one is not read, and halves are never mixed); otherwise the saved server is used, with no pairing code of its own");
    }

    private static ClientToken TokenOf(Pc pc, IStateProtector protector) => new(Folder(pc.Root), protector, RemoteServer.TokenFile);
    private static ServerBinding BindingOf(Pc pc, IStateProtector protector) => new(Path.Combine(Folder(pc.Root), RemoteServer.ServerFile), protector);

    private static Task<ConnectResult> ConnectAsync(Pc pc, SpyProtector spy, Lines log, string address, string fingerprint, string? code) =>
        ServerSetup.ConnectAsync(address, fingerprint, code, new SavedServerStore(Folder(pc.Root), spy), TokenOf(pc, spy), BindingOf(pc, spy), "0.0.0-test", "Test PC", log.Add,
            limit: TimeSpan.FromSeconds(10));

    private static async Task ConnectingAsync()
    {
        using var pc = new Pc();
        await using var server = new Server();
        await server.StartAsync();
        var address = $"wss://127.0.0.1:{server.Socket.Port}";
        var fingerprint = Convert.ToHexStringLower(server.Pin);
        var spy = new SpyProtector();
        var log = new Lines();
        var store = new SavedServerStore(Folder(pc.Root), spy);

        // Input that cannot be a server never reaches the network and saves nothing.
        Check((await ConnectAsync(pc, spy, log, "https://home", fingerprint, "x")).Outcome == ConnectOutcome.BadAddress, "a web address was taken");
        Check((await ConnectAsync(pc, spy, log, "", fingerprint, "x")).Outcome == ConnectOutcome.BadAddress);
        Check((await ConnectAsync(pc, spy, log, address, "abc", "x")).Outcome == ConnectOutcome.BadFingerprint, "a short fingerprint was taken");
        Check((await ConnectAsync(pc, spy, log, address, fingerprint, "")).Outcome == ConnectOutcome.NeedsCode && (await ConnectAsync(pc, spy, log, address, fingerprint, "   ")).Outcome == ConnectOutcome.NeedsCode,
            "a server was paired with no code");
        // A wrong code is refused; another server's fingerprint is not that server.
        Check((await ConnectAsync(pc, spy, log, address, fingerprint, "WRONG-CODE")).Outcome == ConnectOutcome.CodeRefused, "a wrong code was taken");
        Check((await ConnectAsync(pc, spy, log, address, new string('9', 64), server.Code())).Outcome == ConnectOutcome.WrongCertificate, "another fingerprint was trusted");
        Check(await store.ReadAsync() is null && !File.Exists(TokenOf(pc, spy).Path), "a failed connect saved something");
        // Given up (Manage server closed during a Pair again): the claim stops at once, nothing is saved, and the
        // caller is not kept waiting for the 20 s bound.
        using (var giveUp = new CancellationTokenSource())
        {
            var claimed = new TaskCompletionSource();
            var waiting = ServerSetup.ConnectAsync(address, fingerprint, "ABCDE-FGHJK", store, TokenOf(pc, spy), BindingOf(pc, spy), "0.0.0-test", "Test PC", log.Add,
                claim: async (_, token) => { claimed.TrySetResult(); await Task.Delay(Timeout.Infinite, token); return []; }, cancellationToken: giveUp.Token);
            await claimed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var asked = System.Diagnostics.Stopwatch.StartNew();
            giveUp.Cancel();
            var stopped = false;
            try { await waiting.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) { stopped = true; }
            Check(stopped && asked.Elapsed < TimeSpan.FromSeconds(5) && await store.ReadAsync() is null && !File.Exists(TokenOf(pc, spy).Path), "a connect given up kept running or saved something");
        }
        // Nothing listens.
        await using (var gone = new Server())
        {
            await gone.StartAsync();
            var goneAddress = $"wss://127.0.0.1:{gone.Socket.Port}";
            var goneFingerprint = Convert.ToHexStringLower(gone.Pin);
            var goneCode = gone.Code();
            await gone.StopAsync();
            Check((await ConnectAsync(pc, spy, log, goneAddress, goneFingerprint, goneCode)).Outcome == ConnectOutcome.NotReached && await store.ReadAsync() is null, "a stopped server connected");
        }

        // A server whose greeting refuses this PC's version: paired (the code is spent, so the token is kept) but not
        // saved, and the next try needs no code. A server older than this PC accepts is refused the same way
        // (ProtocolTransportChecks).
        using (var olderPc = new Pc())
        await using (var older = new Server(extend: services => services with { RequiredProtocol = () => ProtocolVersion.Current + 1 }))
        {
            await older.StartAsync();
            var olderStore = new SavedServerStore(Folder(olderPc.Root), spy);
            var (olderAddress, olderFingerprint) = ($"wss://127.0.0.1:{older.Socket.Port}", Convert.ToHexStringLower(older.Pin));
            var tooOld = await ConnectAsync(olderPc, spy, log, olderAddress, olderFingerprint, older.Code());
            Check(tooOld.Outcome == ConnectOutcome.TooOld && await olderStore.ReadAsync() is null && await TokenOf(olderPc, spy).ReadAsync() is not null, tooOld.Outcome.ToString());
            Check(tooOld.Sentence.Contains("Update the server", StringComparison.Ordinal) && tooOld.Sentence != new ConnectResult(ConnectOutcome.NotReached).Sentence, "too old has no sentence of its own");
            Check((await ConnectAsync(olderPc, spy, log, olderAddress, olderFingerprint, null)).Outcome == ConnectOutcome.TooOld && await olderStore.ReadAsync() is null,
                "the kept token was not tried again");
        }
        var spent = server.Code();
        var connected = await ConnectAsync(pc, spy, log, address + "/", fingerprint.ToUpperInvariant(), spent);
        Check(connected is { Outcome: ConnectOutcome.Connected, Server: not null } && (await store.ReadAsync())!.ServerId == fingerprint, "the kept token did not connect: " + connected.Outcome);
        // The code is used once to claim the token and dropped: nowhere it could have been kept.
        Check(spent.Length >= 6 && spy.Protected.Count >= 3 && spy.Protected.All(text => !text.Contains(spent, StringComparison.Ordinal)) && !log.All.Any(line => line.Contains(spent, StringComparison.Ordinal))
            && !File.ReadAllText(store.Path, Encoding.Latin1).Contains(spent, StringComparison.Ordinal), "the code was kept");
        // Connecting with a code again pairs again (a new token), and works.
        var again = await ConnectAsync(pc, spy, log, address, fingerprint, server.Code());
        Check(again.Connected, again.Outcome.ToString());
        // Nothing logged names the server or its secrets: words and outcomes only.
        Check(log.All.All(line => !line.Contains("127.0.0.1", StringComparison.Ordinal) && !line.Contains(fingerprint, StringComparison.OrdinalIgnoreCase) && !line.Contains("WRONG-CODE", StringComparison.Ordinal)
            && !line.Contains(server.Socket.Port.ToString(), StringComparison.Ordinal)), "a log line names the server");
        Check(log.Count("^server setup connect outcome=connected$") == 2 && log.Count("^server setup connect outcome=tooold$") == 2 && log.Count("^server setup connect outcome=coderefused$") == 1, string.Join(" | ", log.All));
        Console.WriteLine("PASS Connect pairs once and checks the server before saving anything: bad input, a wrong code, another fingerprint, a stopped server and a server too old each leave nothing saved and have a sentence of their own; the code is never kept or logged");
    }

    private static async Task JoiningAsync()
    {
        // The address as a person types it: a name, a name and port, or the full form; nothing else.
        Check(ServerSetup.SocketFor("server.lan")!.ToString() == "wss://server.lan:8787/v1/socket" && ServerSetup.SocketFor(" 192.168.1.20:9443/ ")!.ToString() == "wss://192.168.1.20:9443/v1/socket"
            && ServerSetup.SocketFor("wss://server.lan:9000")!.ToString() == "wss://server.lan:9000/v1/socket", "a typed address was not read");
        foreach (var bad in new[] { null, "", "  ", "https://server.lan", "ws://server.lan", "someone@server.lan", "server.lan/?x=1" })
            Check(ServerSetup.SocketFor(bad) is null, "took " + bad);

        using var pc = new Pc();
        await using var server = new Server(configure: WithPassword);
        await server.StartAsync();
        var pairedToken = (await NetworkEndpoint.ClaimAsync(server.Socket, server.Pin, server.Code(), "Paired PC", "0.0.0-test").WaitAsync(TimeSpan.FromSeconds(20))).Token;
        using var paired = new ProtocolClient(NetworkEndpoint.Connector(server.Socket, server.Pin, _ => Task.FromResult<byte[]?>(pairedToken)), "0.0.0-test");
        await paired.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(20));
        var spy = new SpyProtector();
        var log = new Lines();
        var store = new SavedServerStore(Folder(pc.Root), spy);
        var address = $"127.0.0.1:{server.Socket.Port}";
        var fingerprint = Convert.ToHexStringLower(server.Pin);

        // Asked with the address alone: the code is shown, the page approves the same one, and the server is then saved
        // as Connect saves it.
        var shown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var joining = ServerSetup.JoinAsync(address, store, TokenOf(pc, spy), BindingOf(pc, spy), "0.0.0-test", "Test PC", log.Add, code => shown.TrySetResult(code),
            (_, token) => finish.Task.WaitAsync(token), limit: TimeSpan.FromSeconds(10));
        var code = await shown.Task.WaitAsync(TimeSpan.FromSeconds(20));
        // Showing the code happens before the joining socket sends its wait. A paired device's separate connection must
        // wait for that arrival, since a nonce alone makes no notice.
        using var arrival = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        IReadOnlyList<JoinRequest> waiting;
        while ((waiting = await paired.CallAsync<IReadOnlyList<JoinRequest>>(ProtocolMethods.DevicesJoinRequests, arrival.Token)).Count == 0)
            await Task.Delay(10, arrival.Token);
        var request = waiting.Single();
        Check(request.Code == code && request.DeviceName == "Test PC" && await store.ReadAsync() is null, "a paired device did not see this PC's request");
        // Approved: the page is given the finish code, and this PC saves nothing until it is typed here.
        var approval = await server.Host.Joins.ApproveAsync(request.Id, "page").WaitAsync(TimeSpan.FromSeconds(20));
        Check(approval is { Approved: true, FinishCode: { } } && await store.ReadAsync() is null && !joining.IsCompleted, "the approval joined before the finish code was typed");
        finish.SetResult(approval.FinishCode);
        var joined = await joining.WaitAsync(TimeSpan.FromSeconds(20));
        Check(joined is { Outcome: JoinOutcome.Connected, Server: not null } && (await store.ReadAsync())!.ServerId == fingerprint && joined.Sentence == "Joined.", joined.Outcome.ToString());
        // Kept as a pairing keeps it: connecting again needs no code.
        Check((await ConnectAsync(pc, spy, log, address, fingerprint, null)).Connected, "the joined PC's key did not connect");

        // Every way a request ends without joining has its own sentence, and saves nothing.
        using var other = new Pc();
        var otherStore = new SavedServerStore(Folder(other.Root), spy);
        Task<JoinResult> Fails(Exception thrown, string where = "127.0.0.1:1", CancellationToken cancellationToken = default) =>
            ServerSetup.JoinAsync(where, otherStore, TokenOf(other, spy), BindingOf(other, spy), "0.0.0-test", "Test PC", log.Add, _ => { },
                join: (_, _, _, _) => Task.FromException<JoinedDevice>(thrown), cancellationToken: cancellationToken);
        var sentences = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (thrown, outcome) in new (Exception, JoinOutcome)[] { (new JoinDeclinedException(), JoinOutcome.Declined), (new JoinExpiredException(), JoinOutcome.Expired),
            (new JoinNotOfferedException(), JoinOutcome.NotOffered), (new JoinNotOfferedException(noApprover: true), JoinOutcome.NoApprover), (new JoinNotOfferedException(notHome: true), JoinOutcome.NotHome),
            (new JoinUntrustedException(), JoinOutcome.Untrusted), (new JoinFinishMismatchException(), JoinOutcome.FinishMismatch), (new PairingPacedException(), JoinOutcome.Busy),
            (new InvalidOperationException(JoinWords.Failed), JoinOutcome.Failed),
            (new IOException("gone"), JoinOutcome.NotReached), (new InvalidDataException("odd"), JoinOutcome.NotReached) })
        {
            var result = await Fails(thrown);
            Check(result.Outcome == outcome && result.Server is null && await otherStore.ReadAsync() is null && !File.Exists(TokenOf(other, spy).Path), $"{thrown.GetType().Name} became {result.Outcome}");
            sentences.Add(result.Sentence);
        }
        Check(sentences.Count == 10, "two outcomes share a sentence");
        // A key this PC cannot keep is never said to be kept: the join stops there (the server then removes the
        // device), and nothing is saved.
        var unkept = await ServerSetup.JoinAsync("127.0.0.1:1", otherStore, TokenOf(other, new Refusing()), BindingOf(other, new Refusing()), "0.0.0-test", "Test PC", log.Add, _ => { },
            join: async (_, _, keep, _) => { await keep(new JoinedDevice("0123456789abcdef", new byte[ClientToken.Length], server.Pin)); throw new InvalidOperationException("acknowledged"); });
        Check(unkept.Outcome == JoinOutcome.NotSaved && await otherStore.ReadAsync() is null, "a key that was not kept was acknowledged: " + unkept.Outcome);
        Check((await Fails(new InvalidOperationException("reached"), "https://server.lan")).Outcome == JoinOutcome.BadAddress, "a web address was asked");
        using (var giveUp = new CancellationTokenSource())
        {
            giveUp.Cancel();
            Check((await Fails(new OperationCanceledException(giveUp.Token), cancellationToken: giveUp.Token)).Outcome == JoinOutcome.Cancelled, "a request given up was not cancelled");
        }
        Check(log.Count("^server setup join outcome=connected$") == 1 && log.Count("^server setup join outcome=declined$") == 1 && log.Count("^server setup join outcome=cancelled$") == 1
            && log.All.All(line => !line.Contains(code, StringComparison.Ordinal) && !line.Contains(approval.FinishCode!, StringComparison.Ordinal) && !line.Contains("127.0.0.1", StringComparison.Ordinal)
                && !line.Contains(fingerprint, StringComparison.OrdinalIgnoreCase)),
            string.Join(" | ", log.All));
        Check(ServerSetup.JoinPageUri("server.lan:8787")?.ToString() == "https://server.lan:8787/?section=join" && ServerSetup.JoinPageUri("not a server address") is null, "the join page's address");
        Check(ServerSetup.WholeFinishCode("ABC-D2F") && ServerSetup.WholeFinishCode(" ABC-D2F ") && !ServerSetup.WholeFinishCode("ABC-D2") && !ServerSetup.WholeFinishCode("ABCD2FG") && !ServerSetup.WholeFinishCode(null), "a whole finish code");
        Console.WriteLine("PASS Ask to join takes the address as typed, shows the code the page approves, then keeps the key and saves the server as Connect does; every other end (declined, ran out, not offered, nobody to approve, not at home, busy, failed, not reached, given up) saves nothing and has its own sentence; nothing logged names the server or the code");
    }

    private static async Task LaunchModeAsync()
    {
        using var pc = new Pc();
        var pinned = new string('e', 64);
        var other = new string('f', 64);
        var joined = new MoveMark(MoveState.Moved, "id", pinned, At: 1);
        ProtocolChoice Choose(string? setting, MoveMark mark, string? server, bool real = true) =>
            ProtocolMode.Choose(setting, pc.Root, isRealData: _ => real, marker: _ => mark, serverFingerprint: () => server);

        // A root that uses the server the settings name: the app is that server's client whatever the setting says but
        // local.
        foreach (var setting in new string?[] { null, "", "loopback", ProtocolMode.RemoteSetting })
        {
            var choice = Choose(setting, joined, pinned);
            Check(choice is { Refused: false, Mode: HostingMode.Local, Remote: true, OwnServer: false } && choice.Lines.SequenceEqual(["protocol real_data allowed reason=moved"]), (setting ?? "unset") + " did not open as the server's client");
        }
        Check(Choose("loopback", joined, pinned.ToUpperInvariant()).Remote, "the pin's case matters");
        // Another server than the one the settings name: refused in its own words.
        foreach (var setting in new string?[] { null, "loopback", ProtocolMode.RemoteSetting })
        {
            var choice = Choose(setting, joined, other);
            Check(choice is { Refused: true } && choice.RefusalText == ProtocolMode.OtherServer && choice.Lines.SequenceEqual(["protocol refused reason=moved_elsewhere mode=remote"]), (setting ?? "unset") + " ran on another server");
        }
        // No server named at all: refused, and the way out is the uninstaller's question.
        foreach (var setting in new string?[] { null, "loopback" })
        {
            var choice = Choose(setting, joined, null);
            Check(choice is { Refused: true } && choice.Lines.SequenceEqual(["protocol refused reason=moved"]) && choice.RefusalText == ProtocolMode.MovedNoServer && choice.RefusalText.Contains("uninstall", StringComparison.Ordinal),
                (setting ?? "unset") + " opened a joined root with no server");
        }
        // An explicit local server is not turned into a remote: refused.
        Check(Choose("local", joined, pinned) is { Refused: true, RealData: true, Remote: false } local && local.Lines.Single() == "protocol refused reason=real_data mode=local", "local was turned into remote");
        // A move an earlier version left unfinished, or a record that cannot be read, opens nothing, server named or
        // not.
        foreach (var mark in new[] { new MoveMark(MoveState.Moving, "id", pinned), new MoveMark(MoveState.Unreadable) })
            foreach (var setting in new string?[] { null, "loopback" })
                Check(Choose(setting, mark, pinned) is { Refused: true, Remote: false, OwnServer: false }, mark.State + " opened");
        // A root with no record is claimed for its own server, and the server the settings name is not asked about;
        // remote on it is refused.
        Check(Choose(ProtocolMode.RemoteSetting, MoveMark.Absent, pinned) is { Refused: true, RealData: true }, "a real root with no record became a client");
        foreach (var setting in new string?[] { null, "loopback" })
            Check(ProtocolMode.Choose(setting, pc.Root, isRealData: _ => true, marker: _ => MoveMark.Absent, serverFingerprint: () => throw new InvalidOperationException("the server was asked about a new root"))
                is { Refused: false, OwnServer: true, ClaimOwnServer: true, Mode: HostingMode.Local, Remote: false }, (setting ?? "unset") + " on a new root was not claimed for its own server");

        // With the real marker file and the saved server, as the launch reads them.
        var spy = new SpyProtector();
        var store = new SavedServerStore(Folder(pc.Root), spy);
        await store.StoreAsync(new SavedServer(NetworkEndpoint.SocketUri("wss://home.example:8787")!, NetworkEndpoint.ParseFingerprint(pinned)!));
        MoveMarker.Write(pc.Root, joined);
        string? Named() => RemoteSettings.Resolve(NoVariables, () => store.Read()).ServerId;
        var launched = ProtocolMode.Choose("loopback", pc.Root, isRealData: _ => true, serverFingerprint: Named);
        Check(launched is { Refused: false, Remote: true, Mode: HostingMode.Local }, "the saved server and the marker file did not open a remote client");
        store.Forget();
        Check(ProtocolMode.Choose("loopback", pc.Root, isRealData: _ => true, serverFingerprint: Named) is { Refused: true }, "a forgotten server still opened");
        // Without a fingerprint function the environment's is the only source.
        Check(ProtocolMode.Choose("loopback", pc.Root, isRealData: _ => true) is { Refused: true }, "no server named opened");
        Console.WriteLine("PASS A root that uses a server opens as its client whatever the setting but local; another server, none, local, an unfinished move or an unreadable record keep their refusals, and a new root is claimed for its own server");
    }

    private static void Pages()
    {
        var named = new RemoteSettings(NetworkEndpoint.SocketUri("wss://home.example:8787"), NetworkEndpoint.ParseFingerprint(Pin), null);
        var none = new RemoteSettings(null, null, null);
        Check(ServerSetup.ViewOf(MoveMark.Absent, none, false) is { Page: ServerPage.NotSetUp, Server: null }, "nothing named");
        Check(ServerSetup.ViewOf(MoveMark.Absent, named, false) is { Page: ServerPage.Connected, Server: "home.example:8787", FromEnvironment: false }, "connected");
        Check(ServerSetup.ViewOf(MoveMark.Absent, named, true) is { Page: ServerPage.Connected, FromEnvironment: true }, "from the environment");
        Check(ServerSetup.ViewOf(new MoveMark(MoveState.Moved, "i", Pin), named, false).Page == ServerPage.Joined && ServerSetup.ViewOf(new MoveMark(MoveState.Moved, "i", Pin), none, false) is { Page: ServerPage.Joined, Server: null }, "joined");
        // A record the app does not open on is no state of its own.
        Check(ServerSetup.ViewOf(new MoveMark(MoveState.Moving, "i", Pin), named, false).Page == ServerPage.Connected && ServerSetup.ViewOf(new MoveMark(MoveState.Unreadable), none, false).Page == ServerPage.NotSetUp, "unfinished");
        Check(ServerSetup.ViewOf(MoveMark.Absent, new RemoteSettings(named.Socket, null, null), false).Page == ServerPage.NotSetUp, "half a server counts as none");
        Check(Enum.GetNames<ServerPage>().SequenceEqual(["NotSetUp", "Connected", "Joined", "OwnServer"]), "the screen has a state of a move");
        Console.WriteLine("PASS The screen's state follows the marker and the settings: not set up, a server named, one this PC joined, or its own");
    }

    private static void Words()
    {
        var all = ServerWords.All().ToArray();
        Check(all.Length > 30 && all.All(sentence => !string.IsNullOrWhiteSpace(sentence)), "no words");
        string[] forbidden = ["protocol", "replica", "marker", "epoch", "D11", "Beeper", "mautrix", "token", "DPAPI", "journal", "lease"];
        foreach (var sentence in all)
            foreach (var word in forbidden)
                Check(!sentence.Contains(word, StringComparison.OrdinalIgnoreCase), $"\"{sentence}\" says {word}");
        var guide = HelpGuide.Load().AllText;
        Check(guide.Contains("Using a Message Link Server", StringComparison.Ordinal) && guide.Contains(ServerWords.Forget, StringComparison.Ordinal)
            && guide.Contains("Connect", StringComparison.Ordinal), "the guide does not describe the dialog");
        Console.WriteLine("PASS The screen's words are plain (no internal names) and the guide describes it");
    }

    private static void Wiring()
    {
        string Source(params string[] parts) => File.ReadAllText(Path.Combine([AppSourceRoot(), .. parts]));
        var program = Regex.Replace(Source("src", "MessageLink.App", "Program.cs"), "//[^\\r\\n]*", "");
        Check(program.Contains("ProtocolMode.Settle(AppPaths.DataRoot, NoServer, () => RemoteServer.CurrentSettings(", StringComparison.Ordinal), "the launch does not look for the saved server");
        // Nothing moves accounts or choices between this PC and a server: no command line takes a move, and no screen
        // offers one.
        var app = string.Join("\n", new[] { "MessageLink.App", "MessageLink.Client" }.SelectMany(project => Directory.GetFiles(Path.Combine(AppSourceRoot(), "src", project), "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Select(File.ReadAllText));
        foreach (var gone in new[] { "MoveCommand", "MoveHandoff", "MoveToServer", "MoveBack", "\"--move-to-server\"", "\"--move-back\"", "\"--reopen\"", "AccountMoveProxy" })
            Check(!app.Contains(gone, StringComparison.Ordinal), "the app still has " + gone);
        Check(Source("src", "MessageLink.App", "Services", "RemoteServer.cs").Contains("RemoteSettings.Resolve(Environment.GetEnvironmentVariable, () => SavedStore(protector).Read())", StringComparison.Ordinal)
            && Source("src", "MessageLink.App", "Services", "ProtocolSeams.Local.cs").Contains("RemoteServer.CurrentSettings(protector)", StringComparison.Ordinal), "the client does not use the saved server");
        Check(Source("src", "MessageLink.App", "MainWindow.Server.cs").Contains("SettingsCards.LinkOver(header, SettingsPane.Resources, Views.SettingsCards.ToScreen, Server_Click)", StringComparison.Ordinal)
            && Source("src", "MessageLink.App", "MainWindow.Settings.cs").Contains("UpdateServerRow();", StringComparison.Ordinal), "Settings has no Messages Server row");
        // Connections opens on the one server card, which goes to the server's own screen and on a PC that uses a
        // server reads as an account's line; every service lists its accounts in rows, and only the rows carry a state.
        var settingsXaml = Source("src", "MessageLink.App", "SettingsView.xaml");
        var accountsPage = settingsXaml[settingsXaml.IndexOf("x:Name=\"PageAccounts\"", StringComparison.Ordinal)..settingsXaml.IndexOf("x:Name=\"PageNotifications\"", StringComparison.Ordinal)];
        Check(!settingsXaml.Contains("ServerAccountsRow", StringComparison.Ordinal) && accountsPage.IndexOf("x:Name=\"ServerRow\"", StringComparison.Ordinal) is var serverAt and >= 0
            && serverAt < accountsPage.IndexOf("x:Name=\"GoogleAccountsPanel\"", StringComparison.Ordinal)
            && accountsPage.Contains("x:Name=\"ServerLine\"", StringComparison.Ordinal), "Settings does not open on the one server card");
        Check(ServerWords.RowJoined("host:1") == "host:1", ServerWords.RowJoined("host:1"));
        foreach (var panel in new[] { "GoogleAccountsPanel", "MessengerAccountsPanel", "InstagramAccountsPanel", "GoogleVoiceAccountsPanel" })
            Check(accountsPage.Contains($"x:Name=\"{panel}\"", StringComparison.Ordinal), panel + " is missing");
        Check(Regex.Matches(accountsPage, "ServiceStatePill").Count == 1 && !accountsPage.Contains("ConnectionState\"", StringComparison.Ordinal), "a card header still carries a state");
        var accountRows = Source("src", "MessageLink.App", "MainWindow.ServiceAccounts.cs");
        Check(accountRows.Contains("internal void ShowServiceAccounts(StackPanel panel, IReadOnlyList<ConnectionRow> rows)", StringComparison.Ordinal)
            && new[] { "MainWindow.Settings.cs", "MainWindow.Instagram.cs", "MainWindow.GoogleVoice.cs" }.All(file => Source("src", "MessageLink.App", file).Contains("ShowServiceAccounts(", StringComparison.Ordinal)), "a service draws its own account rows");
        Console.WriteLine("PASS The launch and the client read the saved server, nothing in the app moves accounts or choices, and Settings has the row");
    }
}
