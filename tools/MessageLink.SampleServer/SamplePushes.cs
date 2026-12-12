using MessageLink.Server.Network;
using MessageLink.Protocol;

namespace MessageLink.SampleServer;

/// <summary>
/// The sample server's pushes: the real notifier and sealing, with a stand-in for Firebase that writes each sealed push to <c>pushes/</c> in its folder
/// (the newest also as <c>pushes/latest.txt</c>), for a person to hand to the emulator's debug receiver. The offer names a made-up project, which a debug
/// build of the phone knows to register without Firebase.
/// </summary>
internal sealed class SamplePushes(string folder, Action<string> say) : IPushTransport
{
    /// <summary>The made-up project a debug phone recognises: it registers with a stand-in token rather than asking Firebase.</summary>
    public const string Project = "sample-project";

    public static PushOffer Offer { get; } = new(true, Project, "0", "sample", [new PushApp("com.natvlabs.messagelink.dev", "sample"), new PushApp("com.natvlabs.messagelink", "sample")]);

    private int count;

    public async Task<PushOutcome> SendAsync(string token, string sealedPush, bool urgent, CancellationToken cancellationToken = default)
    {
        var at = Path.Combine(folder, "pushes");
        Directory.CreateDirectory(at);
        var number = Interlocked.Increment(ref count);
        await File.WriteAllTextAsync(Path.Combine(at, $"{number:D4}.txt"), sealedPush, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(at, "latest.txt"), sealedPush, cancellationToken).ConfigureAwait(false);
        say($"push {number} {(urgent ? "urgent" : "quiet")} written to pushes/{number:D4}.txt");
        return PushOutcome.Sent;
    }
}
