using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

/// <summary>
/// A server's account list for its page and <c>host.accounts</c>, the same on Windows and Linux: each service's first
/// account by its health (<see cref="IProviderConnectionState.Health"/>), in the house order, then Google Voice's numbers
/// (<see cref="VoiceAccountRows"/>). An account not set up is not listed.
/// </summary>
internal sealed record ServerAccountList(Func<string, AccountHealth> Health, bool GoogleRuns, bool GoogleRemovable, IGoogleVoiceAccounts? Voice,
    Func<string?>? GoogleNumber = null, Func<string?>? MessengerName = null, Func<string?>? InstagramName = null, Func<string, Task<string?>>? VoiceSavedNumber = null)
{
    public async Task<IReadOnlyList<ServerAccount>> RowsAsync()
    {
        var rows = new List<ServerAccount>();
        void First(string provider, string scope, bool removable, Func<string?>? name)
        {
            if (Health(scope) is { State: not AccountHealthState.NotSetUp } health) rows.Add(ServerAccount.Of(provider, health, removable, name: name?.Invoke()));
        }
        if (GoogleRuns) First(ServerAccountProviders.GoogleMessages, ProviderScopes.Google, GoogleRemovable, GoogleNumber);
        First(ServerAccountProviders.Messenger, ProviderScopes.Messenger, true, MessengerName);
        First(ServerAccountProviders.Instagram, ProviderScopes.Instagram, true, InstagramName);
        if (Voice is not null) rows.AddRange(await VoiceAccountRows.OfAsync(Voice, Health, VoiceSavedNumber).ConfigureAwait(false));
        return rows;
    }
}
