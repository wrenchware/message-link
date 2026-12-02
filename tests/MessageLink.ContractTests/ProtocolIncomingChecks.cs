using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Protocol;
using static ProtocolTransportChecks;
using Frames = MessageLink.Protocol.Frames;

// Incoming photos as ports: media.prepare, media.requestCard and the caughtUp kind of the event feed. Stand-ins count
// what reaches the host's side of each port, so "the same provider traffic" is the same number there whether the
// services call it directly or over the wire. Nothing here touches a provider, a store or an account.
internal static class ProtocolIncomingChecks
{
    public static async Task RunAsync()
    {
        Catalogue();
        await PrepareAsync();
        await CardsAsync();
        await CaughtUpAsync();
        await BurstAsync();
        await RecentAsync();
        Guards();
    }

    private static readonly string[] Methods = [ProtocolMethods.MediaPrepare, ProtocolMethods.MediaRequestCard];

    /// <summary>Whether a catalogue method is one of these: the other protocol suites leave it to this one.</summary>
    public static bool Owns(string method) => Methods.Contains(method);

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static async Task Until(Func<bool> condition, string what = "a condition the test waits for")
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Patience) throw new TimeoutException(what + " never held");
            await Task.Delay(5);
        }
    }

    private static MessageAttachment Photo(string id) => new(id + ".jpg", "img", "image/jpeg", 100, false, false, false, Id: id, Width: 600, Height: 286);
    private static MessageAttachment Clip(string id) => new("GIF", "video", "video/mp4", 100, false, true, false, id, "still:" + id, 320, 240);
    private static ChatMessage Message(string id, params MessageAttachment[] attachments) => new(id, "synthetic-chat", "peer", "Synthetic peer",
        DateTimeOffset.UtcNow, id, "", "text", false, false, false, null, null, attachments, [], new(null, null, null, null, new Dictionary<string, bool?>()));

    // ---- Stand-ins: the server's side, counting ----

    private sealed class Host : IMediaReader, IMediaPreparer, IIncomingCards
    {
        public readonly ConcurrentDictionary<string, int> Reads = new();
        public readonly ConcurrentQueue<string> Images = new(), Clips = new(), Cards = new();
        public long LastLimit = -1;
        public Func<MessageAttachment, long?> ImageAnswer = _ => 0;
        public Func<MessageAttachment, long, bool> ClipAnswer = (_, _) => false;
        public Func<CancellationToken, Task>? Enter;

        // More than one chunk, so a picture read over the wire is several media.read calls and a single provider read.
        public async Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        {
            Reads.AddOrUpdate(attachment.Id!, 1, (_, count) => count + 1);
            if (Enter is { } enter) await enter(cancellationToken);
            return new byte[UploadStore.MaxChunkBytes + UploadStore.MaxChunkBytes / 2];
        }

        public async Task<long?> PrepareImageAsync(MessageAttachment picture, CancellationToken cancellationToken = default)
        {
            Images.Enqueue(picture.Id!);
            if (Enter is { } enter) await enter(cancellationToken);
            return ImageAnswer(picture);
        }

        public async Task<bool> PrepareClipAsync(MessageAttachment clip, long limit, CancellationToken cancellationToken = default)
        {
            Clips.Enqueue(clip.Id!);
            LastLimit = limit;
            if (Enter is { } enter) await enter(cancellationToken);
            return ClipAnswer(clip, limit);
        }

        public async Task RequestAsync(string chatId, string messageId, bool linkPreviews, bool? listedAsSpam, CancellationToken cancellationToken = default)
        {
            Cards.Enqueue($"{chatId}|{messageId}|{linkPreviews}|{listedAsSpam?.ToString() ?? "<null>"}");
            if (Enter is { } enter) await enter(cancellationToken);
        }
    }

    private sealed class Wire : IDisposable
    {
        public Host Host { get; } = new();
        public LoopbackProtocol Protocol { get; }
        public MediaPrepareProxy Preparer { get; }
        public IncomingCardsProxy Cards { get; }
        public MediaProxy Media { get; }

        public Wire(Host? host = null)
        {
            Host = host ?? Host;
            Protocol = LoopbackProtocol.Start(new ProtocolServices(Media: Host, MediaPreparer: Host, IncomingCards: Host), "0.0.0-test");
            Preparer = new MediaPrepareProxy(Protocol.Client);
            Cards = new IncomingCardsProxy(Protocol.Client);
            Media = new MediaProxy(Protocol.Client, new ServerStateCache());
        }

        public void Dispose() => Protocol.Dispose();
    }

    // ---- The catalogue ----

    private static void Catalogue()
    {
        var entries = ProtocolMethods.Catalog.Where(entry => Owns(entry.Name)).ToList();
        Check(entries.Count == Methods.Length && ProtocolMethods.MediaPrepare == "media.prepare" && ProtocolMethods.MediaRequestCard == "media.requestCard", "both methods are in the catalogue once");
        Check(ProtocolDispatcher.Mismatches().Count == 0, string.Join("; ", ProtocolDispatcher.Mismatches()));
        // Reads from the provider's point of view (a download into the server's cache; a card the provider answers with
        // the message's own change): a repeat finds the cache or the card there, so neither is journaled.
        Check(entries.All(entry => !entry.Mutation && entry.Params is not null && !entry.Params.IsAssignableTo(typeof(MutationParams))), "neither carries a clientOpId");
        Check(entries.Single(entry => entry.Name == ProtocolMethods.MediaPrepare) is { Params: var prepare, Result: var prepared } && prepare == typeof(MediaPrepareParams) && prepared == typeof(MediaPrepared));
        Check(entries.Single(entry => entry.Name == ProtocolMethods.MediaRequestCard).Member == "IIncomingCards.RequestAsync");
        // The kind of the event feed is additive: it has its own word and a payload of ids only.
        Check(EventKinds.CaughtUp == "caughtUp" && !new[] { EventKinds.Realtime, EventKinds.Resync, EventKinds.State, EventKinds.Account, EventKinds.Progress, EventKinds.Typing }.Contains(EventKinds.CaughtUp));
        Check(Json(new CaughtUpNotice("chat-1", ["m-1", "m-2"], true)) == "{\"chatId\":\"chat-1\",\"ids\":[\"m-1\",\"m-2\"],\"announced\":true}", Json(new CaughtUpNotice("chat-1", ["m-1"], true)));
        Check(JsonSerializer.Deserialize<CaughtUpNotice>("{\"chatId\":\"c\",\"ids\":[\"m\"]}", ProtocolJson.Options)!.Announced == false, "a notice that leaves out announced is not announced");
        Console.WriteLine("PASS media.prepare and media.requestCard are in the catalogue and the dispatcher's routes as reads, and the caughtUp kind has a word and a payload of its own");
    }

    // ---- media.prepare: the same answers over the wire as in one process ----

    private static async Task PrepareAsync()
    {
        using var wire = new Wire();
        var host = wire.Host;
        host.ImageAnswer = picture => picture.Id switch { "held" => 0, "new" => 2048, "skipped" => null, _ => throw new IOException("synthetic SECRET") };
        host.ClipAnswer = (clip, limit) => clip.Size <= limit;

        foreach (var id in new[] { "held", "new", "skipped" })
        {
            var direct = await Within(host.PrepareImageAsync(Photo(id)));
            var proxied = await Within(wire.Preparer.PrepareImageAsync(Photo(id)));
            Check(direct == proxied, $"{id}: {direct} against {proxied}");
        }
        Check(wire.Protocol.Served.Count(ProtocolMethods.MediaPrepare) == 3, "each picture crossed exactly once");
        foreach (var (size, limit) in new[] { (100L, 8L * 1024 * 1024), (9L * 1024 * 1024, 8L * 1024 * 1024), (100L, 99L) })
        {
            var clip = Clip("gif") with { Size = size };
            var direct = await Within(host.PrepareClipAsync(clip, limit));
            var proxied = await Within(wire.Preparer.PrepareClipAsync(clip, limit));
            Check(direct == proxied && host.LastLimit == limit, $"clip of {size} within {limit}");
        }
        Check(host.Images.Count == 6 && host.Clips.Count == 6, "every call reached the host once, as many as were made");

        // A host holds a clip to its ceiling whatever it is asked, and a negative one is nonsense.
        await Within(wire.Preparer.PrepareClipAsync(Clip("big"), long.MaxValue));
        Check(host.LastLimit == ProtocolDispatcher.PreparedClipCeiling && ProtocolDispatcher.PreparedClipCeiling == 8L * 1024 * 1024, "a clip's limit is the host's own ceiling at most: " + host.LastLimit);
        var before = host.Clips.Count;
        Check(await Catch(() => wire.Protocol.Client.CallAsync<MediaPrepareParams, MediaPrepared>(ProtocolMethods.MediaPrepare, new(Photo("p"), -1))) is BackendException { Failure: BackendFailure.InvalidResponse }, "a negative limit");
        Check(await Catch(() => wire.Protocol.Client.CallAsync<JsonElement, MediaPrepared>(ProtocolMethods.MediaPrepare, JsonDocument.Parse("{}").RootElement)) is BackendException { Failure: BackendFailure.InvalidResponse }, "no attachment");
        Check(host.Clips.Count == before && host.Images.Count == 6, "a request refused at the door asked nothing of the host");

        // The wire shape: camel case, a picture asks with no limit at all, and a clip's answer carries no byte count.
        Check(Json(new MediaPrepareParams(Photo("p"))).Contains("\"limit\"", StringComparison.Ordinal) == false && Json(new MediaPrepareParams(Photo("p"), 5)).Contains("\"limit\":5", StringComparison.Ordinal));
        Check(Json(new MediaPrepared(true)) == "{\"fetched\":true}" && Json(new MediaPrepared(true, 7)) == "{\"fetched\":true,\"bytes\":7}", Json(new MediaPrepared(true)));

        // A port that fails reaches the client as a fixed error, never the exception's words; a host without the port
        // says so.
        var failure = await Catch(() => wire.Preparer.PrepareImageAsync(Photo("explodes")));
        Check(failure is BackendException && !failure.ToString().Contains("SECRET", StringComparison.Ordinal), "a failure carried the exception's words");
        using var without = LoopbackProtocol.Start(new ProtocolServices(), "0.0.0-test");
        Check(await Catch(() => new MediaPrepareProxy(without.Client).PrepareImageAsync(Photo("p"))) is NotSupportedException, "a host without the port answers not_supported");
        Check(await Catch(() => new IncomingCardsProxy(without.Client).RequestAsync("chat", "m", true, null)) is NotSupportedException);

        // Cancelling the caller ends its wait and asks no more of the server.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Enter = token => held.Task.WaitAsync(token);
        using var cancel = new CancellationTokenSource();
        var waiting = wire.Preparer.PrepareImageAsync(Photo("held"), cancel.Token);
        await Until(() => host.Images.Count == 8, "the call reaching the host");
        cancel.Cancel();
        Check(await Catch(() => waiting) is OperationCanceledException, "cancelling did not end the wait");
        held.SetResult();
        Console.WriteLine("PASS media.prepare gives the same answer over the wire as in one process for a picture and a clip, holds a clip to the host's ceiling, refuses a malformed request before the host is asked, and carries no exception words");
    }

    // ---- media.requestCard ----

    private static async Task CardsAsync()
    {
        using var wire = new Wire();
        var host = wire.Host;
        // Every combination of what only the client knows reaches the server as it was said: the setting, and the
        // list's view (spam, not spam, not shown).
        foreach (var previews in new[] { true, false })
            foreach (bool? spam in new bool?[] { true, false, null })
            {
                await Within(host.RequestAsync("google-direct:c", "m-1", previews, spam));
                await Within(wire.Cards.RequestAsync("google-direct:c", "m-1", previews, spam));
            }
        var asked = host.Cards.ToArray();
        Check(asked.Length == 12 && asked.Take(2).Distinct().Count() == 1 && Enumerable.Range(0, 6).All(index => asked[2 * index] == asked[2 * index + 1]), "the proxied request differs from the direct one: " + string.Join(",", asked));
        Check(wire.Protocol.Served.Count(ProtocolMethods.MediaRequestCard) == 6);
        Check(asked.Select(line => line.Split('|')[2] + line.Split('|')[3]).Distinct().Count() == 6, "a combination was lost on the way");

        // Refused at the door: no ids, ids too long to be real, and a request that does not say whether previews are
        // on.
        var before = host.Cards.Count;
        async Task Refused(object parameters, string what) =>
            Check(await Catch(() => wire.Protocol.Client.CallAsync<object, Done>(ProtocolMethods.MediaRequestCard, parameters)) is BackendException { Failure: BackendFailure.InvalidResponse }, what);
        await Refused(new Dictionary<string, object?> { ["messageId"] = "m", ["linkPreviews"] = true }, "no conversation");
        await Refused(new Dictionary<string, object?> { ["chatId"] = "c", ["linkPreviews"] = true }, "no message");
        await Refused(new Dictionary<string, object?> { ["chatId"] = "", ["messageId"] = "m", ["linkPreviews"] = true }, "an empty conversation");
        await Refused(new Dictionary<string, object?> { ["chatId"] = "c", ["messageId"] = new string('x', ProtocolDispatcher.MaxCardId + 1), ["linkPreviews"] = true }, "an id past the limit");
        await Refused(new Dictionary<string, object?> { ["chatId"] = "c", ["messageId"] = "m" }, "a request that does not say whether previews are on");
        Check(host.Cards.Count == before, "a refused request asked the host");
        await Within(wire.Cards.RequestAsync("c", new string('x', ProtocolDispatcher.MaxCardId), true, null));
        Check(host.Cards.Count == before + 1);
        Console.WriteLine("PASS media.requestCard carries the setting and the list's view of the conversation to the host unchanged in all six combinations, and a request without its ids or its setting is refused before the host is asked");
    }

    // ---- The caughtUp kind of the event feed ----

    private static async Task CaughtUpAsync()
    {
        var source = new ProtocolStateChecks.Source();
        using var log = new EventLog(source);
        using var protocol = LoopbackProtocol.Start(new ProtocolServices(Events: log), "0.0.0-test");
        var cache = new ServerStateCache();
        var feed = new RealtimeFeedProxy(protocol.Client, cache) { RetryDelay = TimeSpan.FromMilliseconds(20) };
        var heard = new List<string>();
        void Note(string line) { lock (heard) heard.Add(line); }
        string[] Heard() { lock (heard) return [.. heard]; }
        var proxy = new CaughtUpProxy(cache);
        proxy.CaughtUp += notice => Note($"caught:{notice.ChatId}:{string.Join(",", notice.Ids)}:{notice.Announced}");
        var receiver = new ProtocolStateChecks.Receiver { Before = change => { if (change.ChatId is not null) Note("event:" + change.ChatId); } };
        using var stop = new CancellationTokenSource();
        var running = feed.RunAsync(receiver.Receive, stop.Token);
        await Until(() => receiver.Count == 1, "the opening resync");

        // In the server's sequence like any event: a notice that goes in ahead of an event is heard ahead of it
        // (Messenger names its messages, then their own events follow), and one that goes in after is heard after.
        log.AppendCaughtUp(new CaughtUpNotice("messenger:chat-1", ["m-1", "m-2"], true));
        await source.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, "messenger:chat-1", ["m-1", "m-2"], true));
        await source.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, "google-direct:chat-2", ["m-3"], true));
        log.AppendCaughtUp(new CaughtUpNotice("instagram:chat-3", ["m-4"]));
        await Until(() => Heard().Length == 4, "four items");
        Check(Heard().SequenceEqual(["caught:messenger:chat-1:m-1,m-2:True", "event:messenger:chat-1", "event:google-direct:chat-2", "caught:instagram:chat-3:m-4:False"]), string.Join("|", Heard()));
        Check(receiver.Received.Count(change => change.Kind == RealtimeKind.MessageChanged) == 2, "a catch-up reached the application as an event");
        await Until(() => feed.Position.Since == log.Head, "the position moving past the last notice");
        var epoch = feed.Position.Epoch;

        // A feed that stops and starts again is given the notices it missed, in order, once.
        stop.Cancel();
        await Within(running);
        log.AppendCaughtUp(new CaughtUpNotice("google-direct:chat-4", ["m-5"]));
        await source.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, "google-direct:chat-4", ["m-5"], true));
        using var again = new CancellationTokenSource();
        var second = feed.RunAsync(receiver.Receive, again.Token);
        await Until(() => Heard().Length == 6, "the missed notice");
        Check(Heard()[4..].SequenceEqual(["caught:google-direct:chat-4:m-5:False", "event:google-direct:chat-4"]) && feed.Position.Epoch == epoch, string.Join("|", Heard()));
        await Task.Delay(100);
        Check(Heard().Length == 6, "a notice was heard twice");
        again.Cancel();
        await Within(second);

        // A client with no cache is not the application's: it hears no notice, and its position still moves past it.
        var plain = new RealtimeFeedProxy(protocol.Client) { RetryDelay = TimeSpan.FromMilliseconds(20) };
        var plainReceiver = new ProtocolStateChecks.Receiver();
        using var plainStop = new CancellationTokenSource();
        var plainRunning = plain.RunAsync(plainReceiver.Receive, plainStop.Token);
        await Until(() => plainReceiver.Count == 1);
        log.AppendCaughtUp(new CaughtUpNotice("instagram:chat-5", ["m-6"]));
        await source.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, "instagram:chat-5", ["m-6"], true));
        await Until(() => plainReceiver.Received.Any(change => change.ChatId == "instagram:chat-5") && plain.Position.Since == log.Head, "the plain client reaching the newest position");
        Check(Heard().Length == 6, "a client with no cache disturbed the application's feed");
        plainStop.Cancel();
        await Within(plainRunning);

        // A newer server's payload this build cannot read is ignored without a resync; a notice with nothing in it is
        // too.
        var (clientEnd, serverEnd) = LoopbackChannel.CreatePair();
        using var client = new ProtocolClient(clientEnd, "test");
        _ = Task.Run(async () =>
        {
            await foreach (var text in serverEnd.Incoming.ReadAllAsync())
            {
                Frames.TryParse(text, out var frame, out _);
                if (frame is HelloFrame) await serverEnd.SendAsync(Frames.Serialize(new HelloFrame(1, "9.9.9", Server: HelloFrame.ServerName)));
                if (frame is not RequestFrame request) continue;
                await serverEnd.SendAsync(Frames.Serialize(ResponseFrame.Success(request.Id, new EventsSubscribed("epoch-x", 10, false))));
                await serverEnd.SendAsync("{\"t\":\"event\",\"seq\":11,\"epoch\":\"epoch-x\",\"kind\":\"caughtUp\",\"payload\":{\"chatId\":5,\"ids\":\"nope\"}}");
                await serverEnd.SendAsync("{\"t\":\"event\",\"seq\":12,\"epoch\":\"epoch-x\",\"kind\":\"caughtUp\"}");
                await serverEnd.SendAsync("{\"t\":\"event\",\"seq\":13,\"epoch\":\"epoch-x\",\"kind\":\"caughtUp\",\"payload\":{\"chatId\":\"c\",\"ids\":[\"m\"]}}");
            }
        });
        var events = await client.SubscribeEventsAsync(9, "epoch-x");
        using var patience = new CancellationTokenSource(Patience);
        var item = await events.ReadAsync(patience.Token);
        Check(item is { IsResync: false, Seq: 13, CaughtUp: { ChatId: "c", Announced: false } } && item.CaughtUp.Ids.SequenceEqual(["m"]), "an unreadable notice was not skipped: " + item?.Seq);
        Console.WriteLine("PASS caughtUp sits in the host's sequence beside the events it goes with, reaches the application's cache and not a client without one, replays what a resumed feed missed exactly once, and an unreadable notice is ignored");
    }

    // ---- The same provider traffic ----

    // A burst of new photos, GIF clips and links, offered to IncomingPhotos as the app wires it: the picture reads go
    // through the media reader, the clips through the preparer and the cards through the requester. The server's
    // counters must agree with the direct run, and with what was offered, however the calls reach it.
    private sealed record Counts(string Reads, string Images, string Clips, string Cards)
    {
        public static Counts Of(Host host) => new(string.Join(",", host.Reads.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value)),
            string.Join(",", host.Images.Order(StringComparer.Ordinal)), string.Join(",", host.Clips.Order(StringComparer.Ordinal)), string.Join(",", host.Cards.Order(StringComparer.Ordinal)));
    }

    private static async Task<Counts> RunBurstAsync(Host host, IMediaReader reader, IMediaPreparer preparer, IIncomingCards cards)
    {
        const int Photos = 6, Clips = 3, Links = 4;
        var peek = new Peek();
        var offered = new List<RealtimeEvent>();
        for (var index = 0; index < Photos; index++) { peek.Rows["photo-" + index] = Message("photo-" + index, Photo("p" + index)); offered.Add(Changed("photo-" + index)); }
        for (var index = 0; index < Clips; index++) { peek.Rows["clip-" + index] = Message("clip-" + index, Clip("clip" + index)); offered.Add(Changed("clip-" + index)); }
        for (var index = 0; index < Links; index++) { peek.Rows["link-" + index] = Message("link-" + index) with { Text = $"see https://example.com/{index}" }; offered.Add(Changed("link-" + index)); }
        // The same link arriving twice is asked for once (IncomingPhotos), and a message that is only words is never
        // read as a picture.
        offered.Add(Changed("link-0"));
        peek.Rows["end"] = Message("end", Photo("end")); offered.Add(Changed("end"));
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var photos = new IncomingPhotos(peek, async (photo, token) =>
            {
                await reader.ReadImageAsync(photo, token, inline: true);
                if (photo.Id == "end") done.TrySetResult();
            },
            requestCard: (chat, id, token) => cards.RequestAsync(chat, id, true, null, token), wantsCard: IncomingPhotos.WantsAnyCard,
            prepareClip: (clip, token) => preparer.PrepareClipAsync(clip, 8L * 1024 * 1024, token));
        photos.Offer(new AppliedBatch(offered, false, new Dictionary<string, ChatSummary>()));
        using var lifetime = new CancellationTokenSource();
        var running = photos.RunAsync(lifetime.Token);
        await done.Task.WaitAsync(Patience);
        lifetime.Cancel();
        await running;
        var counts = Counts.Of(host);
        // What was offered, once each: a read for every picture and every clip's still, a clip prepare for every clip,
        // a card for every link.
        Check(host.Reads.Count == Photos + Clips + 1 && host.Reads.Values.All(count => count == 1), "reads: " + counts.Reads);
        Check(host.Clips.Count == Clips && host.Cards.Count == Links && host.Images.IsEmpty, $"clips {host.Clips.Count}, cards {host.Cards.Count}, images {host.Images.Count}");
        return counts;
    }

    private static RealtimeEvent Changed(string id) => new(RealtimeKind.MessageChanged, "synthetic-chat", [id], true, DateTimeOffset.UtcNow);

    private sealed class Peek : IMessagePeek
    {
        public readonly Dictionary<string, ChatMessage> Rows = [];
        public ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Rows.GetValueOrDefault(messageId));
    }

    private static async Task BurstAsync()
    {
        var direct = new Host();
        var expected = await RunBurstAsync(direct, direct, direct, direct);
        using var wire = new Wire();
        var proxied = await RunBurstAsync(wire.Host, wire.Media, wire.Preparer, wire.Cards);
        Check(expected == proxied, $"the host saw different traffic over the wire:\n{expected}\n{proxied}");
        // Each picture crossed in several chunks and was one read at the provider: the server reads a picture once
        // however it is cut.
        Check(wire.Protocol.Served.Count(ProtocolMethods.MediaRead) >= 2 * direct.Reads.Count, "the pictures did not cross in chunks");
        Check(wire.Protocol.Served.Count(ProtocolMethods.MediaPrepare) == 3 && wire.Protocol.Served.Count(ProtocolMethods.MediaRequestCard) == 4);
        Console.WriteLine("PASS a burst of new photos, GIF clips and links causes the same provider reads, clip preparations and card requests at the host over the wire as in one process, each picture read once however many chunks it crosses in");
    }

    // The recent-photos warmer prepares through the same port: the host is asked for the same pictures, in the same
    // number, either way.
    private static async Task RecentAsync()
    {
        static async Task<(Counts Counts, RecentPhotos.Pass Pass)> Run(Host host, IMediaPreparer preparer)
        {
            host.ImageAnswer = photo => photo.Id switch { "c0-p0" => 0, "c0-p1" => null, _ => 1024 };
            var now = new DateTimeOffset(2026, 10, 4, 12, 0, 0, TimeSpan.Zero);
            var chats = Enumerable.Range(0, 3).Select(index => new ChatSummary("c" + index, "account", "Synthetic", "Network", "single", now.AddMinutes(-index), 0,
                false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 1)).ToList();
            var warmer = new RecentPhotos(_ => Task.FromResult<IReadOnlyList<ChatSummary>>(chats),
                (chat, _) => Task.FromResult<IReadOnlyList<ChatMessage>>(Enumerable.Range(0, 3).Select(index =>
                    Message(chat.Id + "-m" + index, Photo(chat.Id + "-p" + index)) with { ChatId = chat.Id, Timestamp = now.AddMinutes(-index) }).ToArray()),
                preparer.PrepareImageAsync, limits: new(PaceSeconds: 0));
            var pass = await warmer.RunPassAsync(CancellationToken.None);
            return (Counts.Of(host), pass);
        }
        var direct = new Host();
        var (expected, expectedPass) = await Run(direct, direct);
        using var wire = new Wire();
        var (proxied, proxiedPass) = await Run(wire.Host, wire.Preparer);
        Check(expected == proxied && expectedPass == proxiedPass, $"the warmer's pass differs over the wire:\n{expectedPass}\n{proxiedPass}");
        Check(expectedPass is { Photos: 9, Held: 1, Skipped: 1, Fetched: 7, Failed: 0 } && direct.Images.Count == 9 && direct.Reads.IsEmpty, expectedPass.ToString());
        Check(wire.Protocol.Served.Count(ProtocolMethods.MediaRead) == 0, "warming a picture moved its bytes to the client");
        Console.WriteLine("PASS the recent-photos warmer asks the host for the same pictures in the same number over the wire as in one process, and no bytes cross to the client");
    }

    // ---- Guards ----

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Guards()
    {
        var root = RepositoryRoot();
        string Read(string path) => File.ReadAllText(Path.Combine(root, path));
        string[] concrete = ["GoogleMessagesBackend", "MessengerBackend", "InstagramBackend", "MediaRouter", "GoogleIncomingCards"];
        foreach (var path in new[] { "src/MessageLink.App/App.IncomingPhotos.cs", "src/MessageLink.App/App.RecentPhotos.cs", "src/MessageLink.App/App.KeptHistory.cs" })
        {
            var source = Regex.Replace(Read(path), "//.*", "");
            Check(concrete.All(word => !Regex.IsMatch(source, $"\\b{word}\\b")), path + " names a concrete backend");
        }
        // The services ask through the ports, with the switch off and on alike.
        var incoming = Read("src/MessageLink.App/App.IncomingPhotos.cs");
        Check(incoming.Contains("GetService<IMediaPreparer>()", StringComparison.Ordinal) && incoming.Contains("GetService<IIncomingCards>()", StringComparison.Ordinal)
            && incoming.Contains("GetService<ICaughtUpFeed>()", StringComparison.Ordinal) && incoming.Contains("caughtUp.CaughtUp +=", StringComparison.Ordinal));
        Check(Read("src/MessageLink.App/App.RecentPhotos.cs").Contains("GetService<IMediaPreparer>()", StringComparison.Ordinal));
        Check(Read("src/MessageLink.App/App.KeptHistory.cs").Contains("GetService<ICaughtUpFeed>()", StringComparison.Ordinal));
        var protocol = AppSource.Protocol(root);
        foreach (var port in new[] { "IMediaPreparer", "IIncomingCards", "ICaughtUpFeed" })
            Check(protocol.Contains($"Singleton<{port}>(sp => Ports(sp).", StringComparison.Ordinal), port + " is not replaced by its proxy under the switch");
        var backends = Read("src/MessageLink.Backends/Services/BackendServices.cs");
        foreach (var port in new[] { "IMediaPreparer", "IIncomingCards" })
            Check(backends.Contains($"AddSingleton<{port}>(", StringComparison.Ordinal), port + " has no in-process implementation");
        // The catch-up feed is the server's own, built with the added accounts (below); one registered here had none.
        Check(!backends.Contains("AddSingleton<ICaughtUpFeed>(", StringComparison.Ordinal), "the backends register a catch-up feed without the added accounts");
        var seams = AppSource.Seams(root);
        Check(seams.Contains("new MediaPrepareProxy(client)", StringComparison.Ordinal) && seams.Contains("new IncomingCardsProxy(client)", StringComparison.Ordinal)
            && seams.Contains("new CaughtUpProxy(state)", StringComparison.Ordinal),
            "the client's seams do not hand the 3.0b proxies the client and the cache");
        // The servers serve the cards from their own requester: asked of the composed servers
        // (ServerCompositionChecks).
        var host = Read("src/MessageLink.Server/ProtocolServer.cs");
        Check(host.Contains("MediaPreparer: media", StringComparison.Ordinal) && host.Contains("IncomingCards: options.IncomingCards", StringComparison.Ordinal)
            && host.Contains("new BackendCaughtUp(google, options.Messenger, options.Instagram, accounts)", StringComparison.Ordinal) && host.Contains("eventLog.AppendCaughtUp(notice)", StringComparison.Ordinal),
            "the host does not serve the 3.0b ports and announce catch-ups");
        // Messenger announces its messages (their own events follow); the others' are page reads that nothing follows.
        var caught = Read("src/MessageLink.Backends/Services/BackendCaughtUp.cs");
        Check(Regex.IsMatch(caught, "fromInstagram = \\(chat, ids\\) => Raise\\(chat, ids, announced: false\\);") && Regex.IsMatch(caught, "fromMessenger = \\(chat, ids\\) => Raise\\(chat, ids, announced: true\\);")
            && Regex.IsMatch(caught, "fromGoogle = \\(chat, ids\\) => Raise\\(chat, ids, announced: false\\);"), "a provider's catch-up is announced the wrong way");

        // Log lines stay fixed words: the card line is the server's, with its text, and the port code writes no line
        // of its own.
        var cards = Read("src/MessageLink.Backends/Services/IncomingCardRequester.cs");
        Check(cards.Contains("log($\"link card ahead provider=google outcome={(refusal is null ? \"asked\" : \"refused\")} reason={refusal ?? \"-\"}\");", StringComparison.Ordinal), "the card line changed");
        Check(incoming.Contains("AppLog.Write($\"media prepared kind=clip provider={ProviderMedia.DiagnosticFor(clip.Id)} \" +", StringComparison.Ordinal)
            && incoming.Contains("AppLog.Write($\"media prepared kind={IncomingPhotos.KindOf(photo)} provider={ProviderMedia.DiagnosticFor(photo.Id)} \" +", StringComparison.Ordinal), "a prepared line changed");
        foreach (var path in new[] { "src/MessageLink.Protocol/ProtocolDispatcher.Incoming.cs", "src/MessageLink.Protocol/IncomingMediaProxies.cs", "src/MessageLink.Backends/Services/BackendCaughtUp.cs" })
            Check(!Regex.IsMatch(Read(path), "(log\\?\\.Invoke|log|Write)\\(\\$\""), path + " writes an interpolated line");
        Check(!Regex.IsMatch(Read("src/MessageLink.Protocol/ProtocolDispatcher.Incoming.cs"), "\\blog\\b", RegexOptions.IgnoreCase), "the dispatcher's 3.0b routes log");
        Console.WriteLine("PASS the incoming-photo, recent-photo and kept-history services name no backend and ask through the ports, with the switch off and on; the host serves them and announces catch-ups; log lines are unchanged");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolIncomingChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
