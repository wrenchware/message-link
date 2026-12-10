using System.Reflection;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Helpers;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// Typing as each service's backend sends and hears it, on a clock only the check moves. The other person sees this
// account's typing, so every ui.typing call is pinned to the moment it goes: what the PC's composer sends for one key,
// thirty seconds of typing, pauses, a message sent, another conversation, the helper replaced, another device, a window
// closed and the account closed. Incoming typing is pinned the same way: what each watching window is told, and when.
// The expected lines were recorded from each backend's own typing code before it moved into one channel
// (TypingChannel), and the channel gives the same, but for the order of a Messenger group's typists, marked where it
// is expected.
internal static class TypingChannelChecks
{
    private const string Account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
    private static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public static async Task RunAsync()
    {
        foreach (var kind in Kinds)
        {
            foreach (var (name, build, end) in Outgoing(kind))
            {
                // Google's send has no part in its typing, which only ever sends starts.
                if (name == "send" && kind == "google") continue;
                await using var service = await Service.OfAsync(kind);
                await service.ConnectAsync();
                await RunAsync(service.Clock, build(service), end);
                Expect(kind, "out " + name, service.Sent);
                // The pipe broke under the write, so the helper stopped: the slot lets it go, and the service's own
                // recovery decides what comes next.
                if (name == "typing write fails") await service.WaitUntilLetGoAsync();
            }
            Console.WriteLine($"PASS {Title(kind)} typing goes out at the moments it did: one key, thirty seconds, pauses, a send, another conversation, a new helper and a close");
            foreach (var (name, build, end) in Incoming(kind))
            {
                await using var service = await Service.OfAsync(kind);
                await service.ConnectAsync();
                using var stop = new CancellationTokenSource();
                List<string> seen = [];
                await RunAsync(service.Clock, build(service, seen, stop.Token), end);
                stop.Cancel();
                Expect(kind, "in " + name, seen);
            }
            Console.WriteLine($"PASS {Title(kind)} typing from others reaches every watching window, and ends, at the moments it did");
        }
        // Every expectation was looked at: one for a scenario that no longer runs fails here, and one written twice
        // fails as the table is built.
        Check(Used.SetEquals(Expected.Keys));
        await ReportedBeforeTheChangeIsToldAsync();
        Console.WriteLine("PASS A replaced helper's typing reports go with it, even when its replacement reports before the channel hears of the change");
        await GoogleReplacedHelperAsync();
    }

    // A helper put in place over the current one, with no release first: the slot tells of the change after the new
    // helper is current, outside its lock, and the new helper reports in that gap. A listener the slot calls ahead of the
    // channel's own makes the report there. Only the new helper's report shows.
    private static async Task ReportedBeforeTheChangeIsToldAsync()
    {
        var clock = new Clock(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var slot = new HelperSlot("instagram", "typing-helper", 1, () => new InvalidOperationException("out of date"), (code, _) => new InvalidOperationException(code));
        HelperConnection Started() => HelperConnection.Over(new FakeHelperProcess((_, _, _) => Task.FromResult<object?>(new { })), "typing-helper");
        await using var first = Started();
        await using var second = Started();
        TypingChannel? channel = null;
        slot.Changed += departed =>
        {
            if (ReferenceEquals(departed, first)) channel!.Heard(second, "A", "bo", true, TimeSpan.FromSeconds(10));
        };
        channel = new TypingChannel(slot, () => true, (_, person) => person == "ann" ? "Ann" : null, TypingHeardEnds.WithItsHelper) { Clock = clock };
        using var stop = new CancellationTokenSource();
        List<string> seen = [];
        async Task WatchAsync()
        {
            try
            {
                await foreach (var update in channel.WatchAsync(stop.Token))
                    lock (seen) seen.Add($"{(clock.GetUtcNow() - clock.Start).TotalSeconds:0.000} {update.ChatId} [{string.Join(",", update.Participants.Select(p => $"{p.UserId}:{p.DisplayName}@{(p.ExpiresAt - clock.Start).TotalSeconds:0.000}"))}]");
            }
            catch (OperationCanceledException) { }
        }
        slot.Adopt(first, default);
        var watching = WatchAsync();
        channel.Heard(first, "A", "ann", true, TimeSpan.FromSeconds(10));
        clock.AdvanceTo(1_000);
        slot.Adopt(second, default);
        clock.AdvanceTo(3_000);
        stop.Cancel();
        // A watcher that failed after its updates fails the check rather than going unseen.
        await watching;
        string[] actual;
        lock (seen) actual = [.. seen];
        string[] expected = ["0.300 A [ann:Ann@10.000]", "1.200 A [bo:Someone@11.000]"];
        if (!actual.SequenceEqual(expected))
            throw new Exception($"Typing regression: replaced in place gave [{string.Join(" | ", actual)}] where [{string.Join(" | ", expected)}] was expected");
    }

    // Google Messages' realtime loop, its listener and its reads each hear of a failure on the helper they ran on, which
    // another caller's reconnect or a new pairing can have replaced by then. The helper in place stays ready, and the
    // typing it reported still shows. The loop's own connect is driven over fake helpers, so the helper it records is
    // the one its connect put in place, not one read after.
    private static async Task GoogleReplacedHelperAsync()
    {
        var clock = new Clock(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var root = Path.Combine(HarnessIsolation.DataRoot, "typing-google-loop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var protector = new HookedProtector();
        List<HelperConnection> opened = [];
        GoogleMessagesBackend? backend = null;
        HelperConnection Replace()
        {
            var next = HelperConnection.Over(new FakeHelperProcess(Answer), "gmessages-helper");
            lock (opened) opened.Add(next);
            backend!.Helper.Adopt(next, default);
            Check(backend.Helper.MarkReady(next));
            return next;
        }
        Task<object?> Answer(string method, JsonElement _, CancellationToken __)
        {
            switch (method)
            {
                case "hello": return Task.FromResult<object?>(new { protocol = backend!.Helper.Protocol });
                // A new pairing put in place while the helper this read went to was still answering it.
                case "check.stale": Replace(); throw new InvalidOperationException("pairing_lost");
                default: return Task.FromResult<object?>(new { });
            }
        }
        void Typing(HelperConnection from)
        {
            using var report = JsonDocument.Parse(JsonSerializer.Serialize(new { chatId = "42", userId = "p9", active = true, expiresAt = clock.Start.AddSeconds(10) }));
            typeof(GoogleMessagesBackend).GetMethod("Receive", Private)!.Invoke(backend, [from, "typing", report.RootElement]);
        }
        async Task<int> ShownAsync(int at)
        {
            using var stop = new CancellationTokenSource();
            await using var updates = backend!.Typing.WatchAsync(stop.Token).GetAsyncEnumerator(stop.Token);
            var next = updates.MoveNextAsync().AsTask();
            clock.AdvanceTo(at);
            try { return await next.WaitAsync(TimeSpan.FromSeconds(1)) ? updates.Current.Participants.Count : 0; }
            catch (TimeoutException)
            {
                stop.Cancel();
                try { await next; } catch (OperationCanceledException) { }
                return 0;
            }
        }
        try
        {
            FakeHelper? helpers = null;
            helpers = new FakeHelper((method, parameters, token) =>
            {
                // The helper hands over its session during the connect, which the connect then saves.
                if (method == "ui.chatList") helpers!.Started[^1].Emit("session", new { saved = true });
                return Answer(method, parameters, token);
            });
            backend = new(null!, null!, null!, protector, new ProviderAccountSlot(null, root));
            backend.Helper.Launcher = helpers;
            backend.Typing.Clock = clock;
            Directory.CreateDirectory(Path.GetDirectoryName(backend.Files.SessionFile)!);
            await File.WriteAllBytesAsync(backend.Files.SessionFile, await protector.ProtectAsync("{}"u8.ToArray()));

            // The loop's connect puts the first helper in place and is ready; while it saves the session, another caller
            // reconnects. The first helper's pass then fails.
            HelperConnection? first = null, second = null;
            protector.OnProtect = () => { first = backend.Helper.Current; second = Replace(); };
            using var stop = new CancellationTokenSource();
            var upAfter = false;
            var run = backend.RunAsync((update, _) =>
            {
                if (update.Kind == RealtimeKind.Connected)
                {
                    Typing(second!);
                    throw new InvalidOperationException("consumer_failed");
                }
                if (update.Kind == RealtimeKind.Disconnected)
                {
                    upAfter = backend.Helper.IsCurrent(second!) && backend.Helper.IsReady;
                    stop.Cancel();
                }
                return Task.CompletedTask;
            }, stop.Token);
            try { await Within(run); } catch (OperationCanceledException) { }
            if (first is not null) lock (opened) opened.Add(first);
            Check(first is not null && second is not null && upAfter, "the loop's failure took down the helper a reconnect put in place");
            Check(await ShownAsync(300) == 1, "the loop's failure hid the typing the new helper reported");

            // The first helper's listener says it stopped listening after the reconnect.
            using (var failed = JsonDocument.Parse("""{"state":"listen_failed"}"""))
                typeof(GoogleMessagesBackend).GetMethod("Receive", Private)!.Invoke(backend, [first!, "connection", failed.RootElement]);
            Check(backend.Helper.IsCurrent(second!) && backend.Helper.IsReady, "an old helper's listen_failed took down the helper in place");

            // A read on the second helper is answered pairing_lost after a new pairing put a third in place.
            var read = (Task<JsonElement>)typeof(GoogleMessagesBackend).GetMethod("ReadAsync", Private)!.Invoke(backend, ["check.stale", null, CancellationToken.None])!;
            try { await Within(read); Check(false, "a stale read answered"); }
            catch (MessageLink.Core.Backend.BackendException) { }
            Check(!backend.Helper.IsCurrent(second!) && backend.Helper.IsReady, "an old helper's pairing_lost took down the new pairing");
        }
        finally
        {
            backend?.Dispose();
            foreach (var connection in opened) try { await connection.DisposeAsync(); } catch (Exception) { }
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS Google Messages' realtime loop, listener and reads take down only the helper they ran on: one a reconnect or a new pairing put in place since stays ready, and its typing still shows");
    }

    // Seals nothing; runs a step once, inside the next seal, as a save made during a connect reaches it.
    private sealed class HookedProtector : MessageLink.Core.Services.IStateProtector
    {
        private Action? onProtect;
        public Action? OnProtect { set => onProtect = value; }
        public Task<byte[]> ProtectAsync(byte[] value)
        {
            Interlocked.Exchange(ref onProtect, null)?.Invoke();
            return Task.FromResult(value.ToArray());
        }
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.ToArray());
    }

    private static readonly HashSet<(string Kind, string Scenario)> Used = [];

    private static readonly string[] Kinds = ["instagram", "messenger", "google"];
    private static string Title(string kind) => kind switch { "instagram" => "Instagram's", "messenger" => "Messenger's", _ => "Google Messages'" };

    private delegate List<(int At, Func<Task> Act)> Timeline(Service service);
    private delegate List<(int At, Func<Task> Act)> Watched(Service service, List<string> seen, CancellationToken stop);

    // Keys every quarter second, as a steady typist presses them.
    private static IEnumerable<(int, Func<Task>)> Keys(Service service, Composer composer, string chat, int from, int to)
    {
        for (var at = from; at <= to; at += 250) yield return (at, () => composer.KeyAsync(service.Chat(chat)));
    }

    private static IEnumerable<(string Name, Timeline Build, int End)> Outgoing(string kind)
    {
        Composer Pc(Service service) => new(service);
        yield return ("one key", s => [.. Keys(s, Pc(s), "A", 0, 0)], 20_000);
        yield return ("thirty seconds", s => [.. Keys(s, Pc(s), "A", 0, 30_000)], 45_000);
        yield return ("pause 3 s", s => { var pc = Pc(s); return [.. Keys(s, pc, "A", 0, 2_000), .. Keys(s, pc, "A", 5_000, 7_000)]; }, 20_000);
        yield return ("pause 7 s", s => { var pc = Pc(s); return [.. Keys(s, pc, "A", 0, 2_000), .. Keys(s, pc, "A", 9_000, 11_000)]; }, 25_000);
        // The composer empties after a send by the app's own edit, which names no conversation and tells nobody.
        yield return ("send", s => [.. Keys(s, Pc(s), "A", 0, 3_000), (3_500, () => s.SendAsync(s.Chat("A")))], 15_000);
        // Switching conversations sends nothing by itself.
        yield return ("switch", s => { var pc = Pc(s); return [.. Keys(s, pc, "A", 0, 3_000), .. Keys(s, pc, "B", 3_250, 6_000)]; }, 20_000);
        yield return ("helper replaced", s => [.. Keys(s, Pc(s), "A", 0, 8_000), (2_100, s.CloseAsync), (3_100, s.ConnectAsync)], 20_000);
        // A window closed mid-sentence says nothing more; the account closed lets its helper go.
        yield return ("window closed", s => [.. Keys(s, Pc(s), "A", 0, 3_000)], 15_000);
        yield return ("account closed", s => [.. Keys(s, Pc(s), "A", 0, 3_000), (3_100, s.CloseAsync)], 15_000);
        // Another device starts in the same conversation on the new helper while the last helper's stop timer still
        // runs, and is due at the same moment: that timer takes nothing the new helper owes.
        yield return ("another device", s =>
        {
            var pc = Pc(s);
            var phone = Pc(s);
            return [(0, () => pc.KeyAsync(s.Chat("A"))), (1_000, s.CloseAsync), (1_500, s.ConnectAsync),
                (2_000, () => phone.KeyAsync(s.Chat("A"))), (3_500, () => phone.KeyAsync(s.Chat("A")))];
        }, 15_000);
        // Two clients typing in the same conversation on the same helper, each spacing its own starts.
        yield return ("two clients", s =>
        {
            var pc = Pc(s);
            var phone = Pc(s);
            return [.. Keys(s, pc, "A", 0, 3_000), .. Keys(s, phone, "A", 1_000, 2_000)];
        }, 15_000);
        // A start and then a stop whose caller had already given up when it asked.
        yield return ("cancelled", s =>
        [
            (0, () => Settled(s.Typing.SetTypingAsync(s.Chat("A"), true, new CancellationToken(true)))),
            (2_000, () => Settled(s.Typing.SetTypingAsync(s.Chat("A"), false, new CancellationToken(true)))),
        ], 15_000);
        // The helper is replaced between a start reading which helper it goes to and its noting the stop it owes; the
        // next start goes on the new helper.
        yield return ("replaced inside a start", s =>
        [
            (0, () =>
            {
                s.Clock.OnNextRead = () =>
                {
                    _ = s.CloseAsync();
                    s.ConnectAsync().GetAwaiter().GetResult();
                };
                return s.Typing.SetTypingAsync(s.Chat("A"), true);
            }),
            .. Keys(s, Pc(s), "A", 5_000, 5_000),
        ], 20_000);
        if (kind == "google") yield break;
        // The helper refuses each typing call; the pipe breaks under the first typing write; the pipe is busy with
        // another call when the start comes, and until after the stop is due.
        // A start that read the first helper just before it went notes its stop after that helper has gone; a second
        // helper comes and goes, and a third takes the next start, which gets its own stop.
        // A start on the first helper, made by a request that read it before it went, arrives after the new helper's
        // start in the same conversation: the new helper's stop still goes.
        yield return ("late start on the last helper", s =>
        {
            var pc = Pc(s);
            var phone = Pc(s);
            return [(0, () => pc.KeyAsync(s.Chat("A"))), (1_000, s.CloseAsync), (1_500, s.ConnectAsync),
                (2_000, () => phone.KeyAsync(s.Chat("A"))), (2_500, () => s.StartOnFirstHelperAsync(s.Chat("A")))];
        }, 15_000);
        // A message sent on the first helper as it is let go, before it is closed: no stop goes to it.
        yield return ("message sent on a helper let go", s =>
            [.. Keys(s, Pc(s), "A", 0, 0), (1_000, s.LetGoAsync), (1_000, () => s.EndOnFirstHelperAsync(s.Chat("A")))], 15_000);
        yield return ("stop owed on a helper already gone", s =>
        [
            (1_000, s.CloseAsync), (1_000, () => s.StartOnFirstHelperAsync(s.Chat("A"))),
            (2_000, s.ConnectAsync), (2_500, s.CloseAsync), (3_000, s.ConnectAsync),
            .. Keys(s, Pc(s), "A", 4_000, 4_000),
        ], 15_000);
        yield return ("typing call refused", s => [(0, () => Calls(s, TypingCalls.Refused)), .. Keys(s, Pc(s), "A", 0, 3_000)], 15_000);
        yield return ("typing write fails", s => [(0, () => Calls(s, TypingCalls.WriteFails)), .. Keys(s, Pc(s), "A", 0, 8_000)], 20_000);
        yield return ("pipe busy", s => [(0, s.HoldPipeAsync), .. Keys(s, Pc(s), "A", 0, 3_000), (9_000, s.FreePipeAsync)], 20_000);
        if (kind != "messenger") yield break;
        // The helper is replaced, and a start on the new one comes before the typing channel hears the old one went.
        yield return ("start before the change is told", s =>
        {
            var pc = Pc(s);
            var phone = Pc(s);
            return [(0, () => pc.KeyAsync(s.Chat("A"))), (2_000, () =>
            {
                ((MessengerService)s).BeforeReset = () =>
                {
                    s.ConnectAsync().GetAwaiter().GetResult();
                    phone.KeyAsync(s.Chat("A")).GetAwaiter().GetResult();
                };
                return s.CloseAsync();
            })];
        }, 15_000);
    }

    private static Task Calls(Service service, TypingCalls calls)
    {
        service.Calls = calls;
        return Task.CompletedTask;
    }

    private static async Task Settled(Task call)
    {
        try { await call; }
        catch (OperationCanceledException) { }
    }

    private static IEnumerable<(string Name, Watched Build, int End)> Incoming(string kind)
    {
        Func<Task> Watch(Service s, string name, List<string> seen, CancellationToken stop) => () =>
        {
            _ = s.WatchAsync(name, seen, stop);
            return Task.CompletedTask;
        };
        Func<Task> Report(Service s, string chat, string person, bool typing) => () => { s.Report(s.Chat(chat), person, typing); return Task.CompletedTask; };
        yield return ("reports", (s, seen, stop) =>
        [
            (0, Watch(s, "w1", seen, stop)), (1_000, Watch(s, "w2", seen, stop)),
            (0, Report(s, "A", s.Known, true)), (500, Report(s, "A", s.Stranger, true)), (2_000, Report(s, "A", s.Known, true)),
            (3_000, Report(s, "A", s.Stranger, false)), (4_000, Report(s, "A", s.Known, true)),
            (5_000, Report(s, "B", s.Stranger, false)),
        ], 12_000);
        yield return ("group order", (s, seen, stop) =>
        [
            (0, Watch(s, "w1", seen, stop)),
            (0, Report(s, "A", s.Stranger, true)), (100, Report(s, "A", s.Known, true)), (1_000, Report(s, "A", s.Stranger, true)),
        ], 8_000);
        yield return ("helper replaced", (s, seen, stop) =>
        [
            (0, Watch(s, "w1", seen, stop)),
            (0, Report(s, "A", s.Known, true)), (1_000, Report(s, "B", s.Stranger, true)),
            (2_000, s.CloseAsync), (3_000, s.ConnectAsync), (4_000, Report(s, "A", s.Known, true)),
        ], 12_000);
        // Someone else typing there on the new helper: whether the one the last helper reported comes back with them.
        yield return ("left from the last helper", (s, seen, stop) =>
        [
            (0, Watch(s, "w1", seen, stop)),
            (0, Report(s, "A", s.Known, true)), (2_000, s.CloseAsync), (2_500, s.ConnectAsync), (3_000, Report(s, "A", s.Stranger, true)),
        ], 10_000);
        // A report the first helper made reaches the backend only after that helper was let go, just before the next one
        // is in place; someone else then types there on the new one.
        yield return ("report from a helper let go", (s, seen, stop) =>
        [
            (0, Watch(s, "w1", seen, stop)), (1_000, s.LetGoAsync), (1_000, () => { s.ReportOnFirstHelper(s.Chat("A"), s.Known, true); return Task.CompletedTask; }),
            (1_100, s.ConnectAsync), (2_000, Report(s, "A", s.Stranger, true)),
        ], 4_000);
        // The helper stops taking calls for a moment and is ready again, still the same one.
        yield return ("helper down", (s, seen, stop) =>
        [
            (0, Watch(s, "w1", seen, stop)),
            (0, Report(s, "A", s.Known, true)), (1_000, s.DownAsync), (2_000, s.UpAsync),
        ], 8_000);
        // Replaced between two ticks of the only window watching, so no tick finds the service without a helper; and
        // replaced while no window watches at all.
        yield return ("replaced between ticks", (s, seen, stop) =>
        [
            (0, Watch(s, "w1", seen, stop)), (0, Report(s, "A", s.Known, true)), (1_900, s.CloseAsync), (2_000, s.ConnectAsync),
        ], 8_000);
        yield return ("replaced with nobody watching", (s, seen, stop) =>
        [
            (0, Report(s, "A", s.Known, true)), (1_000, s.CloseAsync), (1_500, s.ConnectAsync), (2_000, Watch(s, "w1", seen, stop)),
        ], 8_000);
        // Google reads the time for each conversation a tick looks at: one whose report ends between two of those reads
        // ends on that tick.
        if (kind == "google")
            yield return ("read per conversation", (s, seen, stop) =>
            [
                (0, Watch(s, "w1", seen, stop)), (0, Report(s, "A", s.Known, true)),
                (0, () => { ((GoogleService)s).Report(s.Chat("B"), s.Stranger, true, s.Clock.Start.AddMilliseconds(601)); return Task.CompletedTask; }),
                (500, () => { s.Clock.StepNextReads(2, TimeSpan.FromMilliseconds(1)); return Task.CompletedTask; }),
            ], 2_000);
        // The realtime loop handles the failure of the connection it ran on after a reconnect has put the next helper in
        // place: that helper stays up, and so does the typing it reported.
        if (kind == "google")
            yield return ("old connection lost after a reconnect", (s, seen, stop) =>
            [
                (0, Watch(s, "w1", seen, stop)), (0, Report(s, "A", s.Known, true)),
                (1_000, s.CloseAsync), (1_500, s.ConnectAsync), (2_000, Report(s, "A", s.Stranger, true)),
                (2_500, ((GoogleService)s).FirstConnectionLostAsync),
            ], 6_000);
        if (kind == "google")
            yield return ("self", (s, seen, stop) => [(0, Watch(s, "w1", seen, stop)), (0, Report(s, "A", "me", true))], 4_000);
    }

    private static async Task RunAsync(Clock clock, List<(int At, Func<Task> Act)> timeline, int end)
    {
        foreach (var (at, act) in timeline.OrderBy(step => step.At))
        {
            clock.AdvanceTo(at);
            await act();
        }
        clock.AdvanceTo(end);
    }

    private static void Expect(string kind, string scenario, List<string> got)
    {
        string[] actual;
        lock (got) actual = [.. got];
        Used.Add((kind, scenario));
        var expected = Expected[(kind, scenario)];
        if (!actual.SequenceEqual(expected))
            throw new Exception($"Typing regression: {kind} {scenario} gave [{string.Join(" | ", actual)}] where [{string.Join(" | ", expected)}] was expected");
    }

    // The PC as its server hears it: an edit is told at most once a second a conversation (ComposerActivityProxy), and
    // a start goes at most every five seconds a conversation (OutgoingTypingThrottle), each awaited as the window awaits
    // it.
    private sealed class Composer(Service service)
    {
        private readonly OutgoingTypingThrottle starts = new();
        private readonly Dictionary<string, DateTimeOffset> noted = [];

        public async Task KeyAsync(string chat)
        {
            var now = service.Clock.GetUtcNow();
            if (!noted.TryGetValue(chat, out var last) || now - last >= ComposerActivityProxyInterval)
            {
                noted[chat] = now;
                service.Note(chat);
            }
            if (starts.TryAcquire(chat, now)) await service.Typing.SetTypingAsync(chat, true);
        }

        private static readonly TimeSpan ComposerActivityProxyInterval = MessageLink.Protocol.ComposerActivityProxy.Interval;
    }

    // One service's backend as these checks drive it, with helpers that answer every call and say when a typing call
    // was written.
    private abstract class Service : IAsyncDisposable
    {
        public static async Task<Service> OfAsync(string kind)
        {
            Service service = kind switch
            {
                "instagram" => new InstagramService(),
                "messenger" => new MessengerService(),
                _ => new GoogleService(),
            };
            await service.PrepareAsync();
            return service;
        }

        /// <summary>The account as its own sign-in and list read learn it, from a stand-in helper of their own that is then
        /// let go: who it is and the two conversations A and B. The check's own helpers then take its place.</summary>
        protected abstract Task PrepareAsync();

        public Clock Clock { get; } = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        public List<string> Sent { get; } = [];
        protected string Root { get; } = Path.Combine(HarnessIsolation.DataRoot, "typing-" + Guid.NewGuid().ToString("N"));
        protected XorProtector Protector { get; } = new();
        private readonly List<HelperConnection> helpers = [];
        private readonly Dictionary<HelperConnection, FakeHelperProcess> processes = [];

        protected Service() => Directory.CreateDirectory(Root);

        public abstract ITypingService Typing { get; }
        /// <summary>The people who type to this account: one the conversation names, one it does not.</summary>
        public abstract string Known { get; }
        public abstract string Stranger { get; }
        public abstract string Chat(string name);
        public abstract void Note(string chat);
        public abstract Task SendAsync(string chat);
        public void Report(string chat, string person, bool typing) => Report(Helper.Current!, chat, person, typing);
        /// <summary>A typing report as the backend hears it from <paramref name="from"/>.</summary>
        public abstract void Report(HelperConnection from, string chat, string person, bool typing);
        public abstract Task ConnectAsync();
        public abstract Task CloseAsync();

        public Task DownAsync()
        {
            Helper.MarkDown();
            return Task.CompletedTask;
        }

        public Task UpAsync()
        {
            Check(Helper.MarkReady(Helper.Current!));
            return Task.CompletedTask;
        }

        protected abstract HelperSlot Helper { get; }

        /// <summary>Waits until the slot has let its helper go, as a stop the connection's own pump raises does; that
        /// pump runs on its own.</summary>
        public Task WaitUntilLetGoAsync() => Until(() => !Helper.IsReady && Helper.Current is null, "the slot letting its helper go");

        /// <summary>A start straight into the typing channel on the first helper this check put in place, as a request
        /// that read the helper before it went reaches the channel.</summary>
        public Task StartOnFirstHelperAsync(string chat) => Channel.SetAsync(helpers[0], chat, Native(chat), true);

        /// <summary>A message sent on the first helper ending the typing that led to it, as a send that read the helper
        /// before it went reaches the channel.</summary>
        public Task EndOnFirstHelperAsync(string chat)
        {
            Channel.EndedBySend(helpers[0], chat, Native(chat));
            return Task.CompletedTask;
        }

        /// <summary>Lets the current helper go without closing it, as a connect does before it closes the last one.</summary>
        public Task LetGoAsync()
        {
            Helper.Release();
            return Task.CompletedTask;
        }

        /// <summary>
        /// Says <paramref name="report"/> as a typing event of <paramref name="from"/> when it is the current helper, so
        /// it reaches the backend through its own dispatch, and returns once the backend has taken it in: the helper's
        /// frames are read in order, so the answer to a call made after it comes only then. False for a helper let go,
        /// which nothing reads any more.
        /// </summary>
        protected bool Emitted(HelperConnection from, object report)
        {
            if (!ReferenceEquals(from, Helper.Current)) return false;
            processes[from].Emit("typing", report);
            from.CallAsync("check.flush", null, CancellationToken.None).GetAwaiter().GetResult();
            return true;
        }

        protected HelperConnection FirstHelper => helpers[0];

        /// <summary>A typing report the first helper made, reaching the backend whenever it does.</summary>
        public void ReportOnFirstHelper(string chat, string person, bool typing) => Report(helpers[0], chat, person, typing);

        protected virtual TypingChannel Channel => throw new NotSupportedException();
        protected virtual string Native(string chat) => throw new NotSupportedException();

        public async Task WatchAsync(string name, List<string> seen, CancellationToken stop)
        {
            try
            {
                await foreach (var update in Typing.WatchAsync(stop))
                    lock (seen) seen.Add($"{Clock.Seconds:0.000} {name} {update.ChatId} [{string.Join(",", update.Participants.Select(p => $"{p.UserId}:{p.DisplayName}@{(p.ExpiresAt - Clock.Start).TotalSeconds:0.000}"))}]".Replace(Account, "acct", StringComparison.Ordinal));
            }
            catch (OperationCanceledException) { }
        }

        /// <summary>How the helpers take a typing call: answered, answered with a refusal, or a write the pipe fails.
        /// </summary>
        public TypingCalls Calls { get; set; }
        // Held while a call of the check's own fills the pipe, so a start finds it busy.
        private readonly ManualResetEventSlim pipeFree = new(true);
        private readonly ManualResetEventSlim pipeHeld = new(false);

        /// <summary>Fills the current helper's pipe with a write that does not finish until <see cref="FreePipeAsync"/>.</summary>
        public Task HoldPipeAsync()
        {
            pipeFree.Reset();
            var holder = Helper.Current!;
            _ = Task.Run(() => holder.CallAsync("ui.hold", null, CancellationToken.None));
            Check(pipeHeld.Wait(TimeSpan.FromSeconds(2)));
            return Task.CompletedTask;
        }

        /// <summary>Lets the held write finish, and waits for a typing call queued behind it to be written.</summary>
        public Task FreePipeAsync()
        {
            int before;
            lock (Sent) before = Sent.Count;
            pipeFree.Set();
            for (var waited = 0; waited < 100; waited++)
            {
                lock (Sent) if (Sent.Count > before) break;
                Thread.Sleep(10);
            }
            return Task.CompletedTask;
        }

        protected HelperConnection NewHelper()
        {
            var index = helpers.Count + 1;
            var process = new FakeHelperProcess((method, _, _) => method == "ui.typing" && Calls == TypingCalls.Refused
                ? throw new InvalidOperationException("refused")
                : Task.FromResult<object?>(method switch
                {
                    "ui.sendText" => new { id = "m" + index },
                    _ => new { },
                }));
            process.Heard += (method, parameters) =>
            {
                if (method == "ui.hold")
                {
                    pipeHeld.Set();
                    pipeFree.Wait();
                    return;
                }
                if (method != "ui.typing") return;
                var chat = parameters.GetProperty("chatId").GetString();
                var what = parameters.TryGetProperty("typing", out var typing) ? (typing.GetBoolean() ? "start" : "stop")
                    : $"start until={(parameters.GetProperty("expiresAt").GetDateTimeOffset() - Clock.Start).TotalSeconds:0.000}";
                lock (Sent) Sent.Add($"{Clock.Seconds:0.000} h{index} {chat} {what}");
                // The frame is said, and then the pipe breaks under it: the connection closes and calls nothing more.
                if (Calls == TypingCalls.WriteFails) throw new IOException("synthetic");
            };
            var connection = HelperConnection.Over(process, "typing-helper");
            helpers.Add(connection);
            processes[connection] = process;
            return connection;
        }

        public virtual async ValueTask DisposeAsync()
        {
            pipeFree.Set();
            foreach (var helper in helpers) await helper.DisposeAsync();
            try { Directory.Delete(Root, true); } catch (IOException) { }
        }
    }

    private sealed class InstagramService : Service
    {
        private readonly InstagramBackend backend;
        private readonly InstagramIdentity identity = new(Account);

        public InstagramService()
        {
            backend = new(Protector, new Present(), new MessageLink.Storage.InstagramSessionStore(Root, Protector));
            backend.Typing.Clock = Clock;
        }

        protected override async Task PrepareAsync()
        {
            InstagramChat[] listed =
            [
                new InstagramChat("t1", "Ann", [new("456", "Ann"), new("100", "Me", true)], null, 1_700_000_000_000, false, false, false, false, "inbox"),
                new InstagramChat("t2", "Bo", [new("789", "Bo"), new("100", "Me", true)], null, 1_700_000_000_000, false, false, false, false, "inbox"),
            ];
            backend.Helper.Launcher = new FakeHelper((method, _, _) => Task.FromResult<object?>(method switch
            {
                "hello" => new { protocol = 2 },
                "session" => new { accountKey = Account, seqID = 1 },
                "ui.chats" => listed,
                _ => new { },
            }));
            await backend.ConnectAsync(new() { ["ds_user_id"] = "100", ["sessionid"] = "synthetic" });
            Check(backend.IsConnected);
            await CloseAsync();
            // Nothing reconnects by itself here: a helper whose pipe broke stays gone.
            backend.Helper.MayStart = () => false;
        }

        public override ITypingService Typing => backend;
        protected override TypingChannel Channel => backend.Typing;
        protected override string Native(string chat) => identity.NativeChat(chat);
        public override string Known => "456";
        public override string Stranger => "999";
        public override string Chat(string name) => identity.Chat(name == "A" ? "t1" : "t2");
        public override void Note(string chat) => backend.NoteComposerActivity(chat);
        public override Task SendAsync(string chat) => backend.SendTextAsync(chat, "synthetic");

        public override void Report(HelperConnection from, string chat, string person, bool typing)
        {
            var data = new { chatId = identity.NativeChat(chat), sender = person, typing };
            if (Emitted(from, data)) return;
            // A helper let go is read no more, so its late report is handed to the backend as its dispatch would.
            using var report = JsonDocument.Parse(JsonSerializer.Serialize(data));
            typeof(InstagramBackend).GetMethod("ReceiveTyping", Private)!.Invoke(backend, [from, report.RootElement]);
        }

        public override Task ConnectAsync()
        {
            var helper = NewHelper();
            backend.Adopt(helper);
            Check(backend.Helper.MarkReady(helper) && backend.IsConnected);
            return Task.CompletedTask;
        }

        protected override HelperSlot Helper => backend.Helper;

        // As a connect, a sign-out and a quit let the helper go.
        public override Task CloseAsync() => (Task)typeof(InstagramBackend).GetMethod("CloseCoreAsync", Private)!.Invoke(backend, null)!;

        public override async ValueTask DisposeAsync()
        {
            backend.Dispose();
            await base.DisposeAsync();
        }
    }

    private sealed class MessengerService : Service
    {
        private readonly MessengerBackend backend;
        private Action? beforeReset;

        /// <summary>Runs once, when the helper next changes, before the typing channel hears of it.</summary>
        public Action? BeforeReset { set => beforeReset = value; }

        public MessengerService()
        {
            backend = new(Protector, new ProviderAccountSlot(null, Root));
            // Ahead of the typing channel's own, so it runs before the channel hears the change.
            backend.Helper.Changed += _ => Interlocked.Exchange(ref beforeReset, null)?.Invoke();
            backend.Typing.Clock = Clock;
        }

        protected override async Task PrepareAsync()
        {
            var at = Clock.Start;
            MessengerChat[] listed =
            [
                new MessengerChat("100", "Ann", [new("456", "Ann", false, "456"), new("1", "Me", true, "1")], "", at, false, false),
                new MessengerChat("200", "Bo", [new("789", "Bo", false, "789"), new("1", "Me", true, "1")], "", at, false, false),
            ];
            backend.Helper.Launcher = new FakeHelper((method, _, _) => Task.FromResult<object?>(method switch
            {
                "hello" => new { protocol = 4 },
                "session" => new { cookies = new { c_user = "1", xs = "synthetic" } },
                "ui.chats" => listed,
                _ => new { },
            }));
            await backend.ConnectAsync(new() { ["c_user"] = "1", ["xs"] = "synthetic" });
            Check(backend.IsConnected);
            await CloseAsync();
            // Nothing reconnects by itself here: a helper whose pipe broke stays gone.
            backend.Helper.MayStart = () => false;
        }

        public override ITypingService Typing => backend;
        protected override TypingChannel Channel => backend.Typing;
        protected override string Native(string chat) => MessengerModels.Native(chat);
        public override string Known => "456";
        public override string Stranger => "999";
        public override string Chat(string name) => name == "A" ? "messenger:100" : "messenger:200";
        public override void Note(string chat) => backend.NoteComposerActivity(chat);
        public override Task SendAsync(string chat) => backend.SendTextAsync(chat, "synthetic");

        public override void Report(HelperConnection from, string chat, string person, bool typing)
        {
            var data = new { chatId = MessengerModels.Native(chat), sender = person, typing };
            if (Emitted(from, data)) return;
            // A helper let go is read no more, so its late report is handed to the backend as its dispatch would.
            using var report = JsonDocument.Parse(JsonSerializer.Serialize(data));
            typeof(MessengerBackend).GetMethod("ReceiveTyping", Private)!.Invoke(backend, [from, report.RootElement]);
        }

        public override Task ConnectAsync()
        {
            var helper = NewHelper();
            backend.Adopt(helper);
            Check(backend.Helper.MarkReady(helper) && backend.IsConnected);
            return Task.CompletedTask;
        }

        protected override HelperSlot Helper => backend.Helper;

        // As a connect and a sign-out let the helper go.
        public override Task CloseAsync() => (Task)typeof(MessengerBackend).GetMethod("CloseAsync", Private)!.Invoke(backend, null)!;

        public override async ValueTask DisposeAsync()
        {
            backend.Dispose();
            await base.DisposeAsync();
        }
    }

    private sealed class GoogleService : Service
    {
        // A Google Messages account with nothing real behind it, whose saved pairing its connect reads.
        private readonly GoogleAccountRig rig = new(firstAccount: true);
        private GoogleMessagesBackend backend => rig.Google;

        public GoogleService() => backend.Typing.Clock = Clock;

        protected override async Task PrepareAsync()
        {
            GoogleChat[] listed =
            [
                new GoogleChat("42", "Ann", [new("p1", "Ann", false, "n1"), new("me", "Me", true, "n0")], "", Clock.Start, false, false),
                new GoogleChat("43", "Bo", [new("p2", "Bo", false, "n2"), new("me", "Me", true, "n0")], "", Clock.Start, false, false),
            ];
            await rig.SaveSessionAsync();
            // The inbox holds both conversations; the archive and spam folders hold none.
            rig.Answer("ui.chatList", parameters => Task.FromResult<object?>(parameters.TryGetProperty("folder", out _) ? Array.Empty<GoogleChat>() : listed));
            await backend.GetChatsAsync();
            Check(backend.Helper.IsReady);
            if (backend.Helper.Release() is { } connected) await connected.DisposeAsync();
        }

        public override ITypingService Typing => backend;
        public override string Known => "p1";
        public override string Stranger => "p9";
        public override string Chat(string name) => name == "A" ? "google-direct:42" : "google-direct:43";
        public override void Note(string chat) => backend.NoteComposerActivity(chat);
        public override Task SendAsync(string chat) => throw new NotSupportedException();

        // Google's reports carry their own end, which the phone sets; ten seconds here, under the fifteen it is held to.
        public override void Report(HelperConnection from, string chat, string person, bool typing) => Report(from, chat, person, typing, Clock.GetUtcNow().AddSeconds(10));

        public void Report(string chat, string person, bool typing, DateTimeOffset until) => Report(Helper.Current!, chat, person, typing, until);

        public void Report(HelperConnection from, string chat, string person, bool typing, DateTimeOffset until)
        {
            using var report = JsonDocument.Parse(JsonSerializer.Serialize(new { chatId = chat["google-direct:".Length..], userId = person, active = typing, expiresAt = until }));
            // Straight into Receive, where its connect's events would hand it: the check puts its helpers in place without
            // those events, which Google's connect makes inline.
            typeof(GoogleMessagesBackend).GetMethod("Receive", Private)!.Invoke(backend, [from, "typing", report.RootElement]);
        }

        public override Task ConnectAsync()
        {
            var helper = NewHelper();
            backend.Helper.Adopt(helper, default);
            Check(backend.Helper.MarkReady(helper));
            return Task.CompletedTask;
        }

        protected override HelperSlot Helper => backend.Helper;

        /// <summary>The realtime loop's handling of a failure on the connection the first helper served.</summary>
        public Task FirstConnectionLostAsync()
        {
            typeof(GoogleMessagesBackend).GetMethod("ConnectionLost", Private)!.Invoke(backend, [FirstHelper]);
            return Task.CompletedTask;
        }

        // As its connect lets the last helper go before starting the next.
        public override Task CloseAsync()
        {
            backend.Helper.Release();
            return Task.CompletedTask;
        }

        public override async ValueTask DisposeAsync()
        {
            backend.Dispose();
            await rig.DisposeAsync();
            await base.DisposeAsync();
        }
    }

    private enum TypingCalls { Answered, Refused, WriteFails }

    private sealed class Present : IAppPresence
    {
        bool IAppPresence.Present => true;
        public event Action<bool>? Changed { add { } remove { } }
    }

    // Time moves only when the check moves it. A timer fires at its own moment, in order, on the thread that moved the
    // clock, so whatever it wakes runs before the clock moves on. Not ManualClock, which moves to the end of an Advance
    // before firing what came due and fires a periodic timer once per Advance: the typing channel's checks need each
    // timer at its own moment, and a hook inside a read.
    internal sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<Timer> timers = [];
        private DateTimeOffset now = start;
        private long made;

        public DateTimeOffset Start { get; } = start;
        private Action? onNextRead;
        public double Seconds => (Read() - Start).TotalSeconds;

        /// <summary>Runs once, inside the next read of the time by the code under check, before it gets its answer.</summary>
        public Action? OnNextRead { set => onNextRead = value; }

        private int steppedReads;
        private TimeSpan readStep;

        /// <summary>The next <paramref name="count"/> reads each move the time on by <paramref name="step"/> once read, as
        /// a real clock does between two reads, without firing any timer.</summary>
        public void StepNextReads(int count, TimeSpan step)
        {
            lock (gate) (steppedReads, readStep) = (count, step);
        }

        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Exchange(ref onNextRead, null)?.Invoke();
            lock (gate)
            {
                var read = now;
                if (steppedReads > 0) { steppedReads--; now += readStep; }
                return read;
            }
        }

        private DateTimeOffset Read() { lock (gate) return now; }
        public override long GetTimestamp() => GetUtcNow().UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public void AdvanceTo(int milliseconds)
        {
            var target = Start.AddMilliseconds(milliseconds);
            while (true)
            {
                Timer? next;
                lock (gate)
                {
                    if (target < now) throw new InvalidOperationException("The clock only moves forward.");
                    next = timers.Where(timer => timer.Due <= target).OrderBy(timer => timer.Due).ThenBy(timer => timer.Order).FirstOrDefault();
                    if (next is null) { now = target; return; }
                    now = next.Due;
                    if (next.Period is { } period) next.Due += period;
                    else timers.Remove(next);
                }
                next.Fire();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state, Interlocked.Increment(ref made));
            timer.Change(dueTime, period);
            return timer;
        }

        private sealed class Timer(Clock clock, TimerCallback callback, object? state, long order) : ITimer
        {
            public DateTimeOffset Due { get; set; }
            public TimeSpan? Period { get; private set; }
            public long Order => order;
            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock.gate)
                {
                    clock.timers.Remove(this);
                    if (dueTime == Timeout.InfiniteTimeSpan) return true;
                    Due = clock.now + dueTime;
                    Period = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero ? null : period;
                    clock.timers.Add(this);
                }
                return true;
            }

            public void Dispose() { lock (clock.gate) clock.timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    // What each scenario gave before the typing loops moved into one channel.
    private static readonly Dictionary<(string Kind, string Scenario), string[]> Expected = new()
    {
        // Not recorded: what the old code did, worked out from it. Instagram cleared every pending stop when any helper
        // was let go (ForgetTyping), so the second helper's going took the stop the first one owed; Messenger dropped
        // it at the third helper's start. Either way the third helper's start gets its own stop.
        {
            ("instagram", "out stop owed on a helper already gone"),
            [
                "4.000 h3 t1 start",
                "9.000 h3 t1 stop",
            ]
        },
        {
            ("messenger", "out stop owed on a helper already gone"),
            [
                "4.000 h3 100 start",
                "9.000 h3 100 stop",
            ]
        },
        // Not recorded either: the channel's own rule that only the helper in place sends typing or is heard, so a late
        // start, a late send's stop and a late report on a helper that went do nothing.
        {
            ("instagram", "out late start on the last helper"),
            [
                "0.000 h1 t1 start",
                "2.000 h2 t1 start",
                "7.000 h2 t1 stop",
            ]
        },
        {
            ("messenger", "out late start on the last helper"),
            [
                "0.000 h1 100 start",
                "2.000 h2 100 start",
                "7.000 h2 100 stop",
            ]
        },
        {
            ("instagram", "out message sent on a helper let go"),
            [
                "0.000 h1 t1 start",
            ]
        },
        {
            ("messenger", "out message sent on a helper let go"),
            [
                "0.000 h1 100 start",
            ]
        },
        {
            ("instagram", "in report from a helper let go"),
            [
                "2.100 w1 instagram:acct:chat:dDE [instagram:acct:user:999:Someone@8.000]",
            ]
        },
        {
            ("messenger", "in report from a helper let go"),
            [
                "2.100 w1 messenger:100 [fb:999:Someone@8.000]",
            ]
        },
        {
            ("google", "in report from a helper let go"),
            [
                "2.100 w1 google-direct:42 [p9:Someone@12.000]",
            ]
        },
        // Recorded from the backends before the channel too, after it had first shipped: odd as some are (a stop with
        // no start before it when the pipe was busy), they are what each service did. One changed since: Instagram's
        // start on the new helper after a start made as its helper was replaced gets its own stop, as Messenger's did
        // (#31), where Instagram used to lose it.
        {
            ("instagram", "out two clients"),
            [
                "0.000 h1 t1 start",
                "1.000 h1 t1 start",
                "8.000 h1 t1 stop",
            ]
        },
        {
            ("instagram", "out cancelled"),
            [
                "0.000 h1 t1 start",
                "2.000 h1 t1 stop",
            ]
        },
        {
            ("instagram", "out replaced inside a start"),
            [
                "5.000 h2 t1 start",
                "10.000 h2 t1 stop",
            ]
        },
        {
            ("instagram", "out typing call refused"),
            [
                "0.000 h1 t1 start",
                "8.000 h1 t1 stop",
            ]
        },
        {
            ("instagram", "out typing write fails"),
            [
                "0.000 h1 t1 start",
            ]
        },
        {
            ("instagram", "out pipe busy"),
            [
                "9.000 h1 t1 stop",
            ]
        },
        {
            ("instagram", "in replaced between ticks"),
            [
                "0.300 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@6.000]",
                "2.100 w1 instagram:acct:chat:dDE []",
            ]
        },
        {
            ("instagram", "in replaced with nobody watching"),
            [
                "2.300 w1 instagram:acct:chat:dDE []",
            ]
        },
        {
            ("messenger", "out two clients"),
            [
                "0.000 h1 100 start",
                "1.000 h1 100 start",
                "8.000 h1 100 stop",
            ]
        },
        {
            ("messenger", "out cancelled"),
            [
                "0.000 h1 100 start",
                "2.000 h1 100 stop",
            ]
        },
        {
            ("messenger", "out replaced inside a start"),
            [
                "5.000 h2 100 start",
                "10.000 h2 100 stop",
            ]
        },
        {
            ("messenger", "out typing call refused"),
            [
                "0.000 h1 100 start",
                "8.000 h1 100 stop",
            ]
        },
        {
            ("messenger", "out typing write fails"),
            [
                "0.000 h1 100 start",
            ]
        },
        {
            ("messenger", "out pipe busy"),
            [
                "9.000 h1 100 stop",
            ]
        },
        {
            ("messenger", "out start before the change is told"),
            [
                "0.000 h1 100 start",
                "2.000 h2 100 start",
                "7.000 h2 100 stop",
            ]
        },
        {
            ("messenger", "in replaced between ticks"),
            [
                "0.300 w1 messenger:100 [fb:456:Ann@6.000]",
                "6.000 w1 messenger:100 []",
            ]
        },
        {
            ("messenger", "in replaced with nobody watching"),
            [
                "2.300 w1 messenger:100 [fb:456:Ann@6.000]",
                "6.200 w1 messenger:100 []",
            ]
        },
        {
            ("google", "out two clients"),
            [
                "0.000 h1 42 start until=3.000",
                "1.000 h1 42 start until=4.000",
            ]
        },
        {
            ("google", "out cancelled"),
            [
            ]
        },
        {
            ("google", "out replaced inside a start"),
            [
                "0.000 h1 42 start until=3.000",
                "5.000 h2 42 start until=8.000",
            ]
        },
        // Changed by #29: a connect forgets what the helper it lets go reported, so Ann, reported before the reconnect,
        // no longer shows after it until her report runs out.
        {
            ("google", "in replaced between ticks"),
            [
                "0.300 w1 google-direct:42 [p1:Ann@10.000]",
                "2.100 w1 google-direct:42 []",
            ]
        },
        {
            ("google", "in replaced with nobody watching"),
            [
                "2.300 w1 google-direct:42 []",
            ]
        },
        // The one expectation whose baseline is not 6eaa1c28b: that commit, which let the checks replace the clock, also
        // moved Google's read of the time to once a tick. This is Google as it ran before it (849b4dbcc), reading the
        // time for each conversation, recorded on 6eaa1c28b with that read put back.
        {
            ("google", "in read per conversation"),
            [
                "0.300 w1 google-direct:42 [p1:Ann@10.000]",
                "0.300 w1 google-direct:43 [p9:Someone@0.601]",
                "0.602 w1 google-direct:43 []",
            ]
        },
        {
            ("instagram", "out one key"),
            [
                "0.000 h1 t1 start",
                "5.000 h1 t1 stop",
            ]
        },
        {
            ("instagram", "out thirty seconds"),
            [
                "0.000 h1 t1 start",
                "5.000 h1 t1 start",
                "10.000 h1 t1 start",
                "15.000 h1 t1 start",
                "20.000 h1 t1 start",
                "25.000 h1 t1 start",
                "30.000 h1 t1 start",
                "35.000 h1 t1 stop",
            ]
        },
        {
            ("instagram", "out pause 3 s"),
            [
                "0.000 h1 t1 start",
                "5.000 h1 t1 start",
                "12.000 h1 t1 stop",
            ]
        },
        {
            ("instagram", "out pause 7 s"),
            [
                "0.000 h1 t1 start",
                "7.000 h1 t1 stop",
                "9.000 h1 t1 start",
                "16.000 h1 t1 stop",
            ]
        },
        {
            ("instagram", "out send"),
            [
                "0.000 h1 t1 start",
                "3.500 h1 t1 stop",
            ]
        },
        {
            ("instagram", "out switch"),
            [
                "0.000 h1 t1 start",
                "3.250 h1 t2 start",
                "8.000 h1 t1 stop",
                "10.250 h1 t2 stop",
            ]
        },
        {
            ("instagram", "out helper replaced"),
            [
                "0.000 h1 t1 start",
                "5.000 h2 t1 start",
                "13.000 h2 t1 stop",
            ]
        },
        {
            ("instagram", "out window closed"),
            [
                "0.000 h1 t1 start",
                "8.000 h1 t1 stop",
            ]
        },
        {
            ("instagram", "out account closed"),
            [
                "0.000 h1 t1 start",
            ]
        },
        {
            ("instagram", "out another device"),
            [
                "0.000 h1 t1 start",
                "2.000 h2 t1 start",
                "8.500 h2 t1 stop",
            ]
        },
        {
            ("instagram", "in reports"),
            [
                "0.300 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@6.000]",
                "0.600 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@6.000,instagram:acct:user:999:Someone@6.500]",
                "1.300 w2 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@6.000,instagram:acct:user:999:Someone@6.500]",
                "2.100 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@8.000,instagram:acct:user:999:Someone@6.500]",
                "2.200 w2 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@8.000,instagram:acct:user:999:Someone@6.500]",
                "3.100 w2 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@8.000]",
                "3.300 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@8.000]",
                "4.200 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@10.000]",
                "4.300 w2 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@10.000]",
                "5.100 w1 instagram:acct:chat:dDI []",
                "10.000 w2 instagram:acct:chat:dDE []",
                "10.200 w1 instagram:acct:chat:dDE []",
            ]
        },
        {
            ("instagram", "in group order"),
            [
                "0.300 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@6.100,instagram:acct:user:999:Someone@6.000]",
                "1.200 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@6.100,instagram:acct:user:999:Someone@7.000]",
                "6.300 w1 instagram:acct:chat:dDE [instagram:acct:user:999:Someone@7.000]",
                "7.200 w1 instagram:acct:chat:dDE []",
            ]
        },
        {
            ("instagram", "in helper replaced"),
            [
                "0.300 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@6.000]",
                "1.200 w1 instagram:acct:chat:dDI [instagram:acct:user:999:Someone@7.000]",
                "2.100 w1 instagram:acct:chat:dDE []",
                "2.100 w1 instagram:acct:chat:dDI []",
                "4.200 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@10.000]",
                "10.200 w1 instagram:acct:chat:dDE []",
            ]
        },
        {
            ("instagram", "in left from the last helper"),
            [
                "0.300 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@6.000]",
                "2.100 w1 instagram:acct:chat:dDE []",
                "3.300 w1 instagram:acct:chat:dDE [instagram:acct:user:999:Someone@9.000]",
                "9.000 w1 instagram:acct:chat:dDE []",
            ]
        },
        {
            ("instagram", "in helper down"),
            [
                "0.300 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@6.000]",
                "1.200 w1 instagram:acct:chat:dDE []",
            ]
        },
        {
            ("messenger", "out one key"),
            [
                "0.000 h1 100 start",
                "5.000 h1 100 stop",
            ]
        },
        {
            ("messenger", "out thirty seconds"),
            [
                "0.000 h1 100 start",
                "5.000 h1 100 start",
                "10.000 h1 100 start",
                "15.000 h1 100 start",
                "20.000 h1 100 start",
                "25.000 h1 100 start",
                "30.000 h1 100 start",
                "35.000 h1 100 stop",
            ]
        },
        {
            ("messenger", "out pause 3 s"),
            [
                "0.000 h1 100 start",
                "5.000 h1 100 start",
                "12.000 h1 100 stop",
            ]
        },
        {
            ("messenger", "out pause 7 s"),
            [
                "0.000 h1 100 start",
                "7.000 h1 100 stop",
                "9.000 h1 100 start",
                "16.000 h1 100 stop",
            ]
        },
        {
            ("messenger", "out send"),
            [
                "0.000 h1 100 start",
                "8.000 h1 100 stop",
            ]
        },
        {
            ("messenger", "out switch"),
            [
                "0.000 h1 100 start",
                "3.250 h1 200 start",
                "8.000 h1 100 stop",
                "10.250 h1 200 stop",
            ]
        },
        {
            ("messenger", "out helper replaced"),
            [
                "0.000 h1 100 start",
                "5.000 h2 100 start",
                "13.000 h2 100 stop",
            ]
        },
        {
            ("messenger", "out window closed"),
            [
                "0.000 h1 100 start",
                "8.000 h1 100 stop",
            ]
        },
        {
            ("messenger", "out account closed"),
            [
                "0.000 h1 100 start",
            ]
        },
        {
            ("messenger", "out another device"),
            [
                "0.000 h1 100 start",
                "2.000 h2 100 start",
                "8.500 h2 100 stop",
            ]
        },
        {
            ("messenger", "in reports"),
            [
                "0.300 w1 messenger:100 [fb:456:Ann@6.000]",
                "0.600 w1 messenger:100 [fb:456:Ann@6.000,fb:999:Someone@6.500]",
                "1.300 w2 messenger:100 [fb:456:Ann@6.000,fb:999:Someone@6.500]",
                "2.100 w1 messenger:100 [fb:456:Ann@8.000,fb:999:Someone@6.500]",
                "2.200 w2 messenger:100 [fb:456:Ann@8.000,fb:999:Someone@6.500]",
                "3.100 w2 messenger:100 [fb:456:Ann@8.000]",
                "3.300 w1 messenger:100 [fb:456:Ann@8.000]",
                "4.200 w1 messenger:100 [fb:456:Ann@10.000]",
                "4.300 w2 messenger:100 [fb:456:Ann@10.000]",
                "5.100 w1 messenger:200 []",
                "10.000 w2 messenger:100 []",
                "10.200 w1 messenger:100 []",
            ]
        },
        // The one change: two people typing at once in a Messenger group are listed by id, as Instagram and Google
        // Messages list them, where Messenger's own map listed them in the order it first heard them (999, then 456).
        {
            ("messenger", "in group order"),
            [
                "0.300 w1 messenger:100 [fb:456:Ann@6.100,fb:999:Someone@6.000]",
                "1.200 w1 messenger:100 [fb:456:Ann@6.100,fb:999:Someone@7.000]",
                "6.300 w1 messenger:100 [fb:999:Someone@7.000]",
                "7.200 w1 messenger:100 []",
            ]
        },
        {
            ("messenger", "in helper replaced"),
            [
                "0.300 w1 messenger:100 [fb:456:Ann@6.000]",
                "1.200 w1 messenger:200 [fb:999:Someone@7.000]",
                "2.100 w1 messenger:100 []",
                "2.100 w1 messenger:200 []",
                "4.200 w1 messenger:100 [fb:456:Ann@10.000]",
                "10.200 w1 messenger:100 []",
            ]
        },
        {
            ("messenger", "in left from the last helper"),
            [
                "0.300 w1 messenger:100 [fb:456:Ann@6.000]",
                "2.100 w1 messenger:100 []",
                "3.300 w1 messenger:100 [fb:999:Someone@9.000]",
                "9.000 w1 messenger:100 []",
            ]
        },
        // Messenger hears typing while it has a helper at all, where Instagram and Google Messages hear it only while
        // connected: a helper that stops taking calls for a moment leaves Ann showing until her report runs out.
        {
            ("messenger", "in helper down"),
            [
                "0.300 w1 messenger:100 [fb:456:Ann@6.000]",
                "6.000 w1 messenger:100 []",
            ]
        },
        {
            ("google", "out one key"),
            [
                "0.000 h1 42 start until=3.000",
            ]
        },
        {
            ("google", "out thirty seconds"),
            [
                "0.000 h1 42 start until=3.000",
                "5.000 h1 42 start until=8.000",
                "10.000 h1 42 start until=13.000",
                "15.000 h1 42 start until=18.000",
                "20.000 h1 42 start until=23.000",
                "25.000 h1 42 start until=28.000",
                "30.000 h1 42 start until=33.000",
            ]
        },
        {
            ("google", "out pause 3 s"),
            [
                "0.000 h1 42 start until=3.000",
                "5.000 h1 42 start until=8.000",
            ]
        },
        {
            ("google", "out pause 7 s"),
            [
                "0.000 h1 42 start until=3.000",
                "9.000 h1 42 start until=12.000",
            ]
        },
        {
            ("google", "out switch"),
            [
                "0.000 h1 42 start until=3.000",
                "3.250 h1 43 start until=6.250",
            ]
        },
        {
            ("google", "out helper replaced"),
            [
                "0.000 h1 42 start until=3.000",
                "5.000 h2 42 start until=8.000",
            ]
        },
        {
            ("google", "out window closed"),
            [
                "0.000 h1 42 start until=3.000",
            ]
        },
        {
            ("google", "out account closed"),
            [
                "0.000 h1 42 start until=3.000",
            ]
        },
        {
            ("google", "out another device"),
            [
                "0.000 h1 42 start until=3.000",
                "2.000 h2 42 start until=5.000",
            ]
        },
        {
            ("google", "in reports"),
            [
                "0.300 w1 google-direct:42 [p1:Ann@10.000]",
                "0.600 w1 google-direct:42 [p1:Ann@10.000,p9:Someone@10.500]",
                "1.300 w2 google-direct:42 [p1:Ann@10.000,p9:Someone@10.500]",
                "2.100 w1 google-direct:42 [p1:Ann@12.000,p9:Someone@10.500]",
                "2.200 w2 google-direct:42 [p1:Ann@12.000,p9:Someone@10.500]",
                "3.100 w2 google-direct:42 [p1:Ann@12.000]",
                "3.300 w1 google-direct:42 [p1:Ann@12.000]",
                "4.200 w1 google-direct:42 [p1:Ann@14.000]",
                "4.300 w2 google-direct:42 [p1:Ann@14.000]",
                "5.100 w1 google-direct:43 []",
            ]
        },
        {
            ("google", "in group order"),
            [
                "0.300 w1 google-direct:42 [p1:Ann@10.100,p9:Someone@10.000]",
                "1.200 w1 google-direct:42 [p1:Ann@10.100,p9:Someone@11.000]",
            ]
        },
        {
            ("google", "in helper replaced"),
            [
                "0.300 w1 google-direct:42 [p1:Ann@10.000]",
                "1.200 w1 google-direct:43 [p9:Someone@11.000]",
                "2.100 w1 google-direct:42 []",
                "2.100 w1 google-direct:43 []",
                "4.200 w1 google-direct:42 [p1:Ann@14.000]",
            ]
        },
        // Changed by #29: Google forgot others' typing only where it marks its connection down, so Ann, reported on the
        // last helper and not yet run out, came back with the next report there. A connect now forgets her with that helper.
        {
            ("google", "in left from the last helper"),
            [
                "0.300 w1 google-direct:42 [p1:Ann@10.000]",
                "2.100 w1 google-direct:42 []",
                "3.300 w1 google-direct:42 [p9:Someone@13.000]",
            ]
        },
        {
            ("google", "in helper down"),
            [
                "0.300 w1 google-direct:42 [p1:Ann@10.000]",
                "1.200 w1 google-direct:42 []",
            ]
        },
        {
            ("google", "in old connection lost after a reconnect"),
            [
                "0.300 w1 google-direct:42 [p1:Ann@10.000]",
                "1.200 w1 google-direct:42 []",
                "2.100 w1 google-direct:42 [p9:Someone@12.000]",
            ]
        },
        {
            ("google", "in self"),
            [
                "0.300 w1 google-direct:42 []",
            ]
        },
    };

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Typing channel assertion failed at line {line}" + (what is null ? "" : ": " + what));
    }
}
