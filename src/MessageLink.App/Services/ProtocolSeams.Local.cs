using Microsoft.Extensions.DependencyInjection;
using MessageLink.Client;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.App.Services;

// The client half, made from the server this run chose (ProtocolMode): its own on this PC over the pipe, or one on the network. No backend, no router, no helper.
internal sealed partial class ProtocolSeams
{
    /// <summary>
    /// The client half alone, for <c>MESSAGELINK_PROTOCOL=local</c> and <c>remote</c>: no backend, no router, no helper; the link
    /// to the server (on the pipe, or on the network) is made here and begun by <see cref="App"/> once the services exist.
    /// </summary>
    public static ProtocolSeams CreateLocal(IServiceProvider provider)
    {
        var protector = provider.GetRequiredService<IStateProtector>();
        var version = typeof(ProtocolSeams).Assembly.GetName().Version?.ToString(3) ?? "dev";
        var remote = ProtocolMode.Current.Remote;
        var settings = remote ? RemoteServer.CurrentSettings(protector) : null;
        var link = remote
            ? RemoteServer.CreateLink(protector, version, AppLog.Write, () => ProgressIndicator.SinceLaunch, settings)
            : LocalLink.Create(protector, version, AppLog.Write, () => ProgressIndicator.SinceLaunch, headless: ProtocolMode.Current.OwnServer,
                relaunchForRestore: App.RelaunchForServerRestore, packageClosing: WindowsStoreUpdates.PackageClosing);
        // The replica of a server on the network is filed under the certificate this client pins, so pairing with another server starts another replica.
        var serverId = remote ? ReplicatedStateStore.ServerIdOf(settings!.Fingerprint) : ReplicatedStateStore.LocalServer;
        // The server decodes no video (a Linux one cannot), so a still made from a clip is this client's, kept in a cache of its own and never
        // in this PC's media.db (ClientVideoStills).
        // Only for a server on the network: the server on this PC makes its stills itself, and asking it for the clip would copy it once more for nothing.
        var stills = remote ? ClientVideoStills.Create(provider.GetService<IVideoFrameExtractor>(), protector, serverId, AppLog.Write) : null;
        return Over(link.Client, link.State, protector, provider.GetRequiredService<PrivateReading>(), link: link, serverId: serverId, stills: stills);
    }
}
