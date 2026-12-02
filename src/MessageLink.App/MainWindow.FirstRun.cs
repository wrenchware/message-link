using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using MessageLink.App.Services;

namespace MessageLink.App;

// What someone new to Message Link is told, once each, and what a launch after a crash says:
//
// - The first time closing the window leaves Message Link running in the tray (the default), a Windows notification
//   says where it went. Vanishing with nothing said reads as quitting.
// - After the first account connects through a new sign-in or pairing, the setup pages (MainWindow.Setup) ask about
//   notifications, the look, starting with Windows and privacy. Starting with Windows is off by default, so unasked,
//   after a restart nothing runs and no notification arrives until Message Link is opened.
// - The launch after this build's last run ended without its shutdown says "Message Link closed unexpectedly last
//   time", with Save logs, rather than only writing previous_exit=unclean.
//
// The first two are recorded in app-preferences.json (FirstUse has the rules); an install that already has an account
// saved never sees either. The third is the run marker's (RunMarker.CrashNotice).
public sealed partial class MainWindow
{
    // From the constructor, before the window is first shown and before any sign-in this run: the crash notice is in the
    // first frame or not at all, and an existing install's notes are settled before it can close or connect anything.
    private void InitializeFirstRun()
    {
        var accounts = AppPreferences.SettleFirstUse(AnySavedAccount);
        AppLog.Write($"first use launch accounts={accounts} tray_hint={(AppPreferences.TrayHintDue ? "due" : "done")} " +
            $"setup={(AppPreferences.SetupDue ? "due" : "done")}");
        OpenCrashNoticeIfDue();
        InitializeSetup();
    }

    // Any service's saved sign-in on this PC. Unreadable counts as saved: a note an existing install never sees is the
    // safe mistake, setup pages shown on a restore the unsafe one.
    private static bool AnySavedAccount()
    {
        try
        {
            return Services.ServiceSetup.Any;
        }
        catch (Exception) { return true; }
    }

    // ---- Closing to the tray ----

    // Closing has just hidden the window in the tray (HideToTray). The first time, a notification says it is still
    // running and where to find it; clicking it opens the window (App.HandleNotificationActionFirst). Notifications off,
    // paused or unavailable (a development copy) skip it, and skipped is as final as shown. Queued behind the hide, since
    // registering for notifications on the spot can take most of a tenth of a second.
    private void ExplainTrayOnce()
    {
        if (!AppPreferences.TrayHintDue) return;
        AppPreferences.MarkTrayHintShown();
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            string outcome;
            try
            {
                var toasts = App.Ports.Toasts;
                if (Notifications.Enabled && !Notifications.IsPaused) toasts.Register();
                outcome = FirstUse.TrayHint(Notifications.Enabled, Notifications.IsPaused, toasts.IsReady);
                if (outcome == "show")
                {
                    var notification = new AppNotificationBuilder().AddArgument("action", FirstUse.TrayHintAction)
                        .AddText("Message Link is still running")
                        .AddText("Find it in the system tray to open it or quit.")
                        .MuteAudio().BuildNotification();
                    notification.Tag = "tray-hint"; notification.Group = "app";
                    notification.Expiration = DateTimeOffset.UtcNow.AddDays(1);
                    AppNotificationManager.Default.Show(notification);
                    outcome = "shown";
                }
            }
            catch (Exception failure) { outcome = "failed error=" + failure.GetType().Name; }
            AppLog.Write($"tray hint {outcome}");
        });
    }

    // ---- After a crash ----

    // Opened here, before the first frame, so it is part of the window as it appears rather than a bar that pushes the
    // list down a moment later. Closed by its X or by saving the logs; the next launch after a clean exit has none.
    private void OpenCrashNoticeIfDue()
    {
        var decision = RunMarker.CrashNotice(Program.PreviousExit, RunMarker.PreviousVersion, RunMarker.CurrentVersion);
        if (decision == "upgraded") AppLog.Write("crash notice skipped reason=upgraded");
        if (decision != "show") return;
        CrashNotice.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (_, _) => UpdateCompactNotices());
        CrashNotice.IsOpen = true;
        AppLog.Write("crash notice shown");
    }

    // The log viewer's Export logs: this run's logs and the run before, which is the one that ended.
    private async void CrashNoticeSave_Click(object sender, RoutedEventArgs args)
    {
        if (closed) return;
        CrashNoticeSave.IsEnabled = false;
        try
        {
            var outcome = await SaveAllLogsAsync(AppWindow.Id);
            if (closed) return;
            AppLog.Write($"crash notice {(outcome == "saved" ? "saved" : "save_" + outcome)}");
            if (outcome == "saved") CrashNotice.IsOpen = false;
            else if (outcome == "failed") CrashNotice.Message = "The logs could not be saved there. Try another folder.";
        }
        finally { if (!closed) CrashNoticeSave.IsEnabled = true; }
    }

    private void CrashNotice_CloseButtonClick(InfoBar sender, object args) => AppLog.Write("crash notice dismissed");
}
