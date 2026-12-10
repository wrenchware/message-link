using MessageLink.App.Services.Helpers;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.GoogleVoice;

// Connection health's Restart for one Voice account: what the paced restart does once a helper has stopped by itself,
// run at once — the saved session started again — by the account's slot (HelperRecovery.RestartAsync). When Google
// refuses that session it stops at Sign in again, as the other services' restarts do: renewing it from the kept browser
// profile is Voice's own recovery, never a restart's. It owns the account's recovery throughout, as that restart does
// (HelperRecoveryPolicy.OneAtATime), so no other replacement starts beside it; and if it fails otherwise, the recovery a
// stopped helper gets takes over, exactly as it would after a crash. It takes no start lock: the start it makes takes
// that itself.
internal sealed partial class GoogleVoiceAccounts
{
    private GoogleVoiceAccount? Listed(string key) => Accounts.FirstOrDefault(account => account.Key == key);

    /// <summary>What a restart answers when Google refused the saved sign-in: only signing in again helps.</summary>
    internal const string RestartSignInRefused = "auth_required";

    /// <summary>Every code as a Voice account's slot reads it (<see cref="HelperRefusals"/>): Google refusing the saved
    /// sign-in waits on a new one, which the browser recovery may still renew; anything else may pass on another
    /// attempt.</summary>
    internal static readonly HelperRefusals Refusals = new("Google Voice", HelperRecoveryPolicy.GoogleVoice, code =>
        code == RestartSignInRefused ? HelperVerdict.SignIn(AccountHealthReasons.SignedOut) : HelperVerdict.Retry);

    /// <summary>Where every Voice account's helper comes from, one per account; a stand-in in the harness.</summary>
    internal IHelperLauncher Launcher { get; init; } = HelperProcesses.Launcher;

    /// <summary>Connection health's Restart for one account, by its key: a replaced account's successor is the one
    /// answered for, whichever account object holds the key at each question.</summary>
    internal IHelperRestartTarget RestartTarget(string key) => new KeyTarget(this, key);

    private sealed class KeyTarget(GoogleVoiceAccounts owner, string key) : IHelperRestartTarget
    {
        public string Name => "gvoice";
        public string? Refusal() => owner.Listed(key) is { IsDisposed: false } account ? account.Helper.RestartRefusal() : "not_started";
        public int MutationsInFlight => owner.Listed(key)?.Helper.MutationsInFlight ?? 0;
        public string? Mark => owner.Listed(key)?.Helper.Mark;

        public async Task<string?> RestartAsync(bool force, string? through = null)
        {
            // Looked up once: an account signed out from here on is the one this restart holds, and answers not_started
            // below.
            if (owner.Listed(key) is not { } account) return "not_started";
            var code = await account.Helper.RestartAsync(force, through);
            // Signed out meanwhile, whichever step noticed it (the slot closed with the account, the start cancelled with
            // it, its session already deleted, the account no longer listed): an account that is gone has nothing to
            // restart.
            return code is not null && account.IsDisposed ? "not_started" : code;
        }
    }

    // What the account's slot decides its availability from: saved while it is listed (one signed out or replaced is
    // gone), and Google's refusal once the browser could not renew it. That refusal is not yet the account's while a
    // later renewal or recovery is under way, which may still answer it. A browser recovery, or the paced restart after
    // a stop, owns the account's recovery, which the slot asks itself; the starts it makes take the start lock
    // themselves, so the lock says nothing of one.
    internal static HelperAccountFacts Facts(GoogleVoiceAccounts owner, GoogleVoiceAccount account) => new(Saved: owner.Accounts.Contains(account))
    {
        Starting = false,
        Refused = account.NeedsSignIn && !account.Helper.Recovery.ReconnectExpected ? RestartSignInRefused : null,
    };
}
