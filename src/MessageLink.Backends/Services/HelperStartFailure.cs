namespace MessageLink.App.Services;

// Why the system would not start one of the helper processes, said to someone who did not build Message Link. A helper
// missing from the install, or one the system refused to run, otherwise reaches the person as a build instruction, as
// "check your phone connection", or as a sign-in that could not finish, and the exception's type alone can't tell those
// apart afterwards. Process.Start's own message names the full path, so only the system's error number is ever written
// down (win32=<n>, which on Linux is the errno), never the message.
//
// The numbers and the sentences are the platform's (HelperStartTable): Windows' in MessageLink.Windows, Linux's in the
// Linux server. Each host sets its table before it starts a helper.
internal static class HelperStartFailure
{
    public const string Missing = "helper_missing";
    public const string Blocked = "helper_blocked";
    public const string Failed = "helper_start_failed";

    // The app and a helper from different versions of Message Link, which only a mixed or damaged install produces.
    public static readonly MessageLink.Core.Services.Sentence OutOfDateSentence = $"Part of Message Link is out of date. Reinstall Message Link.";

    private static HelperStartTable? platform;

    /// <summary>The table of the system this process starts helpers on. Read only once a start was refused, so a
    /// process that starts none (the app) never sets it.</summary>
    public static HelperStartTable Platform
    {
        get => platform ?? throw new InvalidOperationException("No helper start table: the host sets one before it starts a helper.");
        set => platform = value;
    }

    // The system's error number a refused start carried, or null for anything that is not a refused start.
    public static int? Win32Code(Exception failure) =>
        failure is System.ComponentModel.Win32Exception refused ? refused.NativeErrorCode : null;

    // helper_blocked, helper_missing or helper_start_failed for a start the system refused; null otherwise.
    public static string? Code(Exception failure) => Win32Code(failure) is { } code ? Platform.Code(code) : null;

    /// <summary>Whether the code says the helper could not be started. Needs no table, so a client that starts no
    /// helper can read a server's code with it.</summary>
    public static bool IsStartCode(string? code) => code is Missing or Blocked or Failed;

    // What the person is told for one of these codes, or null when the code is not about starting a helper.
    public static MessageLink.Core.Services.Sentence? Sentence(string? code) => code switch
    {
        Missing or Blocked or Failed => Platform.Sentence(code),
        "unsupported_protocol" => OutOfDateSentence,
        _ => null,
    };

    public static MessageLink.Core.Services.Sentence? Sentence(Exception failure) => Sentence(Code(failure));

    // For a log line: the code and the number, both fixed words.
    public static string Fields(Exception failure) =>
        $"reason={Code(failure) ?? "none"} win32={Win32Code(failure)?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}";
}

/// <summary>
/// A helper the system would not start, as a backend failure whose message is the platform's sentence for its code. The
/// sentence is the app's own, never a provider's, so a face that ends a sign-in shows it as it is (the server page).
/// </summary>
internal sealed class HelperStartException(string code)
    : MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.Unavailable, HelperStartFailure.Sentence(code)!)
{
    public string Code { get; } = code;
}

/// <summary>
/// One system's reading of a refused helper start: which of its error numbers mean the helper is missing and which that
/// it was not allowed to run (any other is a start that failed), and the sentence a person reads for each.
/// </summary>
internal sealed record HelperStartTable(IReadOnlySet<int> MissingNumbers, IReadOnlySet<int> BlockedNumbers,
    MessageLink.Core.Services.Sentence MissingSentence, MessageLink.Core.Services.Sentence BlockedSentence, MessageLink.Core.Services.Sentence FailedSentence)
{
    public string Code(int number) =>
        BlockedNumbers.Contains(number) ? HelperStartFailure.Blocked : MissingNumbers.Contains(number) ? HelperStartFailure.Missing : HelperStartFailure.Failed;

    public MessageLink.Core.Services.Sentence Sentence(string code) => code switch
    {
        HelperStartFailure.Missing => MissingSentence,
        HelperStartFailure.Blocked => BlockedSentence,
        _ => FailedSentence,
    };
}
