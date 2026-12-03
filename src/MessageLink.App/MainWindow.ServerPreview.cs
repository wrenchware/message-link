using MessageLink.App.Services;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    // --shell-preview (tools\Run-DevBuild.ps1 -Preview): the server's screen with sample data and no server (PreviewServerPlace). -ServerState connected or lost
    // draws this PC as a client of a server, which a preview otherwise never is. The preview exists in Debug builds only (ShellNavigationProbe), so a release
    // never takes this path.
#if DEBUG
    private static bool ServerPreview => ShellNavigationProbe.Preview;
    private static string? PreviewServerState => ShellNavigationProbe.Preview ? Environment.GetEnvironmentVariable("MESSAGELINK_PREVIEW_SERVER") : null;

    private static IServerPlace ServerPlace(ServerPlaceHooks hooks) => ServerPreview ? new PreviewServerPlace(PreviewServerState, hooks) : new LiveServerPlace(hooks);
#else
    private static bool ServerPreview => false;
    private static string? PreviewServerState => null;

    private static IServerPlace ServerPlace(ServerPlaceHooks hooks) => new LiveServerPlace(hooks);
#endif
}
