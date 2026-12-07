using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using MessageLink.Server.Linux;
using static RemoteSignInChecks;

// Helpers shared by suites that run a dispatcher over a loopback pair: a tap on what the host sent, a journal store
// that keeps every write, a wire with peers, and a search of a folder for strings that must never be written to it.
[NotASuite("Helpers for suites that run a dispatcher over a loopback pair.")]
internal static class RemoteSignInProtocolChecks
{
    internal sealed class SendTap(IFrameChannel inner) : IFrameChannel
    {
        private readonly List<string> sent = [];
        public ChannelReader<string> Incoming => inner.Incoming;
        public ValueTask SendAsync(string frame, CancellationToken cancellationToken = default)
        {
            lock (sent) sent.Add(frame);
            return inner.SendAsync(frame, cancellationToken);
        }
        public void Close() => inner.Close();
        public string[] Sent { get { lock (sent) return [.. sent]; } }
    }

    internal sealed class CapturingStore : IOperationJournalStore
    {
        public byte[]? Last;
        private readonly List<byte[]> writes = [];
        public Task<byte[]?> ReadAsync() => Task.FromResult(Last);
        public Task WriteAsync(byte[] value) { Last = value; lock (writes) writes.Add(value); return Task.CompletedTask; }
        // Every blob the journal ever wrote, not only the last: an earlier write holds what a later one has pruned or
        // rewritten.
        public string Everything { get { lock (writes) return string.Join("\n", writes.Select(Encoding.UTF8.GetString)); } }
    }

    internal sealed class Peer : IDisposable
    {
        public SendTap Server { get; }
        public ProtocolDispatcher Dispatcher { get; }
        public ProtocolClient Client { get; }
        public ServerStateCache Cache { get; } = new();
        public GoogleMessagesAccountProxy Proxy { get; }
        public GoogleVoiceAccountsProxy VoiceProxy { get; }
        public ProtocolCallStats ClientStats { get; }

        public Peer(Wire wire, int highest)
        {
            // A bare dispatcher over the sign-in fakes: the sign-in methods are checked alone.
            var (clientEnd, serverEnd) = ProtocolRig.CreatePair();
            Server = new SendTap(serverEnd);
            Dispatcher = new ProtocolDispatcher(Server, wire.Services, "0.0.0-test", wire.Served, wire.Write, wire.Journal) { HighestProtocol = highest };
            Dispatcher.Start();
            ClientStats = new ProtocolCallStats("protocol calls", wire.Write);
            Client = new ProtocolClient(clientEnd, "0.0.0-test", stats: ClientStats, log: wire.Write, cache: Cache);
            Proxy = new GoogleMessagesAccountProxy(Client, Cache);
            VoiceProxy = new GoogleVoiceAccountsProxy(Client, Cache);
            Cache.Apply(new ServerState([], new MessengerAccountState(false, false, false, MessengerEncryption.Off), new InstagramAccountState(false, false, null, null),
                new GoogleMessagesAccountState(false, false, false, false, null, null, false), [], [], new ServerLimits(true, 1000, 100, 20, 10),
                new TypingState(false, false), new AccountRevisions()));
        }

        public async Task<Peer> ReadyAsync()
        {
            await Within(Client.CallAsync<Done>(ProtocolMethods.EventsUnsubscribe));
            return this;
        }

        public string[] ServerFrames(string kind) => [.. Server.Sent.Where(frame => frame.Contains($"\"kind\":\"{kind}\"", StringComparison.Ordinal))];
        public void Dispose() => Client.Close();
    }

    internal sealed class Wire : IDisposable
    {
        private readonly List<Peer> peers = [];
        public List<string> Lines { get; } = [];
        public EventLog Log { get; } = new(new ProtocolStateChecks.Source());
        public CapturingStore Store { get; } = new();
        public OperationJournal Journal { get; }
        public ProtocolCallStats Served { get; }
        public ProtocolServices Services { get; }
        public int SignedInTold;

        /// <summary>The Google Voice sign-in port this host was given (protocol 15), or null.</summary>
        public IRemoteSignInHost? VoiceHost { get; }

        public Wire(IRemoteSignInHost? host, IRemoteSignInHost? voice = null, IGoogleVoiceAccounts? voiceAccounts = null)
        {
            VoiceHost = voice;
            Journal = new OperationJournal(log: Write, store: Store);
            Served = new ProtocolCallStats("protocol served", Write);
            Services = new ProtocolServices(Events: Log, RemoteSignIn: host, VoiceRemoteSignIn: voice, VoiceAccounts: voiceAccounts, GoogleSignedIn: () => Interlocked.Increment(ref SignedInTold));
        }

        public void Write(string line) { lock (Lines) Lines.Add(line); }
        public string[] AllLines { get { lock (Lines) return [.. Lines]; } }
        public Peer Connect(int highest = ProtocolVersion.Current) { var peer = new Peer(this, highest); lock (peers) peers.Add(peer); return peer; }
        public void Dispose() { lock (peers) foreach (var peer in peers) peer.Dispose(); Log.Dispose(); }
    }


    internal static List<string> FilesHolding(string root, string[] secrets)
    {
        var found = new List<string>();
        var needles = secrets.Select(secret => Encoding.UTF8.GetBytes(secret)).Concat(secrets.Select(secret => Encoding.Unicode.GetBytes(secret))).ToArray();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            byte[] bytes;
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
            }
            catch (IOException) { continue; }
            if (needles.Any(needle => bytes.AsSpan().IndexOf(needle) >= 0)) found.Add(Path.GetRelativePath(root, file));
        }
        return found;
    }

}
