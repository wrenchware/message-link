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
                var selected = server.SignInPorts(account);
                if (account.Google is { } g)
                {
                    var port = new GoogleMessagesAccountPort(g, account.GoogleMedia!);
                    selected = selected with { GoogleAccount = port, RemoteSignIn = browser.SignIn(port, log, google.Guard, g.Files.BrowserProfile),
                        GoogleSignedIn = () => { account.Keeper!.SignedIn(); accounts.NotifyChanged(); } };
                }
                return selected with { AccountSignInEnded = () => signIn.EndAsync().GetAwaiter().GetResult() };
            }, ct);
        });
    }
}
