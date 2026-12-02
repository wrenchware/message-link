using Microsoft.UI.Xaml;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// The window's part in a Store update (App.StoreUpdates.cs): what it is doing now, the quit itself, and Settings → About's
// Restart to update, shown once an update has downloaded.
public sealed partial class MainWindow
{
    // When the window last went to the tray, or the background launch began. Read only while it is hidden.
    private long hiddenAt = Environment.TickCount64;

    private Microsoft.UI.Xaml.FrameworkElement UpdateCard => settingsView is null ? null! : (Microsoft.UI.Xaml.FrameworkElement)settingsView.FindName("UpdateCard");
    private Microsoft.UI.Xaml.Controls.Button RestartToUpdateButton => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.Button)settingsView.FindName("RestartToUpdateButton");
    private Microsoft.UI.Xaml.Controls.TextBlock UpdateStatus => settingsView is null ? null! : (Microsoft.UI.Xaml.Controls.TextBlock)settingsView.FindName("UpdateStatus");

    // QuitForCommandAsync's checks, saying why rather than only logging it, under an update's rule (LeaveWay.RestartToUpdate; the
    // schedule's window rule is the App's, after this). A message in its Undo send wait is a send, not something to turn back into a
    // draft for an update. Drafts and layout are written first, so a quit that goes ahead loses nothing Quit would have kept.
    internal async Task<string?> PrepareUpdateQuitAsync()
    {
        if (closed) return "shutting_down";
        if (LeavePolicy.Blocker(ReadLeaveFacts() with { UnsavedDrafts = false }, LeaveWay.RestartToUpdate) is { } early) return early;
        await FlushForLeaveAsync();
        return LeavePolicy.Blocker(ReadLeaveFacts(), LeaveWay.RestartToUpdate);
    }

    // CloseWithConversationWindowsAsync, made for an update: the window stays usable while the conversation windows close
    // and the drafts are written, so everything is checked once more after the last wait, and the app's flags (commit) are
    // set and the window closed with nothing awaited in between. A refusal keeps this run, says why, and shows nothing:
    // the schedule's install happens with the window in the tray, where a notice would pull it forward.
    internal async Task<string?> CloseForUpdateAsync(Func<string?> blocker, Action commit)
    {
        if (closed) return "shutting_down";
        try { await conversationWindows.FreezeLayoutAsync(); }
        catch (Exception failure) { AppLog.Write($"close conversation windows save error={failure.GetType().Name}"); }
        if (!await conversationWindows.CloseAllAsync()) { conversationWindows.ThawLayout(); return "conversation_window"; }
        await layoutWriter.FlushAsync();
        await Composer.FlushDraftsAsync();
        await FlushLabelsAsync();
        // From here to Close nothing is awaited.
        if ((closed ? "shutting_down" : blocker()) is { } refusal)
        {
            conversationWindows.ThawLayout();
            return refusal;
        }
        commit();
        closingApproved = true;
        Close();
        return null;
    }

    // From the update's schedule, on the interface thread; and when Settings is first built.
    internal void StoreUpdateChanged()
    {
        if (settingsView is null || closed) return;
        var ready = App.Current.StoreUpdates is { IsReady: true };
        UpdateCard.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        RestartToUpdateButton.IsEnabled = ready;
        if (!ready) UpdateStatus.Visibility = Visibility.Collapsed;
    }

    internal async void RestartToUpdate_Click(object sender, RoutedEventArgs args)
    {
        if (App.Current.StoreUpdates is not { } updates) return;
        RestartToUpdateButton.IsEnabled = false;
        UpdateStatus.Visibility = Visibility.Collapsed;
        string? reason;
        try { reason = await updates.RestartNowAsync(); }
        catch (Exception failure) { reason = "failed_" + failure.GetType().Name; }
        if (reason is null || closed) return;
        UpdateStatus.Text = StoreUpdatePolicy.Explain(reason);
        UpdateStatus.Visibility = Visibility.Visible;
        RestartToUpdateButton.IsEnabled = updates.IsReady;
    }
}
