using System.Text.Json;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Messenger;
using MessageLink.App.Services.Instagram;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

namespace MessageLink.App.Services;

// Every Google Messages, Messenger and Instagram account the server has, each made and run by its kind (AccountKind),
// and the kinds themselves, Google Voice's among them. The first account of each kind is an entry like any other, in the
// original slot (ProviderAccountSlot.Legacy) at the original paths, and is never saved in the registry: it exists
// whether or not it has a session. Added slots are never reused, including after removal: a draft, scheduled send or
// cached conversation naming a removed slot must stay unavailable forever.
internal sealed partial class ProviderAccounts(IStateProtector protector, IAppPresence presence, IGoogleBrowser browser,
    IPrivateStateStore privateStore, MediaDiskCache mediaCache, GoogleMessagesBackend google, GoogleMediaBackend googleMedia,
    GoogleSignInKeeper keeper, MessengerBackend messenger, InstagramBackend instagram, GoogleVoiceAccounts voice, string? dataRoot = null) : IAsyncDisposable, IDisposable
{
    internal sealed record Registration(string Key, string Service, string? Identity = null, bool Removed = false, bool Pending = false);

    /// <summary>One account, made by its <see cref="Kind"/>; a removed one keeps only its registration, which fences its
    /// slot.</summary>
    internal record Account(Registration Registration, ProviderAccountSlot Slot, SlotAccountKind Kind)
    {
        internal CancellationTokenSource Lifetime { get; } = new();
        /// <summary>The account's lifecycle lock: its restore, sign-in, helper restart and removal wait for one
        /// another, so it is never logged in while it is removed. Not reentrant.</summary>
        internal SemaphoreSlim Lifecycle { get; } = new(1, 1);
        internal ServiceTag Service => Kind.Tag;
        internal ConnectionScope Scope => new(Service, Slot.Key);
        /// <summary>What the account's kind made for it (its backend); for its kind's own code.</summary>
        internal T Own<T>() where T : class => ((Account<T>)this).Backend;
        /// <summary>Whether its kind made a backend for it: false for a removed account.</summary>
        internal virtual bool Made => false;
    }

    /// <summary>A live account and what its kind made for it.</summary>
    internal sealed record Account<T>(Registration Registration, ProviderAccountSlot Slot, SlotAccountKind Kind, T Backend)
        : Account(Registration, Slot, Kind) where T : class
    {
        internal override bool Made => true;
    }

    // The word the server page and the search cursor already name the first account by.
    internal const string FirstKey = "legacy";
    private readonly SlotAccountKind[] slotKinds =
    [
        new GoogleMessagesKind(protector, browser, privateStore, mediaCache, google, googleMedia, keeper),
        new MessengerKind(protector, messenger),
        new InstagramKind(protector, presence, instagram),
    ];
    private readonly GoogleVoiceKind voiceKind = new(voice);
    private readonly SemaphoreSlim gate = new(1);
    private Account[] accounts = [];
    private bool loaded;
    // When an account joins or leaves the set, or one of them changes what it shows.
    internal event Action? Changed;

    /// <summary>Every account kind, in the order services are shown: Google Messages, Messenger, Instagram, Google
    /// Voice.</summary>
    internal IReadOnlyList<AccountKind> Kinds => [.. slotKinds, voiceKind];
    internal IReadOnlyList<SlotAccountKind> SlotKinds => slotKinds;
    internal bool RequiresAccountProtocol => Volatile.Read(ref accounts).Any(a => !a.Registration.Pending);
    internal IReadOnlyList<Account> Available => Volatile.Read(ref accounts).Where(a => !a.Registration.Removed).ToArray();
    internal IReadOnlyList<Account> Added => Available.Where(a => !a.Registration.Pending).ToArray();
    /// <summary>Every live account: each kind's first, then each added one that finished signing in.</summary>
    internal IReadOnlyList<Account> Live => [.. slotKinds.Select(kind => kind.First), .. Added];
    private string Root => dataRoot ?? AppPaths.DataRoot;
    private string RegistryPath => Path.Combine(Root, "ProviderAccounts", "registry.protected");

    internal async Task LoadAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            if (loaded) return;
            Registration[] rows = [];
            if (File.Exists(RegistryPath))
            {
                var plain = await protector.UnprotectAsync(await File.ReadAllBytesAsync(RegistryPath, token));
                try { rows = JsonSerializer.Deserialize<Registration[]>(plain) ?? throw new InvalidDataException("Invalid account registry."); }
                finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain); }
            }
            if (rows.Length > 256 || rows.Any(row => !AccountNamespace.ValidKey(row.Key) || KindOf(row.Service) is null || row.Identity is { } id && (id.Length != 64 || !id.All(char.IsAsciiHexDigitLower))) || rows.Select(r => r.Key).Distinct().Count() != rows.Length)
                throw new InvalidDataException("Invalid account registry.");
            // Recover a saved session even if the process ended before publishing it. An abandoned attempt has never
            // reached a client.
            var recovered = rows.Where(r => !r.Pending || SessionSaved(r)).Select(r => r with { Pending = false }).ToArray();
            accounts = recovered.Select(Make).ToArray();
            if (!rows.SequenceEqual(recovered)) await SaveAsync(accounts, token);
            foreach (var kind in slotKinds) kind.Attach(kind.First, (id, ct) => BindAsync(null, kind.Service, id, ct), null, null);
            loaded = true;
        }
        finally { gate.Release(); }
    }

    private SlotAccountKind? KindOf(string service) => slotKinds.FirstOrDefault(kind => kind.Service == service);
    private SlotAccountKind Kind(string service) => KindOf(service) ?? throw new ArgumentException("Choose an account on the server page.");
    private async Task<Account> SelectForSignInAsync(string service, string? key, CancellationToken token)
    {
        if (KindOf(service) is not { } kind || string.IsNullOrEmpty(key)) throw new ArgumentException("Choose an account on the server page.");
        await LoadAsync(token);
        if (key == "new" && kind.RefusesUntoldFirstAtOpen && kind.SessionSaved(kind.First) && await kind.SavedIdentityAsync(kind.First) is null)
            throw new AccountRefusedException(kind.UntoldFirst);
        return key switch { FirstKey => kind.First, "new" => await AddAsync(service, token, pending: true), _ => ByKey(key, service) };
    }
    internal async Task<Account> AddAsync(string service, CancellationToken token = default, bool pending = false)
    {
        if (KindOf(service) is null) throw new NotSupportedException();
        await LoadAsync(token);
        Account made;
        await gate.WaitAsync(token);
        try
        {
            if (accounts.Length >= 256) throw new BackendException(BackendFailure.Unsupported, $"The account limit has been reached.");
            var row = new Registration(Guid.NewGuid().ToString("N"), service, Pending: pending);
            made = Make(row);
            var next = accounts.Append(made).ToArray();
            await SaveAsync(next, token);
            Volatile.Write(ref accounts, next);
        }
        finally { gate.Release(); }
        Changed?.Invoke();
        return made;
    }

    private bool SessionSaved(Registration row) => Kind(row.Service).SessionSavedAt(Path.Combine(Root, "ProviderAccounts", row.Key));

    // End of both successful and cancelled attempts. Binding alone is not a session and must not disconnect older
    // clients.
    private async Task FinishSignInAsync(string key)
    {
        Account? abandoned = null, published = null;
        await gate.WaitAsync();
        try
        {
            var account = Available.FirstOrDefault(a => a.Registration.Key == key);
            if (account is null || !account.Registration.Pending) return;
            Account[] next;
            if (SessionSaved(account.Registration))
            {
                published = account with { Registration = account.Registration with { Pending = false } };
                next = accounts.Select(a => a == account ? published : a).ToArray();
            }
            else { abandoned = account; next = accounts.Where(a => a != account).ToArray(); }
            await SaveAsync(next, CancellationToken.None);
            Volatile.Write(ref accounts, next);
        }
        finally { gate.Release(); }
        if (abandoned is not null) await CloseAsync(abandoned);
        if (published is not null) BeginAccount(published);
        Changed?.Invoke();
    }

    private Account Make(Registration row)
    {
        var kind = KindOf(row.Service) ?? throw new InvalidDataException("Unknown account service.");
        var slot = new ProviderAccountSlot(row.Key, Path.Combine(Root, "ProviderAccounts", row.Key));
        if (row.Removed) return new(row, slot, kind);
        var made = kind.Make(row, slot);
        kind.Attach(made, (id, ct) => BindAsync(row.Key, row.Service, id, ct), () => Available.Any(a => a.Registration.Key == row.Key), NotifyChanged);
        return made;
    }
    private async Task SaveAsync(Account[] next, CancellationToken token)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(next.Select(a => a.Registration).ToArray());
        try
        {
            var bytes = await protector.ProtectAsync(plain);
            Directory.CreateDirectory(Path.GetDirectoryName(RegistryPath)!);
            await DurableFile.WriteAsync(RegistryPath + ".tmp", bytes, token);
            File.Move(RegistryPath + ".tmp", RegistryPath, true);
            if (next.Length == 0) File.Delete(RegistryPath);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain); }
    }

    internal Account ByKey(string key, string? service = null) => Available.FirstOrDefault(a => a.Registration.Key == key && (service is null || a.Registration.Service == service))
        ?? throw new BackendException(BackendFailure.Unavailable, $"This account is no longer connected. Open the server page to manage accounts.");
    private Account Published(string key, string service)
    {
        var account = ByKey(key, service);
        if (account.Registration.Pending) throw new BackendException(BackendFailure.Unavailable, $"This account has not finished signing in.");
        return account;
    }
    /// <summary>The first account's lifecycle lock for a kind's word (<see cref="AccountKind.Service"/>), which the host's
    /// own Messenger and Instagram ports take.</summary>
    internal SemaphoreSlim FirstLifecycle(string service) => Kind(service).First.Lifecycle;
    // The account an id names: its slot key's, refused once removed or while signing in; the first account's for an id
    // with none.
    private Account For(string service, string id) => AccountNamespace.KeyOf(id) is { } key ? Published(key, service) : Kind(service).First;
    /// <summary>The account a scope names, a sign-in still open on it included; null for none, or for a removed
    /// one.</summary>
    internal Account? Of(ConnectionScope scope) => scope.Account is null
        ? slotKinds.FirstOrDefault(kind => kind.Tag == scope.Service)?.First
        : Available.FirstOrDefault(a => a.Registration.Key == scope.Account && a.Service == scope.Service);
    internal GoogleMessagesBackend Google(string id) => GoogleMessagesKind.Of(For("google", id)).Backend;
    internal GoogleMediaBackend GoogleMedia(string id) => GoogleMessagesKind.Of(For("google", id)).Media;
    internal MessengerBackend Messenger(string id) => MessengerKind.Of(For("messenger", id));
    internal InstagramBackend Instagram(string id) => InstagramKind.Of(For("instagram", id));
    internal IEnumerable<GoogleMessagesBackend> Googles => Live.OfType<Account<GoogleAccountParts>>().Select(a => a.Backend.Backend);
    internal IEnumerable<MessengerBackend> Messengers => Live.OfType<Account<MessengerBackend>>().Select(a => a.Backend);
    internal IEnumerable<InstagramBackend> Instagrams => Live.OfType<Account<InstagramBackend>>().Select(a => a.Backend);

    private readonly HashSet<string> authenticating = [];
    private async Task<IDisposable> HoldSignInAsync(Account account, CancellationToken token)
    {
        // A first account is held by its service's word, since every first account's key is the same word; an added
        // account's key is its own, which a removal looks for.
        var key = account.Slot.Key ?? account.Registration.Service;
        await gate.WaitAsync(token);
        try
        {
            if (account.Slot.Key is not null) _ = ByKey(key, account.Registration.Service);
            if (!authenticating.Add(key)) throw new BackendException(BackendFailure.Unavailable, $"Sign-in is already open for this account.");
            return new SignInLease(this, key);
        }
        finally { gate.Release(); }
    }
    private sealed class SignInLease(ProviderAccounts owner, string key) : IDisposable
    {
        private int ended;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref ended, 1) != 0) return;
            owner.gate.Wait();
            try { owner.authenticating.Remove(key); } finally { owner.gate.Release(); }
        }
    }

    internal async Task RemoveAsync(string key, CancellationToken token = default)
    {
        Account account;
        await gate.WaitAsync(token);
        try
        {
            account = ByKey(key);
            if (authenticating.Contains(key)) throw new BackendException(BackendFailure.Unavailable, $"Close sign-in before removing this account.");
            // Fence routing durably before closing the connection. An in-flight mutation is never resent.
            var next = accounts.Select(a => a == account ? new Account(a.Registration with { Removed = true }, a.Slot, a.Kind) : a).ToArray();
            await SaveAsync(next, token);
            Volatile.Write(ref accounts, next);
        }
        finally { gate.Release(); }
        // Under its lifecycle lock, as the first account's removal on the server's page: a restore under way ends
        // before the sign-out.
        await account.Lifecycle.WaitAsync(CancellationToken.None);
        try { await account.Kind.RemoveAsync(account, () => CloseAsync(account), token); }
        finally
        {
            account.Lifecycle.Release();
            Changed?.Invoke();
        }
    }
    private static async Task CloseAsync(Account account)
    {
        await account.Lifetime.CancelAsync();
        if (account.Made) await account.Kind.CloseAsync(account);
    }
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
    public async ValueTask DisposeAsync()
    {
        foreach (var account in accounts) await CloseAsync(account);
    }
}
