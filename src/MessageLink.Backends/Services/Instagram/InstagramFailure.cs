using MessageLink.Core.Backend;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Instagram;

/// <summary>
/// What an Instagram connection failure means: the code logged for it, the sentence Settings shows, and whether trying
/// again without the user could change it.
/// </summary>
/// <remarks>
/// The helper answers with fixed codes. Only those are ever written down: arbitrary exception text may carry session or
/// account detail, so anything else is logged as one word.
/// </remarks>
internal static class InstagramConnectionFailure
{
    // Every code login, session and connect can answer with. A code missing here is logged as unknown_helper_error,
    // so a resnapshot, a timeout and a suspended account would all read the same in the log.
    private static readonly HashSet<string> Codes = new(StringComparer.Ordinal)
    {
        "request_timeout", "connection_failed", "resnapshot_required", "login_required",
        "challenge_required", "checkpoint_required", "consent_required", "session_expired", "account_suspended",
        "invalid_session", "identity_mismatch", "invalid_cookies", "missing_cookies",
        "invalid_response", "session_failed", "internal_error",
    };

    /// <summary>
    /// The one reading of an answer that cannot change until the user acts, so asking again only repeats the question,
    /// and on a flagged account repeats it to Instagram: an account check, a suspension, or a session Instagram ended,
    /// refused or never had (an ended or foreign session, cookies without an account). Null for any other answer.
    /// login_required is not one: it can mean the helper lost its client after an earlier close, which a retry mends.
    /// </summary>
    public static InstagramSettled? Settled(string? code) => code switch
    {
        "challenge_required" or "checkpoint_required" or "consent_required" => InstagramSettled.AccountCheck,
        "account_suspended" => InstagramSettled.Suspended,
        "session_expired" or "invalid_session" or "identity_mismatch" or "invalid_cookies" or "missing_cookies" => InstagramSettled.SignedOut,
        _ => null,
    };

    /// <summary>The fixed code for a failure, or one word naming its kind where it carried none.</summary>
    public static string Code(Exception failure) => failure is InvalidOperationException
        ? Codes.Contains(failure.Message) ? failure.Message : "unknown_helper_error"
        : failure.GetType().Name;

    /// <summary>
    /// Whether retrying without the user cannot help: a settled refusal, a helper that is missing or a different
    /// version, or a close that was asked for.
    /// </summary>
    public static bool Definitive(Exception failure) => failure switch
    {
        OperationCanceledException => true,
        BackendException { Failure: BackendFailure.Unsupported or BackendFailure.Unavailable } => true,
        InvalidOperationException => NeedsUser(failure.Message),
        _ => false,
    };

    /// <summary>Whether an answer means the account needs the user, so nothing reconnects it behind their
    /// back.</summary>
    public static bool NeedsUser(string? code) => Settled(code) is not null;

    /// <summary>Instagram ended the saved session or refused its cookies: only signing in again helps. An account check or
    /// a suspension is not one.</summary>
    public static bool SignedOut(string code) => Settled(code) == InstagramSettled.SignedOut;

    private const string SavedSessionPrefix = "saved_session_";

    /// <summary>The code for a saved session this server has none it can read of, naming the step that found nothing
    /// (InstagramSessionStore's problem word), or unreadable when none was named.</summary>
    public static string SavedSession(string? problem) => SavedSessionPrefix + (problem ?? "unreadable");

    /// <summary>The sentence Settings shows for an account check, a suspension or a saved session that can't be read,
    /// which only the person can clear; null for any other code. A restart that ends on one says it too
    /// (HelperRestarts.Describe).</summary>
    public static string? AccountSentence(string code) =>
        Settled(code) is InstagramSettled.AccountCheck or InstagramSettled.Suspended || code.StartsWith(SavedSessionPrefix, StringComparison.Ordinal)
            ? Sentence(code) : null;

    /// <summary>
    /// The realtime state word from a helper frame as it may be logged: one the helper is known to set, or "other".
    /// </summary>
    public static string RealtimeState(string? state) =>
        state is { } known && (known is "authenticating" or "session_loaded" or "authenticated" or "connected" or "disconnected"
            or "request_cancelled" or "typing_unstable" || Codes.Contains(known)) ? known : "other";

    /// <summary>The sentence Settings shows for a code.</summary>
    /// <param name="firstSignIn">
    /// True when the cookies came from the sign-in window just now. Nothing was saved before then, so an answer about
    /// the cookies means that sign-in did not finish, not that a saved one expired. A saved one is resumed by Connect
    /// again, which would only be refused again: the way back is a new sign-in on the server's page.
    /// </param>
    public static string Sentence(string code, bool firstSignIn = false) => code switch
    {
        "request_timeout" => "Instagram took too long to connect. Try Reconnect again later.",
        _ when Settled(code) == InstagramSettled.AccountCheck =>
            "Instagram requires an account check. Open Instagram to complete it, then choose Sign out and Connect here to sign in again.",
        _ when Settled(code) == InstagramSettled.SignedOut && firstSignIn => "The Instagram sign-in didn't finish. Choose Connect to try again.",
        _ when Settled(code) == InstagramSettled.SignedOut =>
            "Instagram has signed Message Link out. Sign in again on your Message Link Server's page.",
        _ when Settled(code) == InstagramSettled.Suspended => "Instagram reports that this account is suspended.",
        _ when code.StartsWith(SavedSessionPrefix, StringComparison.Ordinal) =>
            "Message Link can't read its saved Instagram sign-in. Sign in again on your Message Link Server's page.",
        // Message Link already reloads once from the saved sign-in when Instagram asks for this, so reaching here means
        // that reload did not finish either; another launch gets its own.
        "resnapshot_required" => "Instagram asked to load this account again from the start, and that did not finish. Restart Message Link to try again.",
        _ => "Instagram couldn't connect. Try Reconnect again later.",
    };

    /// <summary>
    /// The sentence for a failure. A backend failure's message is the app's own sentence (a helper missing, blocked or
    /// from another version), never account detail; anything else is said by its fixed code.
    /// </summary>
    public static string SentenceFor(Exception failure, bool firstSignIn = false) =>
        failure is BackendException backend ? backend.Message : Sentence(Code(failure), firstSignIn);
}

/// <summary>What only the person can change about an Instagram account (<see cref="InstagramConnectionFailure.Settled"/>).</summary>
internal enum InstagramSettled { AccountCheck, Suspended, SignedOut }

/// <summary>
/// What a refused Instagram action tells the person, and whether it may already have happened.
/// </summary>
/// <remarks>
/// A code the helper answers before it contacts Instagram is definite: nothing was sent, so the action can simply be
/// tried again. Everything else — including every network code, since the same code can come from before or after the
/// send — stays outcome-unknown, because an unknown outcome is never retried and a definite one is never feared.
/// </remarks>
internal static class InstagramRefusal
{
    internal enum MessageChange { Reaction, Edit, Unsend }

    private static Sentence Noun(MessageChange kind) => kind switch
    {
        MessageChange.Reaction => Sentence.Of("reaction"),
        MessageChange.Edit => Sentence.Of("edit"),
        _ => Sentence.Of("removal"),
    };

    // Answered by the helper before any mutation reaches Instagram (send.go writeClientFor and writable).
    private static readonly HashSet<string> BeforeSending = new(StringComparer.Ordinal)
    {
        "invalid_params", "chat_unknown", "chat_not_writable", "read_only", "login_required", "unsupported", "unknown_method",
    };

    // A file adds the staging and the upload, neither of which sends a message (sendmedia.go).
    private static readonly HashSet<string> BeforeSendingFile = new(BeforeSending, StringComparer.Ordinal)
    {
        "no_media_staged", "upload_failed",
    };

    // A first message resolves the conversation before it sends: its invalid_response comes only from that lookup,
    // since a failed send is mapped by failureCode, which never answers it (startchat.go).
    private static readonly HashSet<string> BeforeFirstMessage = new(BeforeSending, StringComparer.Ordinal)
    {
        "chat_is_self", "invalid_response",
    };

    // A group's members are checked before it is created (startchat.go uiCreateGroup).
    private static readonly HashSet<string> BeforeCreating = new(StringComparer.Ordinal)
    {
        "invalid_params", "chat_is_self", "read_only", "login_required", "unsupported", "unknown_method",
    };

    private static string? CodeOf(Exception failure) => failure is InvalidOperationException ? failure.Message : null;

    // A failure as a word fit for the log: the helper's own code when it is one, else the failure's type.
    public static string LogCode(Exception failure) => CodeOf(failure) is { Length: > 0 and <= 40 } code && code.All(c => char.IsAsciiLetterLower(c) || c == '_')
        ? code : failure.GetType().Name;

    public static SendException Send(Exception failure) =>
        new(!BeforeSending.Contains(CodeOf(failure) ?? ""), SendSentence(failure));

    /// <summary>
    /// A reaction, an edit or taking a message back. Only a code the helper answers before it contacts Instagram is a
    /// plain refusal; everything else, a dropped pipe or a timeout included, may have reached the conversation and is
    /// outcome-unknown, so it is reported and never offered again.
    /// </summary>
    public static SendException Change(Exception failure, MessageChange kind) =>
        new(!BeforeSending.Contains(CodeOf(failure) ?? ""), ChangeSentence(failure, kind));

    public static SendException File(Exception failure) =>
        new(!BeforeSendingFile.Contains(CodeOf(failure) ?? ""), FileSentence(failure));

    public static SendException FirstMessage(Exception failure) =>
        new(!BeforeFirstMessage.Contains(CodeOf(failure) ?? ""), FirstMessageSentence(failure));

    public static SendException Group(Exception failure) =>
        new(!BeforeCreating.Contains(CodeOf(failure) ?? ""), GroupSentence(failure));

    /// <summary>
    /// Opening a conversation is a lookup and never sends, so its refusals are all definite. One of them is not a
    /// refusal at all: no conversation yet means New chat asks for the first message that makes one.
    /// </summary>
    public static Exception Start(Exception failure, ContactPerson contact) => CodeOf(failure) == "chat_not_started"
        ? new FirstMessageRequiredException($"You and {contact} have no Instagram conversation yet. Instagram creates one when the first message is sent — write it here and it will open.")
        : new SendException(false, StartSentence(failure));

    // Only the fixed codes the helper produces reach the interface; nothing upstream describes the account.
    public static Sentence SendSentence(Exception failure) => CodeOf(failure) switch
    {
        "chat_not_writable" => Sentence.Of("Instagram does not allow replies in this conversation."),
        "invalid_params" => Sentence.Of("Instagram would not accept that."),
        "chat_unknown" => Sentence.Of("That Instagram conversation is not loaded. Open it again and retry."),
        "read_only" => Sentence.Of("Instagram can't send right now."),
        "login_required" or "unsupported" or "unknown_method" => Sentence.Of("Instagram is not ready to send yet. Nothing was sent; try again in a moment."),
        "send_uncertain" => Sentence.Of("Instagram did not confirm the message. Check the conversation before sending it again."),
        _ => Sentence.Of("The message couldn't be sent to Instagram. Check the conversation before sending it again."),
    };

    private static Sentence ChangeSentence(Exception failure, MessageChange kind) => CodeOf(failure) switch
    {
        "chat_not_writable" => kind switch
        {
            MessageChange.Reaction => Sentence.Of("Instagram does not allow reactions in this conversation."),
            MessageChange.Edit => Sentence.Of("Instagram does not allow editing messages in this conversation."),
            _ => Sentence.Of("Instagram does not allow removing messages in this conversation."),
        },
        "chat_unknown" => Sentence.Of("That Instagram conversation is not loaded. Open it again and retry."),
        "invalid_params" => (Sentence)$"Instagram would not accept that {Noun(kind)}.",
        "read_only" => Sentence.Of("This Instagram connection cannot change messages."),
        "login_required" or "unsupported" or "unknown_method" => Sentence.Of("Instagram is not ready yet. Nothing was changed; try again in a moment."),
        _ => (Sentence)$"Instagram did not confirm the {Noun(kind)}. Check the message before trying again.",
    };

    private static Sentence FileSentence(Exception failure) => CodeOf(failure) switch
    {
        "no_media_staged" => Sentence.Of("The file did not reach Instagram. Try again."),
        "upload_failed" => Sentence.Of("Instagram would not accept that file. A video from some accounts cannot be sent this way."),
        "chat_not_writable" => Sentence.Of("Instagram does not allow replies in this conversation."),
        "chat_unknown" => Sentence.Of("That Instagram conversation is not loaded. Open it again and retry."),
        "invalid_params" or "read_only" or "login_required" or "unsupported" or "unknown_method" => Sentence.Of("The file was not sent to Instagram. Try again in a moment."),
        "send_uncertain" => Sentence.Of("Instagram did not confirm the file. Check the conversation before sending it again."),
        _ => Sentence.Of("The file couldn't be sent to Instagram. Check the conversation before sending it again."),
    };

    private static Sentence FirstMessageSentence(Exception failure) => CodeOf(failure) switch
    {
        // The helper refuses a request, a spam thread and one whose folder Instagram hasn't named alike (startchat.go),
        // and this code doesn't say which; an unnamed folder may be an inbox thread, so none of them is asserted.
        "chat_not_writable" => Sentence.Of("Instagram hasn't placed that conversation in the inbox, so a message can't be sent into it from here."),
        "chat_is_self" => Sentence.Of("That is this Instagram account."),
        "chat_unknown" or "invalid_response" => Sentence.Of("Instagram couldn't say which conversation this is. Nothing was sent."),
        "send_uncertain" => Sentence.Of("Instagram did not say whether the message was sent. Check Instagram before sending it again."),
        "read_only" => Sentence.Of("This Instagram connection cannot send messages."),
        "login_required" or "session_expired" => Sentence.Of("Instagram needs you to sign in again. Reconnect Instagram in Settings."),
        "checkpoint_required" or "challenge_required" or "consent_required" => Sentence.Of("Instagram wants something confirmed in its own app before this account can be used."),
        "account_suspended" => Sentence.Of("Instagram has suspended this account."),
        "invalid_params" => Sentence.Of("Instagram would not accept that message."),
        "unsupported" or "unknown_method" => Sentence.Of("This Instagram connection cannot start conversations. Nothing was sent."),
        _ => Sentence.Of("The result is unknown. Check Instagram before sending it again."),
    };

    private static Sentence StartSentence(Exception failure) => CodeOf(failure) switch
    {
        "chat_is_self" => Sentence.Of("That is this Instagram account."),
        "invalid_response" => Sentence.Of("Instagram answered with a different conversation than the one asked for. Nothing was opened."),
        "invalid_params" => Sentence.Of("Choose an Instagram account to write to."),
        "read_only" or "unsupported" or "unknown_method" => Sentence.Of("This Instagram connection cannot start conversations."),
        "login_required" or "session_expired" => Sentence.Of("Instagram needs you to sign in again. Reconnect Instagram in Settings."),
        "checkpoint_required" or "challenge_required" or "consent_required" => Sentence.Of("Instagram wants something confirmed in its own app before this account can be used."),
        "account_suspended" => Sentence.Of("Instagram has suspended this account."),
        "request_timeout" => Sentence.Of("Instagram did not answer in time. Try again."),
        _ => Sentence.Of("That Instagram conversation couldn't be opened. Try again."),
    };

    private static Sentence GroupSentence(Exception failure) => CodeOf(failure) switch
    {
        "group_uncertain" => Sentence.Of("Instagram did not say whether the group was created. Check Instagram before creating it again."),
        "chat_is_self" => Sentence.Of("That list includes this Instagram account, which is already in every group it creates."),
        "invalid_params" => Sentence.Of("Instagram would not accept those members."),
        "read_only" or "unsupported" or "unknown_method" => Sentence.Of("This Instagram connection cannot create groups."),
        "login_required" or "session_expired" => Sentence.Of("Instagram needs you to sign in again. Reconnect Instagram in Settings."),
        "checkpoint_required" or "challenge_required" or "consent_required" => Sentence.Of("Instagram wants something confirmed in its own app before this account can be used."),
        "account_suspended" => Sentence.Of("Instagram has suspended this account."),
        _ => Sentence.Of("The result is unknown. Check Instagram before creating the group again."),
    };
}

/// <summary>
/// When a helper that stopped by itself is started again from the saved session, without the user.
/// </summary>
/// <remarks>
/// Only a helper that had connected. One that dies while starting belongs to whoever was starting it — the launch
/// restore has its own three attempts, and recovering behind it as well would multiply sign-ins against a real account.
/// Never while the app is closing, and never once Instagram has refused the session: signing in again is the user's.
/// Three attempts, and the budget comes back only after a helper stays up two minutes, so a helper that dies soon after
/// every connection is a loop that ends rather than one that signs in forever. Not thread-safe; the backend's own
/// helper stop is its only caller.
/// </remarks>
internal sealed class InstagramRecovery
{
    public const int Attempts = 3;
    private static readonly TimeSpan Settles = TimeSpan.FromMinutes(2);
    private int used;
    // Counts each time the budget is given back whole, so a refund can tell whether the attempt it hands back is still
    // counted.
    private int era;

    public int Used => used;

    /// <summary>Why a stopped helper is not recovered — a fixed word — or null when it is.</summary>
    public string? Refuse(bool reachedReady, TimeSpan uptime, bool closing, string? refusedWith)
    {
        if (closing) return "closing";
        if (!reachedReady) return "never_ready";
        if (refusedWith is not null) return "refused";
        if (uptime > Settles) StartOver();
        return used >= Attempts ? "budget_spent" : null;
    }

    private void StartOver()
    {
        used = 0;
        era++;
    }

    /// <summary>Takes one attempt from the budget, or answers zero when none is left.</summary>
    public int Take() => used >= Attempts ? 0 : ++used;

    /// <summary>
    /// Why a restart somebody asked for in Connection health may not run — a fixed word — or null once it has taken one
    /// attempt from this same budget. It is a sign-in like any recovery, so it gets no allowance of its own: a helper
    /// that has stayed connected two minutes gives the budget back first, exactly as its stop would, and a session
    /// Instagram refused is never tried again, least of all after an account check.
    /// </summary>
    public string? TakeForUser(bool reachedReady, TimeSpan uptime, string? refusedWith, out InstagramAttempt taken)
    {
        taken = new(era);
        if (Decide(reachedReady, uptime, refusedWith) is { } refusal) return refusal;
        if (reachedReady && uptime > Settles) StartOver();
        used++;
        taken = new(era);
        return null;
    }

    /// <summary>The same answer, taking nothing: what Connection health checks before it waits for any send.</summary>
    public string? RefuseUser(bool reachedReady, TimeSpan uptime, string? refusedWith) => Decide(reachedReady, uptime, refusedWith);

    /// <summary>
    /// A restart the user asked for that stopped nothing (a send began first) hands back the attempt it took, and only
    /// that one: once the budget has started over since, that attempt is no longer counted, and what is counted is
    /// another's (a recovery's after a long-running helper stopped), so nothing is handed back.
    /// </summary>
    public void Refund(InstagramAttempt taken)
    {
        if (taken.Era == era && used > 0) used--;
    }

    private string? Decide(bool reachedReady, TimeSpan uptime, string? refusedWith)
    {
        // A suspension is refused as itself: signing in again doesn't lift it.
        if (refusedWith is not null)
            return InstagramConnectionFailure.Settled(refusedWith) switch
            {
                InstagramSettled.AccountCheck => "account_check",
                InstagramSettled.Suspended => "account_suspended",
                _ => "needs_sign_in",
            };
        var spent = reachedReady && uptime > Settles ? 0 : used;
        return spent >= Attempts ? "budget_spent" : null;
    }

    public static TimeSpan Delay(int attempt) => TimeSpan.FromSeconds(3 * attempt);
}

/// <summary>The attempt a restart took from <see cref="InstagramRecovery"/>, which its refund names.</summary>
internal readonly record struct InstagramAttempt(int Era);

/// <summary>
/// How a helper process ended, in fixed words. Its standard error is Go runtime output, and a panic's value can be
/// anything an upstream goroutine held, so none of its text is written down: only which kind of ending it was.
/// </summary>
internal static class InstagramHelperExit
{
    public static string Describe(string? lastError)
    {
        var text = lastError ?? "";
        var how = text.StartsWith("the helper closed its output", StringComparison.Ordinal) ? "closed_output"
            : text.StartsWith("the connection to the helper failed", StringComparison.Ordinal) ? "pipe_failed"
            : text.StartsWith("exit ", StringComparison.Ordinal) ? "exited"
            : text.Length == 0 ? "unknown" : "other";
        var said = text.Contains("panic:", StringComparison.Ordinal) ? "panic"
            : text.Contains("fatal error:", StringComparison.Ordinal) ? "fatal"
            : text.Contains(": ", StringComparison.Ordinal) ? "other" : "none";
        return $"how={how} said={said}";
    }
}
