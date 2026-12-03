using MessageLink.Core.Messaging;

namespace MessageLink.Core.Services;

/// <summary>
/// A connection scope as a type: its service, and which of that service's accounts. <see cref="Account"/> is null for
/// a service's first account (<c>messenger:</c>), an added account's slot key (<c>messenger:account:&lt;key&gt;:</c>,
/// <see cref="AccountNamespace"/>), or a Google Voice account's key (<c>gvoice:&lt;key&gt;:</c>), since each Voice
/// account is a scope of its own. The string form is what the wire and the logs carry.
/// </summary>
public sealed record ConnectionScope(ServiceTag Service, string? Account = null)
{
    /// <summary>The scope a scope string names exactly; null for anything else.</summary>
    public static ConnectionScope? Parse(string? scope)
    {
        if (ServiceTags.Of(scope) is not { } tag) return null;
        var rest = scope![tag.Prefix.Length..];
        if (tag.ScopedByAccount) return rest.Length > 1 && rest.IndexOf(':') == rest.Length - 1 ? new(tag, rest[..^1]) : null;
        if (rest.Length == 0) return new(tag);
        if (!tag.AddedAccounts || !rest.StartsWith(Marker, StringComparison.Ordinal)) return null;
        var key = rest[Marker.Length..];
        return key.Length == 33 && key[32] == ':' && AccountNamespace.ValidKey(key[..32]) ? new(tag, key[..32]) : null;
    }

    /// <summary>The scope of the account a conversation id (or a scope) belongs to; null when it names no known service
    /// or account.</summary>
    public static ConnectionScope? Of(string? id)
    {
        if (ServiceTags.Of(id) is not { } tag) return null;
        if (tag.ScopedByAccount)
        {
            var end = id!.IndexOf(':', tag.Prefix.Length);
            return end > tag.Prefix.Length ? new(tag, id[tag.Prefix.Length..end]) : null;
        }
        if (!tag.AddedAccounts) return new(tag);
        try { return new(tag, AccountNamespace.KeyOf(id!)); }
        catch (ArgumentException) { return null; }
    }

    private const string Marker = "account:";

    public override string ToString() => Service.ScopedByAccount ? Service.Prefix + Account + ":" : new AccountNamespace(Account).Qualify(Service.Prefix);
}
