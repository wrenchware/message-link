using System.Security.Cryptography;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// What many suites share: a protector that seals nothing real, a PC of synthetic stores in a scratch folder, and the
// repository's root for the checks that read its source. Nothing here touches a provider, an account or real data.
internal static class TestKit
{
    internal const string LocalKey = "google-direct:EXPORT-SYNTHETIC-KEY";
    internal static readonly string Profile = NotificationIdentity.ProfileOf(LocalKey)!;
    internal static readonly DateTimeOffset Now = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

    internal sealed class XorProtector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).Prepend((byte)0xEE).ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) =>
            value is not [0xEE, ..] ? throw new CryptographicException("Not sealed here.") : Task.FromResult(value[1..].Select(b => (byte)(b ^ 0x5A)).ToArray());
    }

    // Seals as `inner` does, running Hold on what it has just unsealed before handing it back: a check's moment inside
    // a read of something saved.
    internal sealed class HoldingProtector(IStateProtector inner) : IStateProtector
    {
        public Func<byte[], Task>? Hold { get; set; }
        public Task<byte[]> ProtectAsync(byte[] value) => inner.ProtectAsync(value);
        public async Task<byte[]> UnprotectAsync(byte[] value)
        {
            var plain = await inner.UnprotectAsync(value);
            if (Hold is { } hold) await hold(plain);
            return plain;
        }
    }

    // A state.db stand-in that remembers every write.
    internal sealed class Rows : IPrivateStateStore
    {
        public readonly SortedDictionary<string, byte[]> Held = new(StringComparer.Ordinal);
        public int Writes;
        public HashSet<string> Unreadable { get; } = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) =>
            Unreadable.Contains(key) ? throw new CryptographicException("Not sealed here.") : Task.FromResult(Held.GetValueOrDefault(key));
        public HashSet<string> FailWrites { get; } = [];
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { if (FailWrites.Contains(key)) throw new IOException("synthetic"); Writes++; Held[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { if (FailWrites.Contains(key)) throw new IOException("synthetic"); Writes++; Held.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. Held.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]);
    }

    // A PC's data folder in %TEMP%, with a state.db stand-in, removed when the check is done.
    internal sealed class Pc : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-pc-" + Guid.NewGuid().ToString("N"));
        public Rows State { get; } = new();
        public XorProtector Protector { get; } = new();
        public Pc() => Directory.CreateDirectory(Root);
        public PrivateState Typed => new(State, new Fixed(LocalKey));
        public void Dispose() { try { Directory.Delete(Root, true); } catch (IOException) { } }
    }

    internal sealed class Fixed(string? key) : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(key);
    }

    // Every service's real backend over a scratch folder, none of them started: no helper, session, account or network
    // is reached. For the lookup's checks (ConversationOwners), whose answers are each backend's own before it has
    // connected.
    internal sealed class IdleBackends : IAsyncDisposable
    {
        private sealed class Present : IAppPresence
        {
            bool IAppPresence.Present => true;
            public event Action<bool>? Changed { add { } remove { } }
        }

        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-idle-" + Guid.NewGuid().ToString("N"));
        public MessageLink.App.Services.GoogleMessages.GoogleMessagesBackend Google { get; }
        public MessageLink.App.Services.GoogleMessages.GoogleMediaBackend GoogleMedia { get; }
        public MessageLink.App.Services.Messenger.MessengerBackend Messenger { get; }
        public MessageLink.App.Services.GoogleVoice.GoogleVoiceAccounts VoiceAccounts { get; }
        public MessageLink.App.Services.GoogleVoice.GoogleVoiceBackend Voice { get; }
        public MessageLink.App.Services.Instagram.InstagramBackend Instagram { get; }

        public IdleBackends()
        {
            Directory.CreateDirectory(Root);
            var protector = new XorProtector();
            var slot = new MessageLink.App.Services.ProviderAccountSlot(null, Root);
            Google = new(null!, null!, null!, protector, slot);
            GoogleMedia = new(Google, new Fixed(null), new MessageLink.Storage.MediaDiskCache(Path.Combine(Root, "media"), protector));
            Messenger = new(protector, slot);
            VoiceAccounts = new(null!, protector);
            Voice = new(VoiceAccounts, null!);
            Instagram = new(protector, new Present(), new MessageLink.Storage.InstagramSessionStore(Path.Combine(Root, "Instagram"), protector), slot);
        }

        /// <summary>The lookup over these backends, with Hermes when one is given; log takes its refusal
        /// lines.</summary>
        public MessageLink.App.Services.ConversationOwners Owners(MessageLink.App.Services.Hermes.HermesBackend? hermes = null, Action<string>? log = null) =>
            new(Google, GoogleMedia, Messenger, Voice, Instagram, hermes, log ?? (_ => { }));

        public async ValueTask DisposeAsync()
        {
            Google.Dispose();
            await Messenger.DisposeAsync();
            await Instagram.DisposeAsync();
            await VoiceAccounts.DisposeAsync();
            try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal static string AppSourceRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "MessageLink.slnx"))) return directory.FullName;
        throw new InvalidOperationException("The repository root was not found.");
    }
}
