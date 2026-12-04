using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>
/// Google Messages' link to the phone (<see cref="GoogleLink"/>) in words, the same on the server's page, in Settings,
/// in mlink and in a conversation's phone link status, so the four never disagree about one account.
/// </summary>
public static class GoogleLinkWords
{
    /// <summary>What the phone link status says while Google Messages is connected but the conversation's composer is
    /// not live yet.</summary>
    public const string Reconnecting = "Reconnecting to phone…";

    public static string Word(GoogleLink link) => link switch
    {
        GoogleLink.Connected => "Connected",
        GoogleLink.PhoneUnavailable => "Phone unavailable",
        GoogleLink.Renewing => "Renewing Google sign-in…",
        GoogleLink.SignInNeedsRenewing => "Google sign-in needs renewing",
        GoogleLink.NotPaired => "Not paired",
        _ => throw new ArgumentOutOfRangeException(nameof(link)),
    };

    /// <summary>The same words as mlink writes its states, in lower case but for Google's name.</summary>
    public static string ConsoleWord(GoogleLink link) => link switch
    {
        GoogleLink.Connected => "connected",
        GoogleLink.PhoneUnavailable => "phone unavailable",
        GoogleLink.Renewing => "renewing Google sign-in…",
        GoogleLink.SignInNeedsRenewing => "Google sign-in needs renewing",
        GoogleLink.NotPaired => "not paired",
        _ => throw new ArgumentOutOfRangeException(nameof(link)),
    };
}
