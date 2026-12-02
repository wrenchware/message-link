using MessageLink.Core.Backend;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

// The media viewer's own line, apart from the picture rules (MediaAnswers, in Presentation) because it needs the protocol
// library's code words. The contract harness links this file to hold the line to its words and its privacy.
internal static class MediaViewerFailure
{
    // The one line the viewer logs for a media it could not open: fixed words, the provider, the kind of failure and a code word
    // when that is all the message is. Never a message of any other shape, a name, a url or an identifier.
    public static string Line(bool video, string? mediaId, Exception failure, long bytes, long? size, long ms, int tries) =>
        $"media viewer failed kind={(video ? "video" : "photo")} provider={ProviderMedia.DiagnosticFor(mediaId)} error={failure.GetType().Name} " +
        $"failure={(failure is BackendException backend ? backend.Failure.ToString() : "none")} " +
        $"code={(failure is InvalidOperationException && MessageLink.Protocol.ProtocolDispatcher.IsCodeWord(failure.Message) ? failure.Message : "none")} " +
        $"bytes={bytes} size_kb={(size is > 0 ? (size.Value / 1024).ToString(System.Globalization.CultureInfo.InvariantCulture) : "none")} ms={ms} tries={tries}";
}
