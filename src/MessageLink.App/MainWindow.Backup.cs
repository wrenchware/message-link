using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;

namespace MessageLink.App;

// The server keeps the backups, this PC's own server as much as one on the network, and its page manages them: Message Link makes none of
// its own. Settings' Backup row says how the server's backup stands, only when that wants a look, and goes out to the page.
public sealed partial class MainWindow
{
    private TextBlock? BackupStatus => settingsView?.FindName("BackupStatus") as TextBlock;
    private bool followingBackup;

    private void UpdateBackupRow()
    {
        if (closed || BackupStatus is not { } line) return;
        // The sample has no server and so no backup to speak of.
        if (!ProtocolMode.IsLocal && PreviewServerState is null)
        {
            if (settingsView?.FindName("BackupRow") is FrameworkElement sampleRow) sampleRow.Visibility = Visibility.Collapsed;
            return;
        }
        // The server keeps them, so the row goes out to its page.
        if (settingsView?.FindName("BackupLink") is Button link) link.Content = new FontIcon { Glyph = Views.SettingsCards.ToBrowser, FontSize = 14 };
        // The server's backup signal (protocol 26) reads the row again while Settings shows it.
        if (!followingBackup && App.Ports.Seams is { } seams)
        {
            followingBackup = true;
            seams.State.BackupChanged += (_, _) => DispatcherQueue.TryEnqueue(() => { ForgetServerBackupRow(); UpdateBackupRow(); });
        }
        // Nothing until the server has said it wants a look, so the row doesn't flash on the way to hidden.
        if (string.IsNullOrEmpty(line.Text) && settingsView?.FindName("BackupRow") is FrameworkElement row) row.Visibility = Visibility.Collapsed;
        _ = ShowServerBackupRowAsync(line);
    }

    internal static bool UsesRemoteServer => ProtocolMode.Current is { Remote: true } || PreviewServerState is not null;

    // The server's backup on a connection of its own (ServerBackupSession).
    private static Services.Move.ServerBackupSession OpenServerBackup()
    {
        var protector = ServerProtector;
        var folder = AppPaths.Combine("Server");
        var settings = RemoteServer.CurrentSettings(protector);
        var version = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "dev";
        return Services.Move.ServerBackupSession.ForSavedServer(settings, new MessageLink.Protocol.ClientToken(folder, protector, RemoteServer.TokenFile),
            new ServerBinding(Path.Combine(folder, RemoteServer.ServerFile), protector), version, RemoteServer.DeviceName(), AppLog.Write, RemoteServer.Dialing(settings, AppLog.Write));
    }

    // Settings redraws from many places, and each redraw opening a connection of its own to the server for this row is
    // too many. So one read at a time, with at most one more owed when the row was marked stale meanwhile, and an answer kept for a while; opening Settings and the
    // server's backup signal mark it stale.
    private static readonly TimeSpan ServerBackupKept = TimeSpan.FromSeconds(30);
    private Services.Move.ServerBackupView? serverBackupView;
    private long serverBackupReadAt;
    private bool serverBackupReading, serverBackupStale = true;

    // This PC's own server, read over the connection the window already has to it: no pairing or certificate stands between them, so its
    // answer is the backup's or nothing.
    private static async Task<Services.Move.ServerBackupView> ReadOwnServerBackupAsync()
    {
        if (App.Ports.Seams is not { Client: { IsConnected: true } client })
            return Services.Move.ServerBackupView.Of(Services.Move.ServerBackupPage.NotReached);
        if (client.Version is not { } version || version < MessageLink.Protocol.ProtocolVersion.ServerBackup)
            return Services.Move.ServerBackupView.Of(Services.Move.ServerBackupPage.TooOld);
        try { return new(Services.Move.ServerBackupPage.Ready, await new MessageLink.Protocol.ServerBackupProxy(client).StatusAsync()); }
        catch (Exception failure)
        {
            return Services.Move.ServerBackupView.Of(failure is MessageLink.Core.Backend.BackendException { Failure: not MessageLink.Core.Backend.BackendFailure.Unavailable }
                or MessageLink.Protocol.ProtocolException ? Services.Move.ServerBackupPage.Failed : Services.Move.ServerBackupPage.NotReached);
        }
    }

    private void ForgetServerBackupRow() => serverBackupStale = true;

    private async Task ShowServerBackupRowAsync(TextBlock line)
    {
        if (!serverBackupStale && serverBackupView is { } kept && serverBackupReadAt != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(serverBackupReadAt) < ServerBackupKept)
        {
            DrawServerBackupRow(line, kept);
            return;
        }
        // The read under way draws when it ends, and reads once more first if it was marked stale meanwhile.
        if (serverBackupReading) return;
        serverBackupReading = true;
        Services.Move.ServerBackupView view;
        try
        {
            do
            {
                serverBackupStale = false;
                try
                {
                    if (ProtocolMode.Current.OwnServer) view = await ReadOwnServerBackupAsync();
                    else
                    {
                        using var session = OpenServerBackup();
                        view = await session.LoadAsync();
                    }
                }
                catch (Exception) { view = Services.Move.ServerBackupView.Of(Services.Move.ServerBackupPage.NotReached); }
                serverBackupView = view;
                // A failed read isn't kept: the next redraw (the link back, say) asks again.
                serverBackupReadAt = view.Page is Services.Move.ServerBackupPage.NotReached or Services.Move.ServerBackupPage.Failed ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
            }
            while (serverBackupStale && !closed);
        }
        finally { serverBackupReading = false; }
        if (closed) return;
        // The line Settings shows now: it may have been built again while this read.
        DrawServerBackupRow(BackupStatus ?? line, view);
    }

    private void DrawServerBackupRow(TextBlock line, Services.Move.ServerBackupView view)
    {
        line.Text = Services.Move.ServerBackupWords.Row(view, DateTimeOffset.Now);
        if (settingsView?.FindName("BackupRow") is FrameworkElement row) row.Visibility = Services.Move.ServerBackupWords.WantsALook(view) ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void Backup_Click(object sender, RoutedEventArgs args)
    {
        if (closed || !ProtocolMode.IsLocal) return;
        _ = App.Current.OpenServerPageAsync("backups");
    }
}
