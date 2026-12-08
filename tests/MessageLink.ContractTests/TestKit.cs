using System.Security.Cryptography;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// What many suites share: a PC of synthetic stores in a scratch folder, and every service's backend left idle. The
// fakes of each port are in Fakes/. Nothing here touches a provider, an account or real data.
internal static class TestKit
{
    internal const string LocalKey = "google-direct:EXPORT-SYNTHETIC-KEY";
    internal static readonly string Profile = NotificationIdentity.ProfileOf(LocalKey)!;
    internal static readonly DateTimeOffset Now = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

    // A PC's data folder in %TEMP%, with a state.db stand-in, removed when the check is done.
    internal sealed class Pc : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-pc-" + Guid.NewGuid().ToString("N"));
        public MemoryState State { get; } = new();
        public XorProtector Protector { get; } = new();
        public Pc() => Directory.CreateDirectory(Root);
        public PrivateState Typed => new(State, new FakeTokens(LocalKey));
        public void Dispose() { try { Directory.Delete(Root, true); } catch (IOException) { } }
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
            GoogleMedia = new(Google, new FakeTokens(null), new MessageLink.Storage.MediaDiskCache(Path.Combine(Root, "media"), protector));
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
}
