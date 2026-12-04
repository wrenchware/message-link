using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Protocol;

// The server's Messenger and Instagram ports behind their provider's lifecycle lock (LockedAccounts): a sign-in
// finishing in another tab waits for a removal on the server's page, which holds the same lock across reading the
// identity, signing out and setting the device's files aside.
internal static class AccountLockChecks
{
    public static async Task RunAsync()
    {
        var lifecycle = new SemaphoreSlim(1, 1);
        var inner = new CountingMessenger();
        var served = new LockedMessengerAccount(inner, () => lifecycle);
        // A removal holds the lock: a sign-in, a restore, encryption and a sign-out all wait for it; reads do not.
        await lifecycle.WaitAsync();
        var connect = served.ConnectAsync(new Dictionary<string, string>());
        var restore = served.RestoreAsync(() => false);
        var signOut = served.SignOutAsync();
        var encrypted = served.EnableEncryptedAfterSignInAsync();
        _ = served.State;
        await served.DescribeAsync();
        // Fixed: a sign-in blocked on the lock gives no signal; it only does not finish.
        await Task.Delay(50);
        Check(inner.Mutations == 0 && !connect.IsCompleted && !restore.IsCompleted && !signOut.IsCompleted && !encrypted.IsCompleted, "a sign-in went past a removal");
        lifecycle.Release();
        await Within(Task.WhenAll(connect, restore, signOut, encrypted));
        Check(inner.Mutations == 4 && inner.Overlapped == 0 && lifecycle.CurrentCount == 1, "the lock let two account changes run at once, or was kept");
        // A call that throws still lets the lock go.
        inner.Throw = true;
        try { await served.ConnectAsync(null); Check(false, "the failure was swallowed"); } catch (InvalidOperationException) { }
        Check(lifecycle.CurrentCount == 1, "a failed sign-in kept the lock");
        // Both servers serve their ports behind the lock their start's restore and a removal take, and the removal
        // itself uses the unlocked port (the lock is not reentrant): asked of the composed servers in
        // ServerCompositionChecks.
        var host = File.ReadAllText(Path.Combine(TestKit.AppSourceRoot(), "src", "MessageLink.Server", "ProtocolServer.cs"));
        Check(host.Contains("new LockedMessengerAccount(messengerAccount,", StringComparison.Ordinal) && host.Contains("new LockedInstagramAccount(instagramAccount,", StringComparison.Ordinal)
            && host.Contains("LockRestarts(", StringComparison.Ordinal), "the host serves an account port or a restart outside the lock");
        Console.WriteLine("PASS The server's Messenger and Instagram sign-ins, restores, restarts and sign-outs wait for a removal on its page, one at a time");
        await SignInHoldAsync();
    }

    private sealed class CountingMessenger : IMessengerAccount
    {
        private int running;
        public int Mutations, Overlapped;
        public bool Throw;
        public MessengerAccountState State => new(false, false, false, MessengerEncryption.Off);
        public event EventHandler? Changed { add { } remove { } }
        public Task<bool> HasUsableSavedSessionAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<string> DescribeAsync(CancellationToken cancellationToken = default) => Task.FromResult("");
        public Task<bool> RefreshEncryptedStateAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        private async Task<T> Change<T>(T answer)
        {
            if (Throw) throw new InvalidOperationException("refused");
            if (Interlocked.Increment(ref running) > 1) Interlocked.Increment(ref Overlapped);
            await Task.Delay(5);
            Interlocked.Decrement(ref running);
            Interlocked.Increment(ref Mutations);
            return answer;
        }
        public Task<int> ConnectAsync(Dictionary<string, string>? cookies, CancellationToken cancellationToken = default) => Change(1);
        public Task<AccountRestore> RestoreAsync(Func<bool> stopped) => Change(new AccountRestore(1));
        public Task<string?> EnableEncryptedAsync(CancellationToken cancellationToken = default) => Change<string?>(null);
        public Task<string?> EnableEncryptedAfterSignInAsync() => Change<string?>(null);
        public Task SignOutAsync() => Change(true);
    }

    private static void Check(bool condition, string what, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Account lock regression at AccountLockChecks.cs:{line}: {what}"); }

    // A sign-in in the server's own browser holds an added account's lifecycle lock across the connect and the
    // encryption after it, as one step: nothing that takes the lock (a restore, a restart, a removal) comes between them.
    private static async Task SignInHoldAsync()
    {
        var lifecycle = new SemaphoreSlim(1, 1);
        var inner = new HeldMessenger(lifecycle);
        var services = new ProtocolServices { SignInLock = lifecycle } with { MessengerAccount = inner };
        var result = await Within(RemoteSignInFinish.ConnectAsync(services, RemoteSignInServices.Messenger, new Dictionary<string, string> { ["c_user"] = "1" },
            new Progress<string>(), null, default));
        Check(inner.Connected && inner.Encrypted && inner.HeldThroughout && lifecycle.CurrentCount == 1,
            "an added account's connect and encryption were not one hold of its lock, or the lock was kept");
        Console.WriteLine("PASS A sign-in in the server's own browser holds an added account's lock across its connect and encryption");
    }

    private sealed class HeldMessenger(SemaphoreSlim lifecycle) : IMessengerAccount
    {
        public bool Connected, Encrypted, HeldThroughout = true;
        public MessengerAccountState State => new(Connected, Connected, false, MessengerEncryption.Off);
        public event EventHandler? Changed { add { } remove { } }
        public Task<bool> HasUsableSavedSessionAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<string> DescribeAsync(CancellationToken cancellationToken = default) => Task.FromResult("");
        public Task<bool> RefreshEncryptedStateAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<int> ConnectAsync(Dictionary<string, string>? cookies, CancellationToken cancellationToken = default)
        {
            HeldThroughout &= lifecycle.CurrentCount == 0;
            Connected = true;
            return Task.FromResult(1);
        }
        public Task<AccountRestore> RestoreAsync(Func<bool> stopped) => Task.FromResult(new AccountRestore(null, Skipped: true));
        public Task<string?> EnableEncryptedAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> EnableEncryptedAfterSignInAsync()
        {
            HeldThroughout &= lifecycle.CurrentCount == 0;
            Encrypted = true;
            return Task.FromResult<string?>(null);
        }
        public Task SignOutAsync() => Task.CompletedTask;
    }
}
