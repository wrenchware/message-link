namespace MessageLink.App.Services;

// What the Google Messages and Google Voice sign-in windows say about Google turning a sign-in away, and whether a
// saved connection is worth mentioning.
internal static class GoogleSignInNotices
{
    // Google's "Couldn't sign you in" page, which it shows to browsers and embedded windows it will not accept ("This
    // browser or app may not be secure", support.google.com/accounts/answer/7675428). Unrecognised, it would leave the person
    // on Google's page, and closing the window would say the sign-in had been cancelled. Recognised by where it
    // lives on accounts.google.com, as public reports give it: /v3/signin/rejected in the current flow (the chrome-use
    // project's issue 387) and /signin/v2/deniedsigninrejected in the one before it (a Vivaldi forum report, 2020). Not
    // seen live from this app; a page Google moves elsewhere is simply not recognised, which leaves things as they were.
    // The same page may give other reasons, so the wording claims only that Google did not allow the sign-in.
    public static bool IsRejectedPage(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || !uri.Host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase)) return false;
        var path = uri.AbsolutePath.TrimEnd('/');
        return path.Equals("/v3/signin/rejected", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/signin/v2/deniedsigninrejected", StringComparison.OrdinalIgnoreCase);
    }

    // In the window, while Google's page is showing.
    public const string RejectedInWindow = "Google didn't allow sign-in in this window. Close it and try again later.";
    // Afterwards, once the window has closed.
    public const string Rejected = "Google didn't allow sign-in from the sign-in window. Try again later.";
}
