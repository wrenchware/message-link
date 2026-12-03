namespace MessageLink.Presentation.Services;

/// <summary>
/// The words a chosen reply shows when the answered message's own weren't kept (a restored draft, a scheduled reply or a
/// send put back): the composer's strip then reads "Reply · Earlier message". The one owner of that stand-in.
/// </summary>
internal static class ReplyStandIn
{
    public const string Text = "Earlier message";
    // Drafts saved before this wording, and the Android client's (SharedEdits.EARLIER_MESSAGE), carry this one.
    private const string Earlier = "Reply to an earlier message";

    /// <summary>A reply's saved words as the composer shows them: the stand-in when none were kept.</summary>
    public static string Of(string? saved) => saved is null or Earlier ? Text : saved;
}
