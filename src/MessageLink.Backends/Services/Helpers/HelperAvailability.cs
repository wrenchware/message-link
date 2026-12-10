using MessageLink.Core.Backend;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Helpers;

/// <summary>Where one helper account stands for everything that asks whether it can be used now.</summary>
internal enum AccountAvailability
{
    Connected,
    /// <summary>Nothing saved to connect: never signed in here, or signed out.</summary>
    NotSetUp,
    /// <summary>Not connected, and something will connect it without the person: a helper running, or a restore,
    /// recovery or restart on its way.</summary>
    Waiting,
    /// <summary>Stopped until the person signs in again or acts on the account; the verdict carries why.</summary>
    NeedsUser,
    /// <summary>Nothing will connect it by itself any more; a Restart or a new sign-in brings it back.</summary>
    GaveUp,
}

/// <summary>
/// What a backend knows of its account that its slot can't see (<see cref="IHelperRecoverable.Facts"/>): whether a
/// session is saved, whether a sign-in of its own is under way, and the refusal code the service gave, kept until a
/// connection succeeds. <c>Starting</c> is a start under way when the backend says so itself rather than by the start
/// lock; a restart waits for one.
/// </summary>
internal readonly record struct HelperAccountFacts(bool Saved)
{
    public bool SigningIn { get; init; }
    public bool? Starting { get; init; }
    public string? Refused { get; init; }
}

/// <summary>
/// One account's availability as its slot decides it (<see cref="HelperSlot.Availability"/>), and everything a client
/// is answered from it: the account's health, a send to it, a read of it, and a restart's refusal. A verdict that needs
/// the person carries the health reason and the refusal code it came from.
/// </summary>
internal readonly record struct HelperAvailability(AccountAvailability State, string? Reason = null, string? Code = null)
{
    public static readonly HelperAvailability Connected = new(AccountAvailability.Connected);
    public static readonly HelperAvailability NotSetUp = new(AccountAvailability.NotSetUp);
    public static readonly HelperAvailability Waiting = new(AccountAvailability.Waiting);
    public static readonly HelperAvailability GaveUp = new(AccountAvailability.GaveUp);

    public bool IsConnected => State == AccountAvailability.Connected;

    /// <summary>
    /// The verdict, asked in this order: connected; nothing saved; a refusal the service's reading
    /// (<paramref name="refusals"/>) says only the person can change, whatever is still running, since signing in again
    /// is all that helps; something on its way to connect it; otherwise gave up. A service whose recovery waits for its
    /// next read (<paramref name="neverGivesUp"/>) always has a connect coming.
    /// </summary>
    public static HelperAvailability Of(bool ready, HelperAccountFacts facts, HelperRefusals refusals, bool reconnectComing, bool neverGivesUp) =>
        ready ? Connected
        : Stopped(facts, refusals) is { } stopped ? stopped
        : reconnectComing || neverGivesUp ? Waiting
        : GaveUp;

    /// <summary>The verdict while only the person can bring the account back, whether or not a helper is still marked
    /// ready (a refusal heard just before its helper is put down): nothing saved, or a refusal the service's reading
    /// says waits on a sign-in. Null otherwise. A restart and a recovery are refused by it.</summary>
    public static HelperAvailability? Stopped(HelperAccountFacts facts, HelperRefusals refusals) =>
        !facts.Saved ? NotSetUp
        : facts.Refused is { } code && refusals.Read(code) is { WaitsOnSignIn: true } verdict
            ? new(AccountAvailability.NeedsUser, verdict.Reason ?? AccountHealthReasons.SignedOut, code)
        : null;

    public AccountHealth Health => State switch
    {
        AccountAvailability.Connected => AccountHealth.Connected,
        AccountAvailability.NotSetUp => AccountHealth.NotSetUp,
        AccountAvailability.Waiting => AccountHealth.Reconnecting,
        AccountAvailability.NeedsUser => AccountHealth.WaitsOnSignIn(Reason!),
        _ => AccountHealth.GaveUp,
    };

    /// <summary>A send asked of an account that can't take it now, in one wording per state: waited for while something
    /// will connect it (a connected account whose own steps are not done yet included), otherwise refused until the
    /// person signs in.</summary>
    public SendPermission Unsendable(ServiceTag service) => State is AccountAvailability.Waiting or AccountAvailability.Connected
        ? new(false, $"{service} is reconnecting.", Pending: true)
        : new(false, $"{service} is not connected. Sign in to {service} in Settings.");

    /// <summary>A read asked of an account that can't take it now: NotReady, a wait that ends when it connects, while
    /// something will connect it; otherwise the person's to act on.</summary>
    public BackendException NotConnected(ServiceTag service) => State is AccountAvailability.Waiting or AccountAvailability.Connected
        ? new(BackendFailure.NotReady, $"{service} is reconnecting.")
        : new(BackendFailure.AuthenticationRequired, $"{service} is not connected. Sign in to {service} in Settings.");

    /// <summary>The word a restart is refused with while the account needs the person: the refusal code itself when the
    /// service has the account's own sentence for it (Instagram's account check), otherwise
    /// <see cref="HelperSlot.NeedsSignIn"/>. Null for any other verdict.</summary>
    public string? RestartWord(HelperRefusals refusals) => State != AccountAvailability.NeedsUser ? null
        : refusals.Read(Code).Sentence is not null ? Code : HelperSlot.NeedsSignIn;
}
