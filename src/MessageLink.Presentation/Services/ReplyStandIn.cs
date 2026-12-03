namespace MessageLink.Presentation.Services;

/// <summary>
/// The words a chosen reply shows when the answered message's own weren't kept (a restored draft, a scheduled reply or a
/// send put back): the composer's strip then reads "Reply · Earlier message". Shown only, never saved: a reply keeps the
/// words it was saved with, or none, so another device's draft carries its own stand-in rather than this one.
/// </summary>
internal static class ReplyStandIn
{
    private const string Text = "Earlier message";
    // Drafts saved before this wording, by either app, carry this one (the Android client's copy: DraftRows.shownPreview).
    private const string Earlier = "Reply to an earlier message";

    /// <summary>A reply's saved words as the composer shows them: the stand-in when none were kept.</summary>
    public static string Of(string? saved) => saved is null or Earlier ? Text : saved;
}
