using MessageLink.Core.Services;
using MessageLink.App.Services.Helpers;

namespace MessageLink.App.Services.Messenger;

internal static class MessengerFailure
{
    public const string Reconnecting = "Not sent. Messenger is reconnecting; send it again in a moment.";

    // A call someone else would see that failed, in this service's words. Whether it may have happened is the
    // transport's to say (HelperFailure); explain words the helper's code, and is given "" for a failure that carries
    // none. One that never reached the helper was not sent: the helper was being restarted or had stopped.
    public static SendException Failed(Exception failure, Func<string, Sentence> explain, bool send = true) =>
        HelperFailure.Outcome(failure) == HelperOutcome.Unwritten
            ? new(false, send ? Sentence.Of(Reconnecting)
                : Sentence.Of("Messenger is reconnecting, so nothing changed. Try again in a moment."))
            : new(HelperFailure.MayHaveHappened(failure), explain(HelperFailure.Code(failure)));

    public static Sentence Explain(string code) => code switch
    {
        "send_rejected" => Sentence.Of("Facebook refused the message."),
        "upload_failed" => Sentence.Of("Messenger could not upload that attachment, so it was not sent."),
        "not_connected" or "login_required" => Sentence.Of("Messenger is not connected. Reconnect it in Settings."),
        "invalid_input" => Sentence.Of("That message cannot be sent to Messenger."),
        "reply_unavailable" => Sentence.Of("That message is no longer loaded, so it cannot be quoted."),
        "reaction_unavailable" => Sentence.Of("That message is no longer available for a reaction."),
        "e2ee_off" => Sentence.Of("This conversation is end-to-end encrypted. Sign in to Messenger again on your Message Link Server's page to reply to it here."),
        "e2ee_offline" => Sentence.Of("The encrypted connection is not up, so this message was not sent. It will work once Messenger reconnects."),
        _ => Sentence.Of("Messenger did not confirm the message."),
    };

    // Deleting a conversation. delete_failed and delete_unconfirmed leave whether Facebook deleted it unknown.
    public static Sentence ExplainDelete(string code) => code switch
    {
        "delete_rejected" => Sentence.Of("Facebook refused to delete this conversation."),
        "delete_unconfirmed" => Sentence.Of("Messenger did not confirm deletion, so the conversation was kept. Check Messenger before trying again."),
        "chat_unavailable" => Sentence.Of("That conversation is no longer loaded."),
        "not_connected" or "login_required" => Sentence.Of("Messenger is not connected. Reconnect it in Settings."),
        _ => Sentence.Of("The delete outcome is unknown. Check Messenger before trying again."),
    };

    // Archiving or bringing back a conversation. The helper moves its copy when Messenger states the new folder or
    // acknowledges the request, so update_unconfirmed means the wait was given up: like an errored request, it may yet
    // have happened, and is never repeated by itself.
    public static Sentence ExplainUpdate(string code) => code switch
    {
        "update_rejected" or "chat_unavailable" => Sentence.Of("Messenger would not change that conversation."),
        "update_unconfirmed" => Sentence.Of("Messenger didn't confirm the move, so the conversation stays where it was here. Check Messenger before trying again."),
        "not_connected" or "login_required" => Sentence.Of("Messenger is not connected. Reconnect it in Settings."),
        "invalid_input" => Sentence.Of("That change can't be made to this conversation."),
        _ => Sentence.Of("The archive result is unknown. Refresh chats before trying again."),
    };

    // A connect with the saved session found none on this disk (signed out, or removed from a server, meanwhile). Its
    // own word, not the helper's missing_cookies, which is Facebook's session lacking a cookie it needs and so a
    // refusal.
    public const string SessionGone = "session_gone";

    // A saved session still on this disk that can't be read (cut short, or sealed elsewhere): only a new sign-in
    // replaces it, so it stops for one as a refusal does.
    public const string SessionUnusable = "session_unusable";

    // Facebook's own answer to a saved session, which signing in again with it cannot change: only the person can,
    // at facebook.com or by connecting afresh. login_failed is deliberately not here. It is also how a network that is
    // not up yet at boot or wake reads, and that is exactly the case retrying exists for.
    public static bool IsLoginRefusal(string code) => code is "checkpoint_required" or "challenge_required"
        or "consent_required" or "session_expired" or "missing_cookies";

    // Facebook refused the saved session itself: only signing in again helps. Its checks (checkpoint, challenge,
    // consent) are done at facebook.com instead.
    public static bool SignedOut(string code) => code is "session_expired" or "missing_cookies";

    // What Settings says for a refusal only the person can clear that isn't a sign-in Facebook ended (its checks at
    // facebook.com), or for a saved sign-in that can't be read (a restart's saved_session_unreadable, a connect's
    // session_unusable); null for any other code. A restart that ends on one says it too (HelperRestarts.Describe).
    public static string? AccountSentence(string code) =>
        code is "saved_session_unreadable" ? ExplainConnect(SessionUnusable, saved: true)
        : code == SessionUnusable || IsLoginRefusal(code) && !SignedOut(code) ? ExplainConnect(code, saved: true)
        : null;

    // A connect attempt that a second one moments later cannot fix: a login refusal, a helper missing from the install
    // or from another version, or one Windows refused to start (HelperStartFailure).
    public static bool IsDefiniteConnectFailure(Exception failure) => failure is InvalidOperationException { Message: var code } &&
        (IsLoginRefusal(code) || code is "unsupported_protocol" or SessionUnusable || MessageLink.App.Services.HelperStartFailure.Sentence(code) is not null);

    // What Settings says when connecting fails, by the fixed code. saved: whether a saved sign-in was used, which is
    // what decides how to sign in afresh: with one saved, Connect only uses it again, so the way back is Sign out and
    // Connect. login_failed is also what no network looks like (IsLoginRefusal), so it must not say Facebook refused
    // anything.
    public static string ExplainConnect(string code, bool saved) => code switch
    {
        "checkpoint_required" => "Facebook wants to confirm it's you. Open facebook.com in your browser, follow its steps, then connect again.",
        "challenge_required" => "Facebook asked for an extra security check. Complete it at facebook.com, then connect again.",
        "consent_required" => "Facebook is waiting for you to accept something. Accept it at facebook.com, then connect again.",
        SessionUnusable => "Message Link can't read its saved Facebook sign-in. Sign in again on your Message Link Server's page.",
        var refused when saved && (SignedOut(refused) || refused == SessionGone) => "Facebook has signed Message Link out. Sign in again on your Message Link Server's page.",
        "session_expired" => "Facebook didn't accept this sign-in. Choose Connect to try again.",
        "missing_cookies" or SessionGone => "The Facebook sign-in didn't finish. Choose Connect to try again.",
        "login_failed" => "Couldn't sign in to Facebook. Check your internet connection and try again.",
        "connect_failed" => "Couldn't connect to Messenger. Check your internet connection and try again.",
        var other when MessageLink.App.Services.HelperStartFailure.Sentence(other) is { } start => start,
        _ => "Couldn't connect to Messenger. Try again.",
    };

    // How a helper that stopped by itself is written down: how long it ran and, in the fixed words Instagram's stops
    // use, what kind of ending it was. Its standard error is Go runtime output, and a panic's value can be anything an
    // upstream goroutine held, so none of its text is kept (HelperConnection.LastError is never logged).
    public static string StoppedLine(TimeSpan uptime, string? lastError) =>
        $"helper stopped after {(long)Math.Max(0, uptime.TotalSeconds)}s {MessageLink.App.Services.Instagram.InstagramHelperExit.Describe(lastError)}";

    // Whether a helper that stopped gives recovery its attempts back: only one that finished connecting (readyAtTicks,
    // UTC ticks, 0 when it never did) and then stayed up longer than two minutes.
    public static readonly TimeSpan RecoveryEarnedAfter = TimeSpan.FromMinutes(2);
    public static bool EarnsRecoveryBack(long readyAtTicks, DateTimeOffset now) =>
        readyAtTicks > 0 && now.UtcTicks - readyAtTicks > RecoveryEarnedAfter.Ticks;

    // What a failed connect may put in a log: a helper's fixed code, or only the exception's type. An
    // InvalidOperationException is not always the helper's (a malformed reply raises one with prose), so only a
    // snake_case token is taken for a code.
    public static string Code(Exception failure) => failure is InvalidOperationException { Message: { Length: > 0 and <= 48 } code }
        && code.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_') ? code : failure.GetType().Name;
}
