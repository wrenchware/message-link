namespace MessageLink.Core.Services;

/// <summary>How one account's connection stands, as its backend knows it beside the account's helper.</summary>
public enum AccountHealthState
{
    /// <summary>No account is set up here: nothing is saved to connect.</summary>
    NotSetUp,
    Connected,
    /// <summary>Not connected now, and the service is getting it back by itself (or waits on something only time
    /// brings, such as the phone).</summary>
    Reconnecting,
    /// <summary>The service stopped for authorization; only the person signing in (or pairing) again brings it
    /// back.</summary>
    WaitsOnSignIn,
    /// <summary>Its automatic reconnects ran out; a Restart or a new sign-in is what brings it back.</summary>
    GaveUp,
}

/// <summary>
/// One account's health: its state and, where the state has more than one cause a person would act on differently, a
/// reason from <see cref="AccountHealthReasons"/>. Codes only: every place that shows it says it in its own words.
/// </summary>
public sealed record AccountHealth(AccountHealthState State, string? Reason = null)
{
    public static AccountHealth NotSetUp { get; } = new(AccountHealthState.NotSetUp);
    public static AccountHealth Connected { get; } = new(AccountHealthState.Connected);
    public static AccountHealth Reconnecting { get; } = new(AccountHealthState.Reconnecting);
    public static AccountHealth GaveUp { get; } = new(AccountHealthState.GaveUp);

    public static AccountHealth WaitsOnSignIn(string reason) => new(AccountHealthState.WaitsOnSignIn, reason);

    /// <summary>What a connection that knows only whether it is up and set up says of itself.</summary>
    public static AccountHealth Of(bool connected, bool configured) => connected ? Connected : configured ? Reconnecting : NotSetUp;

    public bool IsConnected => State == AccountHealthState.Connected;
    /// <summary>The person has to sign in or pair again.</summary>
    public bool WaitsOnUser => State == AccountHealthState.WaitsOnSignIn;
    /// <summary>Set up and not connected: what every place shows amber or asks about.</summary>
    public bool IsDown => State is AccountHealthState.Reconnecting or AccountHealthState.WaitsOnSignIn or AccountHealthState.GaveUp;

    /// <summary>Google Messages' health from its link to the phone (<see cref="GoogleLinks.Link"/>), and the link back
    /// from a health, so the phone link's words stay Google's everywhere.</summary>
    public static AccountHealth OfGoogle(GoogleLink link) => link switch
    {
        GoogleLink.Connected => Connected,
        GoogleLink.PhoneUnavailable => new(AccountHealthState.Reconnecting, AccountHealthReasons.PhoneUnavailable),
        GoogleLink.Renewing => new(AccountHealthState.Reconnecting, AccountHealthReasons.Renewing),
        GoogleLink.SignInNeedsRenewing => WaitsOnSignIn(AccountHealthReasons.SignInExpired),
        GoogleLink.NotPaired => WaitsOnSignIn(AccountHealthReasons.PairingLost),
        _ => throw new ArgumentOutOfRangeException(nameof(link)),
    };

    /// <summary>The link this health says for Google Messages; null when it isn't set up.</summary>
    public GoogleLink? Google => State switch
    {
        AccountHealthState.NotSetUp => null,
        AccountHealthState.Connected => GoogleLink.Connected,
        _ when Reason == AccountHealthReasons.PairingLost => GoogleLink.NotPaired,
        _ when Reason == AccountHealthReasons.Renewing => GoogleLink.Renewing,
        AccountHealthState.WaitsOnSignIn => GoogleLink.SignInNeedsRenewing,
        _ => GoogleLink.PhoneUnavailable,
    };
}

/// <summary>
/// The reasons an <see cref="AccountHealth"/> carries. Reconnecting: <see cref="PhoneUnavailable"/> and
/// <see cref="Renewing"/> (Google Messages). Waiting on a sign-in: every other one. A reason a reader does not know
/// reads as its state's plain words.
/// </summary>
public static class AccountHealthReasons
{
    /// <summary>Google Messages is paired, and its phone is out of reach.</summary>
    public const string PhoneUnavailable = "phone_unavailable";
    /// <summary>Google Messages' sign-in is being renewed.</summary>
    public const string Renewing = "renewing";
    /// <summary>Google stopped accepting the sign-in; the phone keeps the pairing.</summary>
    public const string SignInExpired = "sign_in_expired";
    /// <summary>The phone removed the pairing.</summary>
    public const string PairingLost = "pairing_lost";
    /// <summary>The service refused the saved sign-in.</summary>
    public const string SignedOut = "signed_out";
    /// <summary>The saved sign-in can't be read here.</summary>
    public const string SessionUnreadable = "session_unreadable";
    /// <summary>The service wants the person to confirm the account (a checkpoint, a challenge, a consent).</summary>
    public const string AccountCheck = "account_check";
    /// <summary>The service suspended the account.</summary>
    public const string AccountSuspended = "account_suspended";

    public static IReadOnlyList<string> All { get; } = [PhoneUnavailable, Renewing, SignInExpired, PairingLost, SignedOut, SessionUnreadable, AccountCheck, AccountSuspended];
}
