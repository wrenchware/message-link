using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Services;

namespace MessageLink.App.Services;

// Each service's helper slot, for Connection health's Restart, with who is signing in to it. A sign-in the caller says
// it is running (Messenger's or Instagram's Connect, adding a Voice account) refuses it the same way the backend's own
// state does; Google's invisible refresh is the account's keeper's, asked here.
internal static class HelperRestartTargets
{
    // firstGoogle: whether this host runs its first Google Messages account (a Linux image without its own browser
    // doesn't; its added accounts still restart).
    public static (IHelperRestartTarget Target, Func<bool> SigningIn)? For(ConnectionScope scope, ProviderAccounts accounts, GoogleVoiceAccounts voice, bool signingIn, bool firstGoogle)
    {
        if (scope.Service == ServiceTags.GoogleVoice) return (voice.RestartTarget(scope.Account!), () => signingIn);
        if (scope is { Account: null } && scope.Service == ServiceTags.GoogleMessages && !firstGoogle) return null;
        if (accounts.Of(scope) is not { } account) return null;
        if (account.Google is { } google) return (google.Helper, () => account.Keeper!.Recovering);
        if (account.Messenger is { } messenger) return (messenger.Helper, () => signingIn);
        if (account.Instagram is { } instagram) return (instagram.Helper, () => signingIn);
        return null;
    }
}

// Connection health's Restart as the server serves it (IHelperRestarter): the targets above under one HelperRestarts,
// which keeps the one-at-a-time rule and the restart log across every client of this host. Only the client knows
// whether a sign-in window of its own is open, so that arrives as a flag; the server's own refusals (the backend's
// state, the keeper's recovery) are asked here. The Hold that keeps the client's Connect and Sign out still while a
// restart runs is the client's to take: its calls reach this server through their own (journaled) methods, and the
// backend refuses them while it restarts.
internal sealed class ServerHelperRestarter(ProviderAccounts accounts, GoogleVoiceAccounts voice, HelperRestarts restarts, bool firstGoogle = true) : IHelperRestarter
{
    // The scope is a client's string and goes no further than the table and the running set, so its size is all that is
    // checked.
    internal const int MaxScopeLength = 128;

    public ServerHelperRestarter(ProviderAccounts accounts, GoogleVoiceAccounts voice, Action<string> log, bool firstGoogle = true)
        : this(accounts, voice, new HelperRestarts(TimeProvider.System, log), firstGoogle) { }

    public async Task<HelperRestartResult> RestartAsync(string scope, bool signingIn, bool force, string? token = null, bool settle = false)
    {
        var target = scope.Length <= MaxScopeLength && ConnectionScope.Parse(scope) is { } parsed
            ? HelperRestartTargets.For(parsed, accounts, voice, signingIn, firstGoogle) : null;
        // A scope no helper serves, an account no longer here, or Google's first account on a server that doesn't run
        // it: said as the refusals the window already words.
        if (target is not { } found) return new("refused", HelperRestartScope.Service(scope) is null ? "unknown_scope" : "not_started", 0);
        return await restarts.RunAsync(scope, found.Target, settle, force, token, found.SigningIn).ConfigureAwait(false);
    }
}
