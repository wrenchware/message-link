using System.Reflection;
using MessageLink.App.Services;
using Microsoft.Data.Sqlite;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Server;
using MessageLink.Storage;

/// <summary>What a check gives the harness's server; everything else is the server's own.</summary>
internal sealed record HarnessServerOptions
{
    /// <summary>The provider behind the server's conversations: each port of <see cref="ServerConversations"/> it
    /// implements is its, and every other refuses. Null: no conversations, and every send refused.</summary>
    public object? Provider { get; init; }
    /// <summary>What the server serves besides its own parts (accounts, contacts, media, snoozes): the ports
    /// <see cref="ProtocolServer.Compose"/> fills are replaced, as on every server.</summary>
    public ProtocolServices Ports { get; init; } = new();
    /// <summary>Every provider's events as one feed; none arrive by default.</summary>
    public IRealtimeFeed? Feed { get; init; }
    /// <summary>The key the server is paired as, in its identity and its state, unless a check gives those.</summary>
    public string LocalKey { get; init; } = SharedRig.LocalKey;
    /// <summary>The accounts' identities, read live; paired as <see cref="LocalKey"/> by default.</summary>
    public IServerIdentity? Identity { get; init; }
    /// <summary>The clock of the shared state, the journal, the schedule and the incoming unarchive.</summary>
    public TimeProvider? Clock { get; init; }
    /// <summary>The state the server pushes, made from the parts Compose assembled (the identity with the space
    /// attached), as each server makes its own, and read each time it is built; <see cref="HarnessServer.StateFor"/> its
    /// key by default.</summary>
    public Func<ServerParts, Func<ServerState>>? State { get; init; }
    /// <summary>How often the server looks at its state again unprompted; the publisher's own few seconds by default.
    /// A check that counts the states it caused sets it far away.</summary>
    public TimeSpan? StateInterval { get; init; }
    /// <summary>Where the incoming unarchive keeps its watermarks; a store in the server's folder by default.</summary>
    public IPrivateStateStore? UnarchiveRows { get; init; }
    public long ScheduledFilesCapacity { get; init; } = ScheduledFileStore.DefaultCapacity;
    /// <summary>What seals the server's stores; none by default, so a check can read them.</summary>
    public IStateProtector? Protector { get; init; }
    /// <summary>Where the journal keeps itself across a restart; in memory by default.</summary>
    public IOperationJournalStore? JournalStore { get; init; }
    public Action<string>? Log { get; init; }
    /// <summary>What counts the calls every connection serves, as a server's <c>protocol served</c> lines do.</summary>
    public ProtocolCallStats? Served { get; init; }
}

/// <summary>
/// The harness's one server: the parts every server keeps, assembled by <see cref="ProtocolServer.Compose"/> as the two
/// servers and the sample assemble theirs, over a scratch folder and the check's own provider, ports, feed, identity and
/// clock. Each connection is a dispatcher over the server's services and journal on <see cref="ProtocolRig"/>'s wire, so
/// a suite that runs over a pipe or TCP+TLS reaches it through that transport. It outlives its connections, and a
/// restart is another server over the same files, as a process that started again.
/// </summary>
internal sealed class HarnessServer : IDisposable
{
    public const string Version = "0.0.0-test";

    private readonly HarnessServerOptions options;
    private readonly List<IFrameChannel> open = [];
    private readonly IOperationJournalStore journal;
    private readonly IPrivateStateStore unarchiveRows;
    private readonly IStateProtector protector;
    private int stores;
    private string storeFolder;

    public HarnessServer(HarnessServerOptions? options = null)
    {
        this.options = options ?? new();
        Directory.CreateDirectory(Folder);
        storeFolder = Path.Combine(Folder, "Server");
        journal = this.options.JournalStore ?? new MemoryJournalStore();
        protector = this.options.Protector ?? new ProtocolTransportChecks.ClientProtector();
        unarchiveRows = this.options.UnarchiveRows ?? new SqlitePrivateStateStore(Path.Combine(Folder, "unarchive.db"), protector);
        Server = Compose();
    }

    /// <summary>Its files, deleted with it.</summary>
    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "messages-server-" + Guid.NewGuid().ToString("N"));
    public ProtocolServer Server { get; private set; }
    /// <summary>The shared state of the server now running.</summary>
    public SharedStateStore Store { get; private set; } = null!;
    public string StorePath => Path.Combine(storeFolder, SharedStateStore.FileName);
    public EventLog Log => Server.EventLog;
    public OperationJournal Journal => Server.Journal;
    /// <summary>The scheduled sends' files of the server now running.</summary>
    public ScheduledFileStore ScheduledFiles { get; private set; } = null!;
    /// <summary>The highest protocol a connection made from now on speaks.</summary>
    public int Highest { get; set; } = ProtocolVersion.Current;
    /// <summary>What a connection made from now on is served instead of the server's own services: a check standing
    /// between, or a server from before a port.</summary>
    public Func<ProtocolServices, ProtocolServices>? Serve { get; set; }
    /// <summary>Nothing is listening: a connection is refused.</summary>
    public volatile bool Down;

    /// <summary>Raised under the store's gate for each commit of the server now running.</summary>
    public event Action<SharedChange>? Committed;

    public Task<IFrameChannel> Connect(CancellationToken cancellationToken)
    {
        if (Down) return Task.FromException<IFrameChannel>(new IOException("Nothing is listening."));
        var (client, server) = ProtocolRig.CreatePair();
        var running = Server;
        var services = Serve?.Invoke(running.Services) ?? running.Services;
        _ = new ProtocolDispatcher(server, services, Version, options.Served, options.Log, running.Journal) { HighestProtocol = Highest }.Start();
        lock (open)
        {
            // Taken down, or restarted, while this one was being made: it ends with the rest, rather than outliving the
            // Sever that missed it on a server that is gone.
            if (Down || !ReferenceEquals(running, Server))
            {
                client.Close();
                return Task.FromException<IFrameChannel>(new IOException("Nothing is listening."));
            }
            open.Add(client);
        }
        return Task.FromResult(client);
    }

    /// <summary>Every connection ends under its client, as a server that stopped or a network that dropped.</summary>
    public void Sever()
    {
        lock (open)
        {
            foreach (var channel in open) channel.Close();
            open.Clear();
        }
    }

    /// <summary>
    /// The process stopped and started again: its connections end, nothing it was doing is finished, and another server
    /// starts over the same files, journal and watermarks, with a new event log, so a client's feed cannot resume.
    /// <paramref name="freshStore"/>: its shared state (and the space key beside it) made anew, another epoch.
    /// <paramref name="whileDown"/>: what happens between the two, as time passing while it was down.
    /// Connections are refused until the new server stands.
    /// </summary>
    public void Restart(bool freshStore = false, Action? whileDown = null)
    {
        var wasDown = Down;
        Down = true;
        try
        {
            Sever();
            Server.Dispose();
            if (freshStore) storeFolder = Path.Combine(Folder, "Server-" + Interlocked.Increment(ref stores));
            whileDown?.Invoke();
            Server = Compose();
        }
        finally { Down = wasDown; }
    }

    private ProtocolServer Compose()
    {
        var log = options.Log ?? (_ => { });
        var clock = options.Clock;
        Directory.CreateDirectory(storeFolder);
        var store = new SharedStateStore(Path.Combine(storeFolder, SharedStateStore.FileName), protector, log, clock);
        store.Committed += (_, change) => Committed?.Invoke(change);
        Store = store;
        var provider = options.Provider;
        var conversations = new ServerConversations(Port<IChatReader>(provider) ?? new SharedRig.Chats([]), Port<IMessageSender>(provider) ?? Refusing<IMessageSender>(),
            Port<IMessagePeek>(provider), Port<IHistoryWindowReader>(provider), Port<IMessageActions>(provider) ?? Refusing<IMessageActions>(),
            Port<IMessageMutations>(provider) ?? Refusing<IMessageMutations>(), Port<IHistoryFacts>(provider) ?? Plain.Instance,
            Port<IChatSettingsBackend>(provider) ?? Refusing<IChatSettingsBackend>(), Port<IAttachmentBackend>(provider) ?? Refusing<IAttachmentBackend>(),
            Port<IAttachmentBatchBackend>(provider) ?? Refusing<IAttachmentBatchBackend>(), Port<IFirstMessageStarter>(provider) ?? Refusing<IFirstMessageStarter>(),
            Port<ITypingService>(provider) ?? Plain.Instance);
        var state = options.State ?? (_ => () => StateFor(options.LocalKey));
        ScheduledFiles = new ScheduledFileStore(Path.Combine(Folder, "scheduled-files.db"), protector, options.ScheduledFilesCapacity);
        return ProtocolServer.Compose(new ServerCoreOptions(conversations, options.Ports, options.Feed ?? new SharedRig.Idle(), options.Identity ?? new Paired(options.LocalKey),
            store, new HistoryDatabase(Path.Combine(Folder, "history.db"), protector), journal, new ServerUnarchive(new PrivateState(unarchiveRows, () => store.ProfileAsync()), clock),
            new ServerScheduled(clock, ScheduledFiles),
            new SqlitePrivateStateStore(Path.Combine(Folder, "sync.db"), protector), Path.Combine(Folder, "uploads"),
            new SavedPhotos(new SavedPhotoStore(Path.Combine(Folder, "saved-photos.db"), protector), () => options.Ports.Media, log), Hermes: null,
            state, Version, log)
        { Clock = clock, StateInterval = options.StateInterval });
    }

    /// <summary>A server paired as <paramref name="localKey"/> that unarchives and fires scheduled sends, with no account
    /// connected.</summary>
    public static ServerState StateFor(string localKey) => new([], new(false, false, false, MessengerEncryption.Unknown), new(false, false, null, null),
        new(false, false, false, false, null, null, false), [], [], new ServerLimits(UnarchivesChats: true, FiresScheduled: true), new TypingState(),
        new AccountRevisions(), new ServerIdentity(true, localKey, []));

    private static T? Port<T>(object? provider) where T : class => provider as T;

    // A port the check's provider does not have: every call refused, as a provider that cannot do it.
    private static T Refusing<T>() where T : class => DispatchProxy.Create<T, RefusingProxy>();

    public class RefusingProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var refusal = new NotSupportedException($"The harness's provider has no {method?.DeclaringType?.Name}.{method?.Name}.");
            var returns = method?.ReturnType;
            if (returns == typeof(Task)) return Task.FromException(refusal);
            if (returns is { IsGenericType: true } && returns.GetGenericTypeDefinition() == typeof(Task<>))
                return typeof(Task).GetMethod(nameof(Task.FromException), 1, [typeof(Exception)])!.MakeGenericMethod(returns.GetGenericArguments()[0]).Invoke(null, [refusal]);
            // A question that is no call (may this be saved, sent as an album): no.
            return returns is { IsValueType: true } && returns != typeof(void) ? Activator.CreateInstance(returns) : null;
        }
    }

    // A provider that says nothing of itself (HistoryFacts.Plain) and shows nobody typing.
    private sealed class Plain : IHistoryFacts, ITypingService
    {
        public static readonly Plain Instance = new();
        public HistoryFacts FactsOf(string chatId) => HistoryFacts.Plain;
        public bool TryTakeUnaskedRead(string chatId) => true;
        public bool CanReceive => false;
        public bool CanSend => false;
        public async IAsyncEnumerable<TypingUpdate> WatchAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            yield break;
        }
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    // The server's own identity: paired, as the key given, with no account's scope.
    private sealed class Paired(string key) : IServerIdentity
    {
        public bool GooglePaired => true;
        public Task<ServerIdentity> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ServerIdentity(true, key, []));
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public event EventHandler? Changed { add { } remove { } }
    }

    // The journal's file, kept in memory across restarts.
    private sealed class MemoryJournalStore : IOperationJournalStore
    {
        private byte[]? blob;
        public Task<byte[]?> ReadAsync() => Task.FromResult(Volatile.Read(ref blob));
        public Task WriteAsync(byte[] value)
        {
            Volatile.Write(ref blob, value.ToArray());
            return Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        Down = true;
        Sever();
        Server.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(Folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
