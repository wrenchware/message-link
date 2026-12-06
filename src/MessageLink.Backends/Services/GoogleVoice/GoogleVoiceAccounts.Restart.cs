using MessageLink.App.Services.Helpers;

namespace MessageLink.App.Services.GoogleVoice;

// Connection health's Restart for one Voice account: what the paced restart does once a helper has stopped by itself,
// run at once — the saved session started again. When Google refuses that session it stops at Sign in again, as the
// other services' restarts do: renewing it from the kept browser profile is Voice's own recovery, never a restart's. It
// owns the account's recovery throughout, as that restart does, so no other replacement starts beside it; and if it
// fails otherwise, the recovery a stopped helper gets takes over, exactly as it would after a crash.
internal sealed partial class GoogleVoiceAccounts
{
    private GoogleVoiceAccount? Listed(string key) => Accounts.FirstOrDefault(account => account.Key == key);

    /// <summary>What a restart answers when Google refused the saved sign-in: only signing in again helps.</summary>
    internal const string RestartSignInRefused = "auth_required";

    /// <summary>Where every Voice account's helper comes from, one per account; a stand-in in the harness.</summary>
    internal IHelperLauncher Launcher { get; init; } = HelperProcesses.Launcher;

    /// <summary>Connection health's Restart for one account, by its key: a replaced account's successor is the one
    /// answered for, whichever account object holds the key at each question.</summary>
    internal IHelperRestartTarget RestartTarget(string key) => new KeyTarget(this, key);

    private sealed class KeyTarget(GoogleVoiceAccounts owner, string key) : IHelperRestartTarget
    {
        public string Name => "gvoice";
        public string? Refusal() => owner.RestartRefusal(key);
        public int MutationsInFlight => owner.Listed(key)?.Helper.MutationsInFlight ?? 0;
        public string? Mark => owner.Listed(key)?.Helper.Mark;
        public Task<string?> RestartAsync(bool force, string? through = null) => owner.RestartAsync(key, force, through);
    }

    /// <summary>Why a restart of this account may not run now, as a fixed word, or null when it may.</summary>
    internal string? RestartRefusal(string key) => Listed(key) is { } account ? Refusal(account) : "not_started";

    private static string? Refusal(GoogleVoiceAccount account) => account.IsDisposed ? "not_started"
        : account.NeedsSignIn ? "needs_sign_in"
        // A browser recovery, or the paced restart after a stop: already bringing it back.
        : account.Helper.Recovery.IsOwned ? HelperSlot.Reconnecting
        : null;

    /// <summary>
    /// Stops the account's helper and starts it again from the saved session, run by the account's slot
    /// (HelperRecovery.RestartAsync) through the same resume as its recovery (ResumeAsync). Null once reconnected,
    /// HelperRestarts.Busy when a send began before the helper could be stopped (nothing was stopped), or the fixed
    /// code it failed or was refused with. It owns the account's recovery throughout, as Voice's policy says every
    /// replacement does (HelperRecoveryPolicy.OneAtATime), so it is answered reconnecting while another owns it. It takes
    /// no start lock: the start it makes takes that itself.
    /// </summary>
    internal async Task<string?> RestartAsync(string key, bool force, string? through = null)
    {
        // Looked up once: an account signed out from here on is the one this restart holds, and answers not_started
        // below.
        if (Listed(key) is not { } account) return "not_started";
        var code = await account.Helper.Recovery.RestartAsync(new(new(HelperRecovery.ByUser, HelperResumeKind.Restart) { Forced = force }, force, through)
        {
            Refusal = () => Refusal(account),
            HoldsStart = false,
            Prepare = () =>
            {
                try { _ = account.RecoveryToken; }
                catch (ObjectDisposedException) { return Task.FromResult<string?>("not_started"); }
                return Task.FromResult<string?>(null);
            },
        });
        // Signed out meanwhile, whichever step noticed it (the start cancelled with the account, its session already
        // deleted, the account no longer listed): an account that is gone has nothing to restart.
        return code is not null && account.IsDisposed ? "not_started" : code;
    }
}
