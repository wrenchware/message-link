using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Protocol;

namespace MessageLink.Server.Linux;

/// <summary>
/// The Linux server with Google Messages (<c>MESSAGES_GOOGLE=1</c>, <see cref="LinuxGoogle"/>): the Windows server's
/// Google wiring (<c>src/MessageLink.Server.Windows/WindowsServerStartup.cs</c>) on Linux: its ports and sign-ins, its
/// restore and restart, and the threads and Chrome beside the sign-in keepers the composed server starts (its feed is
/// the composition's, ServerFeeds). A server not started to restore never gets here: <see cref="LinuxGoogle.Prepare"/> refuses Google
/// Messages then (<c>no_restore</c>), since a client's sign-in would seed a browser profile that no keeper renews.
/// Instagram runs as it does without it; Google Voice stays refused.
/// </summary>
internal static partial class LinuxServerStartup
{
    // Google Voice's slot too when it runs here (beside the server's own Chrome): a client's restore of it is then the
    // host's own, as on the Windows server.
    private static RestoreOnce GoogleRestores(bool voiceRuns) => new(voiceRuns ? [RestoreOnce.Messenger, RestoreOnce.Instagram, RestoreOnce.Google, RestoreOnce.Voice]
        : [RestoreOnce.Messenger, RestoreOnce.Instagram, RestoreOnce.Google]);

    // The real restarter with Google's backend in it; the account keeps a browser profile of this host's own at every
    // sign-in a client hands over. With Google Voice running (the server's own Chrome), its accounts are the real ones,
    // behind a port that refuses the hand-over of cookies from a client.
    private static ServerUnavailablePorts GooglePorts(LinuxGoogle withGoogle, IGoogleMessagesAccount account,
        GoogleVoiceAccounts voice, IGoogleVoiceAccounts voicePort, Action<string> log, ProviderAccounts accounts) =>
        UnavailableProviders.PortsWithGoogle(new ServerHelperRestarter(accounts, log),
            new ProfileKeepingGoogleAccount(account, withGoogle.Browser, withGoogle.Guard, refuseHandOver: withGoogle.RefusesHandOver), withGoogle.VoiceRuns ? voicePort : null);

    // A sign-in in the server's own browser, only with a headed browser: it pairs through the backend's own account,
    // since it keeps the profile it signed in with itself and a profile seeded from cookies
    // (ProfileKeepingGoogleAccount) would replace it. Null when the host has no headed browser; the client then signs
    // in in its own window. With the server's own Chrome the same window signs a Google Voice account in too (protocol
    // 15): one object serves both, so only one sign-in runs at a time, and the Voice one adds the account to the real
    // accounts (voicePort), never through the port that refuses a client's cookies. Messenger and Instagram too
    // (protocol 27), in the same Chrome and window on a throwaway profile each time: the same object again, so a Meta
    // sign-in and a Google one never run at once. Only where the server's own Chrome offers its sign-in at all;
    // elsewhere a PC signs them in in its own window.
    private static RemoteSignIns RemoteSignIn(LinuxGoogle? withGoogle, IGoogleMessagesAccount? account,
        IGoogleVoiceAccounts voicePort, Action<string> log)
    {
        if (account is null || withGoogle is null) return new(null, null, null);
        // Signed in by hand in the server's own Chrome, which stays running (MESSAGES_GOOGLE_CHROME=1).
        if (withGoogle.Chrome is { } chrome)
        {
            var signIn = chrome.SignIn(account, log, withGoogle.Guard);
            return new(signIn, signIn?.ForVoice(voicePort), signIn?.ForMeta(withGoogle.SignInProfilesRoot));
        }
        return new(withGoogle.SignIn is { } launcher ? new RemoteGoogleSignIn(launcher, withGoogle.Browser, account, log, withGoogle.Guard) : null, null, null);
    }

    /// <summary>
    /// The image's keepers (<see cref="IServerKeepers"/>): the first account's on a thread of its own and the added
    /// accounts' on another (<see cref="SerialQueue"/>), since a keeper's state is a single thread's and there is no
    /// browser thread to borrow here. With the server's own Chrome it runs beside them: up on its kept profile once the
    /// first account's keeper has started, with the 100-minute reload that renews each account's sign-in in place, and
    /// closed gently at the stop so its cookies and state are on disk.
    /// </summary>
    private sealed class LinuxKeepers(LinuxGoogle? google, Action<string> log) : IServerKeepers
    {
        private readonly Lazy<SerialQueue> first = new(() => new SerialQueue("Google sign-in", log));
        private readonly Lazy<SerialQueue> added = new(() => new SerialQueue("Account sign-in", log));
        private CancellationTokenSource? chromeStop;

        public bool PostFirst(Action work) => first.Value.TryEnqueue(work);
        public bool PostAdded(Action work) => added.Value.TryEnqueue(work);

        // Neither waits for anything: a sign-in that is not there yet starts Chrome itself.
        public void FirstStarted(GoogleMessagesBackend account, CancellationToken stop)
        {
            if (google?.Chrome is not { } chrome) return;
            chromeStop = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var token = chromeStop.Token;
            _ = Task.Run(async () =>
            {
                try { await chrome.StartKeptAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception failure) { log($"google chrome start=failed type={failure.GetType().Name}"); }
            });
            var loop = new ChromeRenewalLoop(chrome.Browser, new BackendRenewalTarget(account), log);
            _ = Task.Run(() => loop.RunAsync(token));
        }

        // The added account's profile in the same Chrome, closed before its profile changes.
        public void AddedStarting(ProviderAccounts.Account account, CancellationToken stop)
        {
            if (google?.Chrome is not { } chrome) return;
            var backend = GoogleMessagesKind.Of(account).Backend;
            backend.Files.BrowserProfile.BeforeChange = () => chrome.Chrome.StopAsync();
            _ = Task.Run(() => new ChromeRenewalLoop(chrome.Browser, new BackendRenewalTarget(backend), log).RunAsync(stop));
        }

        // Stops the reload loop; bounded. Safe when Chrome was never started.
        public async Task StopAsync()
        {
            try { chromeStop?.Cancel(); } catch (ObjectDisposedException) { }
            if (google?.Chrome is not { } chrome) return;
            try { await chrome.Chrome.StopAsync().WaitAsync(TimeSpan.FromSeconds(25)).ConfigureAwait(false); }
            catch (TimeoutException) { log("google chrome stop=still_running"); }
            catch (Exception failure) { log($"google chrome stop=failed type={failure.GetType().Name}"); }
        }

        public void Dispose()
        {
            if (first.IsValueCreated) first.Value.Dispose();
            if (added.IsValueCreated) added.Value.Dispose();
        }
    }
}
