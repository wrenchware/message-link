using System.Collections.Concurrent;
using System.Text.Json;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Services;

// The real Voice accounts, their port, backend feed and the Windows server's administration over them, with synthetic
// helpers, browser and sessions in the harness's own data root; no service is reached. Each helper logs in as the
// number its cookies' SID names (through login, which may hold or refuse it), holds the cookies it was given as its
// session, and takes a renewed sign-in in place (cookies.replace) as replace answers.
internal sealed class VoiceAccountsRig : IAsyncDisposable
{
    private readonly ConcurrentQueue<RealtimeEvent> heard = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Task feed;
    private readonly List<string> folders = [], profiles = [];
    // The session the helpers hold: what login or the last hand-over gave them. One at a time is enough for the checks
    // that read it.
    private Dictionary<string, string> held = [];
    public VoiceProtector Protector { get; } = new();
    public FakeHelper Helpers { get; }
    public VoiceBrowser Browser { get; } = new();
    public GoogleVoiceAccounts Accounts { get; }
    public IGoogleVoiceAccounts Port { get; }
    public MessageLink.Server.ServerAdmin Admin { get; }
    // What the host forgot of each number (GoogleVoiceAccounts.Forget), and anything the administration told it
    // besides, which for Voice is nothing.
    public List<string> Ended { get; } = [];
    // Runs inside the forgetting, before it is noted, so a check can hold it open.
    public Func<string, Task>? Forgetting { get; set; }
    /// <summary>The cookies each login and each hand-over was given, in order.</summary>
    public ConcurrentQueue<(string Method, Dictionary<string, string> Cookies)> Given { get; } = new();
    /// <summary>How the helper answers a hand-over; it takes it by default.</summary>
    public Func<Dictionary<string, string>, Task> Replace { get; set; } = _ => Task.CompletedTask;

    public VoiceAccountsRig(Func<string, Task<string>> login)
    {
        Helpers = new FakeHelper(async (method, data, _) =>
        {
            switch (method)
            {
                case "hello": return new { protocol = 1 };
                case "login":
                    var cookies = Cookies(data);
                    Given.Enqueue((method, cookies));
                    var number = await login(cookies["SID"]);
                    held = cookies;
                    return new { number };
                case "cookies.replace":
                    var renewed = Cookies(data);
                    Given.Enqueue((method, renewed));
                    await Replace(renewed);
                    held = renewed;
                    return new { replaced = true };
                case "session": return new { cookies = held };
                case "ui.chats": return Array.Empty<object>();
                default: return new { };
            }
        });
        Accounts = new(Browser, Protector) { Launcher = Helpers };
        Accounts.Forget = key => async () => { if (Forgetting is { } held) await held(key); lock (Ended) Ended.Add("voice:" + key); };
        Port = new GoogleVoiceAccountsPort(Accounts);
        feed = new GoogleVoiceBackend(Accounts, null!).RunAsync((change, _) => { heard.Enqueue(change); return Task.CompletedTask; }, stop.Token);
        Admin = new(new(App: "1.2.3", Host: MessageLink.Server.ServerAdminHost.Windows(DateTimeOffset.UnixEpoch), Messenger: null!, Instagram: null!, Voice: Port,
            VoiceRuns: true, GoogleRuns: true, GooglePaired: () => false, LoginGate: _ => throw new InvalidOperationException("no lifecycle lock for Voice"),
            Health: _ => AccountHealth.NotSetUp, Log: _ => { })) { Ended = (account, key) => { lock (Ended) Ended.Add("admin:" + account + ":" + key); } };
    }

    private static Dictionary<string, string> Cookies(JsonElement data) => data.GetProperty("cookies").Deserialize<Dictionary<string, string>>()!;

    public string Folder(string key) => AppPaths.Combine("GoogleVoice", key);

    public bool Heard(RealtimeKind kind, string key) => heard.Any(change => change.Kind == kind && change.Scope == $"gvoice:{key}:");

    // A kept profile where one is looked for (GoogleSignInProfile.Root): the server's chosen folder when one was, else
    // beside the data.
    public string Profile()
    {
        var id = Guid.NewGuid().ToString("N");
        var chosen = (string?)typeof(GoogleSignInProfile).GetField("profilesRoot", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null);
        var folder = Path.Combine(chosen is { } root ? Path.Combine(root, GoogleSignInProfile.VoiceService) : AppPaths.Combine(GoogleSignInProfile.VoiceService, "WebViewProfiles"), id);
        Directory.CreateDirectory(folder);
        profiles.Add(folder);
        if (!GoogleSignInProfile.TryOpen(id, out _)) throw new InvalidOperationException("the kept profile is not where it is looked for");
        return id;
    }

    /// <summary>Saves a session for the number, as a sign-in made then would have; the SID cookie names the number the
    /// helper logs in as.</summary>
    public async Task<string> SaveAsync(string number, string? profileId, Dictionary<string, string>? cookies = null, DateTimeOffset? madeAt = null)
    {
        var key = GoogleVoiceAccounts.KeyFor(number);
        Directory.CreateDirectory(Folder(key));
        folders.Add(Folder(key));
        var session = JsonSerializer.SerializeToUtf8Bytes(new { Number = number, Cookies = cookies ?? new() { ["SID"] = number }, ProfileId = profileId, MadeAt = madeAt });
        await File.WriteAllBytesAsync(Path.Combine(Folder(key), "session.protected"), await Protector.ProtectAsync(session));
        return key;
    }

    /// <summary>The time the number's saved session keeps for its sign-in.</summary>
    public async Task<DateTimeOffset?> SavedMadeAtAsync(string key)
    {
        var plain = await Protector.UnprotectAsync(await File.ReadAllBytesAsync(Path.Combine(Folder(key), "session.protected")));
        using var saved = JsonDocument.Parse(plain);
        return saved.RootElement.TryGetProperty("MadeAt", out var made) && made.ValueKind == JsonValueKind.String ? made.GetDateTimeOffset() : null;
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await feed; } catch (OperationCanceledException) { }
        await Accounts.DisposeAsync();
        foreach (var folder in folders.Concat(profiles)) if (Directory.Exists(folder)) Directory.Delete(folder, true);
        stop.Dispose();
    }

    // The harness's protector, which can hold the next read of a saved session until released, so a removal can be
    // paused while it reads one.
    internal sealed class VoiceProtector : IStateProtector
    {
        private readonly TestKit.XorProtector inner = new();
        private TaskCompletionSource? holding, release;

        public Task HoldNextRead()
        {
            holding = new(TaskCreationOptions.RunContinuationsAsynchronously);
            release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return holding.Task;
        }

        public void Release() => release?.TrySetResult();

        public Task<byte[]> ProtectAsync(byte[] value) => inner.ProtectAsync(value);

        public async Task<byte[]> UnprotectAsync(byte[] value)
        {
            if (Interlocked.Exchange(ref holding, null) is { } reading)
            {
                reading.SetResult();
                await release!.Task;
            }
            return await inner.UnprotectAsync(value);
        }
    }

    // A browser whose renewal answers as Refresh says, failing outright by default (WebView2 could not start), and
    // which notes the profiles it is told to delete. No check signs in through it.
    internal sealed class VoiceBrowser : IGoogleBrowser
    {
        public int Refreshes => Asked.Count;
        /// <summary>The service and kept profile each renewal was asked for, in order.</summary>
        public ConcurrentQueue<(string Service, string ProfileId)> Asked { get; } = new();
        public ConcurrentQueue<string> Deleted { get; } = new();
        public Func<GoogleRefreshResult> Refresh { get; set; } = () => throw new InvalidOperationException("webview_unavailable");

        public Task<GoogleRefreshResult> RefreshAsync(string service, string profileId, CancellationToken cancellationToken)
        {
            Asked.Enqueue((service, profileId));
            return Task.FromResult(Refresh());
        }

        public Task<GoogleSignInResult?> CreateProfileAsync(IReadOnlyDictionary<string, string> cookies, CancellationToken cancellationToken) => throw new Exception("A check attempted sign-in.");
        public bool HasProfile(string profileId, string service = GoogleSignInProfile.VoiceService) => true;
        public Task DeleteProfileAsync(string profileId, string service = GoogleSignInProfile.VoiceService) { Deleted.Enqueue(profileId); return Task.CompletedTask; }
    }
}
