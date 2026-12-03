using System.Text.Json;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using static ProtocolStateChecks;
using static ProtocolTransportChecks;

// An account state the window shows must reach a client the moment it changes, by an event the server's publisher
// hears. A backend that learns the encrypted connection's state only when someone asks the helper ("counts") and tells
// nobody when it changes leaves Settings on a client of the local server saying "Encrypted conversations: Connecting"
// for a connection the helper called ready seconds before. The publisher's timer cannot find it either: the backend's
// own value has not changed. Here the real Messenger backend and account stand behind the real publisher; nothing
// asks, and the timer is an hour away.
internal static class PushedAccountStateChecks
{
    public static async Task RunAsync()
    {
        await HelperAnnouncesEachChangeAsync();
        await AskingFindsTheSameChangeAsync();
        await ReachesAClientWithoutAskingAsync();
        HelperSide();
    }

    private sealed class PlainProtector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value);
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value);
    }

    private static void Tell(MessengerBackend backend, string word)
    {
        using var data = JsonDocument.Parse($"{{\"encrypted\":\"{word}\"}}");
        backend.OnHelperEvent("encrypted", data.RootElement);
    }

    // Every change of the encrypted connection's state raises the account's change notification once; a repeat raises
    // nothing.
    private static Task HelperAnnouncesEachChangeAsync()
    {
        using var backend = new MessengerBackend(new PlainProtector());
        var account = new MessengerAccount(backend);
        var raised = 0;
        account.Changed += (_, _) => raised++;
        Check(account.State.Encrypted == MessengerEncryption.Unknown && raised == 0);
        var steps = new (string Word, MessengerEncryption State)[]
        {
            ("off", MessengerEncryption.Off), ("connecting", MessengerEncryption.Connecting), ("ready", MessengerEncryption.Ready),
            ("down", MessengerEncryption.Down), ("connecting", MessengerEncryption.Connecting), ("ready", MessengerEncryption.Ready),
            ("device_gone", MessengerEncryption.DeviceGone), ("something new", MessengerEncryption.Unknown),
        };
        var expected = 0;
        foreach (var (word, state) in steps)
        {
            Tell(backend, word);
            Check(account.State.Encrypted == state && raised == ++expected, $"{word}: {account.State.Encrypted}, raised {raised}");
            Tell(backend, word);
            Check(raised == expected, "the same word told twice raised twice");
        }
        // An event that is not an object, or names no word, is not a state.
        Tell(backend, "ready");
        expected++;
        using (var text = JsonDocument.Parse("\"down\"")) backend.OnHelperEvent("encrypted", text.RootElement);
        using (var empty = JsonDocument.Parse("{}")) backend.OnHelperEvent("encrypted", empty.RootElement);
        Check(raised == expected && account.State.Encrypted == MessengerEncryption.Ready, "a malformed event changed the state");
        Console.WriteLine("PASS Messenger raises the account's change notification for each encrypted-connection state the helper announces, and not for a repeat");
        return Task.CompletedTask;
    }

    // The refresh Settings asks for finds a change too (no helper: back to unknown), and that tells listeners as well.
    private static async Task AskingFindsTheSameChangeAsync()
    {
        using var backend = new MessengerBackend(new PlainProtector());
        var account = new MessengerAccount(backend);
        var raised = 0;
        account.Changed += (_, _) => raised++;
        Tell(backend, "ready");
        Check(raised == 1);
        Check(await Within(account.RefreshEncryptedStateAsync()), "the refresh did not say it changed the state");
        Check(account.State.Encrypted == MessengerEncryption.Unknown && raised == 2, "a change found by asking stayed silent");
        Check(!await Within(account.RefreshEncryptedStateAsync()) && raised == 2);
        Console.WriteLine("PASS A change found by asking the helper tells the account's listeners as well");
    }

    // The whole path: backend, account, builder, publisher, log, wire, cache, proxy. Nothing calls the refresh and the
    // timer is an hour away.
    private static async Task ReachesAClientWithoutAskingAsync()
    {
        using var backend = new MessengerBackend(new PlainProtector());
        var account = new MessengerAccount(backend);
        var host = new StateHost();
        var instagram = new InstagramFake();
        var google = new GoogleFake();
        var voice = new VoiceFake();
        var source = new ProtocolStateChecks.Source();
        var lines = new List<string>();
        StatePublisher? publisher = null;
        using var log = new EventLog(source, log: line => { lock (lines) lines.Add(line); }) { BeforeSourceEvent = change => publisher?.Watch(change) };
        var builder = new ServerStateBuilder(new ServerStatePorts(host, host, host, host, host, host, host, host, account, instagram, google, voice, host), 10);
        using (publisher = new StatePublisher(log, builder.Build, TimeSpan.FromHours(1)))
        {
            publisher.Attach(account, instagram, google, voice);
            publisher.Start();
            using var protocol = LoopbackProtocol.Start(new ProtocolServices(Events: log), "0.0.0-test", line => { lock (lines) lines.Add(line); });
            var cache = new ServerStateCache();
            var feed = new RealtimeFeedProxy(protocol.Client, cache);
            var proxy = new MessengerAccountProxy(protocol.Client, cache);
            var heard = 0;
            proxy.Changed += (_, _) => Interlocked.Increment(ref heard);
            using var stop = new CancellationTokenSource();
            var running = feed.RunAsync(new Receiver().Receive, stop.Token);
            await Until(() => cache.HasState, "the first state");
            Check(proxy.State.Encrypted == MessengerEncryption.Unknown);

            foreach (var (word, state) in new[] { ("connecting", MessengerEncryption.Connecting), ("ready", MessengerEncryption.Ready), ("down", MessengerEncryption.Down), ("ready", MessengerEncryption.Ready) })
            {
                var appended = publisher.Appended;
                var before = Volatile.Read(ref heard);
                Tell(backend, word);
                await Until(() => proxy.State.Encrypted == state, $"{word} reaching the proxy");
                Check(publisher.Appended > appended, "no state was appended for " + word);
                await Until(() => Volatile.Read(ref heard) > before, $"{word} reaching the proxy's listeners");
            }
            Check(publisher.Interval == TimeSpan.FromHours(1));
            stop.Cancel();
            await Within(running);
        }
        Console.WriteLine("PASS An encrypted-connection state change the helper announces is appended to the host's state and read by the proxied account, with no refresh and no timer");
    }

    // The helper announces each change; a source check on the places the word can change, since the helper is not run
    // here (its own test runs the words).
    private static void HelperSide()
    {
        var e2ee = ReadSource("helpers/Messenger/helper/e2ee.go");
        var state = ReadSource("helpers/Messenger/helper/encryptedstate.go");
        Check(state.Contains("Event: \"encrypted\"", StringComparison.Ordinal) && state.Contains("func (a *adapter) announceEncrypted()", StringComparison.Ordinal));
        Check(!e2ee.Contains("encryptedChanged.Store(", StringComparison.Ordinal) && state.Contains("a.encryptedChanged.Store(", StringComparison.Ordinal),
            "the stamp that starts the grace is set somewhere that does not announce it");
        Check(System.Text.RegularExpressions.Regex.Matches(e2ee, @"a.announceEncrypted()").Count >= 5 && System.Text.RegularExpressions.Regex.Matches(e2ee, @"a.encryptedStateChanged()").Count == 2,
            "e2ee.go no longer announces where the word can change");
        Check(ReadSource("src/MessageLink.Backends/Services/Messenger/MessengerBackend.cs").Contains("kind == \"encrypted\"", StringComparison.Ordinal));
        Console.WriteLine("PASS The helper announces the encrypted connection's state where it can change: socket opened, dropped, connected, refused, device removed");
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException(what + " never held");
            await Task.Delay(5);
        }
    }

    private static string ReadSource(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at PushedAccountStateChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
