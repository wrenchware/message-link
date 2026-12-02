using System.Diagnostics;
using MessageLink.App.Services;
using MessageLink.Core.Services;

namespace MessageLink.App;

// A PC that runs its own Message Link Server. The server runs as the signed-in user, started by this window (it starts
// with Message Link only), and this window is its client like any other. Close Message Link closes the app only, and the server shows the same tray
// icon until a window is open again (ServerTray); "Quit Message Link and server" closes the app and then the server.
public partial class App
{
    /// <summary>Set by the tray's "Quit Message Link and server" once its quit is going ahead: after this window's own sends, the server is asked to stop too.</summary>
    internal bool StopServerOnQuit { get; set; }

    // Every launch, off the interface thread: the sign-in Run value an earlier per-user install wrote for its server goes (ServerStartup). A development copy and the
    // Store package never reach it.
    private static void RemoveServerStartup()
    {
        if (!ServerStartup.CanRemove) return;
        _ = Task.Run(() =>
        {
            var outcome = ServerStartup.RemoveLeftover(Microsoft.Win32.Registry.CurrentUser);
            if (outcome != "none") AppLog.Write($"server startup value={outcome}");
        });
    }
    // The tray's "Quit Message Link and server", after this window's own sends were waited for (LocalQuit): MessageLinkServer.exe --quit, which asks the server's hidden window
    // and refuses while one of the server's own mutations is still on the wire (exit 2); that is asked again within the sends bound. Waited for within the
    // providers' bound and then left: the stop is under way in the server whatever this window does next.
    private static async Task StopOwnServerAsync(ShutdownBudget budget)
    {
        var clock = Stopwatch.StartNew();
        var executable = LocalServer.Locate(AppContext.BaseDirectory, LocalServer.OverridePath());
        if (executable is null)
        {
            AppLog.Write("shutdown own_server action=stop outcome=missing");
            return;
        }
        var code = -1;
        while (true)
        {
            try
            {
                using var quit = Process.Start(new ProcessStartInfo(executable, "--quit") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable)! });
                if (quit is null) break;
                using var bound = new CancellationTokenSource(budget.Providers + budget.Sweep);
                try { await quit.WaitForExitAsync(bound.Token); code = quit.ExitCode; }
                catch (OperationCanceledException) { code = -2; }
            }
            catch (Exception failure)
            {
                AppLog.Write($"shutdown own_server action=stop error={failure.GetType().Name}");
                return;
            }
            // 2: it refused (a send of its own is on the wire) or was slow; asked again while the sends bound lasts.
            if (code != 2 || clock.Elapsed >= budget.Sends) break;
            await Task.Delay(250);
        }
        AppLog.Write($"shutdown own_server action=stop outcome={code switch { 0 => "stopped", 1 => "none_running", 2 => "busy", -2 => "waiting", _ => "unknown" }} ms={clock.ElapsedMilliseconds}");
    }

    /// <summary>
    /// The server's own page on this PC, opened signed in (<see cref="MessageLink.Server.LocalPageLink"/>): a one-time code the page takes once, in
    /// <see cref="ServerPageWindow"/>. Its certificate is the server's own, which a browser does not know and would ask about; the window trusts it by the fingerprint
    /// the server wrote. A server elsewhere still opens in the browser.
    /// </summary>
    internal async Task OpenServerPageAsync(string? section = null)
    {
        try
        {
            // A server elsewhere: its own address, where the page asks for its password.
            if (ProtocolMode.Current.Remote || !ProtocolMode.Current.OwnServer)
            {
                var socket = RemoteServer.CurrentSettings(new MessageLink.WindowsPlatform.WindowsStateProtector()).Socket;
                AppLog.Write($"server page open outcome={(socket is null ? "no_server" : "opened")}");
                if (socket is not null) await Windows.System.Launcher.LaunchUriAsync(new UriBuilder("https", socket.Host, socket.Port) { Query = section is null ? "" : "section=" + Uri.EscapeDataString(section) }.Uri);
                return;
            }
            // A server just starting (a fresh start, Manage server at sign-in, a new install) hasn't opened its page yet, and page.json is still its last run's or not
            // written: the link is made for the page as it is once something listens there (LocalPageLink.WaitForListeningPageAsync), within the code's lifetime.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var (page, listening) = await MessageLink.Server.LocalPageLink.WaitForListeningPageAsync(AppPaths.DataRoot, TimeSpan.FromSeconds(20), CancellationToken.None);
            if (!listening || clock.ElapsedMilliseconds >= 100) AppLog.Write($"server page waited ms={clock.ElapsedMilliseconds} listening={listening}");
            var link = MessageLink.Server.LocalPageLink.Issue(AppPaths.DataRoot, DateTimeOffset.UtcNow);
            AppLog.Write($"server page open outcome={(link is null ? "no_page" : "opened")}");
            if (link is null)
            {
                if (window is { } main) main.ShowActionNotice("Message Link Server's page isn't on yet. Try again once the server has started.");
                return;
            }
            var address = section is null ? link : link + "&section=" + Uri.EscapeDataString(section);
            // In Message Link's own window, which trusts the server's certificate by its fingerprint; the browser (which asks whether to go on) only when the window
            // can't: a server that wrote no fingerprint, or no WebView2.
            if (page is not null && await ServerPageWindow.ShowAsync(address, page)) return;
            await Windows.System.Launcher.LaunchUriAsync(new Uri(address));
        }
        catch (Exception failure) { AppLog.Write($"server page open error={failure.GetType().Name}"); }
    }
}
