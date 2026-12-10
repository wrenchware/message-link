using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Server;
using MessageLink.Protocol;

namespace MessageLink.Server.Linux;

internal static partial class LinuxServerStartup
{
    // Only the host with its own sign-in browser can add accounts on its page.
    private static void ConfigureSignIn(ComposedServer server, LinuxGoogle? google, Action<string> log)
    {
        if (google?.Chrome is not { SignInOffered: true } browser) return;
        var accounts = server.Services.GetRequiredService<ProviderAccounts>();
        server.Host.ConfigureAccountSignIn((service, key, ct) =>
        {
            // The page here names no key for a first account, which signs in on the host's own ports (Google's keeps its
            // browser profile), never on the added accounts' ports below.
            if (key == ProviderAccounts.FirstKey) throw new ArgumentException("Choose an added account.");
            return accounts.OpenSignInAsync(service, key, signIn =>
            {
                var account = signIn.Account;
                var selected = server.SignInPorts(account) with { AccountSignInEnded = () => signIn.EndAsync().GetAwaiter().GetResult() };
                // A kind that keeps a browser profile (Google Messages) signs in in the server's own Chrome, on that
                // profile; Messenger and Instagram on the host's own Meta sign-in.
                if (account.Kind.ProfileService is null) return selected;
                return selected with { RemoteSignIn = browser.SignIn(selected.GoogleAccount!, log, google.Guard, GoogleMessagesKind.Of(account).Backend.Files.BrowserProfile),
                    GoogleSignedIn = () => { account.Kind.SignedIn(account); accounts.NotifyChanged(); } };
            }, ct);
        });
    }
}
