using System.Reflection;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

// Google Messages is removed from the server's page, so it can be unpaired from the server side and not only on the
// phone (a server whose phone had unpaired it would keep trying the dead pairing until a renewal failed). The phone is
// asked to drop the server when the helper is connected; the pairing is forgotten whatever the answer. The pages'
// half is ServerAdminChecks.GoogleRemove.
internal static class GoogleRemoveChecks
{
    // The real backend over a scratch folder with its own account key, so its clock and browser profile are the
    // folder's and nothing outside it is touched.
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-google-remove-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var protector = new StateImportChecks.Protector();
            var slot = new ProviderAccountSlot(new string('c', 32), root);
            var tokens = new GoogleSessionProfile(protector, slot);
            var state = new SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector);
            using var google = new GoogleMessagesBackend(new GoogleArchive(new MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens, new PrivateState(state, tokens), protector, slot);
            Check(await google.RemoveAsync() == GoogleMessagesBackend.Removal.None, "nothing paired was removed");
            Directory.CreateDirectory(Path.GetDirectoryName(google.Files.SessionFile)!);
            await File.WriteAllBytesAsync(google.Files.SessionFile, [1, 2, 3]);
            await File.WriteAllBytesAsync(google.Files.SessionFile + ".previous", [4, 5, 6]);
            await google.Files.Clock.RecordAsync(DateTimeOffset.UtcNow);
            // The phone has removed the server, so its sign-in is refused and nothing can connect.
            var signIn = (GoogleSignInState)typeof(GoogleMessagesBackend).GetField("signIn", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(google)!;
            signIn.Expire(DateTimeOffset.UtcNow, refreshListening: false, out _);
            Check(google.SignInExpired && google.Files.SessionSaved && google.Files.Clock.MadeAt is not null, "the scratch pairing was not set up");
            Check(await google.RemoveAsync() == GoogleMessagesBackend.Removal.NotConnected, "a pairing nothing was connected to waited for the phone");
            Check(!google.Files.SessionSaved && google.Files.Clock.MadeAt is null, "the pairing or its sign-in's age was kept");
            Check(!File.Exists(google.Files.SessionFile + ".previous"), "the pairing a new device replaced was kept");
            Check(!google.SignInExpired && !google.PairingLost && !google.CanReceive, "a removed pairing still says it needs signing in");
            Check(await google.RemoveAsync() == GoogleMessagesBackend.Removal.None, "a second removal found something");
            // While signing in: the server's own invisible renewal is ended (a Remove during one would be
            // refused), a person's sign-in refuses it.
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var signingIn = typeof(GoogleMessagesBackend).GetField("signingIn", flags)!;
            var renewalField = typeof(GoogleMessagesBackend).GetField("invisibleRenewal", flags)!;
            signingIn.SetValue(google, true);
            var refused = false;
            try { await google.RemoveAsync(); }
            catch (MessageLink.Core.Backend.BackendException busy) when (busy.Failure == MessageLink.Core.Backend.BackendFailure.NotReady) { refused = true; }
            Check(refused, "a removal tore away a sign-in a person is making");
            using var renewal = new CancellationTokenSource();
            renewalField.SetValue(google, renewal);
            Check(await google.RemoveAsync() == GoogleMessagesBackend.Removal.None && renewal.IsCancellationRequested, "a removal waited for the server's own renewal");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        Console.WriteLine("PASS Removing Google Messages forgets the pairing and its sign-in's age, clears an expired sign-in, and asks the phone only over a connection");
    }

    private static void Check(bool condition, string what)
    {
        if (!condition) throw new Exception("Google removal: " + what);
    }
}
