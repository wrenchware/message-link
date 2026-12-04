using System.Text.Json;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// Typing, for every provider: where this account's typing goes, when the stop after it is sent, what each watcher of
// the shared set is told, and how Instagram's reports become the app's. Each case is built so that only the rule
// under test can give its answer.
internal static class TypingChecks
{
    private const string Account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";

    public static async Task RunAsync()
    {
        Routing();
        Watchers();
        Stops();
        InstagramReports();
        InstagramCounts();
        GoogleArrivals();
        await PumpsAsync();
        await PumpFailuresAsync();
        await LetGoDisposedAsync();
    }

    // A Google message that lands ends its sender's typing, matched from the message's participant id to the number
    // typing goes by, and only theirs.
    private static void GoogleArrivals()
    {
        var now = new DateTimeOffset(2026, 11, 14, 12, 0, 0, TimeSpan.Zero);
        GooglePerson me = new("+15550000001", "Me", true, "1"), ann = new("+15550000002", "Ann", false, "2"), bo = new("+15550000003", "Bo", false, "3");
        GoogleChat group = new("g", "Group", [me, ann, bo], "", now, false, true), direct = new("d", "Ann", [me, ann], "", now, false, false);
        GoogleMessage From(string chat, string sender, string status = "INCOMING_COMPLETE", int ageSeconds = 1) =>
            new("m", chat, sender, "", now.AddSeconds(-ageSeconds), status);
        var typing = new DirectTypingState();
        typing.Apply("g", ann.Id, true, now.AddSeconds(15), now);
        typing.Apply("g", bo.Id, true, now.AddSeconds(15), now);
        Check(GoogleModels.EndsTyping(From("g", "2"), group, now, out var person) && person == ann.Id);
        typing.Ended("g", person);
        Check(typing.Active("g", now) is [var still] && still == bo.Id);
        // A group's sender nobody recognizes ends nobody's. A direct conversation's message ends the other person's
        // typing whichever row it names: one person listed twice (a hidden identity, its own number) types under the
        // visible one.
        Check(!GoogleModels.EndsTyping(From("g", "9"), group, now, out _));
        GoogleChat twice = direct with { Participants = [me, ann, new("+15550000009", "Ann", false, "9")] };
        Check(GoogleModels.EndsTyping(From("d", "9"), twice, now, out person) && person is null);
        Check(GoogleModels.EndsTyping(From("d", "2"), direct, now, out person) && person is null);
        typing.Apply("d", ann.Id, true, now.AddSeconds(15), now);
        typing.Ended("d", null);
        Check(typing.Active("d", now).Count == 0 && typing.Active("g", now).Count == 1);
        // This account's own message, from here or from the phone, a conversation note, a deletion, a replayed old one
        // and a conversation not yet known end nothing.
        Check(!GoogleModels.EndsTyping(From("g", "1"), group, now, out _));
        Check(!GoogleModels.EndsTyping(From("d", "1"), direct, now, out _));
        Check(!GoogleModels.EndsTyping(From("d", "9", "OUTGOING_COMPLETE"), direct, now, out _));
        Check(!GoogleModels.EndsTyping(From("d", "9", "TOMBSTONE_PARTICIPANT_JOINED"), direct, now, out _));
        Check(!GoogleModels.EndsTyping(From("d", "2", "INCOMING_DELETED"), direct, now, out _));
        Check(!GoogleModels.EndsTyping(From("g", "2", ageSeconds: 300), group, now, out _));
        Check(!GoogleModels.EndsTyping(From("d", "2"), null, now, out _));
        Console.WriteLine("PASS A Google message that lands ends its sender's typing and nobody else's");
    }

    private static void Routing()
    {
        var instagram = new InstagramIdentity(Account);
        var owners = new MessageLink.App.Services.ConversationOwners(null!, null!, null!, null!, null!);
        bool Sends(string id, ServiceTag tag) => owners.ServiceOf(id) is { SendsTyping: true } owner && owner.Tag == tag;
        Check(Sends(instagram.Chat("thread"), ServiceTags.Instagram));
        // An Instagram conversation never falls through to Google Messages, whose id parsing throws on it.
        Check(Sends("instagram:someone-else:chat:x", ServiceTags.Instagram));
        Check(Sends("messenger:123", ServiceTags.Messenger));
        Check(Sends("google-direct:42", ServiceTags.GoogleMessages));
        // Google Voice and Hermes send no typing, and an id nobody owns sends it nowhere.
        Check(!owners.ServiceOf("gvoice:" + new string('a', 64) + ":thread").SendsTyping && !owners.ServiceOf("hermes:mltest").SendsTyping);
        Check(!owners.ServiceOf("madeup:!room").SendsTyping && !owners.ServiceOf("").SendsTyping);
        Console.WriteLine("PASS Typing goes to the provider that owns the conversation, and nowhere for one nobody owns");
    }

    // Two conversation windows over one shared set, ticking the way the providers' watchers do: the owner drops a
    // conversation on the tick that finds nobody typing there.
    private static void Watchers()
    {
        var now = DateTimeOffset.UtcNow;
        var set = new Dictionary<string, TypingParticipant[]> { ["a"] = [new("one", "One", now.AddSeconds(6))] };
        List<TypingUpdate> Tick(TypingWatch watch)
        {
            var current = set.Select(pair => new TypingUpdate(pair.Key, pair.Value)).ToList();
            foreach (var gone in set.Where(pair => pair.Value.Length == 0).Select(pair => pair.Key).ToArray()) set.Remove(gone);
            return watch.Next(current);
        }
        var main = new TypingWatch();
        var popped = new TypingWatch();
        Check(Tick(main).Single().Participants.Count == 1 && Tick(popped).Single().Participants.Count == 1);
        Check(Tick(main).Count == 0 && Tick(popped).Count == 0);
        set["a"] = [];
        // The first to tick says it ended and the owner drops it; the second never sees it again and must still hear.
        var first = Tick(main);
        Check(first.Single() is { ChatId: "a", Participants.Count: 0 } && !set.ContainsKey("a"));
        var second = Tick(popped);
        Check(second.Single() is { ChatId: "a", Participants.Count: 0 });
        // Each is told once.
        Check(Tick(main).Count == 0 && Tick(popped).Count == 0);
        // A conversation the watcher only ever saw with nobody in it — this account's own typing, filtered out — is
        // told so once, and then leaves without a second word.
        var alone = new TypingWatch();
        Check(alone.Next([new("b", [])]).Single().Participants.Count == 0);
        Check(alone.Next([new("b", [])]).Count == 0);
        Check(alone.Next([]).Count == 0);
        Console.WriteLine("PASS Every window watching typing hears that it ended, not only the first to notice");
    }

    // Twelve seconds of steady typing, an edit every quarter second, with the start throttle the view uses.
    private static void Stops()
    {
        var start = new DateTimeOffset(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);
        var throttle = new OutgoingTypingThrottle();
        var stops = new OutgoingTyping<object>(TimeSpan.FromSeconds(5));
        var helper = new object();
        List<double> starts = [];
        var timers = 0;
        for (var ms = 0; ms <= 12_000; ms += 250)
        {
            var now = start.AddMilliseconds(ms);
            stops.Activity("a", now);
            if (!throttle.TryAcquire("a", now)) continue;
            starts.Add(ms / 1000.0);
            if (stops.Started("a", helper, now)) timers++;
        }
        Check(starts.SequenceEqual([0.0, 5.0, 10.0]) && timers == 1);
        // Five seconds after the first start, mid-sentence, is when a stop timed from the first start would go.
        // Nothing is due.
        Check(!stops.TakeDue("a", helper, start.AddSeconds(5)) && !stops.TakeDue("a", helper, start.AddSeconds(16.9)));
        Check(stops.Remaining("a", helper, start.AddSeconds(12)) == TimeSpan.FromSeconds(5));
        // One stop, five seconds after the last edit, and only one caller gets it.
        Check(stops.TakeDue("a", helper, start.AddSeconds(17)) && !stops.TakeDue("a", helper, start.AddSeconds(18)));
        Check(stops.Remaining("a", helper, start.AddSeconds(18)) is null);

        // An edit with no conversation — one the app made itself — and an edit elsewhere move nothing.
        stops.Started("a", helper, start);
        stops.Activity(null, start.AddSeconds(4));
        stops.Activity("b", start.AddSeconds(4));
        Check(stops.TakeDue("a", helper, start.AddSeconds(5)));
        // Nor does an edit where no typing was sent start a stop.
        Check(stops.Remaining("b", helper, start.AddSeconds(5)) is null);
        // A stop sent now, as a message goes, is the pending one, and nothing is left to send after it.
        stops.Started("a", helper, start);
        Check(stops.Take("a", helper) && !stops.TakeDue("a", helper, start.AddMinutes(1)) && !stops.Take("a", helper));

        // A start through another helper owes its own stop and needs its own timer; the first helper's timer and stop
        // find nothing of theirs, so neither takes the new one.
        var next = new object();
        Check(stops.Started("a", helper, start) && stops.Started("a", next, start.AddSeconds(1)));
        Check(stops.Remaining("a", helper, start.AddSeconds(6)) is null && !stops.TakeDue("a", helper, start.AddSeconds(6)) && !stops.Take("a", helper));
        Check(stops.TakeDue("a", next, start.AddSeconds(6)));
        Console.WriteLine("PASS This account's typing stops once, after a pause, and never in the middle of typing");
    }

    private static void InstagramReports()
    {
        var known = new InstagramIdentity(Account);
        InstagramTypingEvent? Read(string json)
        {
            using var document = JsonDocument.Parse(json);
            return InstagramTypingEvent.Read(document.RootElement, known);
        }
        var typing = Read("""{"chatId":"thread-1","sender":"456","typing":true}""");
        // Qualified exactly as the list qualifies the same conversation and the same person, which is how a group's
        // typing finds each person's face.
        Check(typing == new InstagramTypingEvent(known.Chat("thread-1"), known.Person("456"), true));
        Check(Read("""{"chatId":"thread-1","sender":"456","typing":false}""") is { Active: false });
        foreach (var malformed in new[]
        {
            """{"sender":"456","typing":true}""", """{"chatId":"thread-1","typing":true}""",
            """{"chatId":"thread-1","sender":"456"}""", """{"chatId":"","sender":"456","typing":true}""",
            """{"chatId":7,"sender":"456","typing":true}""", """{"chatId":"thread-1","sender":456,"typing":true}""",
            """{"chatId":"thread-1","sender":"456","typing":"true"}""", """[]""",
        })
            Check(Read(malformed) is null);

        // Upstream's fixed window, and DirectTypingState's own cap, decide when a report no longer shows.
        var now = DateTimeOffset.UtcNow;
        var state = new DirectTypingState();
        state.Apply(typing!.ChatId, typing.PersonId, typing.Active, now.AddSeconds(6), now);
        Check(state.Active(typing.ChatId, now.AddSeconds(5)).Single() == typing.PersonId);
        Check(state.Active(typing.ChatId, now.AddSeconds(6)).Count == 0);
        Console.WriteLine("PASS Instagram typing reports carry the conversation and person the list knows, or nothing");
    }

    private static void InstagramCounts()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        // The shape the helper's snapshot answer carries under "typing".
        var first = JsonSerializer.Deserialize<InstagramTypingCounts>(
            """{"in":4,"out":3,"unplaced":1,"failed":0,"skipped":2,"reopened":0,"reconnects":2,"ttl":25000}""", web)!;
        var later = first with { In = 10, Out = 5, Reopened = 1, Reconnects = 9, Ttl = 30000 };
        Check(later.Since(first) == new InstagramTypingCounts(6, 2, 0, 0, 0, 1, 30000, 7));
        // Upstream reopening the stream by itself is counted apart from the helper reopening the connection.
        Check(first.Reconnects == 2 && (later with { Reconnects = 1 }).Since(first) == later with { Reconnects = 1 });
        // A helper that started again counts from zero.
        var restarted = new InstagramTypingCounts(1, 0, 0, 0, 0, 0, 0);
        Check(restarted.Since(later) == restarted);
        Check(later.Since(first).Describe() == "instagram typing in=6 out=2 unplaced=0 failed=0 skipped=0 reopened=1 reconnects=7 ttl=30000");
        // Reads the app stopped waiting for are counted beside the requests, and a restart resets them too.
        var requests = JsonSerializer.Deserialize<InstagramRequestCounts>(
            """{"index":0,"mailbox":1,"mailboxPages":1,"threads":0,"messagePages":0,"mutations":0,"directory":0,"media":0,"failures":0,"cancelled":3}""", web)!;
        Check(requests.Cancelled == 3 && (requests with { Cancelled = 5 }).Since(requests).Cancelled == 2);
        Check((requests with { Cancelled = 1 }).Since(requests) == requests with { Cancelled = 1 });
        Console.WriteLine("PASS Instagram's typing and cancelled reads are counted apart from its requests, since the last line");
    }

    // The typing watch's pumps, one per account: a source no longer listed has its pump stopped, and once that pump has
    // finished it is let go, so accounts removed one after another leave nothing behind; the end waits for all of them.
    private static async Task PumpsAsync()
    {
        using var stop = new CancellationTokenSource();
        var finished = 0;
        var pumps = new TypingPumps(async (_, token) =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { Interlocked.Increment(ref finished); }
        }, stop.Token);
        ITypingService[] sources = [new Silent(), new Silent(), new Silent()];
        pumps.Follow(sources);
        Check(pumps.Held == 3);
        for (var removed = 1; removed <= 2; removed++)
        {
            pumps.Follow(sources[removed..]);
            for (var waited = 0; pumps.Held != 3 - removed; waited += 10)
            {
                if (waited >= 2000) throw new Exception("Typing assertion failed: a removed account's finished pump is still held");
                await Task.Delay(10);
            }
            Check(Volatile.Read(ref finished) == removed);
        }
        stop.Cancel();
        await pumps.EndAsync().WaitAsync(TimeSpan.FromSeconds(2));
        pumps.Follow(sources);
        Check(pumps.Held == 0 && Volatile.Read(ref finished) == 3);
        Console.WriteLine("PASS A removed account's typing pump is stopped and let go once it finishes, and the end waits for every pump");
    }

    // A pump that fails other than by being stopped, one already removed and one still held: the end fails with both,
    // and disposes every pump's stop all the same.
    private static async Task PumpFailuresAsync()
    {
        using var stop = new CancellationTokenSource();
        ITypingService removed = new Silent(), failing = new Silent(), quiet = new Silent();
        List<CancellationToken> tokens = [];
        var pumps = new TypingPumps(async (source, token) =>
        {
            lock (tokens) tokens.Add(token);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) when (source != quiet) { throw new InvalidOperationException(source == removed ? "removed" : "held"); }
            catch (OperationCanceledException) { }
        }, stop.Token);
        pumps.Follow([removed, failing, quiet]);
        pumps.Follow([failing, quiet]);
        for (var waited = 0; pumps.Held != 2; waited += 10)
        {
            if (waited >= 2000) throw new Exception("Typing assertion failed: a removed account's failed pump is still held");
            await Task.Delay(10);
        }
        stop.Cancel();
        string[] failed = [];
        try { await pumps.EndAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (AggregateException all) { failed = [.. all.InnerExceptions.Select(failure => failure.Message).Order()]; }
        catch (InvalidOperationException one) { failed = [one.Message]; }
        Check(failed.SequenceEqual(["held", "removed"]));
        lock (tokens) Check(tokens.Count == 3 && tokens.All(Disposed));
        Console.WriteLine("PASS A typing pump that fails is told when the watch ends, removed or not, and every pump's stop is disposed");
    }

    // A removed pump that has finished is no longer held only once its stop is disposed: the end, which takes only what
    // is still held, would otherwise return with that stop not yet disposed. Watched the moment the pump is let go, many
    // times over, since nothing else shows the moment between the two.
    private static async Task LetGoDisposedAsync()
    {
        using var stop = new CancellationTokenSource();
        CancellationToken current = default;
        var pumps = new TypingPumps(async (_, token) =>
        {
            current = token;
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { }
        }, stop.Token);
        ITypingService source = new Silent();
        for (var round = 0; round < 2000; round++)
        {
            pumps.Follow([source]);
            var token = current;
            pumps.Follow([]);
            var spins = 0;
            while (pumps.Held != 0)
            {
                if (++spins > 50_000_000) throw new Exception("Typing assertion failed: a removed pump was never let go");
                Thread.SpinWait(1);
            }
            if (!Disposed(token)) throw new Exception($"Typing assertion failed: a let-go pump's stop was not yet disposed (round {round})");
        }
        stop.Cancel();
        await pumps.EndAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Console.WriteLine("PASS A removed typing pump is let go only once its stop is disposed");
    }

    // A token whose source has been disposed refuses its wait handle.
    private static bool Disposed(CancellationToken token)
    {
        try { _ = token.WaitHandle; return false; }
        catch (ObjectDisposedException) { return true; }
    }

    private sealed class Silent : ITypingService
    {
        public bool CanReceive => true;
        public bool CanSend => false;
        public async IAsyncEnumerable<TypingUpdate> WatchAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static void Check(bool value) { if (!value) throw new Exception("Typing assertion failed"); }
}
