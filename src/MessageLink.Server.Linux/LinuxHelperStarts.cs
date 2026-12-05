using MessageLink.App.Services;

namespace MessageLink.Server.Linux;

/// <summary>Linux's reading of a helper it would not start (<see cref="HelperStartFailure"/>), by errno, worded for
/// the server's image.</summary>
internal static class LinuxHelperStarts
{
    public static readonly HelperStartTable Table = new(
        // ENOENT: the helper's file is not in the image.
        MissingNumbers: new HashSet<int> { 2 },
        // EACCES: the file is there but may not be run, as a volume mounted noexec or a lost execute bit leaves it.
        BlockedNumbers: new HashSet<int> { 13 },
        MissingSentence: $"Part of Message Link is missing. Reinstall the server image.",
        BlockedSentence: $"Part of Message Link isn't allowed to run. Check the container's file permissions.",
        FailedSentence: $"Part of Message Link couldn't start. Restart the server.");
}
