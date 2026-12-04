using MessageLink.App.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

// An added account is listed by its health (its own scope's), as the first accounts are (ServerAccountList).
internal sealed class MultipleAccountAdmin(IServerAdmin original, ProviderAccounts accounts, Func<string, MessageLink.Core.Services.AccountHealth> health) : IServerAdmin
{
    internal Action<string, string?>? Ended { get; set; }
    public Task<ServerStatus> StatusAsync(CancellationToken cancellationToken = default) => original.StatusAsync(cancellationToken);
    public async Task<IReadOnlyList<ServerAccount>> AccountsAsync(CancellationToken cancellationToken = default)
    {
        var result = (await original.AccountsAsync(cancellationToken)).ToList();
        foreach (var account in accounts.Added)
        {
            var service = account.Registration.Service;
            result.Add(ServerAccount.Of(Provider(service), health(account.Scope.ToString()), true, account.Registration.Key, account.Google?.OwnNumber ?? account.Messenger?.OwnName ?? account.Instagram?.AccountName));
        }
        return result;
    }
    internal static string Provider(string service) => service == "google" ? ServerAccountProviders.GoogleMessages : service;
    internal static string Service(string provider) => provider == ServerAccountProviders.GoogleMessages ? "google" : provider;
    public async Task<AccountRemoved> RemoveAccountAsync(string provider, string? key, CancellationToken cancellationToken = default)
    {
        if (provider == ServerAccountProviders.GoogleVoice || string.IsNullOrEmpty(key)) return await original.RemoveAccountAsync(provider, key, cancellationToken);
        var account = accounts.ByKey(key, Service(provider));
        await accounts.RemoveAsync(account.Registration.Key, cancellationToken);
        Ended?.Invoke("account-slot", key);
        return new(true);
    }
}
