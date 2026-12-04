using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>
/// An account's health (<see cref="AccountHealth"/>) in words: one word for Settings and the server's page, which say it
/// the same, and mlink's lower-case one with its state. Google Messages says its link to the phone
/// (<see cref="GoogleLinkWords"/>). A reason a reader does not know reads as its state's plain words.
/// </summary>
public static class HealthWords
{
    public const string GoogleMessages = "Google Messages";

    /// <summary>The word beside an account in Settings and on the server's page; null for no account.</summary>
    public static string? Word(AccountHealth health, string network)
    {
        if (network == GoogleMessages && health.Google is { } link) return GoogleLinkWords.Word(link);
        return health.State switch
        {
            AccountHealthState.NotSetUp => null,
            AccountHealthState.Connected => "Connected",
            AccountHealthState.Reconnecting => "Reconnecting…",
            AccountHealthState.GaveUp => "Not connected",
            _ => health.Reason switch
            {
                AccountHealthReasons.SignedOut => "Signed out",
                AccountHealthReasons.AccountCheck => "Account check needed",
                AccountHealthReasons.AccountSuspended => "Suspended",
                _ => "Sign in again",
            },
        };
    }

    /// <summary>
    /// The account as mlink's state: waiting on the person is something to do (a red cross), except Google's sign-in that
    /// needs renewing, which is amber everywhere; reconnecting and gave up are amber.
    /// </summary>
    public static ConsoleServiceState ConsoleState(AccountHealth health, string network) => health.State switch
    {
        AccountHealthState.NotSetUp => ConsoleServiceState.Unconfigured,
        AccountHealthState.Connected => ConsoleServiceState.Connected,
        AccountHealthState.WaitsOnSignIn when !(network == GoogleMessages && health.Google == GoogleLink.SignInNeedsRenewing) => ConsoleServiceState.SignInNeeded,
        _ => ConsoleServiceState.Offline,
    };

    /// <summary>mlink's word for the account, in its lower case but for Google's name.</summary>
    public static string ConsoleWord(AccountHealth health, string network)
    {
        if (network == GoogleMessages && health.Google is { } link) return GoogleLinkWords.ConsoleWord(link);
        return health.State switch
        {
            AccountHealthState.NotSetUp => "not set up",
            AccountHealthState.Connected => "connected",
            AccountHealthState.Reconnecting => "reconnecting…",
            AccountHealthState.GaveUp => "not connected",
            _ => health.Reason switch
            {
                AccountHealthReasons.SignedOut => "signed out",
                AccountHealthReasons.AccountCheck => "account check needed",
                AccountHealthReasons.AccountSuspended => "suspended",
                _ => "sign in again",
            },
        };
    }
}
