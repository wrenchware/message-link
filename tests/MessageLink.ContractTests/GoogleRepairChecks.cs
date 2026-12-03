using MessageLink.App.Services.GoogleMessages;

// Sign in again on the Windows server page is also how Google Messages is paired again once the phone has removed the
// server. When the server's own renewal has just failed (phone_unavailable) as the person's sign-in gets its turn,
// that sign-in goes straight to pairing rather than renewing again, which would put off the emoji by two failed
// minutes.
internal static class GoogleRepairChecks
{
    public static Task RunAsync()
    {
        // A sign-in someone is watching, after the renewal ahead of it found the phone gone: straight to the emoji.
        Check(GoogleSignInPlan.Fresh(asNewDevice: false, saved: true, qrSession: false, pairIfRenewalCannot: true, pairingLost: false, previousFailure: "phone_unavailable"),
            "a watched sign-in after a renewal ended phone_unavailable pairs afresh");
        Check(GoogleSignInPlan.Fresh(false, true, false, true, pairingLost: true, previousFailure: null), "a watched sign-in with the pairing known lost pairs afresh");
        // Otherwise it renews first: a healthy pairing with an expired sign-in needs no emoji.
        Check(!GoogleSignInPlan.Fresh(false, true, false, true, false, previousFailure: null), "a watched sign-in renews a pairing nothing says is gone");
        Check(!GoogleSignInPlan.Fresh(false, true, false, true, false, previousFailure: "authentication_required"),
            "stale cookies in the renewal before do not stop a renewal with the person's fresh ones");
        Check(!GoogleSignInPlan.Fresh(false, true, false, true, false, previousFailure: "wrong_account"), "a different account before is no reason to pair");
        // The invisible renewal never pairs, whatever happened before.
        Check(!GoogleSignInPlan.Fresh(false, true, false, pairIfRenewalCannot: false, pairingLost: true, previousFailure: "phone_unavailable"),
            "a sign-in nobody watches never chooses pairing");
        Check(GoogleSignInPlan.Fresh(true, true, false, false, false, null) && GoogleSignInPlan.Fresh(false, false, false, false, false, null)
            && GoogleSignInPlan.Fresh(false, true, true, false, false, null), "asked for, nothing saved, or a QR pairing: a new pairing");

        // This sign-in's own renewal failed.
        Check(GoogleSignInPlan.PairAfterFailedRenewal(true, renewed: true, cancelled: false, pairingLost: false, failure: "phone_unavailable"), "phone_unavailable goes on to pairing");
        Check(GoogleSignInPlan.PairAfterFailedRenewal(true, true, false, false, "authentication_required"), "Google refusing the person's own sign-in goes on to pairing");
        Check(GoogleSignInPlan.PairAfterFailedRenewal(true, true, false, pairingLost: true, failure: null), "a pairing found lost goes on to pairing");
        Check(!GoogleSignInPlan.PairAfterFailedRenewal(true, true, false, false, "wrong_account"), "a different Google account is never paired over the one there");
        Check(!GoogleSignInPlan.PairAfterFailedRenewal(true, true, cancelled: true, false, "phone_unavailable"), "a closed window stops there");
        Check(!GoogleSignInPlan.PairAfterFailedRenewal(true, renewed: false, false, false, "phone_unavailable"), "a failed pairing is not tried twice");
        Check(!GoogleSignInPlan.PairAfterFailedRenewal(false, true, false, true, "phone_unavailable"), "the invisible renewal never pairs");

        // Another Google account than the paired one is an account refusal, which the server page and the sign-in
        // window say as it is; the helper's other refusals are not, and keep each face's plain line.
        Check(GoogleMessagesBackend.SignInFailure("wrong_account") is MessageLink.App.Services.AccountRefusedException
        {
            Refusal: MessageLink.App.Services.AccountRefusal.GoogleWrongAccount, Failure: MessageLink.Core.Backend.BackendFailure.AuthenticationRequired,
            Message: "Sign in with the same Google account already paired with this app.",
        }, "a different Google account is not an account refusal");
        Check(GoogleMessagesBackend.SignInFailure("pairing_lost") is not MessageLink.App.Services.AccountRefusedException
            && GoogleMessagesBackend.SignInFailure("unknown-code") is not MessageLink.App.Services.AccountRefusedException, "another helper refusal became an account refusal");

        // The decision is taken inside the backend, after the sign-in has its turn, and the page asks for it rather
        // than deciding.
        var repo = FindRepository();
        var backend = File.ReadAllText(Path.Combine(repo, "src", "MessageLink.Backends", "Services", "GoogleMessages", "GoogleMessagesBackend.Authentication.cs"));
        var page = File.ReadAllText(Path.Combine(repo, "src", "MessageLink.Server.Windows", "WindowsServerStartup.Accounts.cs"));
        var gate = backend.IndexOf("await Helper.EnterAsync(token);", StringComparison.Ordinal);
        Check(gate > 0 && backend.IndexOf("GoogleSignInPlan.Fresh(", StringComparison.Ordinal) > gate, "the backend chooses after waiting its turn");
        Check(page.Contains("pairIfRenewalCannot: true", StringComparison.Ordinal) && !page.Contains("PairingLost", StringComparison.Ordinal),
            "the Windows page asks for a watched sign-in and decides nothing itself");
        Console.WriteLine("PASS Google Messages Sign in again pairs afresh at once when the renewal before it found the phone gone");
        StaysRefused(repo);
        return Task.CompletedTask;
    }

    // A pairing removed on the phone: Google's markers expire the sign-in during a connect, and that connect then ends
    // on the phone's silence (backend_unavailable). Were its failure to decide authenticationRequired alone, clearing
    // the expiry's, the server would reconnect to the dead pairing every two to five minutes for as long as it ran.
    private static void StaysRefused(string repo)
    {
        var state = new GoogleSignInState();
        Check(!state.StillRefused(refusedNow: false) && state.StillRefused(refusedNow: true), "a connect's own refusal decides while nothing else is known");
        state.Expire(DateTimeOffset.UtcNow, refreshListening: false, out _);
        Check(state.StillRefused(refusedNow: false), "a connect that failed for another reason cleared an expired sign-in");
        var lost = new GoogleSignInState();
        lost.LosePairing();
        Check(lost.StillRefused(refusedNow: false), "a connect that failed for another reason cleared a lost pairing");
        state.SignedIn();
        Check(!state.StillRefused(refusedNow: false), "a renewed sign-in still counts as refused");
        var backend = File.ReadAllText(Path.Combine(repo, "src", "MessageLink.Backends", "Services", "GoogleMessages", "GoogleMessagesBackend.cs"));
        Check(backend.Contains("authenticationRequired=signIn.StillRefused(failure.Failure==BackendFailure.AuthenticationRequired);", StringComparison.Ordinal),
            "the connect's failure is weighed with what is already known");
        Console.WriteLine("PASS A Google Messages connect that fails for another reason keeps an expired sign-in or lost pairing, so the server stops reconnecting");
    }

    private static void Check(bool condition, string what)
    {
        if (!condition) throw new Exception("Google repair: " + what);
    }

    private static string FindRepository()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "MessageLink.slnx"))) return dir.FullName;
        throw new Exception("Repository not found.");
    }
}
