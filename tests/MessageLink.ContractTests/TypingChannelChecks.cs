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
                await using var service = Service.Of(kind);
                await service.ConnectAsync();
                await RunAsync(service.Clock, build(service), end);
                Expect(kind, "out " + name, service.Sent);
            }
            Console.WriteLine($"PASS {Title(kind)} typing goes out at the moments it did: one key, thirty seconds, pauses, a send, another conversation, a new helper and a close");
            foreach (var (name, build, end) in Incoming(kind))
            {
                await using var service = Service.Of(kind);
                await service.ConnectAsync();
                using var stop = new CancellationTokenSource();
                List<string> seen = [];
                await RunAsync(service.Clock, build(service, seen, stop.Token), end);
                stop.Cancel();
                Expect(kind, "in " + name, seen);
            }
            Console.WriteLine($"PASS {Title(kind)} typing from others reaches every watching window, and ends, at the moments it did");
        }
    }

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
        // The helper stops taking calls for a moment and is ready again, still the same one.
        yield return ("helper down", (s, seen, stop) =>
        [
            (0, Watch(s, "w1", seen, stop)),
            (0, Report(s, "A", s.Known, true)), (1_000, s.DownAsync), (2_000, s.UpAsync),
        ], 8_000);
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
        public static Service Of(string kind) => kind switch
        {
            "instagram" => new InstagramService(),
            "messenger" => new MessengerService(),
            _ => new GoogleService(),
        };

        public Clock Clock { get; } = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        public List<string> Sent { get; } = [];
        protected string Root { get; } = Path.Combine(HarnessIsolation.DataRoot, "typing-" + Guid.NewGuid().ToString("N"));
        protected TestKit.XorProtector Protector { get; } = new();
        private readonly List<HelperConnection> helpers = [];

        protected Service() => Directory.CreateDirectory(Root);

        public abstract ITypingService Typing { get; }
        /// <summary>The people who type to this account: one the conversation names, one it does not.</summary>
        public abstract string Known { get; }
        public abstract string Stranger { get; }
        public abstract string Chat(string name);
        public abstract void Note(string chat);
        public abstract Task SendAsync(string chat);
        public abstract void Report(string chat, string person, bool typing);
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

        public async Task WatchAsync(string name, List<string> seen, CancellationToken stop)
        {
            try
            {
                await foreach (var update in Typing.WatchAsync(stop))
                    lock (seen) seen.Add($"{Clock.Seconds:0.000} {name} {update.ChatId} [{string.Join(",", update.Participants.Select(p => $"{p.UserId}:{p.DisplayName}@{(p.ExpiresAt - Clock.Start).TotalSeconds:0.000}"))}]".Replace(Account, "acct", StringComparison.Ordinal));
            }
            catch (OperationCanceledException) { }
        }

        protected HelperConnection NewHelper()
        {
            var index = helpers.Count + 1;
            var process = new FakeHelperProcess((method, _, _) => Task.FromResult<object?>(method switch
            {
                "ui.sendText" => new { id = "m" + index },
                _ => new { },
            }));
            process.Heard += (method, parameters) =>
            {
                if (method != "ui.typing") return;
                var chat = parameters.GetProperty("chatId").GetString();
                var what = parameters.TryGetProperty("typing", out var typing) ? (typing.GetBoolean() ? "start" : "stop")
                    : $"start until={(parameters.GetProperty("expiresAt").GetDateTimeOffset() - Clock.Start).TotalSeconds:0.000}";
                lock (Sent) Sent.Add($"{Clock.Seconds:0.000} h{index} {chat} {what}");
            };
            var connection = HelperConnection.Over(process, "typing-helper");
            helpers.Add(connection);
            return connection;
        }

        public virtual async ValueTask DisposeAsync()
        {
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
            typeof(InstagramBackend).GetField("identity", Private)!.SetValue(backend, identity);
            typeof(InstagramBackend).GetField("chats", Private)!.SetValue(backend, new[]
            {
                new InstagramChat("t1", "Ann", [new("456", "Ann"), new("100", "Me", true)], null, 1_700_000_000_000, false, false, false, false, "inbox"),
                new InstagramChat("t2", "Bo", [new("789", "Bo"), new("100", "Me", true)], null, 1_700_000_000_000, false, false, false, false, "inbox"),
            });
        }

        public override ITypingService Typing => backend;
        public override string Known => "456";
        public override string Stranger => "999";
        public override string Chat(string name) => identity.Chat(name == "A" ? "t1" : "t2");
        public override void Note(string chat) => backend.NoteComposerActivity(chat);
        public override Task SendAsync(string chat) => backend.SendTextAsync(chat, "synthetic");

        public override void Report(string chat, string person, bool typing)
        {
            using var report = JsonDocument.Parse(JsonSerializer.Serialize(new { chatId = identity.NativeChat(chat), sender = person, typing }));
            typeof(InstagramBackend).GetMethod("ReceiveTyping", Private)!.Invoke(backend, [report.RootElement]);
        }

        public override Task ConnectAsync()
        {
            var helper = NewHelper();
            backend.Helper.Adopt(helper, default);
            Check(backend.Helper.MarkReady(helper) && backend.IsConnected);
            return Task.CompletedTask;
        }

        // As a connect, a sign-out and a quit let the helper go.
        protected override HelperSlot Helper => backend.Helper;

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

        public MessengerService()
        {
            backend = new(Protector, new ProviderAccountSlot(null, Root));
            backend.Typing.Clock = Clock;
            var at = Clock.Start;
            typeof(MessengerBackend).GetField("chats", Private)!.SetValue(backend, new[]
            {
                new MessengerChat("100", "Ann", [new("456", "Ann", false, "456"), new("1", "Me", true, "1")], "", at, false, false),
                new MessengerChat("200", "Bo", [new("789", "Bo", false, "789"), new("1", "Me", true, "1")], "", at, false, false),
            });
        }

        public override ITypingService Typing => backend;
        public override string Known => "456";
        public override string Stranger => "999";
        public override string Chat(string name) => name == "A" ? "messenger:100" : "messenger:200";
        public override void Note(string chat) => backend.NoteComposerActivity(chat);
        public override Task SendAsync(string chat) => backend.SendTextAsync(chat, "synthetic");

        public override void Report(string chat, string person, bool typing)
        {
            using var report = JsonDocument.Parse(JsonSerializer.Serialize(new { chatId = MessengerModels.Native(chat), sender = person, typing }));
            backend.OnHelperEvent("typing", report.RootElement);
        }

        public override Task ConnectAsync()
        {
            var helper = NewHelper();
            backend.Adopt(helper);
            Check(backend.Helper.MarkReady(helper) && backend.IsConnected);
            return Task.CompletedTask;
        }

        // As a connect and a sign-out let the helper go.
        protected override HelperSlot Helper => backend.Helper;

        public override Task CloseAsync() => (Task)typeof(MessengerBackend).GetMethod("CloseAsync", Private)!.Invoke(backend, null)!;

        public override async ValueTask DisposeAsync()
        {
            backend.Dispose();
            await base.DisposeAsync();
        }
    }

    private sealed class GoogleService : Service
    {
        private readonly GoogleMessagesBackend backend;

        public GoogleService()
        {
            backend = new(null!, null!, null!, Protector, new ProviderAccountSlot(null, Root));
            backend.Typing.Clock = Clock;
            var chats = (System.Collections.Concurrent.ConcurrentDictionary<string, GoogleChat>)typeof(GoogleMessagesBackend).GetField("chats", Private)!.GetValue(backend)!;
            chats["42"] = new GoogleChat("42", "Ann", [new("p1", "Ann", false, "n1"), new("me", "Me", true, "n0")], "", Clock.Start, false, false);
            chats["43"] = new GoogleChat("43", "Bo", [new("p2", "Bo", false, "n2"), new("me", "Me", true, "n0")], "", Clock.Start, false, false);
        }

        public override ITypingService Typing => backend;
        public override string Known => "p1";
        public override string Stranger => "p9";
        public override string Chat(string name) => name == "A" ? "google-direct:42" : "google-direct:43";
        public override void Note(string chat) => backend.NoteComposerActivity(chat);
        public override Task SendAsync(string chat) => throw new NotSupportedException();

        // Google's reports carry their own end, which the phone sets; ten seconds here, under the fifteen it is held to.
        public override void Report(string chat, string person, bool typing)
        {
            using var report = JsonDocument.Parse(JsonSerializer.Serialize(new { chatId = chat["google-direct:".Length..], userId = person, active = typing, expiresAt = Clock.GetUtcNow().AddSeconds(10) }));
            typeof(GoogleMessagesBackend).GetMethod("Receive", Private)!.Invoke(backend, ["typing", report.RootElement]);
        }

        public override Task ConnectAsync()
        {
            var helper = NewHelper();
            backend.Helper.Adopt(helper, default);
            Check(backend.Helper.MarkReady(helper));
            return Task.CompletedTask;
        }

        // As its connect lets the last helper go before starting the next.
        protected override HelperSlot Helper => backend.Helper;

        public override Task CloseAsync()
        {
            backend.Helper.Release();
            return Task.CompletedTask;
        }

        public override async ValueTask DisposeAsync()
        {
            backend.Dispose();
            await base.DisposeAsync();
        }
    }

    private sealed class Present : IAppPresence
    {
        bool IAppPresence.Present => true;
        public event Action<bool>? Changed { add { } remove { } }
    }

    // Time moves only when the check moves it. A timer fires at its own moment, in order, on the thread that moved the
    // clock, so whatever it wakes runs before the clock moves on.
    internal sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<Timer> timers = [];
        private DateTimeOffset now = start;
        private long made;

        public DateTimeOffset Start { get; } = start;
        public double Seconds => (GetUtcNow() - Start).TotalSeconds;
        public override DateTimeOffset GetUtcNow() { lock (gate) return now; }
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
        [("instagram", "out one key")] =
        [
            "0.000 h1 t1 start",
            "5.000 h1 t1 stop",
        ],
        [("instagram", "out thirty seconds")] =
        [
            "0.000 h1 t1 start",
            "5.000 h1 t1 start",
            "10.000 h1 t1 start",
            "15.000 h1 t1 start",
            "20.000 h1 t1 start",
            "25.000 h1 t1 start",
            "30.000 h1 t1 start",
            "35.000 h1 t1 stop",
        ],
        [("instagram", "out pause 3 s")] =
        [
            "0.000 h1 t1 start",
            "5.000 h1 t1 start",
            "12.000 h1 t1 stop",
        ],
        [("instagram", "out pause 7 s")] =
        [
            "0.000 h1 t1 start",
            "7.000 h1 t1 stop",
            "9.000 h1 t1 start",
            "16.000 h1 t1 stop",
        ],
        [("instagram", "out send")] =
        [
            "0.000 h1 t1 start",
            "3.500 h1 t1 stop",
        ],
        [("instagram", "out switch")] =
        [
            "0.000 h1 t1 start",
            "3.250 h1 t2 start",
            "8.000 h1 t1 stop",
            "10.250 h1 t2 stop",
        ],
        [("instagram", "out helper replaced")] =
        [
            "0.000 h1 t1 start",
            "5.000 h2 t1 start",
            "13.000 h2 t1 stop",
        ],
        [("instagram", "out window closed")] =
        [
            "0.000 h1 t1 start",
            "8.000 h1 t1 stop",
        ],
        [("instagram", "out account closed")] =
        [
            "0.000 h1 t1 start",
        ],
        [("instagram", "out another device")] =
        [
            "0.000 h1 t1 start",
            "2.000 h2 t1 start",
            "8.500 h2 t1 stop",
        ],
        [("instagram", "in reports")] =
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
        ],
        [("instagram", "in group order")] =
        [
            "0.300 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@6.100,instagram:acct:user:999:Someone@6.000]",
            "1.200 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@6.100,instagram:acct:user:999:Someone@7.000]",
            "6.300 w1 instagram:acct:chat:dDE [instagram:acct:user:999:Someone@7.000]",
            "7.200 w1 instagram:acct:chat:dDE []",
        ],
        [("instagram", "in helper replaced")] =
        [
            "0.300 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@6.000]",
            "1.200 w1 instagram:acct:chat:dDI [instagram:acct:user:999:Someone@7.000]",
            "2.100 w1 instagram:acct:chat:dDE []",
            "2.100 w1 instagram:acct:chat:dDI []",
            "4.200 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@10.000]",
            "10.200 w1 instagram:acct:chat:dDE []",
        ],
        [("instagram", "in left from the last helper")] =
        [
            "0.300 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@6.000]",
            "2.100 w1 instagram:acct:chat:dDE []",
            "3.300 w1 instagram:acct:chat:dDE [instagram:acct:user:999:Someone@9.000]",
            "9.000 w1 instagram:acct:chat:dDE []",
        ],
        [("instagram", "in helper down")] =
        [
            "0.300 w1 instagram:acct:chat:dDE [instagram:acct:user:456:Ann@6.000]",
            "1.200 w1 instagram:acct:chat:dDE []",
        ],
        [("messenger", "out one key")] =
        [
            "0.000 h1 100 start",
            "5.000 h1 100 stop",
        ],
        [("messenger", "out thirty seconds")] =
        [
            "0.000 h1 100 start",
            "5.000 h1 100 start",
            "10.000 h1 100 start",
            "15.000 h1 100 start",
            "20.000 h1 100 start",
            "25.000 h1 100 start",
            "30.000 h1 100 start",
            "35.000 h1 100 stop",
        ],
        [("messenger", "out pause 3 s")] =
        [
            "0.000 h1 100 start",
            "5.000 h1 100 start",
            "12.000 h1 100 stop",
        ],
        [("messenger", "out pause 7 s")] =
        [
            "0.000 h1 100 start",
            "7.000 h1 100 stop",
            "9.000 h1 100 start",
            "16.000 h1 100 stop",
        ],
        [("messenger", "out send")] =
        [
            "0.000 h1 100 start",
            "8.000 h1 100 stop",
        ],
        [("messenger", "out switch")] =
        [
            "0.000 h1 100 start",
            "3.250 h1 200 start",
            "8.000 h1 100 stop",
            "10.250 h1 200 stop",
        ],
        [("messenger", "out helper replaced")] =
        [
            "0.000 h1 100 start",
            "5.000 h2 100 start",
            "13.000 h2 100 stop",
        ],
        [("messenger", "out window closed")] =
        [
            "0.000 h1 100 start",
            "8.000 h1 100 stop",
        ],
        [("messenger", "out account closed")] =
        [
            "0.000 h1 100 start",
        ],
        [("messenger", "out another device")] =
        [
            "0.000 h1 100 start",
            "2.000 h2 100 start",
            "8.500 h2 100 stop",
        ],
        [("messenger", "in reports")] =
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
        ],
        // The one change: two people typing at once in a Messenger group are listed by id, as Instagram and Google
        // Messages list them, where Messenger's own map listed them in the order it first heard them (999, then 456).
        [("messenger", "in group order")] =
        [
            "0.300 w1 messenger:100 [fb:456:Ann@6.100,fb:999:Someone@6.000]",
            "1.200 w1 messenger:100 [fb:456:Ann@6.100,fb:999:Someone@7.000]",
            "6.300 w1 messenger:100 [fb:999:Someone@7.000]",
            "7.200 w1 messenger:100 []",
        ],
        [("messenger", "in helper replaced")] =
        [
            "0.300 w1 messenger:100 [fb:456:Ann@6.000]",
            "1.200 w1 messenger:200 [fb:999:Someone@7.000]",
            "2.100 w1 messenger:100 []",
            "2.100 w1 messenger:200 []",
            "4.200 w1 messenger:100 [fb:456:Ann@10.000]",
            "10.200 w1 messenger:100 []",
        ],
        [("messenger", "in left from the last helper")] =
        [
            "0.300 w1 messenger:100 [fb:456:Ann@6.000]",
            "2.100 w1 messenger:100 []",
            "3.300 w1 messenger:100 [fb:999:Someone@9.000]",
            "9.000 w1 messenger:100 []",
        ],
        // Messenger hears typing while it has a helper at all, where Instagram and Google Messages hear it only while
        // connected: a helper that stops taking calls for a moment leaves Ann showing until her report runs out.
        [("messenger", "in helper down")] =
        [
            "0.300 w1 messenger:100 [fb:456:Ann@6.000]",
            "6.000 w1 messenger:100 []",
        ],
        [("google", "out one key")] =
        [
            "0.000 h1 42 start until=3.000",
        ],
        [("google", "out thirty seconds")] =
        [
            "0.000 h1 42 start until=3.000",
            "5.000 h1 42 start until=8.000",
            "10.000 h1 42 start until=13.000",
            "15.000 h1 42 start until=18.000",
            "20.000 h1 42 start until=23.000",
            "25.000 h1 42 start until=28.000",
            "30.000 h1 42 start until=33.000",
        ],
        [("google", "out pause 3 s")] =
        [
            "0.000 h1 42 start until=3.000",
            "5.000 h1 42 start until=8.000",
        ],
        [("google", "out pause 7 s")] =
        [
            "0.000 h1 42 start until=3.000",
            "9.000 h1 42 start until=12.000",
        ],
        [("google", "out switch")] =
        [
            "0.000 h1 42 start until=3.000",
            "3.250 h1 43 start until=6.250",
        ],
        [("google", "out helper replaced")] =
        [
            "0.000 h1 42 start until=3.000",
            "5.000 h2 42 start until=8.000",
        ],
        [("google", "out window closed")] =
        [
            "0.000 h1 42 start until=3.000",
        ],
        [("google", "out account closed")] =
        [
            "0.000 h1 42 start until=3.000",
        ],
        [("google", "out another device")] =
        [
            "0.000 h1 42 start until=3.000",
            "2.000 h2 42 start until=5.000",
        ],
        [("google", "in reports")] =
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
        ],
        [("google", "in group order")] =
        [
            "0.300 w1 google-direct:42 [p1:Ann@10.100,p9:Someone@10.000]",
            "1.200 w1 google-direct:42 [p1:Ann@10.100,p9:Someone@11.000]",
        ],
        [("google", "in helper replaced")] =
        [
            "0.300 w1 google-direct:42 [p1:Ann@10.000]",
            "1.200 w1 google-direct:43 [p9:Someone@11.000]",
            "2.100 w1 google-direct:42 []",
            "2.100 w1 google-direct:43 []",
            "4.200 w1 google-direct:42 [p1:Ann@14.000]",
        ],
        // Google forgets others' typing where it marks its connection down, not when a connect lets the last helper go,
        // so Ann, reported on the last helper and not yet run out, comes back with the next report there.
        [("google", "in left from the last helper")] =
        [
            "0.300 w1 google-direct:42 [p1:Ann@10.000]",
            "2.100 w1 google-direct:42 []",
            "3.300 w1 google-direct:42 [p1:Ann@10.000,p9:Someone@13.000]",
        ],
        [("google", "in helper down")] =
        [
            "0.300 w1 google-direct:42 [p1:Ann@10.000]",
            "1.200 w1 google-direct:42 []",
        ],
        [("google", "in self")] =
        [
            "0.300 w1 google-direct:42 []",
        ],
    };

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Typing channel assertion failed at line {line}");
    }
}
