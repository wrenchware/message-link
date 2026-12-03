using MessageLink.Core.Services;
using MessageLink.Server;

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
        await Task.Delay(50);
        Check(inner.Mutations == 0 && !connect.IsCompleted && !restore.IsCompleted && !signOut.IsCompleted && !encrypted.IsCompleted, "a sign-in went past a removal");
        lifecycle.Release();
        await Task.WhenAll(connect, restore, signOut, encrypted).WaitAsync(TimeSpan.FromSeconds(2));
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
}
