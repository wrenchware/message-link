using System.Text.Json;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// A pairing the phone removed, and what the app does about it: a reconnect paced rather than retried back to back, one
// plain instruction to pair again instead of a banner per symptom, and local state that stays filed where it is when
// the same account is paired as a new device.
internal static class GooglePairingChecks
{
    public static async Task RunAsync()
    {
        Pauses();
        LostPairingMessage();
        await ListStaysQuietAsync();
        Identities();
        MarkersAndFailures();
    }

    // Google's logout marker alone reconnects; a second within half an hour says the pairing is gone. Library lines and
    // pairing failures arrive as fixed words the user can act on, and never as text from the network.
    private static void MarkersAndFailures()
    {
        var at = new DateTimeOffset(2026, 9, 23, 12, 0, 0, TimeSpan.Zero);
        Check(!GoogleReconnect.LogoutConfirmed(null, at), "A first marker is not proof");
        Check(GoogleReconnect.LogoutConfirmed(at, at.AddMinutes(29)), "A second within the window is");
        Check(!GoogleReconnect.LogoutConfirmed(at, at.AddMinutes(31)), "A marker a day later is the daily rotation");
        Check(!GoogleReconnect.LogoutConfirmed(at, at.AddMinutes(-1)), "A clock gone backwards proves nothing");

        Check(GoogleReconnect.LibraryMessage("Failed to refresh auth token") == "Failed to refresh auth token", "Words pass");
        Check(GoogleReconnect.LibraryMessage("Got 3 messages") == "(other)" && GoogleReconnect.LibraryMessage("person@example.com") == "(other)" &&
            GoogleReconnect.LibraryMessage(null) == "(other)", "Anything else does not");

        Check(GooglePairingFailure.IsCode("pair_refused_3_32") && GooglePairingFailure.IsCode("pair_start_google_5") &&
            GooglePairingFailure.IsCode("pair_no_devices") && !GooglePairingFailure.IsCode("pair_x_12345") && !GooglePairingFailure.IsCode("history_failed"),
            "Pairing codes reach the log only in their fixed shape");
        // libgm reports only the phone's timeouts (2, 3, 6) as "pairing timed out (code: t/c)"; attestation (32, 33,
        // 35) comes as an unknown error the helper names (pair_errors.go). A timeout is not a beta, and attestation
        // cannot be retried away.
        Check(GooglePairingFailure.Message("pair_refused_3_2")?.Text.Contains("code 3/2", StringComparison.Ordinal) == true &&
            !GooglePairingFailure.Message("pair_refused_3_2")!.Text.Contains("beta", StringComparison.Ordinal), "A timeout names its code and no beta");
        Check(GooglePairingFailure.IsCode("pair_attestation_32") && GooglePairingFailure.IsCode("pair_failed_code_17") &&
            GooglePairingFailure.Message("pair_attestation_32")?.Text.Contains("code 32", StringComparison.Ordinal) == true &&
            GooglePairingFailure.Message("pair_attestation_32")!.Text.Contains("can't finish", StringComparison.Ordinal) &&
            !GooglePairingFailure.Message("pair_attestation_32")!.Text.Contains("try again", StringComparison.OrdinalIgnoreCase), "Attestation says a new pairing cannot finish, not to try again");
        Check(GooglePairingFailure.Message("pair_failed_code_17")?.Text.Contains("code 17", StringComparison.Ordinal) == true, "Another refusal names its number");
        Check(GooglePairingFailure.Message("pair_finish_google_9")?.Text.Contains("error 9", StringComparison.Ordinal) == true, "Google's own error number");
        Check(GooglePairingFailure.Message("pair_wrong_emoji") is { } emoji && emoji.Text.Contains("emoji", StringComparison.Ordinal), "Wrong emoji");
        Check(GooglePairingFailure.Message("history_failed") is null, "Other codes keep the general message");
        Console.WriteLine("PASS One logout marker reconnects and a second within 30 minutes means unpaired; pairing failures name Google's reason");
    }

    private static void Pauses()
    {
        Check(GoogleReconnect.Pause(1) == TimeSpan.FromSeconds(15) && GoogleReconnect.Pause(2) == TimeSpan.FromSeconds(30) &&
            GoogleReconnect.Pause(3) == TimeSpan.FromMinutes(1) && GoogleReconnect.Pause(4) == TimeSpan.FromMinutes(2) &&
            GoogleReconnect.Pause(5) == TimeSpan.FromMinutes(5) && GoogleReconnect.Pause(40) == TimeSpan.FromMinutes(5) &&
            GoogleReconnect.Pause(0) == TimeSpan.FromSeconds(15), "Reconnect pauses");
        Check(GoogleReconnect.Code("pairing_lost") == "pairing_lost" && GoogleReconnect.Code("not_found") == "not_found" &&
            GoogleReconnect.Code("Pairing") == "other" && GoogleReconnect.Code("a b") == "other" && GoogleReconnect.Code(null) == "other" &&
            GoogleReconnect.Code(new string('a', 33)) == "other", "Helper connection codes reach the log only as known characters");
        Console.WriteLine("PASS A failed Google connection pauses 15 s, 30 s, 1, 2 then 5 minutes, and helper codes reach the log only as fixed words");
    }

    private static void LostPairingMessage()
    {
        var lost = GoogleReadFailure.Map("pairing_lost");
        Check(lost.Failure == BackendFailure.AuthenticationRequired && lost.Message.Contains("Sign in again on your Message Link Server's page", StringComparison.Ordinal), "Lost pairing");
        // A pause after a failed attempt is an ordinary unavailable read, which the conversation already retries
        // quietly.
        Check(GoogleReadFailure.Map("connect_backoff").Failure == BackendFailure.Unavailable, "Pause");
        Console.WriteLine("PASS A pairing the phone removed asks for a new sign-in on the server's page, and a paused reconnect reads as unavailable");
    }

    // The connection notice says a service needs signing in or pairing again. The list adds nothing for that cause (no
    // "could not refresh … reconnect") and still keeps the saved conversations.
    private static async Task ListStaysQuietAsync()
    {
        var lost = await PartialChatPages.ReadAsync(() => throw GoogleReadFailure.Map("pairing_lost"), "google-direct:", "Google Messages", null, default);
        Check(lost.Warning is null && lost.UnavailableScopes is ["google-direct:"], "A lost pairing added a list banner");
        var away = await PartialChatPages.ReadAsync(() => throw GoogleReadFailure.Map("phone_unavailable"), "google-direct:", "Google Messages", null, default);
        Check(away.Warning?.Contains("could not refresh", StringComparison.Ordinal) == true && away.UnavailableScopes is ["google-direct:"], "An unreachable phone lost its banner");
        Console.WriteLine("PASS The list says nothing of its own about a lost pairing, keeps its saved rows, and still reports an unreachable phone");
    }

    private static void Identities()
    {
        static (string? Device, string? Account) Parse(string json) { using var document = JsonDocument.Parse(json); return GooglePairingIdentity.Identity(document.RootElement.Clone()); }
        Check(Parse("""{"mobile":{"userID":123456,"sourceID":"person@example.com"}}""") == ("123456", "person@example.com"), "Numeric device");
        Check(Parse("""{"mobile":{"userID":"abc","sourceID":""}}""") == ("\"abc\"", null), "String device keeps its raw text, as the profile has always hashed it");
        Check(Parse("""{"browser":{}}""") == (null, null) && Parse("[]") == (null, null), "No device");

        var kept = ("111", "person@example.com");
        Check(GooglePairingIdentity.ProfileDevice("222", "person@example.com", kept) == "111", "Same account files under the kept device");
        Check(GooglePairingIdentity.ProfileDevice("222", "other@example.com", kept) == "222", "Another account never uses it");
        Check(GooglePairingIdentity.ProfileDevice("222", null, kept) == "222" && GooglePairingIdentity.ProfileDevice("222", "person@example.com", null) == "222", "Nothing kept");

        Check(GooglePairingIdentity.KeepsOldDevice("111", "person@example.com", "222", "person@example.com"), "Same account, new device keeps");
        Check(!GooglePairingIdentity.KeepsOldDevice("111", "person@example.com", "111", "person@example.com"), "Same device needs nothing kept");
        Check(!GooglePairingIdentity.KeepsOldDevice("111", "person@example.com", "222", "other@example.com"), "Another account starts afresh");
        Check(!GooglePairingIdentity.KeepsOldDevice("111", null, "222", null), "An unknown account keeps nothing");
        Console.WriteLine("PASS Pairing the same account as a new device keeps local state under the old device; another account starts afresh");
    }

    private static void Check(bool condition, string what) { if (!condition) throw new Exception("Google pairing check failed: " + what); }
}
