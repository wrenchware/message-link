using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>
/// One card of Settings → Troubleshooting › Connection health: the scope its helper serves, its title (the account and
/// how it stands), and whether it offers Restart, which it does for an account that is set up.
/// </summary>
public sealed record ConnectionHealthCard(string Scope, string Title, bool OffersRestart);

/// <summary>
/// Which helpers Connection health has a card for, and in what order: each helper service's first account by the
/// service's name, each added Messenger and Instagram account after its service's first by the name its Connections row
/// gives it (<see cref="ConnectionRows.AddedOf"/>, the same loaded accounts), then each Google Voice number. Every card
/// is read by its own scope, so an added account is connected, set up and restarted apart from its service's first.
/// </summary>
public static class ConnectionHealthCards
{
    /// <param name="loaded">The accounts the window loaded for Connections.</param>
    /// <param name="voiceKeys">The Voice accounts the server knows, in its order.</param>
    public static IReadOnlyList<ConnectionHealthCard> For(IEnumerable<ChatAccount> loaded, IReadOnlyList<string> voiceKeys, IProviderConnectionState connections)
    {
        var accounts = loaded.ToArray();
        var sources = new List<(string Name, string Scope)>();
        foreach (var tag in ServiceTags.All.Where(tag => tag.HasHelper && !tag.ScopedByAccount))
        {
            sources.Add((tag.Name, tag.Prefix));
            if (tag != ServiceTags.Messenger && tag != ServiceTags.Instagram) continue;
            foreach (var account in ConnectionRows.AddedOf(accounts, tag.Name))
                sources.Add(($"{tag.Name} ({account.DisplayName})", new ConnectionScope(tag, AccountNamespace.KeyOf(account.Id)).ToString()));
        }
        var voice = ServiceTags.GoogleVoice;
        for (var index = 0; index < voiceKeys.Count; index++) sources.Add(($"{voice.Name} {index + 1}", new ConnectionScope(voice, voiceKeys[index]).ToString()));
        return [.. sources.DistinctBy(source => source.Scope, StringComparer.Ordinal).Select(source =>
        {
            var configured = connections.IsConfigured(source.Scope);
            var state = connections.IsScopeConnected(source.Scope) ? "Connected" : configured ? "Not connected" : "Not configured";
            return new ConnectionHealthCard(source.Scope, $"{source.Name} — {state}", configured);
        })];
    }
}
