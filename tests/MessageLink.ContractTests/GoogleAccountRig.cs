using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Services;

// One Google Messages account as a server runs it, with nothing real behind it: its backend over stand-in helpers in a
// slot of its own (session, sign-in clock and kept browser profile under a temporary folder), the account's keeper over
// a stand-in browser and host, and its realtime feed read as a client reads it. Checks drive it and look at what a
// client sees: the feed's events, the account's state, and what each helper and the browser were asked.
internal sealed class GoogleAccountRig : IAsyncDisposable
{
    // The saved pairing: a device, an account, and the sign-in cookie a refresh is compared with.
    public static readonly object Session = new
    {
        mobile = new { userID = "synthetic-device", sourceID = "synthetic-account" },
        cookies = new Dictionary<string, string> { ["__Secure-1PSIDTS"] = "saved" },
    };

    private readonly ConcurrentDictionary<string, Func<JsonElement, Task<object?>>> answers = new();
    private readonly ConcurrentQueue<RealtimeEvent> heard = new();
    private readonly StateImportChecks.Protector protector = new();
    private CancellationTokenSource? listening;
    private Task? feed;
    private int refusals;

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-google-account-" + Guid.NewGuid().ToString("N"));
    public GoogleMessagesBackend Google { get; }
    public FakeHelper Helpers { get; }
    public StandInBrowser Browser { get; } = new();
    public StandInHost Host { get; } = new();
    public GoogleSignInKeeper? Keeper { get; private set; }
    // How often the backend told whoever listens that Google refused the sign-in (CountRefusals).
    public int Refusals => Volatile.Read(ref refusals);

    // firstAccount: the account in the original slot, whose ids carry no account key, rather than an added one.
    public GoogleAccountRig(bool firstAccount = false)
    {
        Directory.CreateDirectory(Root);
        var slot = new ProviderAccountSlot(firstAccount ? null : new string('e', 32), Root);
        var tokens = new GoogleSessionProfile(protector, slot);
        var state = new MessageLink.Storage.SqlitePrivateStateStore(Path.Combine(Root, "state.db"), protector);
        Google = new GoogleMessagesBackend(new GoogleArchive(new MessageLink.Storage.MessageArchive(Path.Combine(Root, "archive.db"), protector)), tokens,
            new MessageLink.Presentation.Services.PrivateState(state, tokens), protector, slot)
        { HistoryIndexingEnabled = false, ReconnectPause = Quick.Resync };
        Helpers = new FakeHelper((method, parameters, _) => answers.TryGetValue(method, out var answer) ? answer(parameters) : Task.FromResult(Default(method)));
        Google.Helper.Launcher = Helpers;
        Host.Reconnecting = async () => { try { await Google.DiscoverAsync(); } catch (Exception) { } };
    }

    // What a helper answers when a check has said nothing else: it connects, lists nothing, and a renewal or a pairing
    // hands back the same device and account.
    private static object? Default(string method) => method switch
    {
        "hello" => new { protocol = 7 },
        "ui.chatList" => Array.Empty<object>(),
        "reauthenticate" or "pair.finish" => Session,
        "pair.start" => new { emoji = "🙂" },
        _ => new { },
    };

    public void Answer(string method, Func<JsonElement, Task<object?>> answer) => answers[method] = answer;
    public void Answer(string method, Func<object?> answer) => answers[method] = _ => Task.FromResult(answer());
    // Every call of the method from now on is refused with this code.
    public void Refuse(string method, string code) => answers[method] = _ => Task.FromException<object?>(new InvalidOperationException(code));
    // Back to the default answer.
    public void Accept(string method) => answers.TryRemove(method, out _);

    // The next call of this method waits until released; Asked ends once it is waiting.
    public (Task Asked, TaskCompletionSource Release) Hold(string method)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = answers.TryGetValue(method, out var given) ? given : null;
        answers[method] = async parameters =>
        {
            if (previous is null) answers.TryRemove(method, out _); else answers[method] = previous;
            asked.TrySetResult();
            await release.Task;
            return previous is null ? Default(method) : await previous(parameters);
        };
        return (asked.Task, release);
    }

    // How many times any helper was asked this method.
    public int Calls(string method) => Helpers.Started.Sum(helper => helper.Asked.Count(asked => asked == method));

    // An event the newest helper sends of its own accord, as the helper reports Google's answers (connection_state.go).
    public void Say(string kind, object data) => Helpers.Started[^1].Emit(kind, data);
    public void SayConnection(string state) => Say("connection", new { state, reason = "poll" });

    // A saved pairing, as a sign-in leaves it; madeAt is when that sign-in was made (GoogleSignInClock).
    public async Task SaveSessionAsync(DateTimeOffset? madeAt = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Google.Files.SessionFile)!);
        await File.WriteAllBytesAsync(Google.Files.SessionFile, await protector.ProtectAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Session))));
        if (madeAt is { } made) await Google.Files.Clock.RecordAsync(made);
    }

    // The pairing as it is saved now.
    public async Task<string> SavedSessionAsync() =>
        Encoding.UTF8.GetString(await protector.UnprotectAsync(await File.ReadAllBytesAsync(Google.Files.SessionFile)));

    // The browser profile of the last accepted sign-in, which the keeper refreshes from.
    public async Task KeepProfileAsync()
    {
        var profile = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
        await Google.Files.BrowserProfile.KeepAsync(new GoogleSignInResult([], profile));
    }

    // Listening to the refusal, as a keeper does: a refusal then holds its notice for the refresh.
    public void CountRefusals() => Google.SignInRefused += (_, _) => Interlocked.Increment(ref refusals);

    // The account's keeper, started with this rig's host, on the given clock.
    public GoogleSignInKeeper StartKeeper(TimeProvider? time = null)
    {
        Keeper = new GoogleSignInKeeper(Google, Browser, null!) { Time = time ?? TimeProvider.System };
        Keeper.Start(Host);
        return Keeper;
    }

    // The realtime feed, read as a client of the server reads Google's.
    public void Listen()
    {
        listening = new CancellationTokenSource();
        var token = listening.Token;
        feed = Task.Run(() => Google.RunAsync((change, _) => { heard.Enqueue(change); return Task.CompletedTask; }, token));
    }

    public async Task StopListeningAsync()
    {
        listening?.Cancel();
        if (feed is not null) try { await feed.WaitAsync(Waits.Patience); } catch (OperationCanceledException) { }
        feed = null;
    }

    public IReadOnlyList<RealtimeEvent> Heard(RealtimeKind kind) => [.. heard.Where(change => change.Kind == kind)];

    // What a call that should fail failed with.
    public static async Task<Exception?> FailureOf(Task task)
    {
        try { await task.WaitAsync(Waits.Patience); return null; }
        catch (Exception failure) { return failure; }
    }

    public async ValueTask DisposeAsync()
    {
        Host.Closed = true;
        Keeper?.Dispose();
        await StopListeningAsync();
        Browser.ReleaseAll();
        await Google.StopAsync();
        foreach (var helper in Helpers.Started) helper.Kill();
        Google.Dispose();
        await Google.Files.BrowserProfile.ForgetAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // The kept browser: each refresh answers what Next says, or waits while held.
    internal sealed class StandInBrowser : IGoogleBrowser
    {
        private readonly ConcurrentQueue<TaskCompletionSource<GoogleRefreshResult>> held = new();
        private int refreshes;
        private TaskCompletionSource? holdNext;
        private TaskCompletionSource<GoogleRefreshResult>? heldAnswer;

        public bool RefreshBeforeConnect { get; set; } = true;
        public int Refreshes => Volatile.Read(ref refreshes);
        public Func<GoogleRefreshResult> Next { get; set; } = () => Renewed();

        // Google handed the profile a new sign-in cookie (or, with the saved one, the sign-in it already had).
        public static GoogleRefreshResult Renewed(string sidts = "renewed") => new(new Dictionary<string, string> { ["__Secure-1PSIDTS"] = sidts }, "ok", "525599");
        public static GoogleRefreshResult Failed(string reason) => new(null, reason);

        // The next refresh waits for its answer; Asked ends once it is waiting.
        public (Task Asked, TaskCompletionSource<GoogleRefreshResult> Answer) Hold()
        {
            holdNext = new(TaskCreationOptions.RunContinuationsAsynchronously);
            heldAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return (holdNext.Task, heldAnswer);
        }

        public void ReleaseAll()
        {
            heldAnswer?.TrySetResult(Failed("closed"));
            while (held.TryDequeue(out var answer)) answer.TrySetResult(Failed("closed"));
        }

        public async Task<GoogleRefreshResult> RefreshAsync(string service, string profileId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref refreshes);
            if (Interlocked.Exchange(ref holdNext, null) is { } asked && heldAnswer is { } answer)
            {
                held.Enqueue(answer);
                asked.TrySetResult();
                return await answer.Task.WaitAsync(cancellationToken);
            }
            return Next();
        }

        public Task<GoogleSignInResult?> CreateProfileAsync(IReadOnlyDictionary<string, string> cookies, CancellationToken cancellationToken) => throw new Exception("A check attempted a sign-in.");
        public bool HasProfile(string profileId, string service = GoogleSignInProfile.VoiceService) => true;
        public Task DeleteProfileAsync(string profileId, string service = GoogleSignInProfile.VoiceService) => Task.CompletedTask;
    }

    // The server as the keeper's host: one decision at a time, in the order posted, and a count of what it was asked.
    internal sealed class StandInHost : IGoogleSignInHost
    {
        private readonly object gate = new();
        private Task queue = Task.CompletedTask;
        private int pauses, resumes, reconnects, reloads;

        public volatile bool closed;
        public bool Closed { get => closed; set => closed = value; }
        public bool UserBusy { get; set; }
        public Task StartupLoad { get; set; } = Task.CompletedTask;
        public Func<Task> Reconnecting { get; set; } = () => Task.CompletedTask;
        public int Pauses => Volatile.Read(ref pauses);
        public int Resumes => Volatile.Read(ref resumes);
        public int Reconnects => Volatile.Read(ref reconnects);
        public int Reloads => Volatile.Read(ref reloads);

        public void Post(Action action)
        {
            if (Closed) return;
            lock (gate) queue = queue.ContinueWith(_ => action(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
        public Task PauseSyncAsync() { Interlocked.Increment(ref pauses); return Task.CompletedTask; }
        public void ResumeSync() => Interlocked.Increment(ref resumes);
        public Task ReconnectAsync() { Interlocked.Increment(ref reconnects); return Reconnecting(); }
        public void ReloadAfterRelease() => Interlocked.Increment(ref reloads);
    }
}
