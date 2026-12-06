using Microsoft.Extensions.DependencyInjection;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Protocol;
using MessageLink.WindowsPlatform;

namespace MessageLink.Server.Windows;

/// <summary>
/// The PC's server (<see cref="ServerComposition"/>) with what only Windows has: DPAPI, Windows' imaging, the renewal's
/// WebView2 on the shell's STA thread, and its own administration and sign-in windows. Building it connects nothing;
/// the providers are started only by the run's restore (<see cref="ComposedServer.StartRunAsync"/>), and only when the
/// server was started with <c>--restore</c>.
/// </summary>
internal static partial class WindowsServerStartup
{
    /// <param name="log">Where the composition's words go.</param>
    /// <param name="sta">The shell's STA thread (<see cref="ServerShell.Sta"/>), where the Google renewal's browser
    /// runs.</param>
    /// <param name="restore">Whether the run's restore will run (the server was started with <c>--restore</c>), so that
    /// a client's restore calls wait for it.</param>
    public static ComposedServer Compose(Action<string> log, IStaQueue sta, bool restore = false)
    {
        var layout = ServerLayout.Windows(AppPaths.DataRoot);
        var folderChoice = Path.Combine(layout.BackupPaths.Backup, "folder.txt");
        var version = typeof(WindowsServerStartup).Assembly.GetName().Version?.ToString(3) ?? "dev";
        var protector = new WindowsStateProtector();
        // Before anything can open a profile or a page sign-in make one (the pipe and the page open after this): the
        // Voice profiles no saved number names go, as on Linux. A sweep that fails leaves them for the next start.
        try { GoogleProfileSweep.SweepVoiceAsync(protector, log).GetAwaiter().GetResult(); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { log($"browser sweep failed reason={failure.GetType().Name}"); }
        var platform = new ServerPlatform(protector, new WindowsPhotoReencoder(),
            // The renewal's browser is WebView2 on the shell's STA thread, the app's own code (MessageLink.Windows).
            // Building it loads nothing: WebView2 starts only when something asks for a refresh, and nothing does until
            // the keeper starts, which only a restore does.
            new WebViewGoogleBrowser(sta), new StaKeepers(sta), new MessengerSealedCells(),
            // On its page the PC's server names itself windows, and removing Messenger there keeps the device where it
            // is, so a later sign-in on this PC reuses it.
            ServerAdminHost.Windows(DateTimeOffset.UtcNow),
            ServerFeeds.All,
            // The server restores its own accounts only with --restore. The slots exist from here, before the pipe
            // opens, so a client that asks for a restore ahead of the server's own begins waits for it (RestoreOnce).
            restore ? RestoreOnce.ForAll() : RestoreOnce.None,
            new ProtectedChatSnoozeStore(AppPaths.Combine(ProtectedChatSnoozeStore.FolderName)),
            new ServerLogFiles(ServerLogs.Paths(AppPaths.DataRoot)), version,
            // The server's own backup goes into the folder the person chose on the page, the PC backup's folder and
            // password taken over the first time: once the backends are built, just before the backup is made, so a
            // start that fails before then has taken nothing over.
            () =>
            {
                PcBackupHandover.Take(AppPaths.DataRoot, layout.BackupPaths, folderChoice, log);
                return MessageLink.Server.Backup.ServerBackupService.ReadFolderChoice(folderChoice);
            }, log)
        { VideoFrames = new WindowsVideoFrameExtractor() };
        // The sign-in keeper is not started here: it listens for Google's refusals and renews, so it starts with the
        // restore and only with --restore, the one thing that lets a provider touch the network.
        var server = ServerComposition.Compose(layout, platform);
        ConfigureSignIn(server, log);
        return server;
    }

    // Every keeper's decisions on the shell's STA thread, where the renewal's WebView2 lives, as the window's are on its
    // interface thread; nothing runs beside them.
    private sealed class StaKeepers(IStaQueue sta) : IServerKeepers
    {
        public bool PostFirst(Action work) => sta.TryEnqueue(work);
        public bool PostAdded(Action work) => sta.TryEnqueue(work);
        public void FirstStarted(GoogleMessagesBackend account, CancellationToken stop) { }
        public void AddedStarting(ProviderAccounts.Account account, CancellationToken stop) { }
        public Task StopAsync() => Task.CompletedTask;
        public void Dispose() { }
    }
}
