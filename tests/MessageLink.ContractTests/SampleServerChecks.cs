using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Net;
using System.Net.Sockets;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.SampleServer;

// The sample-data server (tools/MessageLink.SampleServer), which the Android client is built against: a device asks it
// to join and is let in with the codes it says; it serves the phone's made-up inbox through the real door (the
// conversations of four accounts, a long history to page back through, pictures, merges, labels, a draft and the
// private reading choice as a PC writes them), and its other side answers a send (delivered, read, a reply). Every
// check runs a fresh server on 127.0.0.1 in a temporary folder, with the other side's pace shortened.
internal static class SampleServerChecks
{
    public static async Task RunAsync()
    {
        await using var run = await Run.StartAsync();
        await JoinAsync(run);
        await InboxAsync(run);
        await SharedRowsAsync(run);
        await HermesAsync(run);
        await SendAsync(run);
        await ReadAndSettingsAsync(run);
        await PicturesAsync(run);
        await SendFileAsync(run);
        await ScheduledAsync(run);
        await ScaleAsync();
        await LatencyAsync();
    }

    // Both directions keep byte order and drain on a half-close; disposal also finishes a connection whose peer has
    // said nothing.
    private static async Task LatencyAsync()
    {
        using var target = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        var endpoint = (IPEndPoint)target.LocalEndpoint;
        var bytes = Enumerable.Range(0, 200_000).Select(i => (byte)(i % 251)).ToArray();
        await using (var relay = SampleLatency.Start(new IPEndPoint(IPAddress.Loopback, 0), endpoint, TimeSpan.FromMilliseconds(80)))
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, relay.Port);
            using var server = await target.AcceptTcpClientAsync();
            var clientStream = client.GetStream();
            var serverStream = server.GetStream();
            var answer = Task.Run(async () =>
            {
                using var received = new MemoryStream();
                await serverStream.CopyToAsync(received);
                Check(received.ToArray().SequenceEqual(bytes), "the delayed upload keeps every byte in order");
                await serverStream.WriteAsync(bytes);
                server.Client.Shutdown(SocketShutdown.Send);
            });
            var clock = Stopwatch.StartNew();
            for (var at = 0; at < bytes.Length; at += 997)
                await clientStream.WriteAsync(bytes.AsMemory(at, Math.Min(997, bytes.Length - at)));
            client.Client.Shutdown(SocketShutdown.Send);
            using var returned = new MemoryStream();
            await Within(clientStream.CopyToAsync(returned));
            await Within(answer);
            Check(returned.ToArray().SequenceEqual(bytes), "a half-closed upload still receives the whole delayed answer");
            Check(clock.Elapsed >= TimeSpan.FromMilliseconds(60), "the relay holds both directions back");
        }
        var idle = SampleLatency.Start(new IPEndPoint(IPAddress.Loopback, 0), endpoint, TimeSpan.FromMilliseconds(80));
        using var waiting = new TcpClient();
        await waiting.ConnectAsync(IPAddress.Loopback, idle.Port);
        using var accepted = await target.AcceptTcpClientAsync();
        var acceptedStream = accepted.GetStream();
        await Within(idle.DisposeAsync().AsTask());
        Check(await Within(acceptedStream.ReadAsync(new byte[1]).AsTask()) == 0, "shutdown closes an idle relay before returning");
    }

    // --scale and --history, the measure the Android client is timed with: the sample's own conversations kept, made-up
    // ones up to the count, listed a page at a time newest first with every one once, and one long history that pages
    // back whole. In process: the door is the same as above.
    private static async Task ScaleAsync()
    {
        var provider = new SampleProvider(new SampleWorld(scale: new SampleScale(260, 420)));
        var listed = new List<ChatSummary>();
        string? cursor = null;
        for (var pages = 0; pages < 20; pages++)
        {
            var page = await provider.GetChatsAsync(cursor);
            Check(page.Items.Count <= SampleProvider.ListPageSize, $"a page of {page.Items.Count}");
            listed.AddRange(page.Items);
            if (!page.HasMore) break;
            cursor = page.OldestCursor;
        }
        Check(listed.Count == 261 && listed.Select(c => c.Id).Distinct().Count() == 261, $"260 conversations and the long thread once each, got {listed.Count}");
        Check(listed.Zip(listed.Skip(1)).All(pair => pair.First.LastActivity >= pair.Second.LastActivity), "newest first across pages");
        Check(listed.Any(c => c.Id == SampleWorld.Messenger("leo")) && listed.All(c => c.Preview is not null && c.Id.StartsWith(c.AccountId.Split(':')[0] + ":", StringComparison.Ordinal)),
            "the sample's own kept, each under its account's scope with a preview");
        var seen = 0;
        string? older = null;
        for (var pages = 0; pages < 20; pages++)
        {
            var messages = await provider.GetMessagesAsync(SampleWorld.Messenger("long-thread"), older);
            seen += messages.Items.Count;
            if (!messages.HasMore) break;
            older = messages.OldestCursor;
        }
        Check(seen == 420, $"the long thread's whole history, got {seen}");
        Console.WriteLine("PASS A grown sample (--scale, --history) lists its conversations a page at a time, newest first and each once, and pages its long history whole");
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(4);

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at SampleServerChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private sealed class Run : IAsyncDisposable
    {
        private readonly List<string> said = [];
        public string Folder { get; } = Path.Combine(Path.GetTempPath(), "messages-sample-check-" + Guid.NewGuid().ToString("N"));
        public SampleHost Host { get; private set; } = null!;
        public ProtocolClient? Client { get; set; }
        public Uri Socket => new($"wss://127.0.0.1:{Host.Port}{NetworkEndpoint.Target}");
        public byte[] Pin => Convert.FromHexString(Host.Fingerprint);

        public string[] Said() { lock (said) return [.. said]; }

        public static async Task<Run> StartAsync()
        {
            var run = new Run();
            run.Host = await SampleHost.StartAsync(new SampleHostOptions(run.Folder, Port: 0,
                Pace: new SampleProvider.Pace(TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(30)),
                Say: line => { lock (run.said) run.said.Add(line); }));
            return run;
        }

        public async ValueTask DisposeAsync()
        {
            Client?.Dispose();
            await Host.DisposeAsync();
            try { Directory.Delete(Folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<T> Within<T>(Task<T> task) => await task.WaitAsync(Patience);
    private static async Task Within(Task task) => await task.WaitAsync(Patience);

    private static async Task JoinAsync(Run run)
    {
        string? shown = null;
        var joined = await NetworkEndpoint.JoinAsync(run.Socket, "Pixel", "0.0.0-test", code => shown = code, finishCode: async (again, token) =>
        {
            Check(!again, "the finish code the sample said did not match");
            // The sample says the finish code as soon as it has approved, which the wait's answer follows.
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < Patience)
            {
                if (run.Said().Select(line => Regex.Match(line, "finish code ([A-Z0-9]{3}-[A-Z0-9]{3})")).FirstOrDefault(match => match.Success) is { } match) return match.Groups[1].Value;
                await Task.Delay(10, token);
            }
            return null;
        }).WaitAsync(Patience);
        Check(joined.Pin.SequenceEqual(run.Pin), "the device pinned another certificate than the sample's");
        Check(shown is not null && run.Said().Any(line => line.Contains("\"Pixel\"", StringComparison.Ordinal) && line.Contains(shown, StringComparison.Ordinal)),
            "the sample did not say the code the device showed");
        run.Client = new ProtocolClient(NetworkEndpoint.Connector(run.Socket, joined.Pin, _ => Task.FromResult<byte[]?>(joined.Token)), "0.0.0-test", client: "android");
        await Within(run.Client.ConnectAsync());
        Check(run.Client.Version == ProtocolVersion.Current);
        Console.WriteLine("PASS A phone asks the sample server to join, is let in with the codes the server says, and connects with its token and pin");
    }

    private static async Task InboxAsync(Run run)
    {
        var client = run.Client!;
        var accounts = await Within(client.CallAsync<IReadOnlyList<ChatAccount>>(ProtocolMethods.AccountsList));
        Check(accounts.Select(a => a.Network).SequenceEqual(["Google Messages"]), "Google Messages' account alone, as the real server lists it");
        var page = await Within(client.CallAsync<ChatsListParams, Page<ChatSummary>>(ProtocolMethods.ChatsList, new()));
        Check(page is { HasMore: false } && page.Items.Count == 19, $"the sample's 17 provider conversations and two Hermes threads, got {page.Items.Count}");
        Check(page.Items.Zip(page.Items.Skip(1)).All(pair => pair.First.LastActivity >= pair.Second.LastActivity), "newest first");
        Check(page.Items.All(chat => chat.Preview is not null && chat.Id.StartsWith(chat.AccountId.Split(':')[0] + ":", StringComparison.Ordinal)),
            "each conversation sits under its account's scope and has a preview");
        Check(page.Items.Single(chat => chat.Id == SampleWorld.Google("landlord")).IsArchived && page.Items.Single(chat => chat.Id == SampleWorld.Messenger("crew")) is { Type: "group", IsMuted: true });
        // Leo's conversation has 120 older messages behind its recent ones: three pages back, oldest first within each,
        // no message twice.
        var seen = new List<ChatMessage>();
        string? cursor = null;
        for (var pages = 0; pages < 5; pages++)
        {
            var messages = await Within(client.CallAsync<MessagesPageParams, Page<ChatMessage>>(ProtocolMethods.MessagesPage, new(SampleWorld.Messenger("leo"), cursor)));
            Check(messages.Items.Count <= SampleProvider.PageSize && messages.Items.Zip(messages.Items.Skip(1)).All(p => string.CompareOrdinal(p.First.SortKey, p.Second.SortKey) < 0));
            seen.InsertRange(0, messages.Items);
            if (!messages.HasMore) break;
            cursor = messages.OldestCursor;
        }
        Check(seen.Count == 123 && seen.Select(m => m.Id).Distinct().Count() == 123, $"Leo's whole history once, got {seen.Count}");
        Console.WriteLine("PASS The sample server lists Google's account as the real one does, and seventeen conversations and two Hermes threads newest first, and pages a long history back to its start");
    }

    private static async Task SharedRowsAsync(Run run)
    {
        var client = run.Client!;
        var feed = await Within(client.SubscribeEventsAsync(null, null));
        // A first subscription starts with a resync, and a state follows it: the identity the shared rows are filed
        // under.
        ServerState? state = null;
        while (state is null) state = (await Within(feed.ReadAsync()))?.State;
        Check(state.Identity?.LocalKey == SampleHost.LocalKey && state.Scopes.Count == 5 && state.Scopes.Any(scope => scope.Scope == ProviderScopes.Hermes)
            && state.Scopes.Where(scope => scope.Scope != ProviderScopes.Hermes).All(scope => scope.Connected), "four accounts connected, and Hermes");
        var profile = NotificationIdentity.ProfileOf(state.Identity!.LocalKey)!;
        var sync = await Within(client.CallAsync<StateSyncParams, StateSyncResult>(ProtocolMethods.StateSync, new()));
        JsonElement? Row(string category, string id) => sync.Rows.SingleOrDefault(row => row.Key == PrivateState.KeyOf(profile, category, id))?.Value;
        var merges = Row(SharedCategories.Merges, SharedCategories.MergesRow)?.Deserialize<MergedConversation[]>();
        Check(merges is { Length: 2 } && merges.All(merge => merge.Id.StartsWith("merged:", StringComparison.Ordinal) && merge.Members.Length >= 2)
            && merges[0].Members.Select(m => m.Id).SequenceEqual([SampleWorld.Google("maya"), SampleWorld.Instagram("maya")]) && merges[1].Members.Length == 3, "the merges row as the PC writes it");
        var labels = Row(SharedCategories.Labels, SharedCategories.LabelsRow)?.Deserialize<LabelBook>();
        Check(labels is { Labels.Count: 4 } && labels.On(merges![0].Id).Count == 1 && !labels.ChatIds.Contains(SampleWorld.Google("maya")),
            "a merged conversation wears its label as the merge");
        // A scope for each of the four accounts, which saved messages are filed under; Messenger's also files a
        // Messenger draft.
        Check(state.Identity.SavedScopes.Count == 4 && state.Identity.SavedScopes.Single(s => s.AccountId == DraftOwners.MessengerAccount).Scope == SampleHost.MessengerScope &&
            state.Identity.SavedScopes.Select(s => s.AccountId).SequenceEqual(state.Identity.SavedScopes.Select(s => s.AccountId).Order(StringComparer.Ordinal)), "the sample's account scopes");
        var draftKey = PrivateState.KeyOf(DraftOwners.FileUnder(profile, SampleWorld.Draft.ChatId, SampleHost.MessengerScope), SharedCategories.Draft, SampleWorld.Draft.ChatId);
        Check(sync.Rows.Single(row => row.Key == draftKey).Value?.GetProperty("Text").GetString() == SampleWorld.Draft.Text, "Sam's draft, filed under the Messenger account as the PC files it");
        foreach (var word in SharedCategories.PrivateReadingWords)
        {
            var choice = Row(SharedCategories.Preferences, SharedCategories.PrivateReadingRowPrefix + word);
            Check(word == "instagram" ? choice is null : choice?.GetBoolean() == false, $"private reading for {word}");
        }
        Console.WriteLine("PASS The sample server's state names its identity, and its shared rows hold the PC's merges, labels, a draft and the private reading choice under that profile");
    }

    // The made-up Hermes (protocol 31): two profiles checked and titled from /v1/models, their scrollback (a repeat's
    // prompt, a picture, a note), the seeded repeat as a host-owned row, the state a client reads (never a key, set up
    // on the page only), and a message answered as Hermes streams a reply.
    private static async Task HermesAsync(Run run)
    {
        var client = run.Client!;
        var clock = Stopwatch.StartNew();
        ChatSummary research;
        while ((research = await Within(client.CallAsync<ChatIdParams, ChatSummary>(ProtocolMethods.ChatsGet, new(SampleHermes.ResearchChat)))).Title != "Research")
        {
            Check(clock.Elapsed < Patience, "the research profile was checked and named Research: " + research.Title);
            await Task.Delay(20);
        }
        var main = await Within(client.CallAsync<ChatIdParams, ChatSummary>(ProtocolMethods.ChatsGet, new(SampleHermes.DefaultChat)));
        Check(main is { Title: "Hermes", Network: "Hermes", Type: "single", UnreadCount: 0 } && research.UnreadCount == 1, "the threads' titles, and research's answer unread");
        var feed = await Within(client.SubscribeEventsAsync(null, null));
        ServerState? state = null;
        while (state is null) state = (await Within(feed.ReadAsync()))?.State;
        Check(state.Limits.Repeats && state.Hermes is { CanConfigure: false } hermes && hermes.Agents.Select(a => a.Name).SequenceEqual(["default", SampleHermes.Research])
            && hermes.Address == SampleHermes.Address + "/", "repeats kept, and Hermes as a server shows it: " + JsonSerializer.Serialize(state.Hermes, ProtocolJson.Options) + " repeats=" + state.Limits.Repeats);
        Check(!JsonSerializer.Serialize(state, ProtocolJson.Options).Contains("sample-hermes-", StringComparison.Ordinal), "no key in the state");
        var messages = (await Within(client.CallAsync<MessagesPageParams, Page<ChatMessage>>(ProtocolMethods.MessagesPage, new(SampleHermes.DefaultChat, null)))).Items;
        Check(messages.Count == 7 && messages.Single(m => m.Type == "scheduled") is { IsOutgoing: true, Text: SampleHermes.RepeatText }
            && messages.Single(m => m.Type == "system").Text == "New conversation" && messages.Count(m => m.Type == "img") == 1, "the scrollback: a repeat's prompt, a note and a picture");
        var picture = messages.Single(m => m.Type == "img").Attachments.Single();
        var chunk = await Within(client.CallAsync<MediaReadParams, MediaChunk>(ProtocolMethods.MediaRead, new(picture, 0, 64 * 1024)));
        Check(picture.Id!.StartsWith(HermesIds.MediaPrefix, StringComparison.Ordinal) && Convert.FromBase64String(chunk.Data).AsSpan(0, 4).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47 }), "the picture reads back");
        // A file Hermes sent is a file's card, read by the same media read as any service's file, byte for byte.
        var sent = (await Within(client.CallAsync<MessagesPageParams, Page<ChatMessage>>(ProtocolMethods.MessagesPage, new(SampleHermes.ResearchChat, null)))).Items
            .Single(m => m.Type == "file");
        var table = sent.Attachments.Single();
        Check(sent is { IsOutgoing: false, Text: "Here's this week's tide table." } && table is { Type: "file", Name: SampleHermes.TideTableName, MimeType: "application/pdf", SourceUrl: null }
            && table.Size == SampleHermes.TideTable.Length, "a file from Hermes, with its caption: " + JsonSerializer.Serialize(table, ProtocolJson.Options));
        var bytes = await Within(MediaTransfer.ReadAsync(client, table, inline: false, CancellationToken.None));
        Check(bytes.AsSpan().SequenceEqual(SampleHermes.TideTable), "and reads back byte for byte");
        var profile = NotificationIdentity.ProfileOf(SampleHost.LocalKey)!;
        var sync = await Within(client.CallAsync<StateSyncParams, StateSyncResult>(ProtocolMethods.StateSync, new()));
        var repeat = sync.Rows.Where(row => row.Key.StartsWith(SharedCategories.Repeat + ":", StringComparison.Ordinal) && row.Value is not null)
            .Select(row => (row.Key, Item: row.Value!.Value.Deserialize<RepeatingSend>()!)).Single();
        Check(repeat.Key == PrivateState.KeyOf(profile, SharedCategories.Repeat, repeat.Item.Id) && repeat.Item is { Text: SampleHermes.RepeatText, Days: RepeatRule.Weekdays, Minute: 420 }
            && repeat.Item.ChatId == SampleHermes.DefaultChat, "the seeded repeat, weekdays at 7:00");
        // A message: in the thread at once, then the reply fills in under one id and is told as new once, whole.
        var receipt = await Within(client.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, new(ProtocolClient.NewOperationId(), SampleHermes.ResearchChat, "How tall is the tallest tree?")));
        var changes = new List<RealtimeEvent>();
        while (!changes.Any(e => e.IsNewMessage == true))
            if ((await Within(feed.ReadAsync()))?.Event is { ChatId: { } id, Kind: RealtimeKind.MessageChanged } change && id == SampleHermes.ResearchChat) changes.Add(change);
        var replyId = changes.Single(e => e.IsNewMessage == true).Ids!.Single();
        var reply = await Within(client.CallAsync<MessageIdParams, ChatMessage>(ProtocolMethods.MessagesResolve, new(SampleHermes.ResearchChat, replyId)));
        Check(replyId != receipt.PendingMessageId && changes.Any(e => e.IsNewMessage == false && e.Ids?.Contains(replyId) == true), "the reply filled in before it was told as new");
        Check(reply is { IsOutgoing: false } && reply.Text!.Contains("How tall is the tallest tree?", StringComparison.Ordinal), "the reply says what was asked: " + reply.Text);
        Console.WriteLine("PASS The sample server's made-up Hermes: two profiles titled from their models, scrollback with a repeat's prompt, a note and a picture, the seeded repeat, no key in the state, and a reply streamed in");
    }

    private static async Task SendAsync(Run run)
    {
        var client = run.Client!;
        var feed = await Within(client.SubscribeEventsAsync(null, null));
        var chat = SampleWorld.Google("maya");
        var receipt = await Within(client.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, new(ProtocolClient.NewOperationId(), chat, "On my way")));
        Check(receipt.ChatId == chat && !string.IsNullOrEmpty(receipt.PendingMessageId));
        // The send's own event, then delivered and read (receipt only), then a new message from Maya.
        var kinds = new List<RealtimeEvent>();
        while (!kinds.Any(e => e.IsNewMessage == true))
            if ((await Within(feed.ReadAsync()))?.Event is { ChatId: { } id } change && id == chat) kinds.Add(change);
        Check(kinds.Any(e => e.Kind == RealtimeKind.MessageChanged && e.Ids?.Contains(receipt.PendingMessageId) == true && e.ReceiptOnly), "a receipt-only change to the send");
        var sent = await Within(client.CallAsync<MessageIdParams, ChatMessage>(ProtocolMethods.MessagesResolve, new(chat, receipt.PendingMessageId)));
        Check(sent is { IsOutgoing: true, Text: "On my way", Transport: "RCS" } && sent.Delivery is { DeliveredParticipantCount: 1, Seen: true }, "the send was delivered and read");
        var after = await Within(client.CallAsync<ChatIdParams, ChatSummary>(ProtocolMethods.ChatsGet, new(chat)));
        Check(after.Preview is { IsOutgoing: false } && after.UnreadCount == 1, "Maya's answer is the newest message and unread");
        // A send repeated under its operation id is answered as the first one was, and sends nothing twice.
        var op = ProtocolClient.NewOperationId();
        var first = await Within(client.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, new(op, SampleWorld.Google("dad"), "Once")));
        var again = await Within(client.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, new(op, SampleWorld.Google("dad"), "Once")));
        Check(first.PendingMessageId == again.PendingMessageId && run.Host.World.Find(SampleWorld.Google("dad"))!.Messages.Count(m => m.Text == "Once") == 1);
        Console.WriteLine("PASS A text sent to the sample is delivered, read where its route reports reading, answered by a new message, and sent once under one operation id");
    }

    private static async Task ReadAndSettingsAsync(Run run)
    {
        var client = run.Client!;
        var chat = SampleWorld.Voice("t.+15550177");
        var before = await Within(client.CallAsync<ChatIdParams, ChatSummary>(ProtocolMethods.ChatsGet, new(chat)));
        Check(before.UnreadCount == 1 && before.Preview?.CallKind == "voicemail" && before.Preview.Attachments.Single() is { IsVoiceNote: true, DurationSeconds: 18 });
        await Within(client.CallAsync<MarkReadParams, Done>(ProtocolMethods.ChatsMarkRead, new(chat, before.Preview!.Id, Admitted: true)));
        Check((await Within(client.CallAsync<ChatIdParams, ChatSummary>(ProtocolMethods.ChatsGet, new(chat)))).UnreadCount == 0);
        var archived = await Within(client.MutateAsync<ChatSetParams, ChatSummary>(ProtocolMethods.ChatsSet, new(ProtocolClient.NewOperationId(), chat, ChatSetting.Archived, true)));
        Check(archived.IsArchived);
        Console.WriteLine("PASS The sample server marks a conversation read and archives one when asked");
    }

    private static async Task PicturesAsync(Run run)
    {
        var client = run.Client!;
        var photo = run.Host.World.Find(SampleWorld.Google("maya"))!.Messages.SelectMany(m => m.Attachments).First(a => a.Type == "img");
        async Task<byte[]> Read(bool inline)
        {
            var bytes = new List<byte>();
            long total;
            do
            {
                var chunk = await Within(client.CallAsync<MediaReadParams, MediaChunk>(ProtocolMethods.MediaRead, new(photo, bytes.Count, 64 * 1024, Inline: inline)));
                bytes.AddRange(Convert.FromBase64String(chunk.Data));
                total = chunk.Total;
            } while (bytes.Count < total);
            return [.. bytes];
        }
        static (int Width, int Height) Size(byte[] png) =>
            (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
        var full = await Read(false);
        var small = await Read(true);
        Check(full.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) && Size(full) == (1600, 1200), "the photograph itself");
        Check(Size(small) == (480, 360) && small.Length < full.Length, "the smaller copy a conversation draws");
        Console.WriteLine("PASS The sample server's photographs come down in chunks as PNGs, the conversation's copy smaller than the photograph");
    }

    private static async Task ScheduledAsync(Run run)
    {
        var client = run.Client!;
        var profile = NotificationIdentity.ProfileOf(SampleHost.LocalKey)!;
        async Task<List<(string Key, ScheduledSend Item, long Rev)>> Rows()
        {
            var sync = await Within(client.CallAsync<StateSyncParams, StateSyncResult>(ProtocolMethods.StateSync, new()));
            return [.. sync.Rows.Where(row => row.Key.StartsWith(SharedCategories.Scheduled + ":", StringComparison.Ordinal) && row.Value is not null)
                .Select(row => (row.Key, Item: ScheduledRowJson.Read(System.Text.Encoding.UTF8.GetBytes(row.Value!.Value.GetRawText()))!, row.Rev))
                .Where(row => row.Key == PrivateState.KeyOf(profile, SharedCategories.Scheduled, row.Item.Id))];
        }
        // The phone's birthday message for Leo is kept from the start, waiting for eight o'clock.
        var seed = (await Rows()).Single();
        Check(seed.Item is { Text: SampleHost.SeedText, State: ScheduledSendState.Waiting } && seed.Item.ChatId == SampleWorld.Messenger("leo") && seed.Item.Due.Hour == 20, "the seeded message");
        // A message for Dad a moment from now: kept, then sent by the server itself, and its row goes.
        var op = ProtocolClient.NewOperationId();
        var made = await Within(client.MutateAsync<ScheduledCreateParams, ScheduledAnswer>(ProtocolMethods.ScheduledCreate,
            new(op, SampleWorld.Google("dad"), "Leaving now", DateTimeOffset.UtcNow.AddSeconds(1))));
        Check(made is { Status: ScheduledStatuses.Done } && made.Id == ScheduledIds.Of(op) && (await Rows()).Any(row => row.Item.Id == made.Id), "the new message's row");
        var dad = run.Host.World.Find(SampleWorld.Google("dad"))!;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!dad.Messages.Any(m => m.IsOutgoing && m.Text == "Leaving now") || (await Rows()).Any(row => row.Item.Id == made.Id))
        {
            Check(clock.Elapsed < TimeSpan.FromSeconds(4), "the server sent the message at its time and dropped its row");
            await Task.Delay(50);
        }
        // Cancelled at the rev drawn: gone, and a second cancel at that rev is a conflict, not a failure.
        var cancel = await Within(client.MutateAsync<ScheduledCommandParams, ScheduledAnswer>(ProtocolMethods.ScheduledCancel, new(ProtocolClient.NewOperationId(), seed.Item.Id, seed.Rev)));
        Check(cancel.Status == ScheduledStatuses.Done && (await Rows()).Count == 0, "the seed cancelled");
        var again = await Within(client.MutateAsync<ScheduledCommandParams, ScheduledAnswer>(ProtocolMethods.ScheduledCancel, new(ProtocolClient.NewOperationId(), seed.Item.Id, seed.Rev)));
        Check(again.Status == ScheduledStatuses.Conflict, again.Status);
        Console.WriteLine("PASS The sample server keeps Send later as a server does: a seeded message waits, one due now is sent by the server and its row goes, and a cancel at the drawn rev removes one");
    }

    private static async Task SendFileAsync(Run run)
    {
        var client = run.Client!;
        var chat = SampleWorld.Google("dad");
        byte[] bytes = [.. Enumerable.Range(0, 70_000).Select(i => (byte)(i % 251))];
        var permission = await Within(client.CallAsync<AttachmentFileParams, SendPermission>(ProtocolMethods.AttachmentsFilePermission, new(chat, new("garden.png", "image/png", bytes.Length))));
        Check(permission.Allowed);
        var begun = await Within(client.CallAsync<UploadBeginParams, UploadBegun>(ProtocolMethods.MediaUploadBegin, new("image/png", bytes.Length, "garden.png")));
        await Within(client.CallAsync<UploadChunkParams, UploadReceived>(ProtocolMethods.MediaUploadChunk, new(begun.UploadId, 0, Convert.ToBase64String(bytes, 0, 40_000))));
        var received = await Within(client.CallAsync<UploadChunkParams, UploadReceived>(ProtocolMethods.MediaUploadChunk, new(begun.UploadId, 40_000, Convert.ToBase64String(bytes, 40_000, 30_000))));
        var ended = await Within(client.CallAsync<UploadIdParams, UploadEnded>(ProtocolMethods.MediaUploadEnd, new(begun.UploadId)));
        Check(received.Received == bytes.Length && ended.Length == bytes.Length, "the upload held every byte");
        var receipt = await Within(client.MutateAsync<AttachmentSendParams, SendReceipt>(ProtocolMethods.AttachmentsSend,
            new(ProtocolClient.NewOperationId(), chat, new(begun.UploadId, "garden.png", "image/png", bytes.Length), "From the garden")));
        var sent = await Within(client.CallAsync<MessageIdParams, ChatMessage>(ProtocolMethods.MessagesResolve, new(chat, receipt.PendingMessageId)));
        var attachment = sent.Attachments.Single();
        Check(sent.IsOutgoing && attachment is { Type: "img", Name: "garden.png" } && (attachment.Caption ?? sent.Text) == "From the garden", "the sent picture and its caption");
        var chunk = await Within(client.CallAsync<MediaReadParams, MediaChunk>(ProtocolMethods.MediaRead, new(attachment, 0, 1 << 20)));
        Check(Convert.FromBase64String(chunk.Data).SequenceEqual(bytes), "the sent picture reads back as the bytes that went up");
        Console.WriteLine("PASS A picture sent to the sample goes up in chunks, arrives with its caption, and reads back as the bytes that went up");
    }
}
