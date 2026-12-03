using System.Text.RegularExpressions;

namespace MessageLink.Core.Services;

// The source of a shipped build, for the AGPL offer: a server image links to the commit it was built from, and a Windows
// release to its v<version> tag (docs/release.md). A build with neither (a development copy) gets the repository.
public static partial class SourceCode
{
    public const string Repository = "https://github.com/wrenchware/message-link";

    public static string For(string? version = null, string? revision = null)
    {
        if (revision is { } commit && CommitWord().IsMatch(commit)) return Repository + "/tree/" + commit;
        if (version is { } release && VersionWord().IsMatch(release)) return Repository + "/tree/v" + release;
        return Repository;
    }

    [GeneratedRegex(@"^[0-9a-f]{12,40}\z")]
    private static partial Regex CommitWord();

    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+\z")]
    private static partial Regex VersionWord();
}
