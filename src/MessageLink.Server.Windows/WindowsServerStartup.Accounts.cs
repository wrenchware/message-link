using Microsoft.Extensions.DependencyInjection;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Protocol;

namespace MessageLink.Server.Windows;

internal sealed partial class WindowsServerStartup
{
    private void ConfigureAccounts()
    {
        var accounts = Services.GetRequiredService<ProviderAccounts>();
        accounts.StartGoogleKeeper = (account, stop) =>
        {
            var signIn = new ServerSignInHost(sta, Services.GetRequiredService<ServerClientState>(),
                async ct => { await account.Google!.DiscoverAsync(ct); }, stop, log,
                () => Host.EventLog.Append(new RealtimeEvent(RealtimeKind.ResyncRequired, Scope: account.Scope.ToString())));
            account.Keeper!.Start(signIn);
            signIn.EndStartupLoad();
        };
        Host.NativeAuthentication = async (service, key, ct) =>
        {
            var provider = service switch { "google-messages" => "google", "messenger" => "messenger", "instagram" => "instagram", "google-voice" => "voice", _ => throw new NotSupportedException() };
            // A missing selection is never permission to replace the original account.
            if (key is null || provider == "voice" && key != "new") throw new InvalidOperationException("account_selection_required");
            // Google Voice adds its numbers itself (IGoogleVoiceAccounts), so its sign-in holds no account here.
            return provider == "voice" ? Target(service, provider, key, null) : await accounts.OpenSignInAsync(provider, key, signIn => Target(service, provider, key, signIn), ct);
        };
    }

    // The sign-in windows' part of one sign-in: the target they finish on, and its end.
    private NativeAuthenticationTarget Target(string service, string provider, string key, ProviderAccounts.AccountSignIn? signIn)
    {
        var accounts = Services.GetRequiredService<ProviderAccounts>();
        var account = signIn?.Account;
        var slot = account?.Registration.Key ?? key;
        bool Valid() => signIn?.Current ?? true;
        var attempt = provider is "google" or "voice" ? GoogleSignInProfile.CreateAttempt(provider == "google" ? GoogleSignInProfile.MessagesService : GoogleSignInProfile.VoiceService) : null;
        var keptProfile = false;
        return new NativeAuthenticationTarget(service, slot, Valid, async (packet, progress, token) =>
        {
            if (!Valid() || packet.Service != service || packet.Slot != slot) throw new InvalidOperationException("account_removed");
            var cookies = packet.Cookies ?? throw new InvalidOperationException("cookies_missing");
            if (provider is "google" or "voice")
            {
                var profileService = provider == "google" ? GoogleSignInProfile.MessagesService : GoogleSignInProfile.VoiceService;
                if (packet.Profile is null || !GoogleSignInProfile.TryOpen(packet.Profile, out var profile, profileService) || profile is null)
                    throw new InvalidOperationException("profile_missing");
                await using var result = new GoogleSignInResult(cookies, profile);
                if (provider == "google")
                {
                    var backend = account!.Google!;
                    // The page's Sign in again is also how a pairing is made again once the phone has removed this
                    // server: this page has no "Pair as a new device" of its own. The backend chooses renewing or
                    // pairing once the sign-in has its turn (GoogleSignInPlan).
                    await backend.SignInAsync(cookies, progress, token, pairIfRenewalCannot: true);
                    if (!Valid()) throw new InvalidOperationException("account_removed");
                    await backend.Files.BrowserProfile.KeepAsync(result);
                    keptProfile = backend.Files.BrowserProfile.Id == result.ProfileId;
                    account.Keeper!.SignedIn();
                }
                else
                {
                    await Services.GetRequiredService<IGoogleVoiceAccounts>().AddAsync(cookies, result.ProfileId, token);
                    result.TransferProfileOwnership();
                    keptProfile = true;
                }
            }
            else
            {
                var selected = Host.Services with
                {
                    MessengerAccount = new MessengerAccount(account!.Messenger ?? Services.GetRequiredService<MessengerBackend>()),
                    InstagramAccount = new InstagramAccountLifecycle(account.Instagram ?? Services.GetRequiredService<InstagramBackend>())
                };
                // The sign-in holds the account's lifecycle lock across the connect and encryption, as the start's
                // restore and a removal do, so neither runs in the middle of it.
                await account.Lifecycle.WaitAsync(token);
                try { await RemoteSignInFinish.ConnectAsync(selected, provider, cookies, progress, log, token); }
                finally { account.Lifecycle.Release(); }
            }
            if (signIn is not null) await signIn.EndAsync();
            accounts.NotifyChanged();
        }, attempt?.Id, async () => { try { if (!keptProfile && attempt is not null) await attempt.DeleteAsync(); } finally { if (signIn is not null) await signIn.EndAsync(); } });
    }
}
