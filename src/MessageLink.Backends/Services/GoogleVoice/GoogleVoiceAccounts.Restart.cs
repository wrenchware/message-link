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
    /// Stops the account's helper and starts it again from the saved session. Null once reconnected,
    /// HelperRestarts.Busy when a send began before the helper could be stopped (nothing was stopped), or the fixed
    /// code it failed or was refused with.
    /// </summary>
    internal async Task<string?> RestartAsync(string key, bool force, string? through = null)
    {
        // Looked up once: an account signed out from here on is the one this restart holds, and answers not_started
        // below.
        if (Listed(key) is not { } account) return "not_started";
        if (Refusal(account) is { } refusal) return refusal;
        if (!account.Helper.Recovery.TryOwn()) return HelperSlot.Reconnecting;
        var tag = GoogleVoiceLog.Tag(key);
        var handedOn = false;
        string? code;
        try
        {
            CancellationToken token;
            try { token = account.RecoveryToken; }
            catch (ObjectDisposedException) { return "not_started"; }
            code = await account.Helper.ReplaceAsync(force, through, async sealedHelper =>
            {
                if (sealedHelper is not null) await account.LetGoForRestartAsync(sealedHelper);
                GoogleVoiceLog.Write($"restart account={tag} reason=user forced={force}");
                try
                {
                    var saved = await ReadAsync(Path.Combine(Root, account.Key, "session.protected"));
                    if (saved?.Cookies is not { Count: > 0 }) throw new InvalidOperationException("unreadable");
                    await StartAsync(saved with { ProfileId = account.ProfileId }, account.Key, account, token);
                    GoogleVoiceLog.Write($"restart account={tag} connected reason=user");
                    return null;
                }
                catch (InvalidOperationException failure) when (failure.Message == "auth_required")
                {
                    // Google refused the saved sign-in. The account waits on a sign-in, as when Voice's own recovery
                    // cannot renew it; that recovery is not run from here.
                    GoogleVoiceLog.Write($"restart account={tag} refused reason=user");
                    account.RequireSignIn();
                    return RestartSignInRefused;
                }
                catch (Exception failure) when (failure is not OperationCanceledException)
                {
                    var reason = GoogleVoiceLog.Reason(failure);
                    GoogleVoiceLog.Write($"restart account={tag} failed reason={reason} by=user");
                    // The helper is gone and this one did not come back: the recovery a stopped helper gets takes over.
                    account.Helper.Recovery.Disown();
                    handedOn = true;
                    account.Helper.Recovery.Begin("user_restart_failed");
                    return reason;
                }
            });
        }
        catch (OperationCanceledException) { code = "cancelled"; }
        finally { if (!handedOn) account.Helper.Recovery.Disown(); }
        // Signed out meanwhile, whichever step noticed it (the start cancelled with the account, its session already
        // deleted, the account no longer listed): an account that is gone has nothing to restart.
        return code is not null && account.IsDisposed ? "not_started" : code;
    }
}
