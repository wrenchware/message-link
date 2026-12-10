using MessageLink.App.Services;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;

// How a saved Messenger or Instagram session reconnects at launch (HelperRecovery.RestoreAsync, a resume run of the
// helper slot): how many times each service is asked and how far apart, that an answer only the user can change is
// never asked again, and that a helper somebody connected meanwhile, or a close somebody asked for, is left as it is.
// Through each service's real backend and slot over stand-in helpers (FakeHelper), with the pauses on a clock only the
// check moves. These are real accounts, so every extra try counts.
internal static class LaunchRestoreChecks
{
    public static async Task RunAsync()
    {
        await MessengerAsync();
        await MessengerStandsAsideAsync();
        await MessengerStopsReconnectingAsync();
        await InstagramAsync();
    }

    // #152: Messenger tries once after each stop. When that one try fails, or a Restart fails and lets its helper go,
    // nothing else will reconnect the account, so it says it stopped (GaveUp, which offers Restart) rather than
    // Reconnecting, and Settings hears that it changed. While the try is still coming it says Reconnecting.
    private static async Task MessengerStopsReconnectingAsync()
    {
        await using (var rig = await MessengerRig.SavedAsync(null, "login_failed"))
        {
            Check(await Within(rig.Messenger.RestoreAsync(() => false)) is { Conversations: 1 } && rig.Messenger.Health == AccountHealth.Connected);
            var changed = 0;
            rig.Messenger.ChatsChanged += (_, _) => Interlocked.Increment(ref changed);
            rig.Helpers.Started[^1].Kill();
            await Until(() => rig.Clock.Pending == 1, "the recovery's pause");
            Check(rig.Messenger.Health == AccountHealth.Reconnecting, "while its one try is coming: " + rig.Messenger.Health);
            var before = Volatile.Read(ref changed);
            rig.Clock.Advance(TimeSpan.FromSeconds(3));
            await Until(() => rig.Logins == 2 && !rig.Messenger.Helper.Recovery.IsRunning, "the one try");
            Check(rig.Messenger.Health == AccountHealth.GaveUp, "after its one try failed: " + rig.Messenger.Health);
            Check(Volatile.Read(ref changed) > before, "Settings heard that it stopped");
        }
        await using (var rig = await MessengerRig.SavedAsync(null, "login_failed"))
        {
            Check(await Within(rig.Messenger.RestoreAsync(() => false)) is { Conversations: 1 });
            Check(await Within(rig.Messenger.Helper.RestartAsync(force: false)) == "login_failed" && rig.Messenger.Helper.Current is null);
            Check(rig.Messenger.Health == AccountHealth.GaveUp, "after a Restart failed: " + rig.Messenger.Health);
        }
        Console.WriteLine("PASS Messenger says it stopped reconnecting once its one try after a stop fails, or a Restart fails, and Reconnecting only while that try is coming");
    }

    private static async Task MessengerAsync()
    {
        // Nothing saved: no helper starts and nobody is asked.
        await using (var rig = new MessengerRig())
        {
            var skipped = await Within(rig.Messenger.RestoreAsync(() => false));
            Check(skipped is { Skipped: true, Conversations: null } && rig.Started == 0);
        }
        // A checkpoint is Facebook's answer until the user acts: asked once, and the refusal is handed back. The helper's
        // missing_cookies, Facebook's session lacking a cookie it needs, is a refusal too, never "signed out meanwhile".
        foreach (var code in new[] { "checkpoint_required", "missing_cookies" })
            await using (var rig = await MessengerRig.SavedAsync(code))
            {
                var refused = await Within(rig.Messenger.RestoreAsync(() => false));
                Check(rig.Logins == 1 && refused is { Skipped: false, Conversations: null } && refused.Refusal == code, code);
            }
        // A network not up yet is tried again 3 s and then 6 s later, not a moment early, three times in all.
        await using (var rig = await MessengerRig.SavedAsync("login_failed", "login_failed", null))
        {
            var restore = rig.Messenger.RestoreAsync(() => false);
            foreach (var (tries, pause) in new[] { (1, 3), (2, 6) })
            {
                await Until(() => rig.Clock.Pending == 1, $"the pause after try {tries}");
                Check(rig.Logins == tries);
                rig.Clock.Advance(TimeSpan.FromSeconds(pause) - TimeSpan.FromMilliseconds(1));
                Check(rig.Clock.Pending == 1 && rig.Logins == tries, $"try {tries + 1} early");
                rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
            }
            Check(await Within(restore) is { Conversations: 1, Skipped: false } && rig.Logins == 3 && rig.Messenger.IsConnected);
            Check(rig.Messenger.Helper.Recovery.Used == 0 && !rig.Messenger.Helper.Recovery.IsRunning, "a restore spent the recovery's budget");
        }
        // Every try fails: the last failure is thrown, and the account says it gave up.
        await using (var rig = await MessengerRig.SavedAsync("login_failed"))
        {
            var thrown = await Throws(rig.FinishAsync(rig.Messenger.RestoreAsync(() => false)));
            Check(thrown is InvalidOperationException { Message: "login_failed" } && rig.Logins == 3 && rig.Messenger.Health == AccountHealth.GaveUp);
        }
        // Closing stops it between tries.
        await using (var rig = await MessengerRig.SavedAsync("login_failed"))
        {
            var stopped = await rig.FinishAsync(rig.Messenger.RestoreAsync(() => rig.Logins >= 1));
            Check(rig.Logins == 1 && stopped is { Conversations: null, Refusal: null, Skipped: false });
        }
        // Signed out while it waited to try again (or removed from a server): skipped, with no helper started and
        // nothing asked. And a close somebody asked for alone, the session still saved, as a sign-out begins: the try
        // leaves it closed.
        foreach (var signOut in new[] { true, false })
            await using (var rig = await MessengerRig.SavedAsync("login_failed", null))
            {
                var restore = rig.Messenger.RestoreAsync(() => false);
                await Until(() => rig.Clock.Pending == 1, "the restore's pause");
                if (signOut) await Within(rig.Messenger.SignOutAsync());
                else rig.Messenger.Helper.BeginClosing();
                rig.Clock.Advance(TimeSpan.FromSeconds(3));
                Check(await Within(restore) is { Skipped: true, Refusal: null } && rig.Logins == 1 && rig.Started == 1 && rig.Messenger.Helper.IsClosing,
                    signOut ? "signed out" : "closing");
            }
        Console.WriteLine("PASS Messenger's launch restore asks at most three times, 3 s then 6 s apart, never again after a refusal, and skips once signed out or closing");
    }

    // #116: a person's connect lands while the restore waits between tries. The next try waits for the start lock behind
    // it and then stands aside: the person's helper stays current, nothing is started, closed or asked of Facebook, and
    // the restore ends as done with that helper's conversations.
    private static async Task MessengerStandsAsideAsync()
    {
        await using var rig = await MessengerRig.SavedAsync("login_failed", null);
        var looked = 0;
        var restore = rig.Messenger.RestoreAsync(() => Interlocked.Increment(ref looked) < 0);
        await Until(() => rig.Clock.Pending == 1, "the restore's pause");
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Helpers.Starting = () => hold.Task;
        var person = rig.Messenger.ConnectAsync(new() { ["c_user"] = "1" });
        await Until(() => rig.Messenger.Helper.Entered, "the person's connect under the start lock");
        rig.Clock.Advance(TimeSpan.FromSeconds(3));
        // The second try has begun while the person's helper is still starting.
        await Until(() => Volatile.Read(ref looked) == 2, "the second try");
        rig.Helpers.Starting = null;
        hold.SetResult();
        Check(await Within(person) == 1 && rig.Logins == 2);
        var current = rig.Messenger.Helper.Current;
        var restored = await Within(restore);
        Check(restored is { Conversations: 1, Skipped: false, Refusal: null }, $"{restored}");
        Check(rig.Started == 2 && rig.Logins == 2 && ReferenceEquals(rig.Messenger.Helper.Current, current) && rig.Messenger.IsConnected,
            $"started={rig.Started} logins={rig.Logins}");
        Check(rig.Messenger.Health == AccountHealth.Connected);
        Console.WriteLine("PASS Messenger's launch restore stands aside for a helper somebody connected while it waited, and ends as done");
    }

    private static async Task InstagramAsync()
    {
        // A failure that may pass is tried again 3 s later; the reconnect is expected throughout and ends with the
        // restore. Nothing is spent from the recovery's budget.
        await using (var rig = await InstagramRig.SavedAsync("connection_failed", null))
        {
            var restore = rig.Instagram.RestoreAsync(() => false);
            await Until(() => rig.Clock.Pending == 1, "the restore's pause");
            // A conversation read meanwhile waits (NotReady) rather than asking for a sign-in.
            Check(rig.Logins == 1 && rig.Backend.Health == AccountHealth.Reconnecting && await ReadFailure(rig.Backend) == BackendFailure.NotReady);
            rig.Clock.Advance(TimeSpan.FromSeconds(3));
            Check(await Within(restore) is { Conversations: 0, Refusal: null } && rig.Logins == 2 && rig.Backend.IsConnected
                && rig.Backend.Helper.Recovery.Used == 0 && rig.Abandoned == 0);
        }
        // An account check: asked once, said as the sentence Settings shows. Every repeat is another connection to a
        // flagged account.
        await using (var rig = await InstagramRig.SavedAsync("checkpoint_required"))
        {
            var refused = await Within(rig.Instagram.RestoreAsync(() => false));
            Check(rig.Logins == 1 && refused is { Conversations: null, Refusal: "checkpoint_required" }
                && refused.Explanation == InstagramConnectionFailure.Sentence("checkpoint_required") && rig.Abandoned == 1);
        }
        // Anything else: three tries, then it says what the last one answered, and the reconnect it expected is over: a
        // conversation read then asks for a sign-in.
        await using (var rig = await InstagramRig.SavedAsync("connection_failed"))
        {
            var down = await rig.FinishAsync(rig.Instagram.RestoreAsync(() => false));
            Check(rig.Logins == 3 && down is { Conversations: null, Refusal: "connection_failed" } && down.Explanation is not null && rig.Abandoned == 1);
            Check(await ReadFailure(rig.Backend) == BackendFailure.AuthenticationRequired && rig.Backend.Health == AccountHealth.GaveUp, "after it gave up");
        }
        // Nothing saved this Windows user can read: no helper starts, and there is nothing safe to say.
        await using (var rig = new InstagramRig())
        {
            var unreadable = await Within(rig.Instagram.RestoreAsync(() => false));
            Check(rig.Started == 0 && unreadable is { Conversations: null, Refusal: null, Explanation: null, Skipped: false });
        }
        // A helper already in place is stood aside for: its conversations are the answer, and nobody is asked again.
        await using (var rig = await InstagramRig.SavedAsync(new string?[] { null }))
        {
            Check(await Within(rig.Backend.ResumeAsync()) == 0 && rig.Logins == 1);
            var current = rig.Backend.Helper.Current;
            var aside = await Within(rig.Instagram.RestoreAsync(() => false));
            Check(aside is { Conversations: 0, Refusal: null } && rig.Logins == 1 && rig.Started == 1 && ReferenceEquals(rig.Backend.Helper.Current, current));
        }
        Console.WriteLine("PASS Instagram's launch restore asks at most three times, never after an account check, stands aside for a helper in place, and always ends its wait");
    }

    // A service's backend over stand-in helpers whose sign-in answers each try from a script: null signs in, a code
    // refuses. The last answer repeats.
    private abstract class Rig : IAsyncDisposable
    {
        private readonly Queue<string?> answers;
        private int logins;

        protected Rig(int protocol, object session, string?[] answers)
        {
            this.answers = new(answers.Length == 0 ? [null] : answers);
            Helpers = new((method, _, _) => method switch
            {
                "hello" => Task.FromResult<object?>(new { protocol }),
                "login" => Login(),
                "session" => Task.FromResult<object?>(session),
                "ui.chats" => Task.FromResult<object?>(Chats),
                _ => Task.FromResult<object?>(new { }),
            });
            Directory.CreateDirectory(Root);
        }

        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-launch-restore-" + Guid.NewGuid().ToString("N"));
        public XorProtector Protector { get; } = new();
        public FakeHelper Helpers { get; }
        public ManualClock Clock { get; } = new();
        public int Logins => Volatile.Read(ref logins);
        public int Started => Helpers.Started.Count;
        protected abstract object Chats { get; }

        private Task<object?> Login()
        {
            Interlocked.Increment(ref logins);
            string? answer;
            lock (answers) answer = answers.Count > 1 ? answers.Dequeue() : answers.Peek();
            return answer is null ? Task.FromResult<object?>(new { }) : throw new InvalidOperationException(answer);
        }

        /// <summary>Moves the clock through every pause until the restore ends.</summary>
        public async Task<T> FinishAsync<T>(Task<T> restore)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!restore.IsCompleted && clock.Elapsed < Waits.Patience)
            {
                if (Clock.Pending > 0) Clock.Advance(TimeSpan.FromSeconds(6));
                await Task.Delay(1);
            }
            return await Within(restore);
        }

        protected abstract Task CloseAsync();

        public async ValueTask DisposeAsync()
        {
            await CloseAsync();
            foreach (var process in Helpers.Started) process.Kill();
            try { Directory.Delete(Root, true); } catch (IOException) { }
        }
    }

    private sealed class MessengerRig : Rig
    {
        public MessengerRig(params string?[] answers) : base(4, new { cookies = new { c_user = "1" } }, answers)
        {
            Messenger = new(Protector, new ProviderAccountSlot(null, Root)) { Helper = { Launcher = Helpers } };
            Messenger.Helper.Recovery.Clock = Clock;
        }

        public MessengerBackend Messenger { get; }
        protected override object Chats => new[] { new { id = "1", title = "Synthetic", participants = Array.Empty<object>(), preview = "", at = DateTimeOffset.UnixEpoch } };

        public static async Task<MessengerRig> SavedAsync(params string?[] answers)
        {
            var rig = new MessengerRig(answers);
            Directory.CreateDirectory(Path.GetDirectoryName(rig.Messenger.SessionFile)!);
            await File.WriteAllBytesAsync(rig.Messenger.SessionFile, await rig.Protector.ProtectAsync("{\"cookies\":{\"c_user\":\"1\"}}"u8.ToArray()));
            return rig;
        }

        protected override async Task CloseAsync()
        {
            await Within(Messenger.ShutdownAsync());
            Messenger.Dispose();
        }
    }

    private sealed class InstagramRig : Rig
    {
        private const string Account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        private readonly MessageLink.Storage.InstagramSessionStore store;
        private int abandoned;

        public InstagramRig(params string?[] answers) : base(2, new { accountKey = Account, seqID = 1 }, answers)
        {
            store = new(Root, Protector);
            Backend = new(Protector, new Present(), store);
            Backend.Helper.Launcher = Helpers;
            Backend.Helper.Recovery.Clock = Clock;
            Backend.ReconnectAbandoned += (_, _) => Interlocked.Increment(ref abandoned);
            Instagram = new(Backend);
        }

        public InstagramBackend Backend { get; }
        /// <summary>The account as the server restores it.</summary>
        public InstagramAccountLifecycle Instagram { get; }
        /// <summary>How many times an expected reconnect ended with nothing connected.</summary>
        public int Abandoned => Volatile.Read(ref abandoned);
        protected override object Chats => Array.Empty<object>();

        public static async Task<InstagramRig> SavedAsync(params string?[] answers)
        {
            var rig = new InstagramRig(answers);
            await rig.store.SaveSessionAsync(System.Text.Encoding.UTF8.GetBytes($"{{\"accountKey\":\"{Account}\",\"seqID\":1}}"));
            return rig;
        }

        protected override async Task CloseAsync()
        {
            await Within(Backend.CloseAsync());
            await Backend.DisposeAsync();
        }

        private sealed class Present : IAppPresence
        {
            bool IAppPresence.Present => true;
            public event Action<bool>? Changed { add { } remove { } }
        }
    }

    private static async Task<BackendFailure?> ReadFailure(InstagramBackend backend)
    {
        try { await backend.GetMessagesAsync("instagram:1"); return null; }
        catch (BackendException failure) { return failure.Failure; }
    }

    private static async Task<Exception?> Throws(Task task)
    {
        try { await task; return null; }
        catch (Exception failure) { return failure; }
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Launch restore assertion failed at line {line}{(what is null ? "" : $": {what}")}");
    }
}
