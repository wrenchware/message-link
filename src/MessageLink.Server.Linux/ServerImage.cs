using System.Text.RegularExpressions;

namespace MessageLink.Server.Linux;

/// <summary>
/// Where the server's image came from, as the image says (<c>MESSAGES_CHANNEL</c>, <c>MESSAGES_REVISION</c> and the
/// build time, <c>MESSAGES_IMAGE_BUILT</c> or <c>MESSAGES_CHROME_BUILT</c>): build arguments the GitHub workflow and
/// install-unraid.sh set. A value that is not the expected shape is not shown (null), never passed on as it is.
/// </summary>
internal sealed partial record ServerImage(string? Channel, string? Revision, DateTimeOffset? Built)
{
    public static ServerImage FromEnvironment(Func<string, string?> variable) =>
        new(variable("MESSAGES_CHANNEL") is { } channel && ChannelWord().IsMatch(channel) ? channel : null,
            variable("MESSAGES_REVISION") is { } revision && RevisionWord().IsMatch(revision) ? revision[..12] : null,
            ChromeBuild.ParseBuilt(variable("MESSAGES_IMAGE_BUILT")) ?? ChromeBuild.ParseBuilt(variable("MESSAGES_CHROME_BUILT")));

    // \z, not $: $ also matches before a final newline, and these values reach the server's owner's dialog.
    [GeneratedRegex(@"^[a-z][a-z0-9:._-]{0,63}\z")]
    private static partial Regex ChannelWord();

    [GeneratedRegex(@"^[0-9a-f]{12,40}\z")]
    private static partial Regex RevisionWord();
}
