using CommunityToolkit.Mvvm.ComponentModel;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

public sealed class NotificationSettings : ObservableObject
{
    private readonly NotificationPreferences preferences;
    private readonly WindowsNotifications notifications;
    private readonly string path = MessageLink.App.Services.AppPaths.Combine("notifications-enabled.txt");
    private readonly string repeatPath = MessageLink.App.Services.AppPaths.Combine("notifications-repeat.txt");
    private readonly string pausePath = MessageLink.App.Services.AppPaths.Combine("notifications-paused-until.txt");
    private bool enabled = true;
    private bool repeatUnread;
    private string status = "";
    private string testStatus = "";
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? pauseTimer;
    public bool Enabled
    {
        get => enabled;
        set { if (SetProperty(ref enabled, value)) { SaveEnabled(value); OnPropertyChanged(nameof(CanPause)); } }
    }
    public bool RepeatUnread
    {
        get => repeatUnread;
        set
        {
            if (!SetProperty(ref repeatUnread, value)) return;
            preferences.RepeatInterval = value ? TimeSpan.FromMinutes(15) : null;
            try { Directory.CreateDirectory(Path.GetDirectoryName(repeatPath)!); File.WriteAllText(repeatPath, value ? "true" : "false"); }
            catch (IOException) { Status = "Repeat notification preference couldn't be saved."; }
        }
    }
    // Two lines, because the test is under Troubleshooting and the preference is not: Status belongs beside the
    // toggle it reports on, TestStatus beside the button that produced it.
    public string Status { get => status; set => SetProperty(ref status, value); }
    public string TestStatus { get => testStatus; set => SetProperty(ref testStatus, value); }
    public bool IsHandlingAction { get; set; }
    public bool IsReady => notifications.IsReady;

    // Pause notifications. Shared by the tray, Settings and the command palette. While paused, every
    // notification still goes to Notification Center, silently, exactly as when nobody is at the PC.
    public NotificationPause Pause { get; } = new();
    public bool IsPaused => Pause.IsPaused;
    public string PauseSummary => Pause.Describe();
    // With notifications off there is nothing to pause.
    public bool CanPause => Enabled;
    public event EventHandler? PauseChanged;

    public NotificationSettings(NotificationPreferences preferences, WindowsNotifications notifications)
    {
        this.preferences = preferences; this.notifications = notifications;
        try { enabled = !File.Exists(path) || File.ReadAllText(path).Trim() != "false"; }
        catch (IOException) { Status = "Couldn't read notification preferences."; }
        preferences.Enabled = enabled;
        try { repeatUnread = File.Exists(repeatPath) && File.ReadAllText(repeatPath).Trim() == "true"; }
        catch (IOException) { Status = "Couldn't read repeat notification preferences."; }
        preferences.RepeatInterval = repeatUnread ? TimeSpan.FromMinutes(15) : null;
        preferences.Options = optionsStore.Load();
        // The pause comes first and being away second: either one sends a notification silently to Notification Center.
        if (NotificationPauseFile.Attach(preferences, Pause, pausePath)) { AppLog.Write("notifications pause restored"); ArmPauseTimer(); }
        // Every change is announced from here, the end of a pause included: Resume on one that has run out still clears it.
        Pause.Changed += (_, _) => RaisePause();
    }

    // Notification options: services turned off, sounds, and what a notification shows. Every change applies at once
    // and is saved as it is made.
    private readonly NotificationOptionsStore optionsStore = new(NotificationOptionsStore.DefaultPath);
    public NotificationOptions Options => preferences.Options;
    public void SetOptions(NotificationOptions options)
    {
        if (options == preferences.Options) return;
        preferences.Options = options;
        optionsStore.Save(options);
        OnPropertyChanged(nameof(Options));
    }

    public void PauseFor(TimeSpan duration, string from)
    {
        Pause.PauseFor(duration);
        SavePause();
        AppLog.Write($"notifications paused minutes={(int)Math.Round(duration.TotalMinutes)} from={from}");
        ArmPauseTimer();
    }

    public void PauseUntilMorning(string from)
    {
        Pause.PauseUntilMorning();
        SavePause();
        AppLog.Write($"notifications paused until=morning from={from}");
        ArmPauseTimer();
    }

    public void Resume(string from)
    {
        var early = Pause.IsPaused;
        pauseTimer?.Stop();
        Pause.Resume();
        NotificationPauseFile.Delete(pausePath);
        AppLog.Write($"notifications resumed from={from} early={early}");
    }

    private void RaisePause()
    {
        OnPropertyChanged(nameof(IsPaused));
        OnPropertyChanged(nameof(PauseSummary));
        PauseChanged?.Invoke(this, EventArgs.Empty);
    }

    // Announces the end of a pause to whatever shows it, and wakes at local midnight on the way so a Settings page left
    // open does not keep saying "tomorrow" on the morning it ends. Nothing depends on this for correctness: IsPaused is
    // worked out from the clock whenever it is read, so a timer that fires late (after sleep) only delays the words.
    private void ArmPauseTimer()
    {
        if (Pause.NextChange() is not { } next) return;
        if (pauseTimer is null)
        {
            var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if (queue is null) return;
            pauseTimer = queue.CreateTimer();
            pauseTimer.IsRepeating = false;
            pauseTimer.Tick += (_, _) => PauseTimer_Tick();
        }
        pauseTimer.Stop();
        var wait = next - DateTimeOffset.UtcNow;
        pauseTimer.Interval = wait < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : wait + TimeSpan.FromMilliseconds(50);
        pauseTimer.Start();
    }

    private void PauseTimer_Tick()
    {
        // Still paused: midnight passed (the summary's words changed) or the timer fired early (the clock moved).
        if (Pause.IsPaused) { OnPropertyChanged(nameof(PauseSummary)); ArmPauseTimer(); return; }
        Pause.Resume();
        NotificationPauseFile.Delete(pausePath);
        AppLog.Write("notifications pause ended");
    }

    private void SavePause()
    {
        if (NotificationPauseFile.Save(Pause, pausePath) is { } error) AppLog.Write($"notifications pause save failed error={error}");
    }

    private void SaveEnabled(bool value)
    {
        preferences.Enabled = value;
        try { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, value ? "true" : "false"); }
        catch (IOException) { Status = "Notification preference couldn't be saved."; }
    }
    public async Task TestAsync()
    {
        if (!notifications.IsReady) { TestStatus = notifications.Status; return; }
        try { await notifications.ShowTestAsync(); TestStatus = "Test notification requested. Check Windows Notification Center if banners are suppressed."; }
        catch (Exception) { TestStatus = "Windows couldn't show the test notification. Check Windows notification settings."; }
    }
}
