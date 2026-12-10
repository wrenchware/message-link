using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Helpers;

/// <summary>What a service makes of one refusal code its helper answered (<see cref="HelperRefusals"/>).</summary>
internal enum HelperVerdictKind
{
    /// <summary>Another attempt may be answered otherwise.</summary>
    Retry,
    /// <summary>Another attempt can't change it, and signing in again is not what helps (a helper missing from the
    /// install or from another version).</summary>
    Final,
    /// <summary>Only the person can change it, by signing in again or acting on the account.</summary>
    SignIn,
}

/// <summary>
/// One refusal code as a service reads it: whether another attempt can help, and when only the person can, why
/// (<paramref name="Reason"/>, an <see cref="AccountHealthReasons"/> word the account's health says) and the sentence
/// the account shows for it (<paramref name="Sentence"/>), or null where "sign in again" says it all.
/// </summary>
internal readonly record struct HelperVerdict(HelperVerdictKind Kind, string? Reason = null, string? Sentence = null)
{
    public static readonly HelperVerdict Retry = default;
    public static readonly HelperVerdict Stop = new(HelperVerdictKind.Final);
    public static HelperVerdict SignIn(string reason, string? sentence = null) => new(HelperVerdictKind.SignIn, reason, sentence);

    /// <summary>Another attempt can't change it.</summary>
    public bool Final => Kind != HelperVerdictKind.Retry;
    public bool WaitsOnSignIn => Kind == HelperVerdictKind.SignIn;
}

/// <summary>
/// One service's reading of its helper's refusal codes, each as one <see cref="HelperVerdict"/>. Whether an attempt is
/// final (<see cref="HelperRecovery"/>), why the account waits on a sign-in, the restart refusal that follows, and what
/// a restart that ended on the code says (<see cref="HelperRestarts.Describe(HelperRestartResult, HelperRefusals)"/>)
/// all read it. Its slot holds it (<see cref="HelperSlot.Refusals"/>), because the slot already holds the policy and the
/// facts each service supplies. It only interprets a code: whether a request went through is the transport's
/// (HelperRequests, HelperOutcome). Pure, so a client words a restart's end without the server's slot.
/// </summary>
/// <param name="service">The service's name as a person reads it.</param>
/// <param name="policy">Its recovery budget, which the sentence for a spent budget is built from.</param>
internal sealed class HelperRefusals(string service, HelperRecoveryPolicy? policy, Func<string, HelperVerdict> read)
{
    /// <summary>Reads every code as worth another attempt: a slot no service named its reading for.</summary>
    public static readonly HelperRefusals Unread = new("", null, _ => HelperVerdict.Retry);

    public HelperVerdict Read(string? code) => code is null ? HelperVerdict.Retry : read(code);

    /// <summary>What a restart refused for a spent budget (<see cref="HelperRecovery.Spent"/>) says, from the policy's
    /// attempts and the time a helper must stay connected to give them back; null without a budget to spend.</summary>
    public string? Spent => policy is { RestartSpends: true, Attempts: { } attempts, GivenBackAfter: { } after }
        ? $"{service} restarted {attempts} times without staying connected for {Minutes(after)}. To protect the account, it isn't restarted again yet."
        : null;

    private static string Minutes(TimeSpan span) => span.TotalMinutes == 1 ? "1 minute" : $"{span.TotalMinutes:0} minutes";

    /// <summary>The reading of the service whose connection scope this is, for a client that has only the scope; every
    /// code is worth another attempt for a scope no helper serves.</summary>
    public static HelperRefusals Of(string scope) => ServiceTags.Of(scope) switch
    {
        var tag when tag == ServiceTags.GoogleMessages => GoogleMessagesBackend.Refusals,
        var tag when tag == ServiceTags.Messenger => MessengerFailure.Refusals,
        var tag when tag == ServiceTags.GoogleVoice => GoogleVoiceAccounts.Refusals,
        var tag when tag == ServiceTags.Instagram => InstagramConnectionFailure.Refusals,
        _ => Unread,
    };
}
