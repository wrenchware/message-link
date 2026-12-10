using Microsoft.Extensions.DependencyInjection;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Protocol;

namespace MessageLink.Server.Windows;

internal static partial class WindowsServerStartup
{
    // The PC's sign-in windows (NativeAuthentication): what each finishes on.
    private static void ConfigureSignIn(ComposedServer server, Action<string> log)
    {
        var accounts = server.Services.GetRequiredService<ProviderAccounts>();
        server.Host.NativeAuthentication = async (service, key, ct) =>
        {
            var kind = accounts.Kinds.FirstOrDefault(kind => kind.SignInService == service) ?? throw new NotSupportedException();
            // A missing selection is never permission to replace the original account. A kind with no slots (Google
            // Voice) adds its numbers itself (IGoogleVoiceAccounts), so its sign-in holds no account here.
            if (key is null || kind is not SlotAccountKind && key != "new") throw new InvalidOperationException("account_selection_required");
            return kind is not SlotAccountKind ? Target(server, log, kind, key, null)
                : await accounts.OpenSignInAsync(kind.Service, key, signIn => Target(server, log, kind, key, signIn), ct);
        };
    }

    // The sign-in windows' part of one sign-in: the target they finish on, and its end.
    private static NativeAuthenticationTarget Target(ComposedServer server, Action<string> log, AccountKind kind, string key, ProviderAccounts.AccountSignIn? signIn)
    {
        var accounts = server.Services.GetRequiredService<ProviderAccounts>();
        var service = kind.SignInService;
        var account = signIn?.Account;
        var slot = account?.Registration.Key ?? key;
        bool Valid() => signIn?.Current ?? true;
        var attempt = kind.ProfileService is { } profiled ? GoogleSignInProfile.CreateAttempt(profiled) : null;
        var keptProfile = false;
        return new NativeAuthenticationTarget(service, slot, Valid, async (packet, progress, token) =>
        {
            if (!Valid() || packet.Service != service || packet.Slot != slot) throw new InvalidOperationException("account_removed");
            var cookies = packet.Cookies ?? throw new InvalidOperationException("cookies_missing");
            // A kind whose sign-in keeps a browser profile (Google Messages, Google Voice) hands over that profile with
            // its cookies; Messenger and Instagram connect with the cookies alone.
            if (kind.ProfileService is { } profileService)
            {
                if (packet.Profile is null || !GoogleSignInProfile.TryOpen(packet.Profile, out var profile, profileService) || profile is null)
                    throw new InvalidOperationException("profile_missing");
                await using var result = new GoogleSignInResult(cookies, profile);
                if (account is not null)
                {
                    var backend = GoogleMessagesKind.Of(account).Backend;
                    // The page's Sign in again is also how a pairing is made again once the phone has removed this
                    // server: this page has no "Pair as a new device" of its own. The backend chooses renewing or
                    // pairing once the sign-in has its turn (GoogleSignInPlan).
                    await backend.SignInAsync(cookies, progress, token, pairIfRenewalCannot: true);
                    if (!Valid()) throw new InvalidOperationException("account_removed");
                    await backend.Files.BrowserProfile.KeepAsync(result);
                    keptProfile = backend.Files.BrowserProfile.Id == result.ProfileId;
                    account.Kind.SignedIn(account);
                }
                else
                {
                    await server.Services.GetRequiredService<IGoogleVoiceAccounts>().AddAsync(cookies, result.ProfileId, token);
                    result.TransferProfileOwnership();
                    keptProfile = true;
                }
            }
            // The account's own port, under its lifecycle lock across the connect and encryption.
            else await RemoteSignInFinish.ConnectAsync(server.SignInPorts(account!), kind.Service, cookies, progress, log, token);
            if (signIn is not null) await signIn.EndAsync();
            accounts.NotifyChanged();
        }, attempt?.Id, async () => { try { if (!keptProfile && attempt is not null) await attempt.DeleteAsync(); } finally { if (signIn is not null) await signIn.EndAsync(); } });
    }
}
