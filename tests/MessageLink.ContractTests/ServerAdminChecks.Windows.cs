using MessageLink.Core.Services;
using MessageLink.Protocol;

// The Windows server's administration (ServerAdmin with the PC's words) over the same fakes as the Linux one's: what it
// lists, and that a removal is the account's own sign-out on this PC. Run from WindowsServerChecks.
internal static partial class ServerAdminChecks
{
    // Each provider's lifecycle lock, free, for an administration whose lock nothing else takes.
    private static readonly Dictionary<string, SemaphoreSlim> PcGates = [];
    private static SemaphoreSlim PcGate(string provider) { lock (PcGates) return PcGates.TryGetValue(provider, out var gate) ? gate : PcGates[provider] = new(1, 1); }

    internal static async Task WindowsAdminAsync()
    {
        var lines = new List<string>();
        var messenger = new Messenger { Saved = true, Connected = true };
        var instagram = new Instagram { Saved = true };
        var voice = new Voice { Accounts = [new GoogleVoiceAccountState("voice-1", "+15550100", "connected", null, true)] };
        var paired = true;
        var googleState = GoogleState();
        var ended = new List<string>();
        var admin = new MessageLink.Server.ServerAdmin(new("1.2.3", MessageLink.Server.ServerAdminHost.Windows(DateTimeOffset.UnixEpoch), messenger, instagram, voice,
            VoiceRuns: true, GoogleRuns: true, () => paired, PcGate, scope => scope switch
            {
                ProviderScopes.Google => paired ? AccountHealth.OfGoogle(googleState.Link(false)) : AccountHealth.NotSetUp,
                ProviderScopes.Messenger => messenger.State.Connected ? AccountHealth.Connected : messenger.State.Saved ? AccountHealth.Reconnecting : AccountHealth.NotSetUp,
                ProviderScopes.Instagram => instagram.State.Connected ? AccountHealth.Connected : instagram.State.Saved ? AccountHealth.Reconnecting : AccountHealth.NotSetUp,
                _ => voice.Accounts.Any(account => ProviderScopes.Voice(account.Key) == scope) ? AccountHealth.Connected : AccountHealth.GaveUp,
            }, lines.Add)) { Ended = (account, key) => ended.Add(account + ":" + key) };
        Check((await admin.StatusAsync()) is { App: "1.2.3", Channel: "windows", ChromeSandbox: null, Revision: null, Built: null, Protocol: ProtocolVersion.Current });
        var accounts = await admin.AccountsAsync();
        Check(accounts.Select(account => account.Provider + "/" + account.State + "/" + account.Removable).SequenceEqual([
            $"{ServerAccountProviders.GoogleMessages}/{ServerAccountStates.Paired}/False", $"{ServerAccountProviders.Messenger}/{ServerAccountStates.Connected}/True",
            $"{ServerAccountProviders.Instagram}/{ServerAccountStates.Saved}/True", $"{ServerAccountProviders.GoogleVoice}/{ServerAccountStates.Connected}/True"]), "the accounts listed");
        Check(accounts[2].Name == "someone" && accounts[3] is { Key: "voice-1", Name: "+15550100" });
        Check(accounts[0].Reason == AccountHealthReasons.PhoneUnavailable, "a Google pairing nothing doubts was not listed as its phone away");
        // Removed on the phone, or its sign-in refused: not Paired, which would contradict Settings' "sign in again".
        googleState = GoogleState(signInExpired: true);
        Check((await admin.AccountsAsync())[0] is { Provider: ServerAccountProviders.GoogleMessages, State: ServerAccountStates.Saved, Removable: false, Reason: AccountHealthReasons.SignInExpired },
            "a Google sign-in that needs renewing listed as paired");
        googleState = GoogleState(pairingLost: true);
        Check((await admin.AccountsAsync())[0] is { State: ServerAccountStates.Saved, Reason: AccountHealthReasons.PairingLost }, "a pairing the phone removed listed as paired");
        googleState = GoogleState();
        // Google Messages is unpaired on the phone; the others are their own sign-out here, once.
        var refused = false;
        try { await admin.RemoveAccountAsync(ServerAccountProviders.GoogleMessages, null); }
        catch (InvalidOperationException) { refused = true; }
        Check(refused && lines.Contains("server account remove refused provider=google-messages reason=not_offered"));
        Check((await admin.RemoveAccountAsync(ServerAccountProviders.Messenger, null)).Removed && messenger.SignOuts == 1 && !(await admin.RemoveAccountAsync(ServerAccountProviders.Messenger, null)).Removed);
        Check((await admin.RemoveAccountAsync(ServerAccountProviders.Instagram, null)).Removed && instagram.SignOuts == 1);
        Check(!(await admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, "other")).Removed && (await admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, "voice-1")).Removed
            && voice.SignedOut.SequenceEqual(["voice-1"]));
        // A saved number that never came back at the start is removed as a listed one is.
        voice.Saved.Add("voice-2");
        Check((await admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, "voice-2")).Removed && voice.SignedOut.SequenceEqual(["voice-1", "voice-2"]),
            "a saved number that never came back was not removed");
        // Signed in again while it was removed: the new sign-in keeps what the server holds of the number.
        voice.Saved.Add("voice-3");
        voice.SignedInAgain = "voice-3";
        Check((await admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, "voice-3")).Removed
            && lines.Contains("server account remove provider=google-voice outcome=removed kept=signed_in_again"), "a number signed in again was not kept");
        // A Voice number's sign-out forgets what the host kept of it itself (VoiceSignOutChecks).
        Check(ended.SequenceEqual(["messenger:", "instagram:"]), "what the host kept was not told of the removals");
        Check(lines.All(line => !line.Contains("+1555", StringComparison.Ordinal) && !line.Contains("someone", StringComparison.Ordinal)), "a name or number was logged");
        Console.WriteLine("PASS The Windows server's administration lists its accounts, removes each by its own sign-out on this PC (Google Messages is unpaired on the phone), and logs no name");
    }
}
