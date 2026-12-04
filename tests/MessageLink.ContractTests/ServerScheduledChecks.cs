using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Protocol;
using static ProtocolTransportChecks;
using static SharedRig;

// A server keeps its clients' scheduled sends and fires them itself, once, even with every client closed. The server is
// a real shared state (SharedStateStore in a temporary folder), event log, operation journal and ServerScheduledSends
// over a fake provider that counts every frame asked of it, with real dispatchers for its clients, each a client
// composed by the client composition (SharedRig's TestClient) over a ProtocolClient, with the window's ScheduledSends
// over its link. Time moves only when a check moves it. Nothing touches a provider, an account, a real send or the
// person's data.
internal static partial class ServerScheduledChecks
{
    private const string Chat = "google-direct:thread";
    private const string Words = "synthetic scheduled words for the server";
    private static readonly DateTimeOffset Start = new(2026, 10, 9, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    public static bool Owns(string method) => method.StartsWith("scheduled.", StringComparison.Ordinal) || method == ProtocolMethods.RefusedDismiss;

    /// <summary>Samples of every params and result record, for the round trips every record of the protocol is held to
    /// (ProtocolChecks).</summary>
    internal static IEnumerable<(Type Type, object Value)> Samples()
    {
        yield return (typeof(ScheduledCreateParams), new ScheduledCreateParams("op-1", "chat-1", "Words é 😀", Start, "m-1", "Preview"));
        yield return (typeof(ScheduledUpload), new ScheduledUpload(new UploadRef("u-1", "photo é.jpg", "image/jpeg", 300), 40, 30));
        yield return (typeof(ScheduledPlacedFile), new ScheduledPlacedFile(2, new ScheduledFile("note.m4a", "audio/mp4", 9000, true, 4.5)));
        yield return (typeof(ScheduledCommandParams), new ScheduledCommandParams("op-2", "host:scheduled:op-1", 12));
        yield return (typeof(RefusedDismissParams), new RefusedDismissParams("op-3", "sched:host:scheduled:op-1:1"));
        yield return (typeof(ScheduledAnswer), new ScheduledAnswer(ScheduledStatuses.Done, "host:scheduled:op-1", 13, null, new ScheduledText("chat-1", "Words é 😀", Start, "m-1", "Preview")));
    }

    public static async Task RunAsync()
    {
        ComposedReconcile();
        await ReviewOrdinaryUnknownIsSharedAsync();
        await UnknownSendSettledByCopyAsync();
        await ReviewOrdinarySendCrashIsSharedAsync();
        await ReviewSharedReadSuppressesNotificationAsync();
        Catalogue();
        Categories();
        await TwoClientsSendNowAsync();
        await CrashBetweenSendingAndAnswerAsync();
        await FireWithEveryClientClosedAsync();
        await CancelRacesFireAsync();
        await OldClientHermesLineHoldsThroughACancelAsync();
        await RefusedCreateSurvivesARestartAsync();
        await DiscardSurvivesARestartAsync();
        await EditAsync();
        await OfflineRefusedAsync();
        await OldHostAsync();
        await HostWithoutSchedulerAsync();
        await CreateIsJournaledAsync();
        await WholeHistoryAsksNoServiceAwayAsync();
        await RefusedAndUnknownAsync();
        await LostAnswerAsync();
        await AccountScopeAsync();
        await WindowAndRetryAsync();
        await InProcessUnchangedAsync();
        await ReviewUnknownIsSharedAsync();
        await ReviewLeftoverAtUpgradeAsync();
        await NumberedRowsNamedAsync();
        await ManyNumberedRowsNamedAsync();
        await DowngradeLeavesCachedRowsAsync();
        await ReviewScheduledRowsPinTheSpaceAsync();
        await ReviewLostEditKeepsWordsAsync();
        await ReviewUnknownCreateIsAPlaceholderAsync();
        await StandInEditWithoutWordsIsACopyAsync();
        await ReviewASaveIsOneCommitAsync();
        await ReviewSnapshotKeepsOtherProfilesRowsAsync();
        await ReviewDoneIsNotRefusedAsync();
        await ReviewStartRetriesAsync();
        await ReviewUnrecordedStaysSendingAsync();
        await StandInIsKeptOnTheDeviceAsync();
        await ComposerSaysTheEditIsUnresolvedAsync();
        await RetiredIdIsNeverMadeAgainAsync();
        await NoScopeNoMessageAsync();
        await PruneKeepsFreshWarningsAsync();
        await UnsettledOneOwnerAsync();
        await ReplayDuringLoadCannotResurrectAsync();
        await CancelBetweenCheckAndCreateAsync();
        await RetiredIdsAreNeverForgottenAsync();
        await ReviewResetKeepsRetiredIdsAsync();
        await CancelOfStandInNeverMakesAMessageAsync();
        await EditOfStandInAfterALostAnswerKeepsTheWordsAsync();
        await OlderHostNeverGetsADiscardAsync();
        await DiscardWithNoKeyChangesNothingAsync();
        await DoneIsNotRefusedAfterTheSaveAsync();
        await SendNowDoneIsNotRefusedAfterItWentAsync();
        await StopWhileTheStartIsWrittenAsync();
        await UnwrittenStartNeverSendsAsync();
        await ReplayedCreateOverAnUnkeptRemovalAsync();
        await FilesAsync();
        Composition();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerScheduledChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // ---- Fakes ----

    private sealed class MemoryState : IPrivateStateStore
    {
        private readonly ConcurrentDictionary<string, byte[]> values = new(StringComparer.Ordinal);
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.TryGetValue(key, out var value) ? value : null);
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.TryRemove(key, out _); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]);
        public IEnumerable<string> Texts => values.Values.Select(System.Text.Encoding.UTF8.GetString);
    }

    private sealed class MemoryJournal : IOperationJournalStore
    {
        public byte[]? Blob;
        /// <summary>Every write fails, as a full disk's does.</summary>
        public volatile bool FailWrites;
        /// <summary>While set, a write waits on it and never lands: the process died while it was being
        /// written.</summary>
        public volatile TaskCompletionSource? Dying;
        public int DyingWrites;
        public Task<byte[]?> ReadAsync() => Task.FromResult(Blob is null ? null : (byte[]?)Blob.Clone());
        public async Task WriteAsync(byte[] value)
        {
            if (FailWrites) throw new IOException("Synthetic disk full.");
            if (Dying is { } dying) { Interlocked.Increment(ref DyingWrites); await dying.Task; return; }
            Blob = (byte[])value.Clone();
        }
    }

    private sealed class Identity(Func<IReadOnlyList<AccountScope>> scopes, Func<string?>? key = null) : IServerIdentity
    {
        public bool GooglePaired => true;
        public Task<ServerIdentity> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ServerIdentity(true, key is null ? LocalKey : key(), scopes()));
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public event EventHandler? Changed { add { } remove { } }
    }

    // Time moves only when a check advances it; a timer fires when its moment is passed.
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private readonly object gate = new();
        private DateTimeOffset now = start;
        private readonly List<Timer> timers = [];
        public override DateTimeOffset GetUtcNow() { lock (gate) return now; }
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public void Advance(TimeSpan by)
        {
            Timer[] due;
            lock (gate)
            {
                now += by;
                due = [.. timers.Where(t => t.Due <= now)];
                foreach (var timer in due) timers.Remove(timer);
            }
            foreach (var timer in due) timer.Fire();
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }
        private sealed class Timer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset Due { get; private set; }
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock.gate)
                {
                    clock.timers.Remove(this);
                    if (dueTime == Timeout.InfiniteTimeSpan) return true;
                    Due = clock.now + dueTime;
                    clock.timers.Add(this);
                }
                return true;
            }
            public void Dispose() { lock (clock.gate) clock.timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class History(Provider provider) : IMessageSender, IMessageActions
    {
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => provider.GetSendPermissionAsync(chatId, cancellationToken);
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => provider.SendTextAsync(chatId, text, cancellationToken);
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => provider.ResolveMessageAsync(chatId, messageId, cancellationToken);
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => provider.GetOptionsAsync(chatId, messageId, cancellationToken);
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) => provider.ReplyAsync(chatId, messageId, text, cancellationToken);
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) => provider.ReactAsync(chatId, messageId, reaction, remove, cancellationToken);
    }

    // The provider behind the server: every send asked of it is a frame, counted, with the words it carried.
    private sealed class Provider : IMessageSender, IMessageActions, IChatReader, IProviderConnectionState, IReadStateWriter, IAttachmentBackend, IAttachmentBatchBackend
    {
        public readonly List<(string Chat, string Text, string? Reply)> Frames = [];
        public volatile bool Connected = true;
        public volatile TaskCompletionSource? SendGate, PermissionGate;
        /// <summary>While set, a read of a conversation (the account checks') waits on it; ChatReads counts those
        /// reached.</summary>
        public volatile TaskCompletionSource? ChatGate;
        public int ChatReads;
        public int PermissionAsks;
        public int? MaxTextLength;
        public int ReadMarks;
        public Func<int, Exception?>? Fail;
        public readonly ConcurrentDictionary<string, ChatSummary> Chats = new(StringComparer.Ordinal);
        public readonly ConcurrentDictionary<string, ChatMessage> Messages = new(StringComparer.Ordinal);
        public int Sends { get { lock (Frames) return Frames.Count; } }
        public bool AnyConnected => Connected;
        public bool IsConnected(string chatId) => Connected;
        public bool IsScopeConnected(string scope) => Connected;

        public async Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref PermissionAsks);
            if (PermissionGate is { } gate) await gate.Task.WaitAsync(cancellationToken);
            return new SendPermission(true, "", MaxTextLength);
        }

        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => FrameAsync(chatId, text, null);
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) => FrameAsync(chatId, text, messageId);
        public Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken cancellationToken = default) => GetSendPermissionAsync(chatId, cancellationToken);
        public Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => GetSendPermissionAsync(chatId, cancellationToken);
        public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => Task.FromResult(new AttachmentCaptionSupport(true, null));
        public Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default, string? caption = null) => FrameAsync(chatId, caption ?? "Synthetic attachment", null);
        public bool CanSave(MessageAttachment attachment) => false;
        public Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public volatile bool Albums = true;
        /// <summary>The frame of this number, and every one after it, waits while this is not 0 (0: none
        /// waits).</summary>
        public volatile int Hold;
        public bool CanSendBatch(string chatId, IReadOnlyList<AttachmentFile> files) => Albums;
        public Task<SendReceipt> SendBatchAsync(string chatId, IReadOnlyList<AttachmentFile> files, CancellationToken cancellationToken = default) => FrameAsync(chatId, "Synthetic album", null);

        private async Task<SendReceipt> FrameAsync(string chatId, string text, string? reply)
        {
            int number;
            lock (Frames) { Frames.Add((chatId, text, reply)); number = Frames.Count; }
            while (Hold > 0 && number >= Hold) await Task.Delay(10);
            if (SendGate is { } gate) await gate.Task;
            if (Fail?.Invoke(number) is { } failure) throw failure;
            return new SendReceipt(chatId, "pending-" + number);
        }

        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Messages.TryGetValue(messageId, out var message) ? message : new ChatMessage(messageId, chatId, "self", "You", Start, "1", null, "text", true, false, false, null, null, [], [],
                new(null, null, null, null, new Dictionary<string, bool?>())));

        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) { Interlocked.Increment(ref ReadMarks); return Task.CompletedTask; }

        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref ChatReads);
            if (ChatGate is { } gate) await gate.Task;
            return Chats.TryGetValue(chatId, out var chat) ? chat : throw new KeyNotFoundException();
        }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    // ---- A server and its clients ----

    /// <summary>A server as ProtocolServer.Create composes one: the shared state, the server's one journal over a store
    /// that outlives it, the event log, the schedule.</summary>
    private sealed class Host : IDisposable
    {
        private readonly Folder folder = new();
        private readonly List<IFrameChannel> open = [];
        private readonly MemoryJournal journalStore = new();
        public byte[]? JournalBlob => journalStore.Blob;
        public MemoryJournal JournalStore => journalStore;
        private readonly List<IDisposable> retired = [];
        public string Root => folder.Path;
        public ManualClock Clock { get; } = new(Start);
        public Provider Provider { get; } = new();
        public Lines Lines { get; } = new();
        public MemoryState State { get; } = new();
        public Func<IReadOnlyList<AccountScope>> Scopes { get; set; } = () => [];
        public SharedStateStore Store { get; private set; } = null!;
        public OperationJournal Journal { get; private set; } = null!;
        public ServerUnsettledSends Unsettled { get; private set; } = null!;
        public EventLog Log { get; private set; } = null!;
        public UploadStore Uploads { get; } = new();
        /// <summary>What the server's whole history holds, as its held reads answer.</summary>
        public HeldCopies Held { get; } = new();
        public MessageLink.Storage.ScheduledFileStore Files { get; private set; } = null!;
        public long FilesCapacity { get; } = MessageLink.Storage.ScheduledFileStore.DefaultCapacity;
        public ServerScheduledSends? Scheduled { get; private set; }
        public int Highest { get; set; } = ProtocolVersion.Current;
        public bool Schedules { get; }
        /// <summary>Filed under a pinned space key, as the two servers file their shared state; otherwise under the
        /// profile, as a bare store is.</summary>
        public bool Spaced { get; }
        /// <summary>Sends through a stand-in for the whole history, which knows nothing of connections, as a server
        /// keeping whole history does (ProtocolServer).</summary>
        public bool WholeHistory { get; }
        /// <summary>The key the server has now (null: nothing signed in), and how many reads of it fail
        /// first.</summary>
        public Func<string?> LiveKey { get; set; } = () => LocalKey;
        public int KeyFailures;
        private TaskCompletionSource? keyHold;
        private int keyReads;
        /// <summary>How many times the key has been read, and the number of the read that fails (0: none).</summary>
        public int KeyReads => Volatile.Read(ref keyReads);
        public volatile int FailKeyRead;
        /// <summary>Pauses the next read of the key (see Boot) until the returned source is completed.</summary>
        public TaskCompletionSource HoldKey() { var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); keyHold = hold; return hold; }
        /// <summary>No hold is armed: one armed has been reached by a read of the key, which now waits on it.</summary>
        public bool KeyHoldReached => Volatile.Read(ref keyHold) is null;
        public volatile bool Down;

        public Host(bool schedules = true, bool spaced = false, bool wholeHistory = false, long filesCapacity = MessageLink.Storage.ScheduledFileStore.DefaultCapacity)
        {
            Schedules = schedules; Spaced = spaced; WholeHistory = wholeHistory; FilesCapacity = filesCapacity;
            Boot();
        }

        /// <summary>The server started: its files are the same ones, everything else is new.</summary>
        private void Boot()
        {
            Log = new EventLog(new Idle());
            Store = new SharedStateStore(Path.Combine(folder.Path, "Server", SharedStateStore.FileName), new ClientProtector(), Lines.Add, Clock);
            var log = Log;
            IServerIdentity identity = new Identity(() => Scopes(), () => LiveKey());
            // As ProtocolServer.Create attaches a server's store: the key is the pinned one, and the first row kept
            // pins it.
            if (Spaced) identity = Store.AttachSpace(change => log.AppendShared(change), identity);
            else
                Store.Attach(change => log.AppendShared(change), async _ =>
                {
                    // The first read of the profile after a check armed HoldKey waits until the check lets it go: the
                    // only way to stop the server at a point inside one of its steps.
                    if (Interlocked.Exchange(ref keyHold, null) is { } hold) await hold.Task;
                    if (Interlocked.Increment(ref keyReads) == FailKeyRead) throw new IOException("The key could not be read.");
                    if (Interlocked.Decrement(ref KeyFailures) >= 0) throw new IOException("The key could not be read.");
                    return NotificationIdentity.ProfileOf(LiveKey());
                });
            Journal = new OperationJournal(Clock, Lines.Add, journalStore);
            Unsettled = new ServerUnsettledSends(Store, Clock, Lines.Add);
            Unsettled.Watch(Log, Held);
            Unsettled.Serve(Journal);
            if (!Schedules) return;
            var history = WholeHistory ? new History(Provider) : null;
            Files = new MessageLink.Storage.ScheduledFileStore(Path.Combine(folder.Path, "scheduled-files.db"), new FileSeal(), FilesCapacity);
            Scheduled = new ServerScheduledSends(Store, history ?? (IMessageSender)Provider, history ?? (IMessageActions)Provider, Provider, identity, Journal, Unsettled,
                new ServerScheduled(Clock, Files: Files), Lines.Add, new ScheduledFilePorts(Files, Uploads, Provider, Provider));
        }

        /// <summary>The process died: nothing it was doing is finished or told, and the next server finds what it left
        /// on disk and in its journal.</summary>
        public async Task CrashAsync(bool start = true, bool freshStore = false)
        {
            var wasDown = Down;
            Down = true;
            try
            {
                Sever();
                retired.Add(Scheduled!);
                // Stopped, not drained: a send the old server had begun stays begun (its provider call is whatever the
                // check holds open).
                Scheduled!.Dispose();
                Log.Dispose();
                // A shared.db made anew: another epoch, so every client is handed a snapshot.
                if (freshStore) foreach (var file in Directory.GetFiles(Path.Combine(folder.Path, "Server"), SharedStateStore.FileName + "*")) File.Delete(file);
                Boot();
                if (start) await Scheduled!.StartAsync();
            }
            // As a real server does, accept connections only after its service graph is rebuilt. Otherwise a reconnect
            // can capture the disposed old scheduler.
            finally { Down = wasDown; }
        }

        public Task<IFrameChannel> Connect(CancellationToken cancellationToken)
        {
            if (Down) return Task.FromException<IFrameChannel>(new IOException("Nothing is listening."));
            var (client, server) = LoopbackChannel.CreateInProcessPair();
            var services = new ProtocolServices(Events: Log, SharedState: Store, Scheduled: Scheduled, Sender: Provider, Actions: Provider,
                Attachments: Provider, AttachmentBatches: Provider, Uploads: Uploads);
            _ = new ProtocolDispatcher(server, services, "0.0.0-test", null, Lines.Add, Journal) { HighestProtocol = Highest }.Start();
            lock (open) open.Add(client);
            return Task.FromResult(client);
        }

        public void Sever()
        {
            lock (open)
            {
                foreach (var channel in open) channel.Close();
                open.Clear();
            }
        }

        /// <summary>The rows the server holds, as the engine reads them.</summary>
        public async Task<ScheduledSend[]> RowsAsync() =>
            [.. (await Store.LiveRowsWithRevAsync("scheduled:")).Select(row => ScheduledRowJson.Read(row.Value)!).OrderBy(item => item.Due)];

        public async Task<(ScheduledSend Item, long Rev)> RowAsync(string id)
        {
            var rows = await Store.LiveRowsWithRevAsync("scheduled:");
            var row = rows.Single(found => ScheduledRowJson.Read(found.Value)?.Id == id);
            return (ScheduledRowJson.Read(row.Value)!, row.Rev);
        }

        public async Task MoveAsync(TimeSpan by)
        {
            Clock.Advance(by);
            if (Scheduled is not null) await Scheduled.Idle;
        }

        /// <summary>A command as a client's dispatcher would hand it to the schedule, with the rev read from the row
        /// now.</summary>
        public async Task<ScheduledAnswer> CancelNowAsync(string id) =>
            await Scheduled!.CancelAsync(new ScheduledCommandParams(ProtocolClient.NewOperationId(), id, (await RowAsync(id)).Rev));

        public void Dispose()
        {
            Sever();
            Provider.SendGate?.TrySetResult();
            Provider.PermissionGate?.TrySetResult();
            Provider.ChatGate?.TrySetResult();
            Provider.Hold = 0;
            Scheduled?.Dispose();
            foreach (var old in retired) old.Dispose();
            Log.Dispose();
            folder.Dispose();
        }
    }

    // The composed client's Send later is made over the replica's own connection, which says what became of a lost send
    // and is asked about an earlier run's : ProtocolLocalChecks.ReconcileAsync holds what SendLater does with it.
    private static void ComposedReconcile()
    {
        using var host = new Host();
        using var device = new Device(host);
        Check(ReferenceEquals(device.Composed.SendLater.Connection, device.Client), "the composed client's Send later is not over its connection");
        Console.WriteLine("PASS Scheduled sends: the composed client's Send later reconciles over the replica's own connection");
    }

    // What the app on a PC composes for a server's client: the composed client (its connection, replica, scheduled-send
    // link and outbox, over a sender of its own that must never be asked, and read-here marks written at once), and the
    // window's ScheduledSends and InterruptedSends it composes over them (SendLater).
    private sealed class Device : IDisposable
    {
        private readonly Folder folder = new();
        private readonly TestClient client;
        public Lines Lines => client.Lines;
        public ProtocolClient Client => client.Client;
        public ReplicatedStateStore Replica => client.Replica;
        public PrivateState State => client.State;
        public ReadHereMarks Marks => client.Marks;
        public ScheduledServerLink Link => client.Link;
        public ComposedClient Composed => client.Composed;
        public ScheduledSends Sends => client.Composed.SendLater.Scheduled;
        public InterruptedSends Interrupted => client.Composed.SendLater.Interrupted;
        public LocalSender Sender { get; } = new();
        public Outbox Outbox => client.Outbox;
        public List<string> Changes { get; } = [];

        public Device(Host host, int protocol = ProtocolVersion.Current, Func<ScheduledProxy, IScheduledCommands>? commands = null)
        {
            client = new TestClient(host.Connect, folder.Path, protocol, commands is null ? null : scheduled => commands((ScheduledProxy)scheduled), Sender,
                clock: host.Clock, drawsReadHere: true, readHereDelay: TimeSpan.Zero);
            Sends.Changed += (_, chatId) => { lock (Changes) Changes.Add(chatId); };
        }

        /// <summary>Connected, the replica synced, and the server known to fire: the state a window draws send later
        /// from.</summary>
        public async Task ReadyAsync(bool hosted = true)
        {
            await Until(() => Lines.Count("^shared sync reset=") >= 1, "the first sync");
            await UntilAsync(async () => await Link.ServerFiresAsync() is not null, "the host's version");
            await Sends.StartAsync();
            await Interrupted.LoadAsync();
            if (hosted) await UntilAsync(async () => await Link.ServerFiresAsync() == true, "the server to be known to fire");
            await Sends.Idle;
        }

        public void Dispose()
        {
            client.Dispose();
            folder.Dispose();
        }
    }

    // The client's own sender: it must never be asked to send anything while a server holds the schedule.
    private sealed class LocalSender : IMessageSender, IMessageActions
    {
        public int Sends, Replies;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Sends);
            return Task.FromResult(new SendReceipt(chatId, "local-pending"));
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatMessage(messageId, chatId, "self", "You", Start, "1", null, "text", true, false, false, null, null, [], [],
                new(null, null, null, null, new Dictionary<string, bool?>())));
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Replies);
            return Task.FromResult(new SendReceipt(chatId, "local-pending"));
        }
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    // The records of sends that may not have gone, as the server keeps them in the shared state.
    private static async Task<SharedUnsettledSend[]> Unsettled(Host host) =>
        [.. (await host.Store.LiveRowsWithRevAsync(SharedCategories.Refused + ":")).Select(row => JsonSerializer.Deserialize<SharedUnsettledSend>(row.Value)!).OrderBy(send => send.CreatedAt)];

    private static async Task ReviewOrdinaryUnknownIsSharedAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        using var first = new Device(host);
        using var second = new Device(host);
        await first.ReadyAsync(); await second.ReadyAsync();
        host.Provider.Fail = _ => new SendException(true, "Synthetic unknown outcome");
        var request = new SendTextParams("ordinary-unknown", Chat, Words);
        try { await first.Client.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, request); Check(false); }
        catch (SendException ex) when (ex.OutcomeUnknown) { }
        Check(host.Provider.Sends == 1);
        // Published behind the answer, never before it, so the row is waited for.
        await UntilAsync(async () => (await Unsettled(host)).Length > 0, "the shared warning row");
        Check((await Unsettled(host)).SingleOrDefault() is { OperationId: "ordinary-unknown", ChatId: Chat, State: UnsettledStates.Unknown, ScheduledId: null },
            "an ordinary uncertain send has no shared warning for the second device");
        await UntilAsync(async () => (await second.Link.ReadUnsettledAsync()).Count == 1, "the second device's uncertain send warning");
        // Changed redraws the composer, so it is raised on the interface thread that asked: dismissing from the pool
        // crashes the app.
        using var ui = new UiThread();
        var asked = new AsyncLocal<bool>();
        var offThread = 0;
        second.Interrupted.Changed += (_, _) => { if (asked.Value && Thread.CurrentThread.Name != "synthetic interface thread") Interlocked.Increment(ref offThread); };
        await ui.Run(async () => { asked.Value = true; await second.Interrupted.RefreshServerAsync(); return true; });
        Check(second.Interrupted.ForChat(Chat).Single() is { OnServer: true, Scheduled: false });
        // An ordinary send is not called a scheduled one on the other device.
        Check(ComposerViewModel.InterruptedSendTextOf(second.Interrupted.ForChat(Chat)) is var said && said.StartsWith("A message sent ", StringComparison.Ordinal) && !said.Contains("scheduled"), "an ordinary send was worded as a scheduled one");
        // A send its service refused is said as not sent, not as one that may have gone; a mix keeps the doubt.
        InterruptedSend Row(bool refused) => new("server:x", Chat, DateTimeOffset.Now, null, null, null, "x", OnServer: true, Refused: refused);
        Check(ComposerViewModel.InterruptedSendTitleOf([Row(true)]) == "Message not sent" && ComposerViewModel.InterruptedSendTextOf([Row(true)]).Contains("nothing was sent", StringComparison.Ordinal)
            && ComposerViewModel.InterruptedSendTitleOf([Row(false)]) == "Message may not have sent" && ComposerViewModel.InterruptedSendTitleOf([Row(true), Row(false)]) == "Message may not have sent"
            && ComposerViewModel.InterruptedSendTextOf([Row(true), Row(false)]).Contains("may not have gone through", StringComparison.Ordinal), "a refused send was worded as a doubt");
        // A warning kept for days names the day, not only the time.
        var noon = new DateTimeOffset(new DateTime(2026, 10, 26, 12, 0, 0, DateTimeKind.Local));
        Check(ComposerViewModel.SentWhen(noon.AddHours(-1), noon).StartsWith("at ", StringComparison.Ordinal)
            && ComposerViewModel.SentWhen(noon.AddDays(-1), noon).StartsWith("yesterday at ", StringComparison.Ordinal)
            && ComposerViewModel.SentWhen(noon.AddDays(-4), noon).StartsWith("on ", StringComparison.Ordinal), "an old warning's time named no day");
        // Asking the journal and catching up the replicas are reads: neither can resubmit the send.
        Check(host.Journal.Lookup(request.ClientOpId).Error is { OutcomeUnknown: true });
        try { await first.Client.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, request); Check(false); }
        catch (SendException ex) when (ex.OutcomeUnknown) { }
        await ui.Run(async () => { asked.Value = true; await second.Interrupted.DismissAsync(Chat); return true; });
        Check(offThread == 0, "a server warning's refresh or dismissal redrew the composer off the interface thread");
        await UntilAsync(async () => (await first.Link.ReadUnsettledAsync()).Count == 0, "dismissal on the first device");
        Check(host.Provider.Sends == 1 && host.Provider.ReadMarks == 0 && first.Sender.Sends == 0 && second.Sender.Sends == 0);
        // Replies use the same record, and a definite refusal remains definite rather than becoming an uncertain send.
        host.Provider.Fail = _ => new SendException(false, "Synthetic refusal");
        try { await first.Client.MutateAsync<ReplyParams, SendReceipt>(ProtocolMethods.MessagesReply, new("ordinary-refused-reply", Chat, "prior", Words)); Check(false); }
        catch (SendException ex) when (!ex.OutcomeUnknown) { }
        await UntilAsync(async () => (await Unsettled(host)).Length > 0, "the refused reply's shared warning row");
        Check((await Unsettled(host)).Single() is { OperationId: "ordinary-refused-reply", State: UnsettledStates.Failed, Text: null });
        await second.Link.DismissUnsettledAsync("ordinary-refused-reply");
        host.Provider.Fail = null;
        await first.Client.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, new("ordinary-success", Chat, Words));
        Check((await Unsettled(host)).Length == 0 && host.Provider.Sends == 3 && host.Provider.ReadMarks == 0);
        host.Provider.Fail = _ => new SendException(true, "Synthetic unknown attachment outcome");
        async Task<UploadRef> Upload()
        {
            var id = host.Uploads.Begin("image/jpeg", 0); await host.Uploads.EndAsync(id);
            return new UploadRef(id, "synthetic.jpg", "image/jpeg", 0);
        }
        try { await first.Client.MutateAsync<AttachmentSendParams, SendReceipt>(ProtocolMethods.AttachmentsSend, new("ordinary-photo", Chat, await Upload(), Words)); Check(false); }
        catch (SendException ex) when (ex.OutcomeUnknown) { }
        try { await first.Client.MutateAsync<AttachmentBatchParams, SendReceipt>(ProtocolMethods.AttachmentsSendBatch, new("ordinary-album", Chat, [await Upload(), await Upload()])); Check(false); }
        catch (SendException ex) when (ex.OutcomeUnknown) { }
        await UntilAsync(async () => (await second.Link.ReadUnsettledAsync()).Count == 2, "the second device's attachment warnings");
        Check((await Unsettled(host)).All(row => row.State == UnsettledStates.Unknown && row.Text is null) && host.Uploads.Count == 0
            && host.Provider.Sends == 5 && host.Provider.ReadMarks == 0);
        NoWords(host, first, second);
        Console.WriteLine("PASS Ordinary text, reply, photo and album outcomes are shared, successful sends leave no warning, dismissal clears both and journal replay never resends");
    }

    // The server's whole history, as the records of uncertain sends read it: the messages held, nothing more.
    private sealed class HeldCopies : IHistoryWindowReader
    {
        public List<ChatMessage> Messages { get; } = [];
        public bool CanReadWindow(string chatId) => false;
        public Task<HistoryWindow> ReadWindowAsync(string chatId, DateTimeOffset at, int older, int newer, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<HeldHistory?> ReadHeldAsync(string chatId, DateTimeOffset after, int limit, CancellationToken cancellationToken = default)
        {
            lock (Messages) return Task.FromResult<HeldHistory?>(new([.. Messages.Where(m => m.ChatId == chatId && m.Timestamp > after)], true));
        }
    }

    private static ChatMessage OwnCopy(string id, string? text, DateTimeOffset at) =>
        new(id, Chat, "self", "You", at, id, text, "text", true, false, false, null, null, [], [], new("SUCCESS", null, null, null, new Dictionary<string, bool?>()));

    // The owner's decision of 2026-12-03: a copy that matches an uncertain send settles it everywhere. The server retires
    // the record when the copy reaches its history, by the words this run kept in memory; never a second send.
    private static async Task UnknownSendSettledByCopyAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        using var device = new Device(host);
        await device.ReadyAsync();
        host.Provider.Fail = _ => new SendException(true, "Synthetic unknown outcome");
        async Task Unknown<TParams>(string method, TParams request, bool recorded = true) where TParams : MutationParams
        {
            try { await device.Client.MutateAsync<TParams, SendReceipt>(method, request); Check(false); }
            catch (SendException ex) when (ex.OutcomeUnknown) { }
            if (recorded) await UntilAsync(async () => (await Unsettled(host)).Any(row => row.OperationId == request.ClientOpId), "the uncertain send's record");
        }
        // A copy with other words, or before the send, settles nothing; the copy with its words does, as a history change.
        await Unknown(ProtocolMethods.MessagesSend, new SendTextParams("unknown-then-copy", Chat, Words));
        host.Log.AppendHistory(new HistoryChange(Chat, "r1", "r2", [OwnCopy("other-words", "other words", Start.AddSeconds(2)), OwnCopy("too-early", Words, Start.AddSeconds(-30))], []));
        await Task.Delay(200);
        Check((await Unsettled(host)).Any(row => row.OperationId == "unknown-then-copy"), "a copy with other words or from before the send settled it");
        host.Log.AppendHistory(new HistoryChange(Chat, "r2", "r3", [OwnCopy("the-copy", Words, Start.AddSeconds(3))], []));
        await UntilAsync(async () => (await Unsettled(host)).Length == 0, "the record settled by its copy");
        // The journal now answers it as done with the copy as its receipt, so a device that asks after it settles it too.
        Check(host.Journal.Lookup("unknown-then-copy") is { State: OpState.Done, Result: { } settledBy } &&
            settledBy.Deserialize<SendReceipt>(ProtocolJson.Options) is { ChatId: Chat, PendingMessageId: "the-copy" }, "the journal still called the settled send uncertain");
        // A record whose removal could not be written waits for its copy again, and the next change settles it.
        await Unknown(ProtocolMethods.MessagesSend, new SendTextParams("unknown-write-fails", Chat, "written later"));
        Interlocked.Exchange(ref host.KeyFailures, 1);
        host.Log.AppendHistory(new HistoryChange(Chat, "w1", "w2", [OwnCopy("written-copy", "written later", Start.AddSeconds(1))], []));
        await UntilAsync(() => Task.FromResult(host.Lines.All.Any(line => line.StartsWith("unsettled settle failed", StringComparison.Ordinal))), "the failed removal");
        Check((await Unsettled(host)).Any(row => row.OperationId == "unknown-write-fails"));
        host.Log.AppendHistory(new HistoryChange(Chat, "w2", "w3", [OwnCopy("written-copy", "written later", Start.AddSeconds(1))], []));
        await UntilAsync(async () => (await Unsettled(host)).Length == 0, "the record settled at the next change");
        // Already in the history when the record is made: settled at once. A reply is a text send too.
        lock (host.Held.Messages) host.Held.Messages.Add(OwnCopy("held-reply-copy", "a reply's words", Start.AddSeconds(1)));
        await Unknown(ProtocolMethods.MessagesReply, new ReplyParams("unknown-reply", Chat, "prior", "a reply's words"), recorded: false);
        await UntilAsync(() => Task.FromResult(host.Lines.All.Count(line => line == "unsettled record outcome=settled_by_copy") == 3), "the reply's record settled by the copy held already");
        Check((await Unsettled(host)).Length == 0);
        // Two uncertain sends of the same words and one copy: one settles, the other stays.
        await Unknown(ProtocolMethods.MessagesSend, new SendTextParams("same-words-1", Chat, "twice"));
        await Unknown(ProtocolMethods.MessagesSend, new SendTextParams("same-words-2", Chat, "twice"));
        host.Log.AppendHistory(new HistoryChange(Chat, "r3", "r4", [OwnCopy("one-of-two", "twice", Start.AddSeconds(1))], []));
        await UntilAsync(async () => (await Unsettled(host)).Length == 1, "one of two records settled by one copy");
        await device.Link.DismissUnsettledAsync((await Unsettled(host)).Single().OperationId);
        // A photo is never matched by its caption, count, kind or time.
        async Task<UploadRef> Upload()
        {
            var id = host.Uploads.Begin("image/jpeg", 0); await host.Uploads.EndAsync(id);
            return new UploadRef(id, "synthetic.jpg", "image/jpeg", 0);
        }
        await Unknown(ProtocolMethods.AttachmentsSend, new AttachmentSendParams("unknown-photo", Chat, await Upload(), Words));
        host.Log.AppendHistory(new HistoryChange(Chat, "r4", "r5", [OwnCopy("photo-copy", Words, Start.AddSeconds(1)) with { Attachments = [new("p.jpg", "img", "image/jpeg", 1, false, false, false, "p")] }], []));
        await Task.Delay(200);
        Check((await Unsettled(host)).Single().OperationId == "unknown-photo", "a photo's record was settled by a look-alike");
        // Nothing was sent again, and the words were written nowhere: not in the record, the journal or a log line.
        Check(host.Provider.Sends == 6 && (await Unsettled(host)).All(row => row.Text is null));
        Check(!System.Text.Encoding.UTF8.GetString(host.JournalBlob!).Contains("twice", StringComparison.Ordinal) && host.Lines.All.Count(line => line == "unsettled record outcome=settled_by_copy") == 4);
        NoWords(host, device);
        Console.WriteLine("PASS An uncertain text send's record is retired when its copy reaches the history, a photo's never by look, and the words are kept nowhere");
    }

    private static async Task ReviewOrdinarySendCrashIsSharedAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        using var first = new Device(host); using var second = new Device(host);
        await first.ReadyAsync(); await second.ReadyAsync();
        host.Provider.SendGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var send = first.Client.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, new("ordinary-crash", Chat, Words));
        await Until(() => host.Provider.Sends == 1, "the ordinary send to reach the provider");
        Check((await Unsettled(host)).Length == 0, "in-flight sends remain per device");
        Check(System.Text.Encoding.UTF8.GetString(host.JournalBlob!).Contains("sendChatId", StringComparison.Ordinal), "send metadata must precede the provider call");
        await host.CrashAsync();
        try { await send; Check(false); } catch (SendException ex) when (ex.OutcomeUnknown) { }
        await UntilAsync(async () => (await second.Link.ReadUnsettledAsync()).Any(row => row.OperationId == "ordinary-crash"), "the restarted host's shared warning");
        Check(host.Journal.Lookup("ordinary-crash").Error is { OutcomeUnknown: true });
        await second.Link.DismissUnsettledAsync("ordinary-crash");
        // The pre-publication journal can still be on disk when a user dismisses. Replaying it cannot bring back the
        // warning.
        var recorder = new ServerUnsettledSends(host.Store, host.Clock);
        await recorder.RecordAsync(new UnsettledSendOperation("ordinary-crash", Chat, Start, true));
        await host.CrashAsync();
        Check((await Unsettled(host)).Length == 0 && host.Provider.Sends == 1 && host.Provider.ReadMarks == 0);
        NoWords(host, first, second);
        Console.WriteLine("PASS An ordinary send interrupted by a host crash becomes shared unknown, never resends and cannot resurrect after dismissal");
    }

    private sealed class MarkerServices(ReadHereMarks marks) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(ReadHereMarks) ? marks : null;
    }

    private sealed class NotificationMemory : INotificationStore, INotificationPresenter
    {
        private readonly Dictionary<string, NotificationRecord> records = [];
        public int Shown;
        public Task<T> UpdateAsync<T>(string id, Func<NotificationRecord?, (NotificationRecord? Record, T Result)> mutation, CancellationToken cancellationToken = default)
        {
            lock (records)
            {
                var (record, result) = mutation(records.GetValueOrDefault(id));
                if (record is null) records.Remove(id); else records[id] = record;
                return Task.FromResult(result);
            }
        }
        public Task ShowMessageAsync(NotificationContent content) { Shown++; return Task.CompletedTask; }
        public Task ShowResultAsync(NotificationRecord record, string status) => Task.CompletedTask;
        public Task RemoveAsync(string id) => Task.CompletedTask;
    }

    private static async Task ReviewSharedReadSuppressesNotificationAsync()
    {
        using var host = new Host(); await host.Scheduled!.StartAsync();
        using var first = new Device(host); using var second = new Device(host);
        await first.ReadyAsync(); await second.ReadyAsync();
        var firstMarks = first.Marks;
        var secondMarks = second.Marks;
        await firstMarks.EnsureLoadedAsync(); await secondMarks.EnsureLoadedAsync();
        var notifications = new NotificationMemory();
        // Match the app's DI construction; older NotificationObserver constructors can still run this contract when its
        // fix is reverted.
        var observer = ActivatorUtilities.CreateInstance<NotificationObserver>(new MarkerServices(secondMarks), host.Provider, host.Provider, host.Provider,
            new Tokens(LocalKey), notifications, notifications, new NotificationPreferences { RequireUnreadSnapshot = false });
        await observer.ObserveAsync(new(RealtimeKind.Connected), default);
        var arrival = DateTimeOffset.UtcNow.AddSeconds(1);
        host.Provider.Chats[Chat] = new(Chat, "a", "Synthetic", "Google Messages", "single", arrival, 1, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
        host.Provider.Messages["arrival"] = new("arrival", Chat, "sender", "Synthetic", arrival, "1", "Synthetic", "text", false, false, false, null, null, [], [],
            new(null, null, null, null, new Dictionary<string, bool?>()));
        // A privately reads on A; the real replica carries that mark to B. The provider still reports unread and
        // supplies no read watermark.
        firstMarks.Mark(Chat, arrival); await firstMarks.Settled.WaitAsync(TimeSpan.FromSeconds(4));
        await Until(() => secondMarks.Through(Chat) == arrival, "the other device's shared private read");
        await observer.ObserveAsync(new(RealtimeKind.MessageChanged, Chat, ["arrival"], IsNewMessage: true), default);
        Check(notifications.Shown == 0 && host.Provider.ReadMarks == 0 && host.Provider.Sends == 0, "queued arrival ignored the shared private read");
        var newer = arrival.AddSeconds(1);
        host.Provider.Messages["newer"] = host.Provider.Messages["arrival"] with { Id = "newer", Timestamp = newer };
        host.Provider.PermissionGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var permissionAsks = host.Provider.PermissionAsks;
        var pending = observer.ObserveAsync(new(RealtimeKind.MessageChanged, Chat, ["newer"], IsNewMessage: true), default);
        await Until(() => host.Provider.PermissionAsks > permissionAsks, "the notification's action lookup");
        firstMarks.Mark(Chat, newer); await firstMarks.Settled.WaitAsync(TimeSpan.FromSeconds(4));
        await Until(() => secondMarks.Through(Chat) == newer, "the read arriving during notification lookup");
        host.Provider.PermissionGate.SetResult(); await pending;
        Check(notifications.Shown == 0 && host.Provider.ReadMarks == 0 && host.Provider.Sends == 0);
        host.Provider.Messages["latest"] = host.Provider.Messages["arrival"] with { Id = "latest", Timestamp = newer.AddSeconds(1) };
        await observer.ObserveAsync(new(RealtimeKind.MessageChanged, Chat, ["latest"], IsNewMessage: true), default);
        Check(notifications.Shown == 1 && host.Provider.ReadMarks == 0 && host.Provider.Sends == 0);
        Console.WriteLine("PASS Shared private reads suppress queued and resolving notifications on a second device, newer arrivals notify and no read marker is sent");
    }

    private static void NoWords(Host host, params Device[] devices)
    {
        foreach (var line in host.Lines.All.Concat(devices.SelectMany(device => device.Lines.All)))
            Check(!line.Contains("synthetic", StringComparison.OrdinalIgnoreCase) && !line.Contains(Chat, StringComparison.Ordinal) && !line.Contains(LocalKey, StringComparison.Ordinal),
                "a log line carried a message, a conversation or a key: " + line);
    }

    // ---- The catalogue and the rows ----

    private static void Catalogue()
    {
        var entries = ProtocolMethods.Catalog.Where(entry => Owns(entry.Name)).ToList();
        Check(entries.Select(entry => entry.Name).Order(StringComparer.Ordinal).SequenceEqual(
            [ProtocolMethods.RefusedDismiss, ProtocolMethods.ScheduledCancel, ProtocolMethods.ScheduledCreate, ProtocolMethods.ScheduledEdit, ProtocolMethods.ScheduledSendNow]));
        Check(entries.All(entry => entry.Mutation && entry.Params!.IsAssignableTo(typeof(MutationParams)) && entry.Result == (entry.Name == ProtocolMethods.RefusedDismiss ? typeof(Done) : typeof(ScheduledAnswer))), "a scheduled method is not a journaled mutation");
        Check(entries.Single(entry => entry.Name == ProtocolMethods.ScheduledCreate).Params == typeof(ScheduledCreateParams)
            && entries.Where(entry => entry.Name is ProtocolMethods.ScheduledEdit or ProtocolMethods.ScheduledCancel or ProtocolMethods.ScheduledSendNow).All(entry => entry.Params == typeof(ScheduledCommandParams))
            && entries.Single(entry => entry.Name == ProtocolMethods.RefusedDismiss).Params == typeof(RefusedDismissParams));
        Check(ProtocolDispatcher.Mismatches().Count == 0, string.Join("; ", ProtocolDispatcher.Mismatches()));
        // A command on a row names the rev it drew; without it the request is refused at the door, so a flag that
        // silently became 0 can never ask for something else.
        Check(!ParamsShape.HasRequiredValues(typeof(ScheduledCommandParams), JsonSerializer.SerializeToElement(new { clientOpId = "x", id = "y" })));
        Check(ProtocolVersion.ServerScheduled == 9 && ProtocolVersion.ServerFiresScheduledAt(9) == true && ProtocolVersion.ServerFiresScheduledAt(8) == false
            && ProtocolVersion.ServerFiresScheduledAt(1) == false && ProtocolVersion.ServerFiresScheduledAt(0) is null, "who fires is the host's version, and unknown is neither");
        // The wire: every record round trips as the protocol writes it.
        foreach (var sample in new object[] { new ScheduledCreateParams("op", "chat", "words", Start, "m1", "preview"), new ScheduledCommandParams("op", "id", 7),
                     new ScheduledAnswer(ScheduledStatuses.Done, "id", 8, null, new ScheduledText("chat", "words", Start, "m1", "preview")), new ScheduledAnswer(ScheduledStatuses.Conflict) })
        {
            var back = JsonSerializer.Deserialize(JsonSerializer.Serialize(sample, sample.GetType(), ProtocolJson.Options), sample.GetType(), ProtocolJson.Options);
            Check(Equals(back, sample) || JsonSerializer.Serialize(back, ProtocolJson.Options) == JsonSerializer.Serialize(sample, ProtocolJson.Options), sample.GetType().Name + " did not round trip");
        }
        Console.WriteLine("PASS Scheduled sends: four journaled mutations, a command names the rev it drew, who fires is the host's version, and the records round trip");
    }

    private static void Categories()
    {
        var category = SharedCategories.All.Single(found => found.Category == SharedCategories.Scheduled);
        Check(category is { Row: null, HostOwned: true, Since: ProtocolVersion.ServerScheduled }, "scheduled rows are the server's, from version 9");
        Check(SharedCategories.All.Count(found => found.HostOwned) == 3 && SharedCategories.All.Single(found => found.Category == SharedCategories.Repeat) is { Row: null, HostOwned: true, Since: ProtocolVersion.Hermes } && SharedCategories.All.Single(found => found.Category == SharedCategories.Refused) is { Row: null, HostOwned: true, Since: ProtocolVersion.ServerScheduled });
        var key = SharedCategories.KeyOf(Profile, SharedCategories.Scheduled, "host:scheduled:op");
        Check(SharedCategories.Match(key, Profile) is { HostOwned: true } && SharedCategories.Match(key, Profile, protocol: 8) is null && SharedCategories.MayBeShared(key));
        // The in-process schedule's whole-list row shares the prefix and is no part of it: a replica never sends it,
        // drops it for a snapshot or takes a server's row over it.
        var legacy = PrivateState.KeyOf(Profile, "scheduled", "all");
        Check(legacy == SharedCategories.KeyOf(Profile, SharedCategories.Scheduled, SharedCategories.ScheduledLegacyRow) && SharedCategories.Match(legacy, Profile) is null,
            "the in-process schedule's row is a shared row");
        Console.WriteLine("PASS Scheduled sends: the rows are a host-owned category from version 9, and the in-process schedule's own row is not one");
    }

    // ---- Two clients, one Send now ----

    private static async Task TwoClientsSendNowAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        using var one = new Device(host);
        using var two = new Device(host);
        await one.ReadyAsync();
        await two.ReadyAsync();
        var item = await one.Sends.ScheduleAsync(Chat, Words, Start.AddMinutes(30));
        Check(item.Id.StartsWith(ServerScheduledSends.IdPrefix, StringComparison.Ordinal));
        await Until(() => one.Sends.Find(item.Id) is { State: ScheduledSendState.Waiting } && two.Sends.Find(item.Id) is { State: ScheduledSendState.Waiting }, "both clients to draw the row");
        // What the server holds is display state to a client. Nothing was sent by anyone, and the rows are the
        // server's, written once.
        Check(host.Provider.Sends == 0 && one.Sender.Sends == 0 && two.Sender.Sends == 0 && (await host.RowsAsync()).Single().Id == item.Id);

        // Held open at the provider: the message is on its way for as long as the check likes.
        host.Provider.SendGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Both press Send now on the row as each drew it, at once.
        var first = one.Sends.SendNowAsync(item.Id);
        var second = two.Sends.SendNowAsync(item.Id);
        var pressed = await Task.WhenAll(first, second);
        Check(pressed.Count(done => done) == 1, "of two clients pressing Send now on one row exactly one was carried out");
        await Until(() => host.Provider.Sends == 1, "the one frame");
        await host.Scheduled.Idle;
        // Exactly one frame at the provider, with the words, under the attempt's own id; the other press changed
        // nothing and was no failure.
        Check(host.Provider.Sends == 1 && host.Provider.Frames[0] is { Text: Words, Reply: null });
        Check(host.Journal.Lookup(ServerScheduledSends.OperationId(item.Id, 1)).State == OpState.Running, "the attempt is running in the journal under its fixed id");
        Check(host.Lines.Count("^scheduled command outcome=conflict$") == 1);
        var sending = (await host.RowAsync(item.Id)).Item;
        Check(sending is { State: ScheduledSendState.Sending, Attempt: 1 } && sending.SendingAt == host.Clock.GetUtcNow());
        // A send fired by the server draws on every client as on its way, from the shared row.
        await Until(() => one.Sends.Find(item.Id) is { State: ScheduledSendState.Sending } && two.Sends.Find(item.Id) is { State: ScheduledSendState.Sending }, "both clients to draw it as sending");
        Check(ScheduledSendRows.SendState(two.Sends.Find(item.Id)!) == "LOCAL_SENDING");
        // A change to a message that is on its way is `already_sending`, whichever client asks and whatever rev it
        // names; the one at the old rev is only a conflict.
        var now = await host.RowAsync(item.Id);
        var asked = await host.Scheduled.CancelAsync(new ScheduledCommandParams(ProtocolClient.NewOperationId(), item.Id, now.Rev));
        Check(asked.Status == ScheduledStatuses.AlreadySending);
        Check((await host.Scheduled.SendNowAsync(new ScheduledCommandParams(ProtocolClient.NewOperationId(), item.Id, now.Rev))).Status == ScheduledStatuses.AlreadySending);
        Check((await host.Scheduled.SendNowAsync(new ScheduledCommandParams(ProtocolClient.NewOperationId(), item.Id, now.Rev - 1))).Status == ScheduledStatuses.Conflict);
        Check(!await one.Sends.CancelAsync(item.Id) && !await two.Sends.SendNowAsync(item.Id), "a client draws no Cancel or Send now for a message that is sending");
        Check(host.Provider.Sends == 1);
        // The provider has it; the copy is found, the row goes with its receipt, and no client sent anything.
        host.Provider.SendGate.SetResult();
        await Until(() => one.Sends.All.Count == 0 && two.Sends.All.Count == 0, "the row to go from both clients");
        Check((await host.RowsAsync()).Length == 0 && host.Journal.Lookup(ServerScheduledSends.OperationId(item.Id, 1)).State == OpState.Done);
        await host.MoveAsync(TimeSpan.FromHours(3));
        await host.MoveAsync(TimeSpan.FromHours(3));
        Check(host.Provider.Sends == 1 && one.Sender.Sends == 0 && two.Sender.Sends == 0 && one.Sender.Replies == 0 && !one.Outbox.HasUnsettled && !two.Outbox.HasUnsettled);
        NoWords(host, one, two);
        Console.WriteLine("PASS Scheduled sends: two clients pressing Send now on one row give exactly one messages.send frame at the provider, the second is a conflict and no failure, the row draws as sending on both and goes with its receipt");
    }

    // ---- A server that dies between Sending and the answer ----

    private static async Task CrashBetweenSendingAndAnswerAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-crash", Chat, Words, Start.AddMinutes(1)));
        var waiting = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-waits", Chat, "second synthetic words", Start.AddMinutes(30)));
        Check(created.Status == ScheduledStatuses.Done && created.Rev > 0 && waiting.Status == ScheduledStatuses.Done);
        host.Provider.SendGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        await Until(() => host.Provider.Sends == 1, "the provider to be asked");
        // Committed as sending, with its attempt, before the provider was asked; the journal had the attempt running on
        // disk by then.
        var sending = (await host.RowAsync(created.Id!)).Item;
        Check(sending is { State: ScheduledSendState.Sending, Attempt: 1 });
        Check(host.Journal.Lookup(ServerScheduledSends.OperationId(created.Id!, 1)).State == OpState.Running);

        // The process dies here: the provider's answer never comes to anyone.
        await host.CrashAsync();
        Check(await host.Scheduled!.CountAsync() == 1, "the host found the message that was sending and carried it out of its schedule");
        var rows = await host.RowsAsync();
        Check(rows.Length == 1 && rows[0].Id == waiting.Id && rows[0].State == ScheduledSendState.Waiting, "the interrupted message is gone from the rows and the other one waits");
        // Interrupted: unknown, kept as a shared record every client draws (the operation id of the attempt, its
        // conversation and when it began), and its fixed id answers outcome_unknown to a client that asks.
        var carried = (await Unsettled(host)).Single();
        Check(carried.OperationId == ServerScheduledSends.OperationId(created.Id!, 1) && carried.ChatId == Chat && carried.State == UnsettledStates.Unknown && carried.ScheduledId == created.Id,
            "the record of an interrupted send");
        var status = host.Journal.Lookup(ServerScheduledSends.OperationId(created.Id!, 1));
        Check(status.State == OpState.Failed && status.Error is { OutcomeUnknown: true }, "the journal calls the attempt unknown after a restart");
        using var device = new Device(host);
        await device.ReadyAsync();
        var asked = await device.Client.OperationStatusAsync(ServerScheduledSends.OperationId(created.Id!, 1));
        Check(asked.State == OpState.Failed && asked.Error is { Code: ProtocolErrorCodes.OutcomeUnknown });
        // Nothing sends it again, however long the server runs: only the one that waited goes, once, at its time (the
        // provider's gate is still shut for both).
        await host.MoveAsync(TimeSpan.FromMinutes(5));
        await host.MoveAsync(TimeSpan.FromMinutes(25));
        await Until(() => host.Provider.Sends == 2, "the message that waited to be sent at its time");
        Check(host.Provider.Frames[0].Text == Words && host.Provider.Frames[1].Text == "second synthetic words", "the interrupted message was handed over again");
        host.Provider.SendGate.SetResult();
        await host.MoveAsync(TimeSpan.FromHours(6));
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the settled row to go");
        Check(host.Provider.Sends == 2 && host.Provider.Frames.Count(frame => frame.Text == Words) == 1);
        // A restart says so once, with a word and a tag.
        Check(host.Lines.Count("^scheduled interrupted id=[0-9a-f]{10}$") == 1);
        NoWords(host, device);
        Console.WriteLine("PASS Scheduled sends: a host that died between Sending and the provider's answer finds the message sending at its next start, carries it as interrupted, answers outcome_unknown for its attempt and sends no second frame");
    }

    // ---- The server sends with every app closed ----

    private static async Task FireWithEveryClientClosedAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        string id;
        using (var device = new Device(host))
        {
            await device.ReadyAsync();
            id = (await device.Sends.ScheduleAsync(Chat, Words, Start.AddMinutes(20), "quoted-message", "Quoted preview")).Id;
            await Until(() => device.Sends.Find(id) is not null, "the row");
        }
        // Every client is closed: nothing is connected to the server at all.
        host.Sever();
        await Task.Delay(30);
        await host.MoveAsync(TimeSpan.FromMinutes(20));
        await Until(() => host.Provider.Sends == 1, "the host to send by itself");
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the row to go with its receipt");
        // A reply goes as a reply, once, at its time.
        Check(host.Provider.Frames.Single() is { Text: Words, Reply: "quoted-message" });
        await host.MoveAsync(TimeSpan.FromHours(2));
        Check(host.Provider.Sends == 1);
        // A client that opens later finds nothing scheduled, nothing pending, and sends nothing of its own.
        using var later = new Device(host);
        await later.ReadyAsync();
        Check(later.Sends.All.Count == 0 && later.Sender.Sends == 0 && later.Sender.Replies == 0);
        // And the message that was not due in the window of a server that was down is held, not sent: not a thing a
        // server does by itself that late.
        var late = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-late", Chat, "synthetic late words", host.Clock.GetUtcNow().AddMinutes(5)));
        await host.CrashAsync(start: false);
        host.Clock.Advance(TimeSpan.FromHours(2));
        await host.Scheduled!.StartAsync();
        Check((await host.RowAsync(late.Id!)).Item is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Closed } && host.Provider.Sends == 1);
        // Held with nobody listening yet, as pushes start after the schedule: told when somebody is. Told once, and not
        // days later.
        var told = new List<string>();
        host.Scheduled!.OnHeld(told.Add);
        Check(told.SequenceEqual([Chat]), "a message held at the start was not told");
        _ = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-old", Chat, "synthetic old words", host.Clock.GetUtcNow().AddMinutes(5)));
        await host.CrashAsync(start: false);
        host.Clock.Advance(TimeSpan.FromHours(2));
        await host.Scheduled!.StartAsync();
        host.Clock.Advance(TimeSpan.FromHours(2));
        var lateTold = new List<string>();
        host.Scheduled!.OnHeld(lateTold.Add);
        Check(lateTold.Count == 0, "pushes turned on hours later announced an old hold");
        NoWords(host, later);
        Console.WriteLine("PASS Scheduled sends: a message goes at its time with every client closed, once, as a reply when it was one; a client that opens later finds nothing pending, and one overdue at a host's start is held, not sent");
    }

    // ---- Cancel against the fire ----

    private static async Task CancelRacesFireAsync()
    {
        {
            // The pass is asking the service when the Cancel lands: the cancel wins and nothing is sent.
            using var host = new Host();
            await host.Scheduled!.StartAsync();
            var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-race", Chat, Words, Start.AddMinutes(1)));
            var asks = host.Provider.PermissionAsks;
            host.Provider.PermissionGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            // Not awaited to the end of the pass: it is waiting for the service's answer, which the check holds back.
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            await Until(() => host.Provider.PermissionAsks == asks + 1, "the pass to ask the service");
            var cancelled = await host.CancelNowAsync(created.Id!);
            Check(cancelled.Status == ScheduledStatuses.Done);
            host.Provider.PermissionGate.SetResult();
            await host.Scheduled.Idle;
            await host.MoveAsync(TimeSpan.FromMinutes(5));
            Check(host.Provider.Sends == 0 && (await host.RowsAsync()).Length == 0, "a message cancelled while its service was asked was sent");
        }
        {
            // The send is under way when the Cancel lands: it is already sending, and nothing takes it back.
            using var host = new Host();
            await host.Scheduled!.StartAsync();
            var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-race-2", Chat, Words, Start.AddMinutes(1)));
            host.Provider.SendGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await host.MoveAsync(TimeSpan.FromMinutes(1));
            await Until(() => host.Provider.Sends == 1, "the send");
            var stale = created.Rev;
            Check((await host.Scheduled.CancelAsync(new ScheduledCommandParams("c-1", created.Id!, stale))).Status == ScheduledStatuses.Conflict, "the row moved on: a conflict");
            var fresh = await host.RowAsync(created.Id!);
            Check((await host.Scheduled.CancelAsync(new ScheduledCommandParams("c-2", created.Id!, fresh.Rev))).Status == ScheduledStatuses.AlreadySending);
            host.Provider.SendGate.SetResult();
            await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the row to go");
            // Gone: a cancel at any rev is a conflict, the redraw from the replica, never a failure.
            Check((await host.Scheduled.CancelAsync(new ScheduledCommandParams("c-3", created.Id!, fresh.Rev))).Status == ScheduledStatuses.Conflict);
            Check(host.Provider.Sends == 1);
        }
        {
            // Two commands made at the same moment on one row, whatever they are: one is carried out and the other
            // finds the row changed.
            using var host = new Host();
            await host.Scheduled!.StartAsync();
            var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-race-3", Chat, Words, Start.AddHours(2)));
            var cancel = host.Scheduled.CancelAsync(new ScheduledCommandParams("d-1", created.Id!, created.Rev));
            var edit = host.Scheduled.EditAsync(new ScheduledCommandParams("d-2", created.Id!, created.Rev));
            var answers = await Task.WhenAll(cancel, edit);
            Check(answers.Count(answer => answer.Status == ScheduledStatuses.Done) == 1 && answers.Count(answer => answer.Status == ScheduledStatuses.Conflict) == 1);
            Check((await host.RowsAsync()).Length == 0 && host.Provider.Sends == 0);
        }
        Console.WriteLine("PASS Scheduled sends: a Cancel that meets the fire either wins and nothing is sent, or finds the message sending, and a command on a row that moved is a conflict, not a failure");
    }

    // An older client's send-now of a Hermes message met a cancel whose save was pending: the dispatcher asked for the
    // message's conversation outside the message's gate, found nothing while the cancel had it out of the list, and the
    // failed save put it back for the send-now to send.
    private static async Task OldClientHermesLineHoldsThroughACancelAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-hermes", "hermes:mltest", Words, Start.AddHours(1)));
        Check(created.Status == ScheduledStatuses.Done, "the Hermes message was not kept");
        // The cancel reads the key for the row's rev, then for its save: the save's read is held, then fails, so the
        // message is out of the list while the send-now comes and back once the cancel ends.
        TaskCompletionSource? save = null;
        host.FailKeyRead = host.KeyReads + 2;
        host.LiveKey = () => { save ??= host.HoldKey(); return LocalKey; };
        var cancel = host.CancelNowAsync(created.Id!);
        await Until(() => save is not null && host.KeyHoldReached, "the cancel's save");
        host.LiveKey = () => LocalKey;
        using var old = new ProtocolClient(host.Connect, "0.0.0-test", protocol: ProtocolVersion.Hermes - 1);
        var sendNow = old.MutateAsync<ScheduledCommandParams, ScheduledAnswer>(ProtocolMethods.ScheduledSendNow, new ScheduledCommandParams("sn-old-hermes", created.Id!, created.Rev));
        await Task.Delay(200);
        save!.SetResult();
        Check((await cancel).Status == ScheduledStatuses.Refused, "the cancel's save did not fail");
        var answer = await sendNow;
        await host.Scheduled.Idle;
        Check(answer is { Status: ScheduledStatuses.Refused, Message: "Update Message Link to write to Hermes." }, "an older client's send-now of a Hermes message answered " + answer.Status);
        Check(host.Provider.Sends == 0 && (await host.RowsAsync()).Length == 1, "an older client sent a Hermes message early past a cancel's failed save");
        Console.WriteLine("PASS Scheduled sends: an older client's send-now of a Hermes message is refused under the message's own gate, a cancel's failed save in between");
    }

    // A refused create whose answer was lost, asked after the server restarted: the journal kept "done" and dropped the
    // answer, which has a sentence in it, so a phone took the create as kept and cleared the draft. The status word
    // stays on disk; the sentence does not.
    private static async Task RefusedCreateSurvivesARestartAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        using (var first = new ProtocolClient(host.Connect, "0.0.0-test"))
        {
            var refused = await first.MutateAsync<ScheduledCreateParams, ScheduledAnswer>(ProtocolMethods.ScheduledCreate, new ScheduledCreateParams("op-past", Chat, Words, Start.AddMinutes(-1)));
            Check(refused.Status == ScheduledStatuses.Refused, "a create for a time that has passed was " + refused.Status);
        }
        await Until(() => host.JournalBlob is { } blob && Regex.IsMatch(System.Text.Encoding.UTF8.GetString(blob), "\"id\":\"op-past\",\"fp\":\"[^\"]*\",\"state\":\"done\""),
            "the journal to flush the finished create");
        await host.CrashAsync();
        Check(!System.Text.Encoding.UTF8.GetString(host.JournalBlob!).Contains("hasn't passed", StringComparison.Ordinal), "the refusal's sentence was kept on disk");
        using var after = new ProtocolClient(host.Connect, "0.0.0-test");
        var status = await after.OperationStatusAsync("op-past");
        var answer = status.Result is { } result ? JsonSerializer.Deserialize<ScheduledAnswer>(result.GetRawText(), ProtocolJson.Options) : null;
        Check(status.State == OpState.Done && answer?.Status == ScheduledStatuses.Refused, "after a restart a refused create read as " + (answer?.Status ?? "done without an answer"));
        Console.WriteLine("PASS Scheduled sends: a refused create's answer is kept across a restart as its status word, without its sentence");
    }

    // A stand-in's discard replayed after the server restarted: the journal keeps no words, so one that took back a
    // message the server had made must not read as one that closed an id it never made, whose done without words means
    // "never made" to a phone that then asks for all of it again. Through ops.status and a repeat of the same discard,
    // across two restarts (a loaded answer is filtered again at the next write).
    private static async Task DiscardSurvivesARestartAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        const string madeOp = "op-made-then-taken", neverOp = "op-never-made";
        string madeId;
        using (var first = new ProtocolClient(host.Connect, "0.0.0-test"))
        {
            var made = await first.MutateAsync<ScheduledCreateParams, ScheduledAnswer>(ProtocolMethods.ScheduledCreate, new ScheduledCreateParams(madeOp, Chat, Words, Start.AddHours(1)));
            Check(made.Status == ScheduledStatuses.Done && made.Id is not null, "the create was " + made.Status);
            madeId = made.Id!;
            var taken = await first.MutateAsync<ScheduledCommandParams, ScheduledAnswer>(ProtocolMethods.ScheduledEdit, new ScheduledCommandParams("discard-edit:" + madeOp, madeId, 0));
            Check(taken is { Status: ScheduledStatuses.Done, Text.Text: Words, TextLost: false }, "the discard of a made message answered " + taken.Status);
            var never = await first.MutateAsync<ScheduledCommandParams, ScheduledAnswer>(ProtocolMethods.ScheduledEdit,
                new ScheduledCommandParams("discard-edit:" + neverOp, ServerScheduledSends.IdPrefix + neverOp, 0));
            Check(never is { Status: ScheduledStatuses.Done, Text: null, TextLost: false }, "the discard of an id never made answered " + never.Status);
        }
        await Until(() => host.JournalBlob is { } blob && Regex.IsMatch(System.Text.Encoding.UTF8.GetString(blob), "\"id\":\"discard-edit:" + neverOp + "\",\"fp\":\"[^\"]*\",\"state\":\"done\""),
            "the journal to flush the discards");
        for (var restart = 1; restart <= 2; restart++)
        {
            await host.CrashAsync();
            Check(!System.Text.Encoding.UTF8.GetString(host.JournalBlob!).Contains(Words, StringComparison.Ordinal), "the words taken back were kept on disk");
            using var after = new ProtocolClient(host.Connect, "0.0.0-test");
            var status = await after.OperationStatusAsync("discard-edit:" + madeOp);
            var told = status.Result is { } result ? JsonSerializer.Deserialize<ScheduledAnswer>(result.GetRawText(), ProtocolJson.Options) : null;
            Check(status.State == OpState.Done && told is { Status: ScheduledStatuses.Done, Text: null, TextLost: true }, $"restart {restart}: the made discard read as never made");
            var replayed = await after.MutateAsync<ScheduledCommandParams, ScheduledAnswer>(ProtocolMethods.ScheduledEdit, new ScheduledCommandParams("discard-edit:" + madeOp, madeId, 0));
            Check(replayed is { Status: ScheduledStatuses.Done, Text: null, TextLost: true }, $"restart {restart}: the repeated discard read as never made");
            var never = await after.MutateAsync<ScheduledCommandParams, ScheduledAnswer>(ProtocolMethods.ScheduledEdit,
                new ScheduledCommandParams("discard-edit:" + neverOp, ServerScheduledSends.IdPrefix + neverOp, 0));
            Check(never is { Status: ScheduledStatuses.Done, Text: null, TextLost: false }, $"restart {restart}: the never-made discard read as made");
            // Another operation, so the journal is written again from what it loaded.
            var later = "op-after-restart-" + restart;
            await after.MutateAsync<ScheduledCreateParams, ScheduledAnswer>(ProtocolMethods.ScheduledCreate, new ScheduledCreateParams(later, Chat, Words, Start.AddHours(2)));
            await Until(() => host.JournalBlob is { } blob && Regex.IsMatch(System.Text.Encoding.UTF8.GetString(blob), "\"id\":\"" + later + "\",\"fp\":\"[^\"]*\",\"state\":\"done\""),
                "the journal to be written again");
        }
        Console.WriteLine("PASS Scheduled sends: a stand-in's discard that took back a made message still says so across restarts, without its words; one that closed an unmade id does not");
    }

    // ---- Edit takes a row back ----

    private static async Task EditAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        using var device = new Device(host);
        await device.ReadyAsync();
        var plain = await device.Sends.ScheduleAsync(Chat, Words, Start.AddHours(1), "quoted-message", "Quoted preview");
        await Until(() => device.Sends.Find(plain.Id) is not null, "the row");
        // A waiting row comes back whole to the composer and is no longer scheduled anywhere.
        var taken = await device.Sends.TakeForEditAsync(plain.Id);
        Check(taken is { Text: Words, ReplyToId: "quoted-message", ReplyPreview: "Quoted preview" } && taken.ChatId == Chat && taken.Due == Start.AddHours(1));
        Check(device.Sends.Find(plain.Id) is null, "the row stays drawn after an edit took it");
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the row to leave the host");
        Check(await device.Sends.TakeForEditAsync(plain.Id) is null);

        // A row that is sending is refused its edit and its cancel, and keeps its words.
        var item = await device.Sends.ScheduleAsync(Chat, Words, Start.AddMinutes(10));
        await Until(() => device.Sends.Find(item.Id) is not null, "the second row");
        host.Provider.SendGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await host.MoveAsync(TimeSpan.FromMinutes(10));
        await Until(() => host.Provider.Sends == 1, "the send");
        await Until(() => device.Sends.Find(item.Id) is { State: ScheduledSendState.Sending }, "the client to draw it sending");
        var row = await host.RowAsync(item.Id);
        var answer = await host.Scheduled.EditAsync(new ScheduledCommandParams("e-1", item.Id, row.Rev));
        Check(answer.Status == ScheduledStatuses.AlreadySending && answer.Text is null, "an edit of a message that is sending gave its words back");
        Check(await device.Sends.TakeForEditAsync(item.Id) is null && !await device.Sends.CancelAsync(item.Id) && (await host.RowAsync(item.Id)).Item.State == ScheduledSendState.Sending);
        host.Provider.SendGate.SetResult();
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the row to go");
        Check(host.Provider.Sends == 1);
        Console.WriteLine("PASS Scheduled sends: an edit takes a waiting row back whole and unschedules it, and an edit or cancel of one that is sending is refused as already sending, whichever client asks");
    }

    // ---- Scheduling needs a connection ----

    private static async Task OfflineRefusedAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        using var device = new Device(host);
        await device.ReadyAsync();
        var item = await device.Sends.ScheduleAsync(Chat, Words, Start.AddHours(1));
        await Until(() => device.Sends.Find(item.Id) is not null, "the row");
        var journaled = host.Journal.Count;
        // The server goes away and the client knows it.
        host.Down = true;
        host.Sever();
        await Until(() => !device.Client.IsConnected, "the client to see the connection end");
        // Each command is refused at once, like a send; the box keeps its words (it throws), and nothing is queued for
        // later.
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => device.Sends.ScheduleAsync(Chat, "synthetic offline words", Start.AddHours(2)));
        Check(refused.Message == ScheduledServerLink.OfflineSentence, refused.Message);
        Check((await Assert.ThrowsAsync<InvalidOperationException>(() => device.Sends.CancelAsync(item.Id))).Message == ScheduledServerLink.OfflineSentence);
        Check((await Assert.ThrowsAsync<InvalidOperationException>(() => device.Sends.SendNowAsync(item.Id))).Message == ScheduledServerLink.OfflineSentence);
        Check((await Assert.ThrowsAsync<InvalidOperationException>(() => device.Sends.TakeForEditAsync(item.Id))).Message == ScheduledServerLink.OfflineSentence);
        // The drawn row is where it was, and the one that was refused is not drawn.
        Check(device.Sends.All.Single().Id == item.Id && device.Sends.All.All(drawn => drawn.Reason != ScheduledSendReason.Scheduling));
        // The server returns: nothing the client was refused happens by itself.
        host.Down = false;
        await Until(() => device.Client.IsConnected, "the client to reconnect");
        await Task.Delay(100);
        var rows = await host.RowsAsync();
        Check(rows.Length == 1 && rows[0].Id == item.Id && rows[0].State == ScheduledSendState.Waiting && host.Journal.Count == journaled, "a refused command reached the host after all");
        Check(host.Provider.Sends == 0 && device.Sender.Sends == 0);
        Console.WriteLine("PASS Scheduled sends: with no connection every command is refused at once with the connection's own words, none is queued, and nothing refused happens when the server returns");
    }

    // ---- A server below 9 leaves the schedule on the client ----

    private static async Task OldHostAsync()
    {
        using var host = new Host { Highest = 8 };
        await host.Scheduled!.StartAsync();
        using var device = new Device(host);
        await device.ReadyAsync(hosted: false);
        await UntilAsync(async () => await device.Link.ServerFiresAsync() == false, "the host's version");
        Check(device.Client.Version == 8);
        var item = await device.Sends.ScheduleAsync(Chat, Words, Start.AddMinutes(5));
        // Kept on this PC, in the client's own state, and nothing of it reached the server or its replica rows.
        Check(item.Id.StartsWith("local:scheduled:", StringComparison.Ordinal) && device.Sends.All.Single().Id == item.Id);
        Check((await host.RowsAsync()).Length == 0 && host.Journal.Count == 0);
        Check(await device.Replica.PendingCountAsync() == 0, "the in-process schedule's own row was queued to be sent to the host");
        // It is this client's engine that fires it, once; the server sends nothing.
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        await device.Sends.Idle;
        await Until(() => device.Sender.Sends == 1, "the client's own schedule to fire");
        await device.Sends.Idle;
        host.Clock.Advance(TimeSpan.FromHours(1));
        await device.Sends.Idle;
        Check(device.Sender.Sends == 1 && host.Provider.Sends == 0);
        // Not heard from any server yet: the client fires nothing and schedules nothing, since a server that may fire
        // the same message is the one risk.
        var silent = new Host { Down = true };
        using (silent)
        using (var lonely = new Device(silent))
        {
            await lonely.Sends.StartAsync();
            Check(await lonely.Link.ServerFiresAsync() is null);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => lonely.Sends.ScheduleAsync(Chat, Words, Start.AddHours(1)));
            Check(refused.Message.Contains("isn't connected to its server yet", StringComparison.Ordinal));
            Check(lonely.Sends.All.Count == 0 && lonely.Sender.Sends == 0);
        }
        Console.WriteLine("PASS Scheduled sends: a host of version 8 leaves the schedule on the client as before (local rows, its own alarm, nothing to the host), and a client that has heard no host schedules and fires nothing");
    }

    private static async Task HostWithoutSchedulerAsync()
    {
        // A host of version 9 with no schedule of its own (the loopback's host, a server without the option): the
        // methods are not supported, said in the client's words.
        using var host = new Host(schedules: false);
        using var device = new Device(host);
        await device.ReadyAsync();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => device.Sends.ScheduleAsync(Chat, Words, Start.AddHours(1)));
        Check(refused.Message == ScheduledServerLink.UnsupportedSentence, refused.Message);
        Check(device.Sends.All.Count == 0 && device.Sender.Sends == 0 && host.Provider.Sends == 0);
        Console.WriteLine("PASS Scheduled sends: a host of version 9 with no schedule refuses scheduling in a sentence of its own and nothing is kept");
    }

    // ---- Create is journaled by its operation id ----

    // A server keeping whole history sends through it, which knows nothing of connections: the router's state says a
    // service is away, so neither scheduling nor the message's time asks that service anything.
    private static async Task WholeHistoryAsksNoServiceAwayAsync()
    {
        using var host = new Host(wholeHistory: true);
        await host.Scheduled!.StartAsync();
        host.Provider.Connected = false;
        var asks = host.Provider.PermissionAsks;
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-away", Chat, Words, Start.AddMinutes(1)));
        Check(created.Status == ScheduledStatuses.Done && host.Provider.PermissionAsks == asks, "a service away was asked when the message was scheduled");
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        Check(host.Provider.PermissionAsks == asks && host.Provider.Sends == 0, "a service away was asked when the message was due");
        Console.WriteLine("PASS Scheduled sends: through the whole history, a service the router says is away is not asked, when scheduled or when due");
    }

    private static async Task CreateIsJournaledAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        using var device = new Device(host);
        await device.ReadyAsync();
        var request = new ScheduledCreateParams("op-once", Chat, Words, Start.AddHours(1), "quoted-message", "Quoted preview");
        var first = await device.Client.MutateAsync<ScheduledCreateParams, ScheduledAnswer>(ProtocolMethods.ScheduledCreate, request);
        var again = await device.Client.MutateAsync<ScheduledCreateParams, ScheduledAnswer>(ProtocolMethods.ScheduledCreate, request);
        Check(first.Status == ScheduledStatuses.Done && first.Id == ServerScheduledSends.IdPrefix + "op-once" && again == first, "a repeat answered another row");
        Check((await host.RowsAsync()).Length == 1 && host.Lines.Count("protocol journal repeat") >= 1);
        // The same operation id for other words is refused at the journal, and nothing is kept.
        var other = await Assert.ThrowsAsync<ProtocolException>(async () => await host.Journal.ExecuteAsync("op-once", OperationJournal.Fingerprint(ProtocolMethods.ScheduledCreate,
            ProtocolJson.ToElement(request with { Text = "other" })), _ => Task.FromResult(Array.Empty<byte>()), CancellationToken.None));
        Check(other.Error.Code == ProtocolErrorCodes.InvalidRequest);
        // A lost answer is settled from the journal, then the replica: the id is made from the operation id, so the row
        // can be found without asking again.
        var status = await device.Client.OperationStatusAsync("op-once");
        Check(status.State == OpState.Done && status.Result is { } result && result.GetProperty("id").GetString() == first.Id);
        await Until(() => device.Sends.Find(first.Id!) is not null, "the replica to hold the row");
        // Hosts refuse what the composer would: a time that has passed, nothing to say.
        var late = await device.Client.MutateAsync<ScheduledCreateParams, ScheduledAnswer>(ProtocolMethods.ScheduledCreate, new("op-late", Chat, Words, Start.AddMinutes(-1)));
        Check(late.Status == ScheduledStatuses.Refused && late.Message == "Choose a time that hasn't passed yet.");
        Check((await Assert.ThrowsAsync<ArgumentException>(() => device.Sends.ScheduleAsync(Chat, "  ", Start.AddHours(1)))).Message == "There is nothing to schedule.");
        // Words longer than the conversation takes are refused when scheduled, as the composer refuses them, not only
        // held as refused when due.
        host.Provider.MaxTextLength = 10;
        var tooLong = await device.Client.MutateAsync<ScheduledCreateParams, ScheduledAnswer>(ProtocolMethods.ScheduledCreate, new("op-long", Chat, Words, Start.AddHours(1)));
        Check(tooLong.Status == ScheduledStatuses.Refused && tooLong.Message == "This message is longer than Google Messages allows." && (await host.RowsAsync()).Length == 1,
            "words too long were " + tooLong.Status);
        host.Provider.MaxTextLength = null;
        // A client cannot write a scheduled row by state.put, whatever its value: the rows are the server's.
        var key = SharedCategories.KeyOf(Profile, SharedCategories.Scheduled, "host:scheduled:forged");
        var forged = await host.Store.PutAsync(new StatePutParams("put-forged", [new SharedWrite(key, JsonSerializer.SerializeToElement(new ScheduledSend("host:scheduled:forged", Chat, "forged", Start.AddMinutes(-1), Start)))]));
        Check(forged.Results.Single().Status == SharedWriteStatus.Refused && (await host.RowsAsync()).Length == 1 && host.Provider.Sends == 0);
        host.Clock.Advance(TimeSpan.FromHours(3));
        await host.Scheduled.Idle;
        Check(host.Provider.Sends == 0 || host.Provider.Frames.All(frame => frame.Text == Words));
        Console.WriteLine("PASS Scheduled sends: a create is journaled by its operation id (a repeat answers the same row, other words are refused), a lost answer is settled from the journal and the replica, words too long are refused, and a put can never write a scheduled row");
    }

    // ---- A refused or unknown send ----

    private static async Task RefusedAndUnknownAsync()
    {
        {
            // Certainly refused: the words stay, as a message not sent; Send now is a new attempt under its own id and
            // goes once.
            using var host = new Host();
            await host.Scheduled!.StartAsync();
            var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-refused", Chat, Words, Start.AddMinutes(1)));
            host.Provider.Fail = number => number == 1 ? new BackendException(BackendFailure.Forbidden, "The service refused it.") : null;
            await host.MoveAsync(TimeSpan.FromMinutes(1));
            await UntilAsync(async () => (await host.RowsAsync()) is [{ State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Refused, Attempt: 1 }], "the refused message to be kept");
            await host.MoveAsync(TimeSpan.FromHours(1));
            Check(host.Provider.Sends == 1, "a refused message was sent again by itself");
            var kept = await host.RowAsync(created.Id!);
            var now = await host.Scheduled.SendNowAsync(new ScheduledCommandParams("n-1", created.Id!, kept.Rev));
            Check(now.Status == ScheduledStatuses.Done);
            await Until(() => host.Provider.Sends == 2, "the second attempt");
            await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the row to go");
            Check(host.Journal.Lookup(ServerScheduledSends.OperationId(created.Id!, 1)).State == OpState.Failed && host.Journal.Lookup(ServerScheduledSends.OperationId(created.Id!, 2)).State == OpState.Done);
            await host.MoveAsync(TimeSpan.FromHours(6));
            Check(host.Provider.Sends == 2);
        }
        {
            // Unknown: the row goes, the attempt is carried, and nothing asks again.
            using var host = new Host();
            await host.Scheduled!.StartAsync();
            var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-unknown", Chat, Words, Start.AddMinutes(1)));
            host.Provider.Fail = _ => new SendException(true, "The service did not say.");
            await host.MoveAsync(TimeSpan.FromMinutes(1));
            await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the unknown message to leave the schedule");
            await UntilAsync(async () => (await Unsettled(host)).Any(record => record.ScheduledId == created.Id), "the record");
            await host.MoveAsync(TimeSpan.FromHours(6));
            Check(host.Provider.Sends == 1 && host.Journal.Lookup(ServerScheduledSends.OperationId(created.Id!, 1)).State == OpState.Failed);
            Check((await Unsettled(host)).Single() is { State: UnsettledStates.Unknown, Text: Words });
        }
        Console.WriteLine("PASS Scheduled sends: a send the provider refused stays as not sent with its words and Send now is a second attempt under its own id; one of unknown outcome is carried and never asked again");
    }

    // ---- The account a message was written for ----

    private static async Task AccountScopeAsync()
    {
        using var host = new Host();
        const string MessengerChat = "messenger:thread";
        var scope = "messenger:" + NotificationIdentity.Hash("me");
        host.Scopes = () => [new AccountScope("account", scope)];
        host.Provider.Chats[MessengerChat] = new ChatSummary(MessengerChat, "account", "Synthetic", "Messenger", "single", Start, 0, false, false, false, false, null, null, [], null, null,
            ChatCapabilities.Unknown, [new ChatParticipant("person", "Person")], 2);
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-scope", MessengerChat, Words, Start.AddMinutes(5)));
        Check(created.Status == ScheduledStatuses.Done && (await host.RowAsync(created.Id!)).Item.Scope == scope, "the account a message was written from is kept with it");
        // A different account is signed in by its time: held for the user, never sent from the other one.
        host.Scopes = () => [new AccountScope("account", "messenger:" + NotificationIdentity.Hash("someone else"))];
        await host.MoveAsync(TimeSpan.FromMinutes(5));
        await UntilAsync(async () => (await host.RowsAsync()) is [{ State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Account }], "the message to be held");
        await host.MoveAsync(TimeSpan.FromHours(1));
        Check(host.Provider.Sends == 0);
        Console.WriteLine("PASS Scheduled sends: a message written from one Messenger account is held, never sent, when another is signed in at its time");
    }

    // ---- Unknown outcomes, restarts and upgrades ----

    private static async Task ReviewUnknownIsSharedAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        using var device = new Device(host);
        using var other = new Device(host);
        await device.ReadyAsync();
        await other.ReadyAsync();
        var item = await device.Sends.ScheduleAsync(Chat, Words, Start.AddMinutes(1));
        host.Provider.Fail = _ => new SendException(true, "The service did not say.");
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the unknown message to leave the schedule");
        // A send of unknown outcome is a row of the shared state: the server's own record, no file of the in-process
        // app's (it is given none), drawn by every client.
        var records = await Unsettled(host);
        Check(records.Length == 1 && records[0].State == UnsettledStates.Unknown && records[0].ChatId == Chat && records[0].ScheduledId == item.Id, "a send of unknown outcome left no row the clients can see");
        await Until(() => device.Interrupted.ForChat(Chat) is [{ OnServer: true }] && other.Interrupted.ForChat(Chat) is [{ OnServer: true }], "both clients to say it may not have gone");
        Check(device.Interrupted.ChatIds.Single() == Chat && !device.Interrupted.OperationIds.Any(), "a server's record is asked about as if it were this PC's own");
        Check(device.Interrupted.ForChat(Chat) is [{ Scheduled: true }] && ComposerViewModel.InterruptedSendTextOf(device.Interrupted.ForChat(Chat)).StartsWith("A scheduled message sent ", StringComparison.Ordinal));
        // Nothing is sent by anyone, however long they wait.
        await host.MoveAsync(TimeSpan.FromHours(6));
        Check(host.Provider.Sends == 1 && device.Sender.Sends == 0 && other.Sender.Sends == 0);
        // Dismissing it on one device removes it on both; the send is not made again, and a second dismissal of a
        // record already gone is done.
        await device.Interrupted.DismissAsync(Chat);
        await Until(() => device.Interrupted.ForChat(Chat).Count == 0 && other.Interrupted.ForChat(Chat).Count == 0, "the record to go from both clients");
        Check((await Unsettled(host)).Length == 0);
        await device.Link.DismissUnsettledAsync(records[0].OperationId);
        Check(host.Provider.Sends == 1 && (await Unsettled(host)).Length == 0);
        NoWords(host, device, other);
        Console.WriteLine("PASS Scheduled sends: a send of unknown outcome is a shared row every client draws as may not have sent, dismissed everywhere by outbox.dismiss and never made again");
    }

    // More numbered rows than the store takes in one commit, and one so long that its names would take it past a row's limit: the rest are named a page at a
    // time, that one stays as it is, and the schedule loads all of them either way.
    private static async Task ManyNumberedRowsNamedAsync()
    {
        using var host = new Host();
        string Key(string id) => SharedCategories.KeyOf(Profile, SharedCategories.Scheduled, id);
        var items = Enumerable.Range(0, SharedLimits.PageRows + 1)
            .Select(i => new ScheduledSend($"host:scheduled:many-{i:D4}", Chat, Words, Start.AddDays(2), Start.AddDays(-1))).ToList();
        var bare = new ScheduledSend("host:scheduled:long", Chat, Words, Start.AddDays(2), Start.AddDays(-1), ReplyPreview: "");
        var longest = bare with { ReplyPreview = new string('x', SharedLimits.ValueBytes - 5 - JsonSerializer.SerializeToUtf8Bytes(bare).Length) };
        Check(JsonSerializer.SerializeToUtf8Bytes(longest).Length <= SharedLimits.ValueBytes && ScheduledRowJson.Write(longest).Length > SharedLimits.ValueBytes, "the long row's size");
        foreach (var page in items.Append(longest).Chunk(SharedLimits.PageRows))
            await host.Store.WriteOwnBatchAsync([.. page.Select(item => (Key(item.Id), (byte[]?)JsonSerializer.SerializeToUtf8Bytes(item)))], pin: true, makes: [.. page.Select(item => item.Id)]);
        await host.Scheduled!.StartAsync();
        var stored = (await host.Store.LiveRowsWithRevAsync("scheduled:")).ToDictionary(row => row.Key, row => row.Value);
        Check(items.All(item => ScheduledRowJson.Read(stored[Key(item.Id)]) == item), "a page of rows was not named");
        Check(ScheduledRowJson.Read(stored[Key(longest.Id)]) is null && ScheduledRowJson.ReadSaved(stored[Key(longest.Id)]) == longest, "the long row was changed");
        Check(host.Lines.Count($"^scheduled rows named n={items.Count} left=0 too_long=1$") == 1, "the naming was not logged");
        Console.WriteLine("PASS Scheduled sends: numbered rows past one commit's worth are named a page at a time, a row too long for its names stays, and the schedule loads them all");
    }

    // A server before protocol 38 kept a row's state and reason as numbers. The schedule's first load writes each row again with names, in one commit, and
    // a client, which reads names only, draws them; a load after that writes nothing.
    private static async Task NumberedRowsNamedAsync()
    {
        using var host = new Host();
        var late = new ScheduledSend("host:scheduled:numbered", Chat, Words, Start.AddMinutes(-30), Start.AddDays(-1), State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Late);
        var waiting = new ScheduledSend("host:scheduled:numbered-later", Chat, Words, Start.AddDays(2), Start.AddDays(-1));
        string Key(string id) => SharedCategories.KeyOf(Profile, SharedCategories.Scheduled, id);
        var numbered = JsonSerializer.SerializeToUtf8Bytes(late);
        Check(ScheduledRowJson.Read(numbered) is null && ScheduledRowJson.ReadSaved(numbered) == late, "a numbered row read as a client reads one");
        await host.Store.WriteOwnBatchAsync([(Key(late.Id), numbered), (Key(waiting.Id), JsonSerializer.SerializeToUtf8Bytes(waiting))], pin: true, makes: [late.Id, waiting.Id]);
        await host.Scheduled!.StartAsync();
        async Task<Dictionary<string, (string Json, long Rev)>> Stored() =>
            (await host.Store.LiveRowsWithRevAsync("scheduled:")).ToDictionary(row => row.Key, row => (System.Text.Encoding.UTF8.GetString(row.Value), row.Rev));
        var named = await Stored();
        Check(named[Key(late.Id)].Json.Contains("\"State\":\"notSent\"", StringComparison.Ordinal) && named[Key(late.Id)].Json.Contains("\"Reason\":\"late\"", StringComparison.Ordinal)
            && named[Key(waiting.Id)].Json.Contains("\"State\":\"waiting\"", StringComparison.Ordinal) && named[Key(waiting.Id)].Json.Contains("\"Reason\":\"none\"", StringComparison.Ordinal),
            "the rows were not written with names");
        Check(named[Key(late.Id)].Rev == named[Key(waiting.Id)].Rev, "the rows were named in more than one commit");
        using var device = new Device(host);
        await device.ReadyAsync();
        await Until(() => device.Sends.Find(late.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Late } && device.Sends.Find(waiting.Id) is { State: ScheduledSendState.Waiting },
            "the client to draw the named rows");
        await host.CrashAsync();
        Check((await Stored()).All(row => named[row.Key].Rev == row.Value.Rev), "rows of names were written again");
        Console.WriteLine("PASS Scheduled sends: rows kept with numbers before protocol 38 are written again with names once, at the schedule's first load, and a client draws them");
    }

    private static async Task ReviewLeftoverAtUpgradeAsync()
    {
        using var host = new Host { Highest = 8 };
        await host.Scheduled!.StartAsync();
        using var device = new Device(host);
        await device.ReadyAsync(hosted: false);
        await UntilAsync(async () => await device.Link.ServerFiresAsync() == false, "the old host");
        var local = await device.Sends.ScheduleAsync(Chat, Words, Start.AddHours(1));
        Check(local.Id.StartsWith("local:scheduled:", StringComparison.Ordinal));
        // The server is upgraded to 9: what this client kept for the old server must not go dark.
        host.Highest = 9;
        host.Sever();
        await UntilAsync(async () => await device.Link.ServerFiresAsync() == true, "the upgraded host");
        await Until(() => device.Sends.Find(local.Id) is { State: ScheduledSendState.NotSent } found && found.Reason.ToString() == "Moved", "the leftover to be shown as not sent (moved)");
        Check(device.Sends.ForChat(Chat).Single().Id == local.Id && device.Sends.All.Count == 1);
        // Never fired by anyone by itself.
        await host.MoveAsync(TimeSpan.FromHours(3));
        await host.MoveAsync(TimeSpan.FromHours(3));
        Check(device.Sender.Sends == 0 && host.Provider.Sends == 0 && (await host.RowsAsync()).Length == 0, "a leftover was sent by itself");
        // Send now makes it on the server as a new operation, once.
        Check(await device.Sends.SendNowAsync(local.Id));
        await Until(() => host.Provider.Sends == 1, "the server to send it");
        Check(host.Provider.Frames[0].Text == Words && device.Sender.Sends == 0);
        await Until(() => device.Sends.Find(local.Id) is null && device.Sends.All.Count == 0, "the leftover and its row to go");
        Check(!await device.Sends.SendNowAsync(local.Id));
        await host.MoveAsync(TimeSpan.FromHours(3));
        Check(host.Provider.Sends == 1);
        Console.WriteLine("PASS Scheduled sends: what a client kept for a host below 9 is shown as not sent when the host reaches 9, never fired by itself, and Send now makes it on the server once");
    }

    // The server goes back below 9 on a new store, and the device reconnects: the snapshot of a connection that does
    // not know the scheduled rows keeps them, at rev 0. They are still drawn (one may still send if a server of 9 comes
    // back), and never commanded: rev 0 is the server's word for "discard this id".
    private static async Task DowngradeLeavesCachedRowsAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        using var device = new Device(host);
        await device.ReadyAsync();
        var item = await device.Sends.ScheduleAsync(Chat, Words, Start.AddHours(1));
        await UntilAsync(async () => (await device.Link.ReadRowsAsync(await device.State.ProfileAsync())).Any(row => row.Item.Id == item.Id && row.Rev > 0), "the replica to hold the row");
        int mark;
        lock (device.Changes) mark = device.Changes.Count;
        host.Highest = 8;
        await host.CrashAsync(freshStore: true);
        await UntilAsync(async () => await device.Link.ServerFiresAsync() == false, "the older host");
        await Until(() => device.Lines.Count("^shared sync reset=true") >= 2, "the older host's snapshot");
        // The replica says the version changed only after the snapshot is in; the module has heard it once custody
        // moved (Changed for all).
        await Until(() => { lock (device.Changes) return device.Changes.Skip(mark).Contains(""); }, "the module to settle custody");
        await device.Sends.Idle;
        Check((await device.Link.ReadRowsAsync(await device.State.ProfileAsync())).Single().Rev == 0, "the cached row kept a rev");
        Check(device.Sends.Find(item.Id) is { State: ScheduledSendState.Waiting, Text: Words } && device.Sends.ForChat(Chat).Single().Id == item.Id);
        var journaled = host.Journal.Count;
        Check(!await device.Sends.CancelAsync(item.Id));
        Check(await device.Sends.TakeForEditAsync(item.Id) is null);
        Check(!await device.Sends.SendNowAsync(item.Id));
        await device.Sends.Idle;
        Check(host.Journal.Count == journaled && device.Sends.Find(item.Id) is not null && device.Sender.Sends == 0 && host.Provider.Sends == 0);
        Console.WriteLine("PASS Scheduled sends: after a downgrade and reconnect the replica's cached server rows are drawn and, at rev 0, not commanded");
    }

    private static async Task ReviewScheduledRowsPinTheSpaceAsync()
    {
        using var host = new Host(spaced: true);
        await host.Scheduled!.StartAsync();
        Check(!File.Exists(host.Store.Space.FilePath));
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-pin", Chat, Words, Start.AddHours(1)));
        Check(created.Status == ScheduledStatuses.Done);
        Check(File.Exists(host.Store.Space.FilePath), "the first scheduled row did not pin the space key");
        Console.WriteLine("PASS Scheduled sends: the first scheduled row pins the space key");
    }

    private static async Task ReviewLostEditKeepsWordsAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        LosesAnswers? lossy = null;
        using var device = new Device(host, commands: proxy => lossy = new LosesAnswers(proxy));
        await device.ReadyAsync();
        var item = await device.Sends.ScheduleAsync(Chat, Words, Start.AddHours(1), "quoted-message", "Quoted preview");
        await Until(() => device.Sends.Find(item.Id) is not null, "the row");
        // The edit's answer is lost and the server never got it: the words are still handed back from this client's
        // copy of the row.
        lossy!.Lose = true; lossy.Reach = false;
        var unresolved = await Assert.ThrowsAsync<ScheduledEditUnresolvedException>(() => device.Sends.TakeForEditAsync(item.Id));
        Check(unresolved.Copy is { Text: Words, ReplyToId: "quoted-message" } && !unresolved.FilesBack && device.Sends.Find(item.Id) is not null, "an edit with a lost answer lost the words, or stopped drawing the original");
        Check((await host.RowsAsync()).Single().Id == item.Id, "the host's row was taken though the request never reached it");
        Console.WriteLine("PASS Scheduled sends: an edit whose answer is lost hands back the words from the client's copy");
    }

    private static async Task ReviewUnknownCreateIsAPlaceholderAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        LosesAnswers? lossy = null;
        using var device = new Device(host, commands: proxy => lossy = new LosesAnswers(proxy));
        await device.ReadyAsync();
        lossy!.Lose = true; lossy.Reach = false;
        // Nothing is known of the create: the text leaves the composer (no throw), a row stands in for it under the id
        // the server would have made.
        var placeholder = await device.Sends.ScheduleAsync(Chat, Words, Start.AddHours(1));
        Check(placeholder.Id.StartsWith(ServerScheduledSends.IdPrefix, StringComparison.Ordinal));
        Check(device.Sends.Find(placeholder.Id) is { Reason: ScheduledSendReason.Scheduling });
        Check((await host.RowsAsync()).Length == 0 && host.Provider.Sends == 0);
        // The host never answers for it: after the bridge it is shown as not sent (unconfirmed), keeping the words.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Check(device.Sends.Find(placeholder.Id) is { State: ScheduledSendState.NotSent, Text: Words } found && found.Reason.ToString() == "Unconfirmed");
        // Send now asks again under the same operation id: the server makes it once, and sends it once.
        lossy.Lose = false;
        Check(await device.Sends.SendNowAsync(placeholder.Id));
        await Until(() => host.Provider.Sends == 1, "the server to send it");
        await Until(() => device.Sends.All.Count == 0, "the rows to go");
        Check(host.Provider.Frames[0].Text == Words && (await host.RowsAsync()).Length == 0);
        await host.MoveAsync(TimeSpan.FromHours(3));
        Check(host.Provider.Sends == 1);
        Console.WriteLine("PASS Scheduled sends: a create of unknown outcome is a placeholder row, not text kept in the composer; unconfirmed it is shown as not sent, and Send now asks again under the same operation id");
    }

    // Edit on a stand-in whose discard answers done with no words, where the server may have made the message and sent
    // part of it: the words come back as a copy with a warning, not as the whole message none of which went.
    // Answered so by a restarted server's journal (textLost, given here by rewriting the answer as that journal writes
    // it), or settled through ops.status after a lost answer. Answered straight back without words, the id was never
    // made: the words come back plainly.
    private static async Task StandInEditWithoutWordsIsACopyAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        LosesAnswers? lossy = null;
        using var device = new Device(host, commands: proxy => lossy = new LosesAnswers(proxy));
        await device.ReadyAsync();
        async Task<ScheduledSend> StandInAsync(string words, int hours)
        {
            lossy!.Lose = true; lossy.Reach = false;
            var stand = await device.Sends.ScheduleAsync(Chat, words, Start.AddHours(hours));
            Check(device.Sends.Find(stand.Id) is { Reason: ScheduledSendReason.Scheduling }, "no stand-in");
            return stand;
        }
        var restarted = await StandInAsync("synthetic restarted words", 1);
        lossy!.Lose = false;
        lossy.Rewrite = answer => answer with { Text = null, TextLost = true };
        var copy = await Assert.ThrowsAsync<ScheduledEditUnresolvedException>(() => device.Sends.TakeForEditAsync(restarted.Id));
        lossy.Rewrite = null;
        Check(copy.Message == HostedScheduledSends.PartlySentCopySentence && copy.FilesBack && copy.Copy.Text == "synthetic restarted words" && device.Sends.Find(restarted.Id) is null,
            "a discard answered without its words came back as the whole message");
        var settled = await StandInAsync("synthetic settled words", 2);
        lossy.Lose = true; lossy.Reach = true;
        copy = await Assert.ThrowsAsync<ScheduledEditUnresolvedException>(() => device.Sends.TakeForEditAsync(settled.Id));
        Check(copy.Message == HostedScheduledSends.PartlySentCopySentence && copy.FilesBack && copy.Copy.Text == "synthetic settled words" && device.Sends.Find(settled.Id) is null,
            "a discard the journal settled without words came back as the whole message");
        var plain = await StandInAsync("synthetic plain words", 3);
        lossy.Lose = false;
        Check(await device.Sends.TakeForEditAsync(plain.Id) is { Text: "synthetic plain words" } && device.Sends.Find(plain.Id) is null, "a never-made stand-in's Edit was not plain");
        Check(host.Provider.Sends == 0);
        Console.WriteLine("PASS Scheduled sends: a stand-in's Edit whose discard answers done without words (a restarted or settled journal) comes back as a copy that may have partly gone");
    }

    private static async Task ReviewASaveIsOneCommitAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        for (var i = 0; i < 70; i++)
            Check((await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-bulk-" + i, Chat, "synthetic bulk " + i, Start.AddMinutes(5)))).Status == ScheduledStatuses.Done);
        await host.CrashAsync(start: false);
        host.Clock.Advance(TimeSpan.FromHours(2));
        var before = (await host.Store.SyncAsync(new StateSyncParams())).Rev;
        // The start holds every overdue message in one save.
        await host.Scheduled!.StartAsync();
        var after = (await host.Store.SyncAsync(new StateSyncParams())).Rev;
        Check((await host.RowsAsync()).All(item => item.State == ScheduledSendState.NotSent) && (await host.RowsAsync()).Length == 70);
        Check(after == before + 1, $"one save was {after - before} commits");
        Console.WriteLine("PASS Scheduled sends: one save of the schedule is one commit however many messages it touches");
    }

    private static async Task ReviewSnapshotKeepsOtherProfilesRowsAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        using var device = new Device(host);
        await device.ReadyAsync();
        // The in-process app's whole-list row, written under another profile (an earlier Google pairing): this
        // replica's own, with no rev from any server.
        var other = PrivateState.KeyOf(NotificationIdentity.ProfileOf("local:unpaired")!, "scheduled", "all");
        await device.Replica.WriteAsync(other, System.Text.Encoding.UTF8.GetBytes("[]"));
        // A shared.db made anew: another epoch, so the client is handed a snapshot.
        await host.CrashAsync(start: false, freshStore: true);
        await host.Scheduled!.StartAsync();
        await Until(() => device.Lines.Count("^shared sync reset=true") >= 2, "the second snapshot");
        Check(await device.Replica.ReadAsync(other) is not null, "a snapshot dropped another profile's whole-list row");
        Console.WriteLine("PASS Scheduled sends: a snapshot keeps the in-process whole-list rows of every profile");
    }

    private static async Task ReviewStartRetriesAsync()
    {
        // A start whose first read fails is tried again, not left for the whole life of the server.
        using var host = new Host { KeyFailures = 1 };
        var starting = host.Scheduled!.StartWithRetryAsync();
        await Until(() => host.Lines.Count("^scheduled start failed error=IOException retry_s=5$") == 1, "the first start to fail");
        Check(!starting.IsCompleted);
        host.Clock.Advance(TimeSpan.FromSeconds(5));
        await starting.WaitAsync(Patience);
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-retry", Chat, Words, Start.AddMinutes(1)));
        Check(created.Status == ScheduledStatuses.Done);
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        await Until(() => host.Provider.Sends == 1, "the message to go from a schedule that started on its second try");
        // Nothing signed in at the start: the schedule loads empty, refuses a message for want of a key, and takes one
        // once there is a key, without a restart.
        using var quiet = new Host { LiveKey = () => null };
        await quiet.Scheduled!.StartWithRetryAsync();
        var refused = await quiet.Scheduled.CreateAsync(new ScheduledCreateParams("op-quiet", Chat, Words, Start.AddMinutes(30)));
        Check(refused.Status == ScheduledStatuses.Refused);
        quiet.LiveKey = () => LocalKey;
        await quiet.MoveAsync(LocalAlarm.Longest);
        var taken = await quiet.Scheduled.CreateAsync(new ScheduledCreateParams("op-quiet-2", Chat, Words, Start.AddMinutes(30)));
        Check(taken.Status == ScheduledStatuses.Done);
        await quiet.MoveAsync(TimeSpan.FromMinutes(30));
        await Until(() => quiet.Provider.Sends == 1, "the message to go once there was a key");
        Console.WriteLine("PASS Scheduled sends: a start that fails is tried again, and a host with no key at its start takes messages once it has one");
    }

    private static async Task ReviewUnrecordedStaysSendingAsync()
    {
        // The record of an unknown outcome could not be kept (no key to file it under): the message stays sending,
        // nothing is sent again, and the next start carries it.
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-unrecorded", Chat, Words, Start.AddMinutes(1)));
        host.Provider.Fail = _ => { host.LiveKey = () => null; return new SendException(true, "The service did not say."); };
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        await Until(() => host.Lines.Count("^scheduled fire kept_sending ") == 1, "the record to fail");
        host.LiveKey = () => LocalKey;
        Check((await host.RowAsync(created.Id!)).Item.State == ScheduledSendState.Sending && (await Unsettled(host)).Length == 0);
        await host.CrashAsync();
        var records = await Unsettled(host);
        Check(records.Length == 1 && records[0].OperationId == ServerScheduledSends.OperationId(created.Id!, 1) && (await host.RowsAsync()).Length == 0, "the restart did not carry it");
        await host.MoveAsync(TimeSpan.FromHours(3));
        Check(host.Provider.Sends == 1);
        Console.WriteLine("PASS Scheduled sends: a send of unknown outcome whose record could not be kept stays sending, and the next start records it; nothing is sent again");
    }

    private static async Task ReviewDoneIsNotRefusedAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-done", Chat, Words, Start.AddMinutes(1)));
        // The provider did the thing and only what followed failed: never to be offered again, so never kept as a
        // message not sent.
        host.Provider.Fail = _ => new SendException(false, "It went, but the copy could not be found.") { Done = true };
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the row to leave the schedule");
        await host.MoveAsync(TimeSpan.FromHours(3));
        Check(host.Provider.Sends == 1 && (await host.RowsAsync()).Length == 0, "a send that was done was kept to be sent again");
        Console.WriteLine("PASS Scheduled sends: a send the provider did and only the follow-up failed is never kept as not sent");
    }

    // ---- A create whose answer is lost ----

    private static async Task ComposerSaysTheEditIsUnresolvedAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        LosesAnswers? lossy = null;
        using var device = new Device(host, commands: proxy => lossy = new LosesAnswers(proxy));
        await device.ReadyAsync();
        using var composer = new ComposerViewModel(device.Sender, device.Outbox, device.Sender, null, device.Interrupted, null, device.Sends) { IsLive = true };
        await composer.SelectAsync(Chat);
        var item = await device.Sends.ScheduleAsync(Chat, Words, Start.AddHours(1));
        await Until(() => device.Sends.Find(item.Id) is not null, "the row");
        lossy!.Lose = true; lossy.Reach = false;
        // The words come back to the box as a copy, with the warning; the original stays drawn and scheduled, and
        // nothing is said of an edit that worked.
        Check(await composer.EditScheduledAsync(item.Id) == 0);
        Check(composer.Text == Words && composer.Status == HostedScheduledSends.EditUnresolvedSentence && device.Sends.Find(item.Id) is not null && (await host.RowsAsync()).Length == 1);
        Console.WriteLine("PASS Scheduled sends: the composer takes the words of an unresolved edit as a copy and says the original may still send");
    }

    private static async Task StandInIsKeptOnTheDeviceAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        using var device = new Device(host);
        await device.ReadyAsync();
        var item = new ScheduledSend(ScheduledIds.Of("op-stand"), Chat, Words, Start.AddHours(1), Start);
        var profile = await device.State.ProfileAsync();
        await device.Link.KeepStandInAsync(profile, new StandInRecord(item, "op-stand"));
        // Kept in the device's replica as its own row: read back, never queued to the server, and gone once forgotten.
        Check((await device.Link.ReadStandInsAsync(profile)) is [{ OperationId: "op-stand", Item: { Text: Words } }]);
        Check(await device.Replica.PendingCountAsync() == 0 && (await host.RowsAsync()).Length == 0);
        await device.Link.ForgetStandInAsync(profile, item.Id);
        Check((await device.Link.ReadStandInsAsync(profile)).Count == 0);
        Console.WriteLine("PASS Scheduled sends: a stand-in is a row of the device's own replica, never sent to the server");
    }

    private static async Task RetiredIdIsNeverMadeAgainAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        using var device = new Device(host);
        await device.ReadyAsync();
        var request = new ScheduledCreateParams("moved:local:scheduled:x", Chat, Words, Start.AddHours(30));
        var made = await device.Client.MutateAsync<ScheduledCreateParams, ScheduledAnswer>(ProtocolMethods.ScheduledCreate, request);
        Check(made.Status == ScheduledStatuses.Done);
        // Another device sends the server's copy; it goes, and the row is gone.
        var sent = await device.Client.MutateAsync<ScheduledCommandParams, ScheduledAnswer>(ProtocolMethods.ScheduledSendNow, new(ProtocolClient.NewOperationId(), made.Id!, made.Rev));
        Check(sent.Status == ScheduledStatuses.Done);
        await Until(() => host.Provider.Sends == 1, "the send");
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the row to go");
        // A day later the journal has forgotten the create; the same operation id must not make the message again.
        host.Clock.Advance(TimeSpan.FromHours(25));
        await host.Scheduled.Idle;
        Check(host.Journal.Lookup(request.ClientOpId).State == OpState.Unknown, "the journal still knows the create");
        var again = await device.Client.MutateAsync<ScheduledCreateParams, ScheduledAnswer>(ProtocolMethods.ScheduledCreate, request);
        Check(again.Status == "retired" && (await host.RowsAsync()).Length == 0, "a retired id was made again: " + again.Status);
        Check(host.Provider.Sends == 1);
        // The tombstone outlives a restart of the server.
        await host.CrashAsync();
        var third = await host.Scheduled!.CreateAsync(request);
        Check(third.Status == "retired" && host.Provider.Sends == 1);
        Console.WriteLine("PASS Scheduled sends: an id whose message has gone is retired for good, beyond the journal's window and across a restart, and a create for it is refused");
    }

    private static async Task NoScopeNoMessageAsync()
    {
        using var host = new Host();
        // The account of a Messenger conversation cannot be told (not listed): nothing is kept that could later go from
        // another account.
        host.Scopes = () => [new AccountScope("account", "messenger:" + NotificationIdentity.Hash("me"))];
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-scope-null", "messenger:unlisted", Words, Start.AddMinutes(5)));
        Check(created.Status == ScheduledStatuses.Refused, "a message was kept with no account to hold it to: " + created.Status);
        Check((await host.RowsAsync()).Length == 0);
        Console.WriteLine("PASS Scheduled sends: a message for a Messenger conversation whose account cannot be told is refused, never kept without one");
    }

    private static async Task PruneKeepsFreshWarningsAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-prune", Chat, Words, Start.AddMinutes(1)));
        host.Provider.SendGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        await Until(() => host.Provider.Sends == 1, "the send");
        // The server is down for eight days; its restart finds the message sending and records the warning.
        await host.CrashAsync(start: false);
        host.Clock.Advance(TimeSpan.FromDays(8));
        await host.Scheduled!.StartAsync();
        var kept = await Unsettled(host);
        Check(kept.Length == 1 && kept[0].ScheduledId == created.Id, "the warning for a send interrupted eight days ago was pruned as it was recorded");
        // A week after it was recorded, it goes: at the next start, which does not wait for it.
        host.Clock.Advance(TimeSpan.FromDays(8));
        await host.CrashAsync();
        await UntilAsync(async () => (await Unsettled(host)).Length == 0, "the week-old warning expired at the start");
        Console.WriteLine("PASS Scheduled sends: a warning recorded at this start is never pruned, and one is pruned a week after it was recorded");
    }

    // ServerUnsettledSends is the one writer of the records, ordinary and scheduled: a scheduled record the person
    // dismissed is not brought back by a second carry of the same attempt, and the ordinary ones expire with no
    // schedule running, once a day while the server runs.
    private static async Task UnsettledOneOwnerAsync()
    {
        using (var host = new Host())
        {
            var record = new SharedUnsettledSend(ServerScheduledSends.OperationId("host:scheduled:op-owner", 1), Chat, Words, UnsettledStates.Unknown, Start,
                "host:scheduled:op-owner", Start);
            await host.Unsettled.RecordAsync(record);
            Check((await Unsettled(host)).Length == 1, "the scheduled record was not kept");
            await host.Scheduled!.DismissAsync(new RefusedDismissParams("op-dismiss-owner", record.OperationId));
            Check((await Unsettled(host)).Length == 0, "the dismissed record is still there");
            await host.Unsettled.RecordAsync(record);
            Check((await Unsettled(host)).Length == 0, "a second carry of the same attempt brought back a record the person dismissed");
        }
        using (var host = new Host(schedules: false))
        {
            await host.Unsettled.RecordAsync(new UnsettledSendOperation("ordinary-old", Chat, Start, true));
            host.Clock.Advance(TimeSpan.FromDays(8));
            await host.Unsettled.RecordAsync(new UnsettledSendOperation("ordinary-new", Chat, host.Clock.GetUtcNow(), true));
            var left = await Unsettled(host);
            Check(left.Length == 1 && left[0].OperationId == "ordinary-new", $"a week-old ordinary record was not expired without a schedule: n={left.Length}");
            // A client settles a refusal before the journal has published its record: the record, published after,
            // never appears.
            await host.Unsettled.DismissAsync("ordinary-early");
            await host.Unsettled.RecordAsync(new UnsettledSendOperation("ordinary-early", Chat, host.Clock.GetUtcNow(), false));
            Check((await Unsettled(host)).Length == 1, "a record dismissed before it was published appeared");
        }
        Console.WriteLine("PASS Unsettled sends: one writer; a dismissed scheduled record stays dismissed, one dismissed before it is published never appears, and ordinary ones expire with no schedule");
    }

    // ---- Replays, retired ids and discards ----

    // A replay of a create (its journal entry long gone) arrives while the server's start is still loading a row it
    // left sending: the load retires that row, and nothing after the replay's own look at the retired ids may make the
    // message again (attempt zero, a time still ahead: it would be sent a second time).
    private static async Task ReplayDuringLoadCannotResurrectAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var request = new ScheduledCreateParams("op-load-race", Chat, Words, Start.AddHours(30));
        var made = await host.Scheduled.CreateAsync(request);
        host.Provider.SendGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Check((await host.Scheduled.SendNowAsync(new(ProtocolClient.NewOperationId(), made.Id!, made.Rev))).Status == ScheduledStatuses.Done);
        await Until(() => host.Provider.Sends == 1, "the send");
        // The server ends mid-send. Its successor is starting, its load paused on reading the key, when the create is
        // replayed.
        await host.CrashAsync(start: false);
        var hold = host.HoldKey();
        var starting = host.Scheduled!.StartAsync();
        var replay = host.Scheduled.CreateAsync(request);
        await Task.Delay(300);
        hold.SetResult();
        await starting;
        var answer = await replay;
        Check(answer.Status == ScheduledStatuses.Retired && (await host.RowsAsync()).Length == 0, "a create replayed during the load made the message again: " + answer.Status);
        await host.MoveAsync(TimeSpan.FromHours(40));
        Check(host.Provider.Sends == 1, "the message was sent again");
        Console.WriteLine("PASS Scheduled sends: a create replayed while the start is loading a row it left sending cannot make the retired message again");
    }

    // A cancel that completes while a replayed create is between its look at the retired ids and the making of the
    // message must not be undone by it.
    private static async Task CancelBetweenCheckAndCreateAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var request = new ScheduledCreateParams("op-cancel-race", Chat, Words, Start.AddHours(30));
        var made = await host.Scheduled.CreateAsync(request);
        var hold = host.HoldKey();
        var replay = host.Scheduled.CreateAsync(request);
        await Task.Delay(300);
        var cancel = host.Scheduled.CancelAsync(new(ProtocolClient.NewOperationId(), made.Id!, made.Rev));
        await Task.Delay(300);
        hold.SetResult();
        var cancelled = await cancel;
        await replay;
        Check(cancelled.Status == ScheduledStatuses.Done, "the cancel: " + cancelled.Status);
        Check((await host.RowsAsync()).Length == 0, "a message that was cancelled was made again by the create that raced it");
        await host.MoveAsync(TimeSpan.FromHours(40));
        Check(host.Provider.Sends == 0, "a message that was cancelled was sent");
        Console.WriteLine("PASS Scheduled sends: a cancel that completes while a create for the same message is replayed is not undone by it");
    }

    // An id retired by a message that went is retired for good, not forgotten after 400 days: a client can hold a
    // stand-in for longer than that.
    private static async Task RetiredIdsAreNeverForgottenAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var request = new ScheduledCreateParams("op-ancient", Chat, Words, Start.AddDays(800));
        var made = await host.Scheduled.CreateAsync(request);
        Check((await host.Scheduled.SendNowAsync(new(ProtocolClient.NewOperationId(), made.Id!, made.Rev))).Status == ScheduledStatuses.Done);
        await Until(() => host.Provider.Sends == 1, "the send");
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the row to go");
        // A device that was away longer than 400 days comes back with its stand-in; the server restarted meanwhile.
        host.Clock.Advance(TimeSpan.FromDays(401));
        await host.CrashAsync();
        var again = await host.Scheduled!.CreateAsync(request);
        Check(again.Status == ScheduledStatuses.Retired && (await host.RowsAsync()).Length == 0, "an id came back into use after 400 days: " + again.Status);
        Check(host.Provider.Sends == 1);
        // And the commit that would make the row refuses it by itself, whatever looked before it: the look and the
        // commit are one transaction.
        var row = new ScheduledSend(made.Id!, Chat, Words, Start.AddDays(900), Start);
        var key = SharedCategories.KeyOf(Profile, SharedCategories.Scheduled, row.Id);
        await Assert.ThrowsAsync<RetiredIdException>(() => host.Store.WriteOwnBatchAsync([(key, JsonSerializer.SerializeToUtf8Bytes(row))], pin: true, makes: [row.Id]));
        Check((await host.RowsAsync()).Length == 0);
        Console.WriteLine("PASS Scheduled sends: a retired id stays retired however long a restart is after it");
    }

    // --reset-space keeps the retired ids while it throws shared.db away: without them, a device that never saw the
    // answer to its create replays it into the new space and the message goes a second time. The new space keeps only
    // the retired list.
    private static async Task ReviewResetKeepsRetiredIdsAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var request = new ScheduledCreateParams("reset-replay", Chat, Words, Start.AddDays(7));
        var made = await host.Scheduled.CreateAsync(request);
        Check((await host.Scheduled.SendNowAsync(new(ProtocolClient.NewOperationId(), made.Id!, made.Rev))).Status == ScheduledStatuses.Done);
        await Until(() => host.Provider.Sends == 1, "the send");
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the row to go");
        Check(await host.Store.IsRetiredAsync(made.Id!), "the id was not retired");
        // The server stops (the command needs the server stopped) and the person resets the space.
        host.Scheduled.Dispose();
        var reset = MessageLink.Server.Linux.SpaceReset.Run(host.Root, ServerLease.TryAcquire, true, new StringReader("RESET\n"), new StringWriter());
        Check(reset is { ExitCode: 0, Word: "done" }, reset.ToString());
        await host.CrashAsync();
        var replay = await host.Scheduled!.CreateAsync(request);
        Check(replay.Status == ScheduledStatuses.Retired && (await host.RowsAsync()).Length == 0, "a create replayed after the reset made the message again: " + replay.Status);
        Check(host.Provider.Sends == 1, "the message was sent again: " + host.Provider.Sends);
        Console.WriteLine("PASS Scheduled sends: --reset-space keeps the retired ids, so a create replayed into the new space is refused and the message is not sent twice");
    }

    // The commands of a device, which can lose a create on its way (it never reaches the server, and the server's
    // journal knows nothing of it) and can let time pass just before a command is handed over.
    private sealed class Hooked(IScheduledCommands inner) : IScheduledCommands
    {
        public volatile bool LoseNextCreate;
        public Func<Task>? BeforeCommand;
        private async Task Hook()
        {
            if (Interlocked.Exchange(ref BeforeCommand, null) is { } before) await before();
        }
        public async Task<ScheduledAnswer> CreateAsync(ScheduledCreateParams request, CancellationToken cancellationToken = default)
        {
            if (LoseNextCreate) { LoseNextCreate = false; throw new SendException(true, ProtocolClient.InterruptedSentence) { OperationId = request.ClientOpId }; }
            return await inner.CreateAsync(request, cancellationToken);
        }
        // The next edit or cancel reaches the server and its answer is lost on the way back, and the journal cannot be
        // asked either.
        public volatile bool LoseNextAnswer;
        private async Task<ScheduledAnswer> Reached(Func<Task<ScheduledAnswer>> call)
        {
            var answer = await call();
            if (LoseNextAnswer) { LoseNextAnswer = false; throw new ScheduledAnswerLostException(ScheduledServerLink.UnknownSentence); }
            return answer;
        }
        public async Task<ScheduledAnswer> EditAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) { await Hook(); return await Reached(() => inner.EditAsync(request, cancellationToken)); }
        public async Task<ScheduledAnswer> CancelAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) { await Hook(); return await Reached(() => inner.CancelAsync(request, cancellationToken)); }
        public Task<ScheduledAnswer> SendNowAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) => inner.SendNowAsync(request, cancellationToken);
        public Task<Done> DismissAsync(RefusedDismissParams request, CancellationToken cancellationToken = default) => inner.DismissAsync(request, cancellationToken);
    }

    // Cancelling or editing a stand-in for a create that never reached the server must not make the message: made again
    // just before its time and removed just after, it would be sent by the person's own cancel.
    private static async Task CancelOfStandInNeverMakesAMessageAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        Hooked? hooked = null;
        using var device = new Device(host, commands: proxy => hooked = new Hooked(proxy));
        await device.ReadyAsync();
        foreach (var edit in new[] { false, true })
        {
            hooked!.LoseNextCreate = true;
            var stand = await device.Sends.ScheduleAsync(Chat, Words + edit, host.Clock.GetUtcNow().AddMinutes(3));
            Check((await host.RowsAsync()).Length == 0 && device.Sends.Find(stand.Id) is not null, "the create reached the host, or no stand-in was drawn");
            // The command is handed over after the message's time has gone by.
            hooked.BeforeCommand = () => host.MoveAsync(TimeSpan.FromMinutes(5));
            var words = edit ? await device.Sends.TakeForEditAsync(stand.Id) : null;
            var cancelled = !edit && await device.Sends.CancelAsync(stand.Id);
            Check(host.Provider.Sends == 0, (edit ? "an edit" : "a cancel") + " of a stand-in made a message that was sent");
            Check(edit ? words is { } && words.Text == Words + edit : cancelled, "the command was not done");
            Check((await host.RowsAsync()).Length == 0 && device.Sends.Find(stand.Id) is null, "a message was left behind");
            // And the id is closed: the create, asked again by anything, makes nothing.
            var closed = await host.Scheduled.CreateAsync(new ScheduledCreateParams(stand.Id[ServerScheduledSends.IdPrefix.Length..], Chat, Words, host.Clock.GetUtcNow().AddMinutes(3)));
            Check(closed.Status == ScheduledStatuses.Retired && (await host.RowsAsync()).Length == 0, "a stand-in's id was still open: " + closed.Status);
        }
        Console.WriteLine("PASS Scheduled sends: cancelling or editing a stand-in whose create never reached the host makes no message, and closes its id");
    }

    // An edit of a stand-in reaches the server, whose answer is lost and cannot be looked up. The words must still come
    // back: the press is the same command when it is made again, so the server's answer to the first is the answer to
    // the second, and the stand-in is not dropped before the words are in the person's hands.
    private static async Task EditOfStandInAfterALostAnswerKeepsTheWordsAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        Hooked? hooked = null;
        using var device = new Device(host, commands: proxy => hooked = new Hooked(proxy));
        await device.ReadyAsync();
        foreach (var edit in new[] { true, false })
        {
            hooked!.LoseNextCreate = true;
            var stand = await device.Sends.ScheduleAsync(Chat, Words + edit, host.Clock.GetUtcNow().AddHours(1));
            hooked.LoseNextAnswer = true;
            var first = edit ? (Exception?)await Assert.ThrowsAsync<IOException>(() => device.Sends.TakeForEditAsync(stand.Id)) : await Assert.ThrowsAsync<IOException>(() => device.Sends.CancelAsync(stand.Id));
            Check(device.Sends.Find(stand.Id) is not null, "the stand-in was dropped before the person had the words back");
            if (edit)
            {
                Check(first is ScheduledEditUnresolvedException { Copy.Text: var copy } && copy == Words + edit, "the unresolved edit did not carry the words");
                Check((await device.Sends.TakeForEditAsync(stand.Id)) is { } words && words.Text == Words + edit, "the second press lost the words");
            }
            else Check(await device.Sends.CancelAsync(stand.Id), "the second press of a cancel was not a cancel");
            Check(device.Sends.Find(stand.Id) is null && host.Provider.Sends == 0 && (await host.RowsAsync()).Length == 0);
        }
        Console.WriteLine("PASS Scheduled sends: an edit or cancel of a stand-in whose answer was lost is the same command when pressed again, and the words come back");
    }

    // A server below 10 reads a rev of 0 as no row and answers conflict: a client does not send it a discard, keeps the
    // stand-in and says why.
    private static async Task OlderHostNeverGetsADiscardAsync()
    {
        using var host = new Host { Highest = ProtocolVersion.ScheduledDiscard - 1 };
        await host.Scheduled!.StartAsync();
        Hooked? hooked = null;
        using var device = new Device(host, commands: proxy => hooked = new Hooked(proxy));
        await device.ReadyAsync();
        hooked!.LoseNextCreate = true;
        var stand = await device.Sends.ScheduleAsync(Chat, Words, host.Clock.GetUtcNow().AddHours(1));
        var cancel = await Assert.ThrowsAsync<InvalidOperationException>(() => device.Sends.CancelAsync(stand.Id));
        var edit = await Assert.ThrowsAsync<InvalidOperationException>(() => device.Sends.TakeForEditAsync(stand.Id));
        Check(cancel.Message == ScheduledServerLink.DiscardUnsupportedSentence && edit.Message == ScheduledServerLink.DiscardUnsupportedSentence, cancel.Message);
        Check(device.Sends.Find(stand.Id) is not null && !await host.Store.IsRetiredAsync(stand.Id), "a stand-in was dropped, or its id closed, by a host that does not know the command");
        Console.WriteLine("PASS Scheduled sends: a client does not send a discard to a host below version 10; it keeps the stand-in and says why");
    }

    // A server that cannot tell whose messages these are (signed out) loads nothing, so it cannot say "no such
    // message": a discard there is refused, closes nothing, and the message the row still holds is as it was, to be
    // cancelled or sent when the profile is back.
    private static async Task DiscardWithNoKeyChangesNothingAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var made = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-no-key", Chat, Words, Start.AddHours(2)));
        host.LiveKey = () => null;
        var cancel = await host.Scheduled.CancelAsync(new(ProtocolClient.NewOperationId(), made.Id!, 0));
        Check(cancel.Status == ScheduledStatuses.Refused, "a discard with no key was answered " + cancel.Status);
        Check(!await host.Store.IsRetiredAsync(made.Id!), "an id was closed while its row still existed");
        host.LiveKey = () => LocalKey;
        Check((await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-no-key", Chat, Words, Start.AddHours(2)))).Status == ScheduledStatuses.Done && (await host.RowsAsync()).Length == 1);
        Check((await host.CancelNowAsync(made.Id!)).Status == ScheduledStatuses.Done && (await host.RowsAsync()).Length == 0, "the message could not be cancelled once the key was back");
        Console.WriteLine("PASS Scheduled sends: a discard on a host that cannot tell whose messages these are is refused and closes no id");
    }

    // A create whose message was kept answers done whatever fails after it: a refusal would have the person schedule it
    // again, and both would send.
    private static async Task DoneIsNotRefusedAfterTheSaveAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var before = host.KeyReads;
        await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-reads", Chat, Words, Start.AddHours(2)));
        var reads = host.KeyReads - before;
        Check(reads > 1);
        for (var read = 1; read <= reads; read++)
        {
            var op = "op-reads-" + read;
            host.FailKeyRead = host.KeyReads + read;
            var answer = await host.Scheduled.CreateAsync(new ScheduledCreateParams(op, Chat, Words + read, Start.AddHours(3)));
            host.FailKeyRead = 0;
            var exists = (await host.RowsAsync()).Any(row => row.Id == ServerScheduledSends.IdPrefix + op);
            Check(answer.Status == ScheduledStatuses.Done || !exists, $"a message that was kept was answered {answer.Status} (failing read {read} of {reads})");
        }
        Console.WriteLine("PASS Scheduled sends: a create whose message was kept is never answered refused, whichever read fails after the save");
    }

    // The same of Send now: once it has sent the message, a read that fails after (the row's rev) answers done, never
    // refused, or the person presses it again.
    private static async Task SendNowDoneIsNotRefusedAfterItWentAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var probe = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-sn-probe", Chat, Words, Start.AddHours(2)));
        var before = host.KeyReads;
        Check((await host.Scheduled.SendNowAsync(new ScheduledCommandParams("sn-probe", probe.Id!, probe.Rev))).Status == ScheduledStatuses.Done);
        await host.Scheduled.Idle;
        var reads = host.KeyReads - before;
        Check(reads > 1);
        for (var read = 1; read <= reads; read++)
        {
            var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-sn-" + read, Chat, Words + read, Start.AddHours(3)));
            var sends = host.Provider.Sends;
            host.FailKeyRead = host.KeyReads + read;
            // A read that fails before anything is done fails the command, as the protocol then answers it.
            ScheduledAnswer? answer = null;
            try { answer = await host.Scheduled.SendNowAsync(new ScheduledCommandParams("sn-" + read, created.Id!, created.Rev)); }
            catch (IOException) { }
            host.FailKeyRead = 0;
            await host.Scheduled.Idle;
            Check(answer?.Status == ScheduledStatuses.Done || host.Provider.Sends == sends, $"a Send now that sent was answered {answer?.Status ?? "with a failure"} (failing read {read} of {reads})");
        }
        Console.WriteLine("PASS Scheduled sends: a Send now that sent the message is never answered refused, whichever read fails after it");
    }

    private static Task<byte[]> Answers(CancellationToken _) => Task.FromResult("{}"u8.ToArray());

    // A server that stops once a message is saved as sending, while its journal is still writing the send's start,
    // never asked the service. Its next start finds that in the journal and the message goes, once, under its next
    // attempt: carried as may not have gone, it was never sent.
    private static async Task StopWhileTheStartIsWrittenAsync()
    {
        using var host = new Host();
        // A server that has run a while has a journal on disk already.
        await host.Journal.ExecuteAsync("earlier-operation", "fp", Answers, CancellationToken.None);
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-unstarted", Chat, Words, Start.AddMinutes(1)));
        Check(created.Status == ScheduledStatuses.Done, created.Message);
        var dying = new TaskCompletionSource();
        host.JournalStore.Dying = dying;
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        await Until(() => Volatile.Read(ref host.JournalStore.DyingWrites) == 1, "the send's start being written");
        Check((await host.RowsAsync()) is [{ State: ScheduledSendState.Sending, Attempt: 1 }] && host.Provider.Sends == 0);
        host.JournalStore.Dying = null;
        await host.CrashAsync();
        await host.MoveAsync(TimeSpan.FromSeconds(1));
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0 && host.Provider.Sends == 1, "the message to go after the restart");
        Check(host.Journal.Lookup(ServerScheduledSends.OperationId(created.Id!, 2)).State == OpState.Done && (await Unsettled(host)).Length == 0);
        await host.MoveAsync(TimeSpan.FromHours(1));
        Check(host.Provider.Sends == 1);
        dying.SetResult();
        Console.WriteLine("PASS Scheduled sends: a server that stops while a send's start is written finds it never asked, and the message goes once after the restart");
    }

    // A journal that can't write a send's start never lets it reach the service, as a restart would find no start and
    // take it as never asked: the message is held as not sent for the person, and nothing is recorded as may not have
    // gone.
    private static async Task UnwrittenStartNeverSendsAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var created = await host.Scheduled.CreateAsync(new ScheduledCreateParams("op-unwritten", Chat, Words, Start.AddMinutes(1)));
        Check(created.Status == ScheduledStatuses.Done, created.Message);
        host.JournalStore.FailWrites = true;
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        await UntilAsync(async () => (await host.RowsAsync()) is [{ State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Refused }], "the message to be held");
        host.JournalStore.FailWrites = false;
        Check(host.Provider.Sends == 0 && (await Unsettled(host)).Length == 0, "a send whose start was never written went, or was recorded as may not have gone");
        Console.WriteLine("PASS Scheduled sends: a send whose start the journal can't write is never asked of the service, and is held as not sent");
    }

    // A message the server sent whose removal its store did not keep stays stored as sending, its id not retired yet. A
    // create of that id replayed then (the journal had forgotten it) is answered retired, never made over that row as
    // waiting, to go a second time.
    private static async Task ReplayedCreateOverAnUnkeptRemovalAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        var request = new ScheduledCreateParams("op-unkept-removal", Chat, Words, Start.AddMinutes(1));
        Check((await host.Scheduled.CreateAsync(request)).Status == ScheduledStatuses.Done);
        var provider = new TaskCompletionSource();
        host.Provider.SendGate = provider;
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        await Until(() => host.Provider.Sends == 1, "the send");
        // The removal's save reads the key first, and fails there.
        host.KeyFailures = 1;
        provider.SetResult();
        await Until(() => host.Lines.Count("^scheduled-send sent ") == 1, "the answer");
        await host.Scheduled.Idle;
        Check((await host.RowsAsync()) is [{ State: ScheduledSendState.Sending }], "the removal was kept");
        var again = await host.Scheduled.CreateAsync(request with { Due = Start.AddMinutes(30) });
        Check(again.Status == ScheduledStatuses.Retired, "a replayed create was answered " + again.Status);
        await host.MoveAsync(TimeSpan.FromHours(1));
        Check(host.Provider.Sends == 1, "the message went a second time");
        Console.WriteLine("PASS Scheduled sends: a create replayed while a sent message's removal is still unkept is answered retired, and the message never goes twice");
    }

    // ---- A lost answer ----

    // The proxy, except that its answer can be lost on the way back (the connection ended after the request was handed
    // over): as ProtocolClient.MutateAsync reports it, an unknown outcome carrying the operation id. The request may
    // have reached the server (Reach) or not.
    private sealed class LosesAnswers(IScheduledCommands inner) : IScheduledCommands
    {
        public volatile bool Lose, Reach = true;
        public int Asked;
        // An answer that comes straight back, as another server would write it.
        public Func<ScheduledAnswer, ScheduledAnswer>? Rewrite;
        private async Task<ScheduledAnswer> RunAsync(string clientOpId, Func<Task<ScheduledAnswer>> call)
        {
            Interlocked.Increment(ref Asked);
            if (!Lose) return Rewrite is { } rewrite ? rewrite(await call()) : await call();
            if (Reach) await call();
            throw new SendException(true, ProtocolClient.InterruptedSentence) { OperationId = clientOpId };
        }
        public Task<ScheduledAnswer> CreateAsync(ScheduledCreateParams request, CancellationToken cancellationToken = default) => RunAsync(request.ClientOpId, () => inner.CreateAsync(request, cancellationToken));
        public Task<ScheduledAnswer> EditAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) => RunAsync(request.ClientOpId, () => inner.EditAsync(request, cancellationToken));
        public Task<ScheduledAnswer> CancelAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) => RunAsync(request.ClientOpId, () => inner.CancelAsync(request, cancellationToken));
        public Task<ScheduledAnswer> SendNowAsync(ScheduledCommandParams request, CancellationToken cancellationToken = default) => RunAsync(request.ClientOpId, () => inner.SendNowAsync(request, cancellationToken));
        public Task<Done> DismissAsync(RefusedDismissParams request, CancellationToken cancellationToken = default) => inner.DismissAsync(request, cancellationToken);
    }

    private static async Task LostAnswerAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        LosesAnswers? lossy = null;
        using var device = new Device(host, commands: proxy => lossy = new LosesAnswers(proxy));
        await device.ReadyAsync();
        // A Send now whose answer was lost on its way back: the server's journal says it was done, so it was; nothing
        // asks again, and the one message goes once.
        var item = await device.Sends.ScheduleAsync(Chat, Words, Start.AddHours(1));
        await Until(() => device.Sends.Find(item.Id) is not null, "the row");
        lossy!.Lose = true;
        var asked = lossy.Asked;
        Check(await device.Sends.CancelAsync(item.Id), "a cancel the journal says was done was reported as not done");
        Check(lossy.Asked == asked + 1 && (await host.RowsAsync()).Length == 0, "the cancel was asked more than once, or not done");
        Check(host.Journal.Count == 2 && host.Lines.Count("protocol journal repeat") == 0, "a lost answer was asked again");
        // An answer lost for a request the server never received: the journal knows nothing of it, so the outcome is
        // unknown, and the replica, which the server's events keep, says what is true. Nothing is asked again by
        // itself; a later press is a new command against the row as it is drawn then.
        var second = await device.Sends.ScheduleAsync(Chat, "second synthetic words", Start.AddHours(2));
        await Until(() => device.Sends.Find(second.Id) is not null, "the second row");
        lossy.Reach = false;
        asked = lossy.Asked;
        var unknown = await Assert.ThrowsAsync<IOException>(() => device.Sends.CancelAsync(second.Id));
        Check(unknown.Message == ScheduledServerLink.UnknownSentence && lossy.Asked == asked + 1);
        Check((await host.RowsAsync()).Single().Id == second.Id && device.Sends.Find(second.Id) is not null, "an unknown outcome changed the row");
        lossy.Lose = false;
        Check(await device.Sends.CancelAsync(second.Id) && lossy.Asked == asked + 2 && (await host.RowsAsync()).Length == 0, "the next press was not a command of its own");
        // A create whose answer was lost: found by the journal, once; or unknown, and nothing is kept.
        lossy.Lose = true; lossy.Reach = true;
        var kept = await device.Sends.ScheduleAsync(Chat, Words, Start.AddHours(3));
        Check(kept.Id.StartsWith(ServerScheduledSends.IdPrefix, StringComparison.Ordinal) && (await host.RowsAsync()).Length == 1);
        lossy.Reach = false;
        // Or the journal cannot say: the words are not kept in the box (a second press would make a second message) but
        // in a stand-in row under the id the server would have made.
        var stand = await device.Sends.ScheduleAsync(Chat, "third synthetic words", Start.AddHours(4));
        Check(stand.Id.StartsWith(ServerScheduledSends.IdPrefix, StringComparison.Ordinal) && (await host.RowsAsync()).Length == 1 && device.Sends.All.Count == 2,
            "a create that may not have reached the host was lost or made a message");
        Check(host.Provider.Sends == 0 && device.Sender.Sends == 0);
        NoWords(host, device);
        Console.WriteLine("PASS Scheduled sends: an answer lost on its way back is settled from the host's journal and never asked again; where the journal knows nothing the outcome is unknown, the replica says what is true and the next press is a new command");
    }

    // ---- The window and the retry ----

    private static async Task WindowAndRetryAsync()
    {
        using var host = new Host();
        await host.Scheduled!.StartAsync();
        host.Provider.Connected = false;
        using var device = new Device(host);
        await device.ReadyAsync();
        var item = await device.Sends.ScheduleAsync(Chat, Words, Start.AddMinutes(2));
        // The provider is away at the time: the server waits and tries again within the window, never twice for one
        // attempt.
        await host.MoveAsync(TimeSpan.FromMinutes(2));
        await host.MoveAsync(ScheduledSendEngine.RetryInterval);
        Check(host.Provider.Sends == 0 && (await host.RowAsync(item.Id)).Item.State == ScheduledSendState.Waiting);
        host.Provider.Connected = true;
        await host.MoveAsync(ScheduledSendEngine.RetryInterval);
        await Until(() => host.Provider.Sends == 1, "the send once the service is back");
        await UntilAsync(async () => (await host.RowsAsync()).Length == 0, "the row to go");
        await host.MoveAsync(TimeSpan.FromHours(1));
        Check(host.Provider.Sends == 1 && device.Sender.Sends == 0);
        // The window closes on an unreachable service: held as not sent, with Send now, which the client can press and
        // the server carries out once.
        host.Provider.Connected = false;
        var late = await device.Sends.ScheduleAsync(Chat, "synthetic late words", host.Clock.GetUtcNow().AddMinutes(1));
        await host.MoveAsync(TimeSpan.FromMinutes(1));
        for (var pass = 0; pass < 50; pass++) await host.MoveAsync(ScheduledSendEngine.RetryInterval);
        await Until(() => device.Sends.Find(late.Id) is { State: ScheduledSendState.NotSent, Reason: ScheduledSendReason.Offline }, "the message to be held as not sent");
        host.Provider.Connected = true;
        Check(await device.Sends.SendNowAsync(late.Id));
        await Until(() => host.Provider.Sends == 2, "Send now to send it");
        await Until(() => device.Sends.Find(late.Id) is null, "the row to go");
        await host.MoveAsync(TimeSpan.FromHours(1));
        Check(host.Provider.Sends == 2 && device.Sender.Sends == 0);
        NoWords(host, device);
        Console.WriteLine("PASS Scheduled sends: the host waits for an unreachable service within the window and sends once when it returns; past the window the message is held and Send now from a client sends it once");
    }

    // ---- In-process and loopback ----

    private static async Task InProcessUnchangedAsync()
    {
        // No link, no attempt number: the in-process schedule writes no Attempt field (an Attempt of 0 is not written),
        // so its rows are the ones a PC before protocol 9 reads, and its custody is its own.
        var state = new MemoryState();
        var clock = new ManualClock(Start);
        var sender = new LocalSender();
        using var outbox = new Outbox(sender, []);
        using var scheduled = new ScheduledSends(outbox, sender, sender, new PrivateState(state, new Tokens(LocalKey)), null, clock);
        await scheduled.StartAsync();
        var item = await scheduled.ScheduleAsync(Chat, Words, Start.AddMinutes(5));
        Check(item.Id.StartsWith("local:scheduled:", StringComparison.Ordinal) && item.Attempt == 0);
        var stored = state.Texts.Single();
        Check(!stored.Contains("Attempt", StringComparison.Ordinal) && stored.Contains(Words, StringComparison.Ordinal), "the in-process row carries a field it never had");
        clock.Advance(TimeSpan.FromMinutes(5));
        await scheduled.Idle;
        Check(sender.Sends == 1 && !state.Texts.Any(text => text.Contains("Attempt", StringComparison.Ordinal)));
        Check(await ScheduledSendCustody.Local.IsLocalAsync());
        // The row of a message is the bytes of its record, with no field a PC before protocol 9 did not write.
        var plain = new ScheduledSend("local:scheduled:x", Chat, Words, Start, Start);
        Check(JsonSerializer.Serialize(plain) == JsonSerializer.Serialize(plain with { Attempt = 0 }) && !JsonSerializer.Serialize(plain).Contains("Attempt", StringComparison.Ordinal)
            && JsonSerializer.Serialize(plain with { Attempt = 2 }).Contains("\"Attempt\":2", StringComparison.Ordinal));
        Console.WriteLine("PASS Scheduled sends: the in-process schedule keeps its rows without an attempt field, fires its own and has no link to a server");
    }

    // ---- Who is given the schedule ----

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static string Clean(string path) => Regex.Replace(File.ReadAllText(Path.Combine(RepositoryRoot(), path.Replace('/', Path.DirectorySeparatorChar))), "//[^\\r\\n]*", "");

    private static void Composition()
    {
        // Only the two servers give their host a schedule; the app hosts nothing, and the sample's schedule fires
        // nothing to a server.
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(RepositoryRoot(), file).Replace('\\', '/');
            if (Clean(name).Contains("new ServerScheduled(", StringComparison.Ordinal))
                Check(name is "src/MessageLink.Server/Composition/ServerComposition.cs", name + " gives a host a schedule");
        }
        // Both servers' servers are given one: asked of the composed servers (ServerCompositionChecks). A server fires
        // only with the shared state its rows are in and the identity they are filed under, says so in its state, and
        // serves the commands.
        var host = Clean("src/MessageLink.Server/ProtocolServer.cs");
        Check(host.Contains("options.Scheduled is { } scheduledOptions && options.SharedState is { } rowsStore && identity is { } scheduledIdentity", StringComparison.Ordinal)
            && host.Contains("FiresScheduled: scheduled is not null", StringComparison.Ordinal) && host.Contains("Scheduled: scheduled,", StringComparison.Ordinal));
        // Send later's client half is made in one place: the composed client's, which the window, the rigs and the
        // layout probe all take theirs from, so the window's wiring is the one the scheduled and interrupted suites
        // run.
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(RepositoryRoot(), file).Replace('\\', '/');
            var text = Clean(name);
            if (name is not "src/MessageLink.Client/SendLater.cs" && (text.Contains("new ScheduledSends(", StringComparison.Ordinal) || text.Contains("new InterruptedSends(", StringComparison.Ordinal)))
                Check(false, name + " makes Send later's parts by hand");
        }
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(RepositoryRoot(), file).Replace('\\', '/');
            if (name is not ("src/MessageLink.Client/ComposedClient.cs") && Clean(name).Contains("new ScheduledServerLink(", StringComparison.Ordinal))
                Check(false, name + " makes a link to a server's schedule");
        }
        // The server keeps nothing of its own outside the shared state: on the Windows server the server's private
        // state is the root's state.db, whose rows are the in-process app's.
        Check(!Clean("src/MessageLink.Server/ServerScheduledSends.cs").Contains("PrivateState", StringComparison.Ordinal), "the host's schedule reads or writes a private state");
        // The engine's custody in a client of a server is the module's settled value, never a second reading of the
        // link.
        var module = Clean("src/MessageLink.Presentation/Services/ScheduledSends.cs");
        Check(module.Contains("hostLink is null ? ScheduledSendCustody.Local : new SettledCustody(this)", StringComparison.Ordinal)
            && module.Split("ServerFiresAsync(").Length == 2 && module.Contains("hostLink.ServerChanged += ServerChanged;", StringComparison.Ordinal));
        Console.WriteLine("PASS Scheduled sends: only the two servers are given a schedule, a host states it fires, and only a client of a server registers the link that makes the window's engine yield to it");
    }

    // Exceptions asserted without a test framework.
    private static class Assert
    {
        public static async Task<TException> ThrowsAsync<TException>(Func<Task> action) where TException : Exception
        {
            try { await action(); }
            catch (TException expected) { return expected; }
            catch (Exception other) { throw new Exception($"Expected {typeof(TException).Name} but got {other.GetType().Name}: {other.Message}"); }
            throw new Exception($"Expected {typeof(TException).Name} but nothing was thrown");
        }
    }
}
