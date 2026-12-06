namespace MessageLink.App.Services.Helpers;

// Fixed cross-boundary vocabulary: known provider refusals must not become generic, uncertain transport failures.
// Every entry is a string literal in one of this app's own helpers, never upstream text. A code missing here reaches
// the app as "Helper request failed.", so any branch that matches it is dead, as Instagram's first-message
// prompt (chat_not_started) and Google's lost-pairing handling (pairing_lost) would be.
//
// The second column is what a mutation (HelperMethods) answered with the code did (HelperOutcome). Yes: nothing, because
// every helper that answers it does so before anything reaches the service, or for a refusal the service gave that
// means nothing happened. NotStarted: nothing, because the helper never began the call. Some helpers answer a code that
// way for most methods but after the change may have gone for a few, and those methods are named. Every other code
// leaves the outcome unknown, so a code added here starts unknown until its helper's source shows otherwise. Read from
// each helper's Go source; the file names are below.
internal static class HelperErrorCodes
{
    private readonly record struct Refusal(HelperOutcome Outcome, string[] UnknownFor);
    private static readonly Refusal Yes = new(HelperOutcome.Refused, []), No = new(HelperOutcome.Unknown, []), NotStarted = new(HelperOutcome.Unwritten, []);
    private static Refusal YesExcept(params string[] methods) => new(HelperOutcome.Refused, methods);

    private static readonly Dictionary<string, Refusal> Codes = new(StringComparer.Ordinal)
    {
        // Answered before the handler runs, by every helper's dispatcher (dispatch.go, main.go), or by a helper started
        // for something other than the live connection. request_cancelled means the call never started (its input
        // ended, or its time ran out in the queue), except Google Voice's mark read, which also answers it for a request
        // cancelled on its way (main.go authCode).
        ["invalid_request"] = NotStarted,
        ["unknown_method"] = NotStarted,
        ["unsupported_method"] = NotStarted,
        ["request_cancelled"] = NotStarted with { UnknownFor = ["ui.markRead"] },
        ["offline_only"] = NotStarted,
        ["observation_only"] = NotStarted,
        ["internal_error"] = No,
        // The checks every helper makes before asking the service. Messenger's mark read of an encrypted conversation
        // sends its receipts before it finds itself signed out (markread.go).
        ["invalid_input"] = Yes,
        ["invalid_params"] = Yes,
        ["login_required"] = YesExcept("ui.markRead"),
        ["not_connected"] = YesExcept("ui.markRead"),
        ["read_only"] = Yes,
        ["unsupported"] = Yes,
        ["access_denied"] = Yes,
        ["media_unavailable"] = No,
        ["pairing_required"] = Yes,
        ["missing_cookies"] = No,
        ["invalid_session"] = No,
        ["pair_start_failed"] = No,
        ["pair_finish_failed"] = No,
        ["connect_failed"] = No,
        ["config_failed"] = No,
        ["history_failed"] = Yes,
        ["wrong_account"] = No,
        ["login_failed"] = No,
        ["session_already_started"] = No,
        ["search_failed"] = No,
        ["e2ee_failed"] = No,
        ["e2ee_register_failed"] = No,
        ["e2ee_store_failed"] = No,
        ["existing_device_required"] = No,
        ["no_storage"] = No,
        ["unknown_account"] = No,
        ["unknown_message"] = No,
        ["backup_unavailable"] = No,
        ["backup_expired"] = No,
        ["backup_other_account"] = No,
        ["backup_retired"] = No,
        ["backup_unsupported"] = No,
        ["backup_failed"] = No,
        // Google Messages answers a send's network and sign-in codes only from the conversation lookup before it, or
        // as the relay's 4xx to the one SendMessage post, which never reaches the phone (send.go, read_errors.go). A
        // sign-in or pairing loss found during the call takes the place of whatever code the call had, so for a delete
        // or a read mark, whose own failure is unknown, it is unknown too (connection_state.go).
        ["authentication_required"] = YesExcept("ui.markRead", "ui.deleteMessage"),
        ["pairing_lost"] = YesExcept("ui.markRead", "ui.deleteMessage"),
        ["rate_limited"] = Yes,
        ["remote_unavailable"] = Yes,
        ["phone_unavailable"] = Yes,
        ["connection_closed"] = Yes,
        ["network_unavailable"] = Yes,
        ["unexpected_response"] = Yes,
        ["contacts_failed"] = No,
        ["read_failed"] = No,
        ["typing_failed"] = No,
        ["delete_everyone_unsupported"] = Yes,
        // Google Messages, why a read of one conversation failed (read_errors.go conversationReadReasons): a reaction's
        // lookup before it is sent. Elsewhere the app treats each as history_failed and only logs the word.
        ["chat_not_returned"] = Yes,
        ["chat_id_mismatch"] = Yes,
        ["history_http_401"] = Yes,
        ["history_http_403"] = Yes,
        ["history_http_429"] = Yes,
        ["history_unexpected_type"] = Yes,
        ["no_server_response"] = Yes,
        // Google Voice. Sends and deletes make one guarded request, so a sign-in refusal answers it; a read mark and an
        // archive are retried by libgv and may have landed first (send.go, delete.go, folders.go).
        ["auth_required"] = YesExcept("ui.markRead", "ui.updateChat"),
        ["voice_unavailable"] = No,
        // Refusals: the service, or the helper's own look at what it holds, said no before anything changed
        // (Messenger send.go, react.go, mutate.go, updatechat.go, deletechat.go, directory.go; Google Messages
        // deletemessage.go; Google Voice send.go, delete.go).
        ["send_rejected"] = Yes,
        ["upload_failed"] = Yes,
        ["react_rejected"] = Yes,
        ["delete_rejected"] = Yes,
        ["update_rejected"] = Yes,
        ["start_rejected"] = Yes,
        ["unknown_chat"] = Yes,
        ["message_unavailable"] = Yes,
        ["reply_unavailable"] = Yes,
        ["reaction_unavailable"] = Yes,
        ["chat_unavailable"] = Yes,
        ["delete_me_only_unsupported"] = Yes,
        ["not_yours"] = Yes,
        ["e2ee_off"] = Yes,
        ["e2ee_offline"] = Yes,
        // Facebook can reverse itself after refusing an edit, so a refused edit may yet show (mutate.go).
        ["edit_rejected"] = No,
        // The request itself failed, or went unanswered or unconfirmed: it may have happened.
        ["send_failed"] = No,
        ["react_failed"] = No,
        ["edit_failed"] = No,
        ["delete_failed"] = No,
        ["delete_unconfirmed"] = No,
        ["mark_read_failed"] = No,
        ["update_failed"] = No,
        ["start_failed"] = No,
        ["start_unavailable"] = No,
        // Messenger (directory.go, updatechat.go).
        ["start_uncertain"] = No,
        ["update_unconfirmed"] = No,
        // Messenger's group changes (groupstate.go): Messenger's refusal of the task, and the helper's check that the
        // group offers the change, made before anything is sent. An error or no answer may still mean it was made.
        ["change_rejected"] = Yes,
        ["not_allowed"] = Yes,
        ["change_uncertain"] = No,
        // Instagram (readonly.go, chats.go, send.go, sendmedia.go, startchat.go, main.go). Its network and session codes
        // come from one mapping of whatever the send returned (readonly.go failureCode), so they are unknown; a first
        // message's invalid_response comes only from the lookup before it.
        ["chat_not_started"] = Yes,
        ["chat_not_writable"] = Yes,
        ["chat_unknown"] = Yes,
        ["chat_is_self"] = Yes,
        ["invalid_response"] = Yes,
        ["no_media_staged"] = Yes,
        ["send_uncertain"] = No,
        ["group_uncertain"] = No,
        ["challenge_required"] = No,
        ["checkpoint_required"] = No,
        ["consent_required"] = No,
        ["session_expired"] = No,
        ["connection_failed"] = No,
        ["request_timeout"] = No,
        ["account_suspended"] = No,
        ["identity_mismatch"] = No,
        ["session_failed"] = No,
        ["state_expired"] = No,
        ["invalid_cookies"] = No,
        ["resnapshot_required"] = No,
        ["already_logged_in"] = No,
        ["already_connecting"] = No,
    };

    // Google's pairing refusals carry Google's own small numbers (pair_errors.go: pair_refused_3_32,
    // pair_start_google_5), so they are admitted by shape rather than listed. The same shape as
    // GooglePairingFailure.IsCode; a contract check keeps the two in agreement. None answers a mutation.
    private static readonly System.Text.RegularExpressions.Regex PairingShape = new("^pair_[a-z_]+?(_[0-9]{1,4}){0,2}$");

    public static bool IsKnown(string? code) =>
        code is not null && (Codes.ContainsKey(code) || code.Length <= 40 && PairingShape.IsMatch(code));

    public static string Sanitize(string? code) => IsKnown(code) ? code! : "Helper request failed.";

    /// <summary>What <paramref name="method"/> answered with <paramref name="code"/> did.</summary>
    public static HelperOutcome Outcome(string code, string method) =>
        Codes.TryGetValue(code, out var row) && Array.IndexOf(row.UnknownFor, method) < 0 ? row.Outcome : HelperOutcome.Unknown;
}
