using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;

// What an account's kind made for it, for the checks that look at one backend: null when the account is of another kind
// (or removed).
internal static class AccountKindParts
{
    public static GoogleMessagesBackend? GoogleOf(this ProviderAccounts.Account account) => (account as ProviderAccounts.Account<GoogleAccountParts>)?.Backend.Backend;
    public static GoogleSignInKeeper? KeeperOf(this ProviderAccounts.Account account) => (account as ProviderAccounts.Account<GoogleAccountParts>)?.Backend.Keeper;
    public static MessengerBackend? MessengerOf(this ProviderAccounts.Account account) => (account as ProviderAccounts.Account<MessengerBackend>)?.Backend;
    public static InstagramBackend? InstagramOf(this ProviderAccounts.Account account) => (account as ProviderAccounts.Account<InstagramBackend>)?.Backend;
}
