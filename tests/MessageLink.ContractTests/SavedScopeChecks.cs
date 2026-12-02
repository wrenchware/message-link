using System.Runtime.CompilerServices;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static StateImportChecks;

// Google's saved messages are filed by a scope made from the key, so a server that pairs Google as a new device must
// keep serving the PC's scope, the one the pinned key makes, or the PC's Google saved messages vanish. Synthetic
// identities and a scratch folder.
internal static class SavedScopeChecks
{
    public static async Task RunAsync()
    {
        await NewDeviceKeepsTheScopeAsync();
        await NothingInventedAsync();
        await UnpinnedAndSameKeyAsync();
    }

    private const string ServerGoogle = "google-direct:SERVER-PAIRED-AS-A-NEW-DEVICE";
    private static string GoogleScope(string key) => "google:" + NotificationIdentity.ProfileOf(key);

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at SavedScopeChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // The server's own identity as ServerIdentityPort gives it: Google's scope made from the live key when Google is
    // paired, and the other accounts' scopes of their own.
    private sealed class LiveIdentity(string? key, bool googlePaired) : IServerIdentity
    {
        public volatile string? Key = key;
        public volatile bool Paired = googlePaired;
        public bool GooglePaired => Paired;
        public Task<ServerIdentity> ReadAsync(CancellationToken cancellationToken = default)
        {
            var scopes = new List<AccountScope>();
            if (Paired && NotificationIdentity.ProfileOf(Key) is { } profile) scopes.Add(new("google-messages", "google:" + profile));
            scopes.Add(new("messenger", "messenger:SCOPE-OF-THE-SERVERS-ACCOUNT"));
            return Task.FromResult(new ServerIdentity(Paired, Key, scopes));
        }
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public event EventHandler? Changed { add { } remove { } }
    }

    private static (SharedStateStore Store, IServerIdentity Served, string Root) Server(LiveIdentity live)
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-scope-" + Guid.NewGuid().ToString("N"));
        var store = new SharedStateStore(Path.Combine(root, "Server", SharedStateStore.FileName), new Protector());
        return (store, store.AttachSpace(null, live), root);
    }

    private static async Task NewDeviceKeepsTheScopeAsync()
    {
        var live = new LiveIdentity(ServerGoogle, googlePaired: true);
        var (store, served, root) = Server(live);
        try
        {
            // Before the move the server's own pairing is what is served.
            Check((await served.ReadAsync()).SavedScopes.Single(scope => scope.AccountId == "google-messages").Scope == GoogleScope(ServerGoogle));
            var imported = await store.ImportBundleAsync(Bundle(PcKey));
            Check(imported.Status == StateImportStatuses.Done && imported.Pinned);
            var now = await served.ReadAsync();
            // The PC's key, and with it the PC's Google scope, whatever the server pairs (the rows and the saved
            // messages name the PC's).
            Check(now.LocalKey == PcKey && now.GooglePaired, "the pinned key");
            Check(now.SavedScopes.Single(scope => scope.AccountId == "google-messages").Scope == GoogleScope(PcKey), "Google's saved-message scope follows the live key, not the pinned one");
            // Every other account's scope is its own.
            Check(now.SavedScopes.Single(scope => scope.AccountId == "messenger").Scope == "messenger:SCOPE-OF-THE-SERVERS-ACCOUNT" && now.SavedScopes.Count == 2);
            // Paired again as yet another device: still the PC's.
            live.Key = "google-direct:SERVER-PAIRED-AGAIN";
            Check((await served.ReadAsync()).SavedScopes.Single(scope => scope.AccountId == "google-messages").Scope == GoogleScope(PcKey));
            // The scopes stay in the order the server's state keeps them (by account id).
            Check((await served.ReadAsync()).SavedScopes.Select(scope => scope.AccountId).SequenceEqual(["google-messages", "messenger"]));
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(root, true); } catch (IOException) { } }
        Console.WriteLine("PASS A server that pairs Google as a new device keeps serving the PC's Google saved-message scope (made from the pinned key), through further pairings, and leaves every other account's scope alone");
    }

    private static async Task NothingInventedAsync()
    {
        // Google is not paired on the server: it has no Google scope, and the pin does not make one.
        var live = new LiveIdentity("local:unpaired", googlePaired: false);
        var (store, served, root) = Server(live);
        try
        {
            await store.ImportBundleAsync(Bundle(PcKey));
            var now = await served.ReadAsync();
            Check(now.LocalKey == PcKey && !now.GooglePaired && now.SavedScopes.Select(scope => scope.AccountId).SequenceEqual(["messenger"]), "a scope was invented");
            // Paired later: the scope appears, made from the pinned key.
            live.Paired = true;
            live.Key = ServerGoogle;
            Check((await served.ReadAsync()).SavedScopes.Single(scope => scope.AccountId == "google-messages").Scope == GoogleScope(PcKey));
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(root, true); } catch (IOException) { } }
        Console.WriteLine("PASS Where Google is not paired the pin invents no Google scope, and once it is paired the scope is the PC's");
    }

    private static async Task UnpinnedAndSameKeyAsync()
    {
        // No pin: the live identity as it is, scope and all.
        var live = new LiveIdentity(ServerGoogle, googlePaired: true);
        var (_, served, root) = Server(live);
        try
        {
            var before = await served.ReadAsync();
            Check(before.LocalKey == ServerGoogle && before.SavedScopes.Single(scope => scope.AccountId == "google-messages").Scope == GoogleScope(ServerGoogle));
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(root, true); } catch (IOException) { } }
        // Pinned to the very key the server pairs with: nothing to change.
        var same = new LiveIdentity(PcKey, googlePaired: true);
        var (store, servedSame, rootSame) = Server(same);
        try
        {
            await store.ImportBundleAsync(Bundle(PcKey));
            var now = await servedSame.ReadAsync();
            Check(now.LocalKey == PcKey && now.SavedScopes.SequenceEqual((await same.ReadAsync()).SavedScopes), "a pin that is the host's own key changed the scopes");
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(rootSame, true); } catch (IOException) { } }
        Console.WriteLine("PASS With no pin, or a pin that is the host's own key, the scopes are the host's as they were");
    }
}
